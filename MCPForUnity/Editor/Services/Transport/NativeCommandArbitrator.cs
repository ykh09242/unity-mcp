using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.Transport
{
    // Diagnostics describe retained ownership; they never authorize release or replay.
    internal sealed class NativeRecoveryDetails
    {
        [JsonProperty("source")]
        public string Source { get; }

        [JsonProperty("phase")]
        public string Phase { get; }

        [JsonProperty("reason")]
        public string Reason { get; }

        [JsonProperty("mode")]
        public string Mode { get; }

        [JsonProperty("message")]
        public string Message { get; }

        [JsonProperty("job_id", NullValueHandling = NullValueHandling.Ignore)]
        public string JobId { get; }

        [JsonProperty("generation", NullValueHandling = NullValueHandling.Ignore)]
        public string Generation { get; }

        [JsonIgnore]
        internal string Action { get; }

        internal NativeRecoveryDetails(
            string source,
            string phase,
            string reason,
            string mode,
            string action,
            string message,
            string jobId = null,
            string generation = null
        )
        {
            Source = source;
            Phase = phase;
            Reason = reason;
            Mode = mode;
            Action = action;
            Message = message;
            JobId = jobId;
            Generation = generation;
        }

        internal bool Matches(NativeRecoveryDetails other) =>
            other != null
            && Source == other.Source
            && Phase == other.Phase
            && Reason == other.Reason
            && Mode == other.Mode
            && Action == other.Action
            && Message == other.Message
            && JobId == other.JobId
            && Generation == other.Generation;
    }

    internal readonly struct NativeAdmissionBlocker
    {
        internal string Reason { get; }
        internal bool Retryable { get; }
        internal NativeRecoveryDetails Recovery { get; }
        internal string RecoveryAction => Recovery?.Action ?? (Reason == "recovery_required" ? "inspect_native_work" : null);

        internal NativeAdmissionBlocker(string reason, bool retryable, NativeRecoveryDetails recovery = null)
        {
            Reason = reason;
            Recovery = recovery;
            Retryable =
                retryable && (reason == "operation_busy" || reason == "editor_compiling" || reason == "editor_importing" || reason == "native_job_active");
        }
    }

    /// <summary>One Editor-domain authority. Admission never waits while a transport owns its wire.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class NativeCommandArbitrator
    {
        internal const string Capability = "native_arbitration_v1";
        internal static readonly NativeCommandArbitrator Shared = new NativeCommandArbitrator(
            (command, parameters) =>
                NativeOperationBarriers.TryGetBlocker(command, parameters, out NativeAdmissionBlocker reason) ? reason : (NativeAdmissionBlocker?)null
        );
        private static readonly AsyncLocal<Lease> CompositionContext = new AsyncLocal<Lease>();
        private readonly object gate = new object();
        private readonly HashSet<Lease> active = new HashSet<Lease>();
        private readonly Func<string, JObject, NativeAdmissionBlocker?> blocker;
        internal string Generation { get; } = Guid.NewGuid().ToString("N");

        // The trusted composer consumes the handoff before its first await. Child/custom tasks
        // cannot inherit a reentrancy capability from the surrounding ExecutionContext.
        internal static Lease TakeCompositionLease()
        {
            var lease = CompositionContext.Value;
            CompositionContext.Value = null;
            return lease;
        }

        // Exclusive handlers may invoke project callbacks (menu actions, property getters,
        // OnEnable/OnValidate or import hooks) that start Client requests. Only audited reads
        // can claim a narrower package candidate while another read-only request is retained.
        internal static string BarrierCandidate(string commandName, ToolOperationMode mode, bool trustedBuiltIn) =>
            // Preserve the built-in editor action for Play exit admission.
            // It retains the same package-query fence as other exclusive commands.
            trustedBuiltIn && (mode != ToolOperationMode.Exclusive || commandName == "manage_editor")
                ? commandName
                : null;

        internal object CaptureStatus()
        {
            lock (gate)
            {
                int reads = 0,
                    writers = 0;
                foreach (var lease in active)
                    if (lease.Mode == ToolOperationMode.SharedRead)
                        reads++;
                    else
                        writers++;
                return new
                {
                    version = 1,
                    instance_generation = Generation,
                    active_reads = reads,
                    active_writers = writers,
                    owners = active.OrderBy(lease => lease.Started).Take(16).Select(lease => lease.CaptureStatus()).ToArray(),
                    owners_omitted = Math.Max(0, active.Count - 16),
                };
            }
        }

        internal NativeCommandArbitrator(Func<string, JObject, NativeAdmissionBlocker?> blocker) =>
            this.blocker = blocker ?? throw new ArgumentNullException(nameof(blocker));

        internal bool TryAcquire(ToolOperationMode mode, string command, JObject parameters, Lease parent, out Lease lease, out NativeAdmissionBlocker reason)
        {
            lease = null;
            reason = default;
            // The caller is on the Editor thread. Owners, not cached public job outcomes, supply barriers.
            var barrier = mode == ToolOperationMode.Control ? null : blocker(command, parameters);
            if (barrier.HasValue)
            {
                reason = barrier.Value;
                return false;
            }
            lock (gate)
            {
                if (parent != null)
                {
                    if (!ReferenceEquals(parent.Owner, this) || !active.Contains(parent) || parent.Mode != ToolOperationMode.Exclusive)
                    {
                        reason = new NativeAdmissionBlocker("stale_parent", false);
                        return false;
                    }
                    lease = new Lease(null, mode);
                    return true;
                }
                if (mode != ToolOperationMode.Control)
                {
                    foreach (var running in active)
                    {
                        if (mode == ToolOperationMode.Exclusive || running.Mode == ToolOperationMode.Exclusive)
                        {
                            reason = new NativeAdmissionBlocker("operation_busy", true);
                            return false;
                        }
                    }
                }
                lease = new Lease(mode == ToolOperationMode.Control ? null : this, mode);
                if (lease.Owner != null)
                    active.Add(lease);
                return true;
            }
        }

        internal static IDisposable EnterComposition(Lease lease)
        {
            var previous = CompositionContext.Value;
            CompositionContext.Value = lease;
            return new CompositionScope(previous);
        }

        private sealed class CompositionScope : IDisposable
        {
            private readonly Lease previous;

            internal CompositionScope(Lease previous) => this.previous = previous;

            public void Dispose() => CompositionContext.Value = previous;
        }

        internal sealed class Lease : IDisposable
        {
            internal NativeCommandArbitrator Owner { get; }
            internal ToolOperationMode Mode { get; }
            internal bool IsActive => Volatile.Read(ref disposed) == 0;
            internal long Started { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
            private string tool = "custom_or_unknown";
            private string phase = "handler";
            private CancellationToken cancellation;
            private int disposed;

            internal Lease(NativeCommandArbitrator owner, ToolOperationMode mode)
            {
                Owner = owner;
                Mode = mode;
            }

            internal void Describe(string command, bool trustedBuiltIn, CancellationToken token)
            {
                if (Owner == null)
                    return;
                lock (Owner.gate)
                {
                    // Unknown/custom names can be caller-controlled. Never retain parameters,
                    // raw command IDs, paths or arbitrary exception text in ownership status.
                    tool =
                        trustedBuiltIn && command != null && command.Length <= 64 && command.All(c => c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_')
                            ? command
                            : "custom_or_unknown";
                    cancellation = token;
                }
            }

            internal void HandlerSettled()
            {
                if (Owner != null)
                    lock (Owner.gate)
                        phase = "cancellation_settlement";
            }

            // Called under Owner.gate. Observing status has no authority to release ownership.
            internal object CaptureStatus() =>
                new
                {
                    tool,
                    mode = Mode == ToolOperationMode.SharedRead ? "shared_read" : "exclusive",
                    phase,
                    age_ms = Math.Max(0, (long)((System.Diagnostics.Stopwatch.GetTimestamp() - Started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency)),
                    cancellation_requested = cancellation.IsCancellationRequested,
                    recovery_action = "wait_for_owner_settlement",
                };

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0 || Owner == null)
                    return;
                lock (Owner.gate)
                    Owner.active.Remove(this);
            }
        }
    }

    internal sealed class NativeCommandBlockedException : InvalidOperationException
    {
        internal NativeAdmissionBlocker Blocker { get; }
        internal string Reason => Blocker.Reason;

        internal NativeCommandBlockedException(NativeAdmissionBlocker blocker)
            : base("Native command was not started: " + blocker.Reason) => Blocker = blocker;
    }
}
