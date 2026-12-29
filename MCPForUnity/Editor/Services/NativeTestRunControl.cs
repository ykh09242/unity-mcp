using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine.Events;

namespace MCPForUnity.Editor.Services
{
    /// <summary>GUID-scoped passive termination evidence. Only public CancelTestRun mutates Unity execution.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class NativeTestRunControl : IDisposable
    {
        internal static bool DisableForTests = false;
        internal static Func<string, long, NativeTestRunControl> FactoryOverride = null;
        private readonly Func<double> clock;
        private readonly Func<RunnerSnapshot> snapshot;
        private readonly Func<string, bool> cancel;
        private Binding binding;
        private long tick;
        private long finalTick = -1;
        private long editorUpdates;
        private long finalEditorUpdates = -1;
        private double? finalWitnessUptime;
        private double? lastEditorUpdateUptime;
        private double? lastSnapshotUptime;
        private int? registeredCount;
        private int? activeCount;
        private int? serializedActiveCount;
        private bool? globalActive;
        private string lastSnapshotError;
        private bool restoredAfterReload;
        private bool observerUnavailable;
        private bool laterTurn;
        private bool disposed;
        private EditorApplication.CallbackFunction scheduledTurn;
        private Action<Action> defer = action => action();
        internal Func<bool> Persist;
        internal JObject State { get; private set; }
        internal bool CanRequest => !disposed && !Released && !OwnershipLost && (binding != null || FactoryOverride != null);
        private bool OwnershipLost => observerUnavailable || (bool?)State["observation_lost"] == true;
        internal bool Released => (bool?)State["released"] == true;
        internal bool Requested => State["reason"]?.Type == JTokenType.String;
        internal bool CancelAccepted => (string)State["request_state"] == "accepted";
        internal string NativeGuid => (string)State["native_guid"];

        // Injected snapshots never invoke Unity's runner or change Editor preferences/settings.
        internal NativeTestRunControl(string jobId, double timeoutMs, Func<double> clock, Func<JObject> snapshot, Func<string, bool> cancel)
            : this(jobId, timeoutMs, clock, () => RunnerSnapshot.FromJson(snapshot()), cancel) { }

        internal NativeTestRunControl(string jobId, double timeoutMs, Func<double> clock, Func<RunnerSnapshot> snapshot, Func<string, bool> cancel)
        {
            this.clock = clock;
            this.snapshot = snapshot;
            this.cancel = cancel;
            double started = clock();
            State = new JObject
            {
                ["version"] = 1,
                ["job_id"] = jobId,
                ["framework"] = null,
                ["editor_session"] = "injected",
                ["started_uptime"] = started,
                ["deadline_uptime"] = timeoutMs > 0 ? started + timeoutMs / 1000 : JValue.CreateNull(),
                ["termination"] = "not_started",
                ["request_state"] = "none",
                ["released"] = false,
                ["final_witness"] = false,
                ["native_invoked"] = false,
            };
        }

        internal static bool Available
        {
            get
            {
                if (DisableForTests)
                    return false;
                if (FactoryOverride != null)
                    return true;
                try
                {
                    using var probe = new Binding(typeof(TestRunnerApi));
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        private static string Session()
        {
            const string key = "MCPForUnity.NativeTestControlSessionV1";
            string value = SessionState.GetString(key, "");
            if (string.IsNullOrEmpty(value))
            {
                value = Guid.NewGuid().ToString("N");
                SessionState.SetString(key, value);
            }
            return value;
        }

        internal static NativeTestRunControl Create(string jobId, long timeoutMs)
        {
            if (DisableForTests)
                return null;
            if (FactoryOverride != null)
                return FactoryOverride(jobId, timeoutMs);
            Binding native = null;
            try
            {
                native = new Binding(typeof(TestRunnerApi));
                var control = new NativeTestRunControl(jobId, timeoutMs, () => EditorApplication.timeSinceStartup, native.Snapshot, native.Cancel);
                control.binding = native;
                control.defer = control.ScheduleLaterEditorUpdate;
                control.State["editor_session"] = Session();
                var version = InstalledFrameworkVersion();
                control.State["framework"] = version == null ? JValue.CreateNull() : new JValue(version);
                native.Subscribe(control.ObserveFinal);
                return control;
            }
            catch
            {
                native?.Dispose();
                return null;
            }
        }

        private static string InstalledFrameworkVersion()
        {
            try
            {
                string version = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(TestRunnerApi).Assembly)?.version;
                return string.IsNullOrWhiteSpace(version) || version.Length > 128 ? null : version;
            }
            catch
            {
                // Package metadata is diagnostic. The installed runner supplies the control contract.
                return null;
            }
        }

        internal static NativeTestRunControl Restore(string jobId, JObject state)
        {
            if (!ValidState(state, jobId))
                return null;
            bool released = (bool)state["released"];
            var control = released ? null : Create(jobId, 0);
            if (control == null)
            {
                control = new NativeTestRunControl(jobId, 0, () => EditorApplication.timeSinceStartup, () => null, _ => false);
                control.State = (JObject)state.DeepClone();
                if (!released)
                    control.State["termination"] = "unknown";
                control.observerUnavailable = true;
                control.restoredAfterReload = true;
                return control;
            }
            control.State = (JObject)state.DeepClone();
            control.restoredAfterReload = true;
            if (FactoryOverride == null && (string)state["editor_session"] != Session())
            {
                control.State["observation_lost"] = true;
                control.State["termination"] = "unknown";
            }
            if ((bool?)state["final_witness"] == true)
            {
                control.finalTick = 0;
                control.finalEditorUpdates = 0;
                control.defer(() => control.laterTurn = true);
            }
            return control;
        }

        internal static bool ValidState(JToken token, string jobId)
        {
            try
            {
                if (
                    token is not JObject value
                    || Encoding.UTF8.GetByteCount(value.ToString(Newtonsoft.Json.Formatting.None)) > 1536
                    || value["version"]?.Type != JTokenType.Integer
                    || (int?)value["version"] != 1
                    || value["job_id"]?.Type != JTokenType.String
                    || (string)value["job_id"] != jobId
                    || value["framework"] == null
                    || value["framework"].Type != JTokenType.Null
                        && (
                            value["framework"].Type != JTokenType.String
                            || string.IsNullOrWhiteSpace((string)value["framework"])
                            || ((string)value["framework"]).Length > 128
                        )
                )
                    return false;
                if (
                    value["editor_session"]?.Type != JTokenType.String
                    || string.IsNullOrWhiteSpace((string)value["editor_session"])
                    || ((string)value["editor_session"]).Length > 64
                    || value["released"]?.Type != JTokenType.Boolean
                    || value["final_witness"]?.Type != JTokenType.Boolean
                    || value["native_invoked"]?.Type != JTokenType.Boolean
                )
                    return false;
                if (value["started_uptime"] == null || value["started_uptime"].Type == JTokenType.Null)
                    return false;
                foreach (string key in new[] { "started_uptime", "deadline_uptime", "requested_uptime" })
                    if (
                        value[key] != null
                        && value[key].Type != JTokenType.Null
                        && (
                            value[key].Type != JTokenType.Integer && value[key].Type != JTokenType.Float
                            || double.IsNaN((double)value[key])
                            || double.IsInfinity((double)value[key])
                            || (double)value[key] < 0
                        )
                    )
                        return false;
                double started = (double)value["started_uptime"];
                if (value["deadline_uptime"] != null && value["deadline_uptime"].Type != JTokenType.Null)
                {
                    double deadline = (double)value["deadline_uptime"];
                    if (deadline < started || deadline - started > TestJobManager.MaxRunTimeoutMs / 1000d + 0.000001)
                        return false;
                }
                bool hasReason = value["reason"] != null && value["reason"].Type != JTokenType.Null;
                bool hasRequestTime = value["requested_uptime"] != null && value["requested_uptime"].Type != JTokenType.Null;
                if (hasReason != hasRequestTime || hasRequestTime && (double)value["requested_uptime"] < started)
                    return false;
                if (
                    value["native_guid"] != null
                    && value["native_guid"].Type != JTokenType.Null
                    && (value["native_guid"].Type != JTokenType.String || !Guid.TryParse((string)value["native_guid"], out _))
                )
                    return false;
                foreach (string key in new[] { "ambiguous", "observation_lost", "settled" })
                    if (value[key] != null && value[key].Type != JTokenType.Boolean)
                        return false;
                string termination = (string)value["termination"],
                    request = (string)value["request_state"];
                if (
                    !new[] { "not_started", "running", "cleanup_pending", "confirmed", "unknown" }.Contains(termination)
                    || !new[] { "none", "pending", "accepted", "not_accepted_or_already_pending", "persistence_failed", "unknown" }.Contains(request)
                )
                    return false;
                if (
                    value["reason"] != null
                    && value["reason"].Type != JTokenType.Null
                    && (value["reason"].Type != JTokenType.String || (string)value["reason"] != "user" && (string)value["reason"] != "deadline")
                )
                    return false;
                if (hasReason && request == "none" || !hasReason && request != "none" && (request != "unknown" || (bool?)value["observation_lost"] != true))
                    return false;
                bool invoked = (bool)value["native_invoked"],
                    released = (bool)value["released"],
                    final = (bool)value["final_witness"];
                bool hasGuid = value["native_guid"] != null && value["native_guid"].Type != JTokenType.Null;
                if ((request == "accepted" || request == "not_accepted_or_already_pending") && !hasGuid)
                    return false;
                if (hasGuid && !invoked || final && !hasGuid || (bool?)value["settled"] == true && !released)
                    return false;
                if (released && (bool?)value["observation_lost"] == true || released && (bool?)value["ambiguous"] == true)
                    return false;
                if (released && (termination == "not_started" ? invoked || hasGuid || final : termination != "confirmed" || !final || !hasGuid))
                    return false;
                if (termination == "confirmed" && !released || termination == "running" && (!invoked || !hasGuid))
                    return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool Save()
        {
            try
            {
                return Persist == null || Persist();
            }
            catch
            {
                return false;
            }
        }

        internal void BindGuid(string guid)
        {
            if (Requested || Released)
                throw new InvalidOperationException("Test job stopped before native admission.");
            if (!Guid.TryParse(guid, out _))
            {
                State["observation_lost"] = true;
                State["termination"] = "unknown";
                Save();
                return;
            }
            State["native_invoked"] = true;
            State["native_guid"] = guid;
            State["termination"] = "running";
            if (!Save())
            {
                State["observation_lost"] = true;
                State["termination"] = "unknown";
            }
        }

        internal double RemainingRunMs =>
            (double?)State["deadline_uptime"] is double deadline ? Math.Max(0, (deadline - clock()) * 1000) : double.PositiveInfinity;

        internal void CheckAdmission()
        {
            Tick();
            if (Requested || Released)
                throw new InvalidOperationException("Test job stopped before native admission.");
            if ((bool?)State["observation_lost"] == true || (bool?)State["native_invoked"] == true)
                throw new InvalidOperationException("Native ownership is already executing or unknown.");
            if (NativeGuid == null)
            {
                if (!snapshot().Idle)
                    throw new InvalidOperationException("A foreign Unity test run is already in progress.");
            }
        }

        internal void MarkExecuting()
        {
            State["native_invoked"] = true;
            try
            {
                if (!Save())
                    throw new InvalidOperationException("Native ownership could not be persisted before execution.");
                // The ownership write is the last synchronous step before Execute. It may
                // consume either budget, even when the previous admission check passed.
                if (RemainingRunMs <= 0)
                {
                    State["native_invoked"] = false;
                    Request("deadline");
                    throw new InvalidOperationException("Native test job deadline exceeded before execution.");
                }
                TestJobManager.CheckInitializationDeadline((string)State["job_id"]);
            }
            catch
            {
                // Execute has not been called. The caller retires this control on failure.
                State["native_invoked"] = false;
                throw;
            }
        }

        internal static JObject CorruptState(string jobId) =>
            new JObject
            {
                ["version"] = 1,
                ["job_id"] = jobId,
                ["framework"] = null,
                ["editor_session"] = "unknown",
                ["started_uptime"] = 0,
                ["deadline_uptime"] = null,
                ["released"] = false,
                ["final_witness"] = false,
                ["native_invoked"] = true,
                ["observation_lost"] = true,
                ["termination"] = "unknown",
                ["request_state"] = "unknown",
            };

        internal void RetireQueued()
        {
            if (NativeGuid != null || (bool?)State["native_invoked"] == true || (bool?)State["observation_lost"] == true)
                return;
            State["released"] = true;
            State["termination"] = "not_started";
            Save();
        }

        internal void Request(string reason)
        {
            if (disposed || Released || Requested)
                return;
            State["reason"] = reason;
            State["requested_uptime"] = clock();
            State["request_state"] = "pending";
            if (!Save())
            {
                State["request_state"] = "persistence_failed";
                State["termination"] = "unknown";
                return;
            }
            if (OwnershipLost)
            {
                State["termination"] = "unknown";
                State["request_state"] = "unknown";
                Save();
                return;
            }
            if (NativeGuid == null)
            {
                if ((bool?)State["native_invoked"] == true)
                {
                    State["termination"] = "unknown";
                    State["request_state"] = "unknown";
                    Save();
                    return;
                }
                State["termination"] = "not_started";
                State["released"] = true;
                if (!Save())
                {
                    State["released"] = false;
                    State["termination"] = "unknown";
                }
                return;
            }
            try
            {
                State["request_state"] = cancel(NativeGuid) ? "accepted" : "not_accepted_or_already_pending";
            }
            catch
            {
                State["request_state"] = "unknown";
            }
            State["termination"] = "cleanup_pending";
            Save();
        }

        internal void ObserveFinal(string guid)
        {
            if (disposed || Released || (bool?)State["final_witness"] == true || NativeGuid == null || guid != NativeGuid)
                return;
            State["final_witness"] = true;
            State["termination"] = "cleanup_pending";
            finalTick = tick;
            finalEditorUpdates = editorUpdates;
            finalWitnessUptime = clock();
            if (!Save())
            {
                State["final_witness"] = false;
                State["observation_lost"] = true;
                return;
            }
            laterTurn = false;
            defer(() => laterTurn = true);
        }

        private void ScheduleLaterEditorUpdate(Action callback)
        {
            if (scheduledTurn != null)
                EditorApplication.update -= scheduledTurn;
            EditorApplication.CallbackFunction scheduled = null;
            scheduled = () =>
            {
                EditorApplication.update -= scheduled;
                if (scheduledTurn == scheduled)
                    scheduledTurn = null;
                if (!disposed)
                    callback();
            };
            scheduledTurn = scheduled;
            EditorApplication.update += scheduled;
        }

        // All values are cached from the existing monitor. Status reads never probe UTF.
        internal Transport.NativeRecoveryDetails RecoveryDetails()
        {
            if (Released)
                return null;
            string reason;
            string mode;
            string message;
            if ((bool?)State["ambiguous"] == true)
            {
                reason = "test_callback_attribution_ambiguous";
                mode = "restart_required";
                message = "A foreign or incoherent test runner made callback attribution ambiguous. The retained owner cannot safely release native work.";
            }
            else if ((bool?)State["observation_lost"] == true)
            {
                reason = "test_ownership_evidence_lost";
                mode = "restart_required";
                message = "The persisted test ownership or completion evidence was lost. An idle Editor cannot prove that this native run stopped.";
            }
            else if (NativeGuid == null && (bool?)State["native_invoked"] == true)
            {
                reason = "test_native_guid_missing";
                mode = "restart_required";
                message = "Native test execution was invoked without a retained run GUID. Completion cannot be attributed safely to this owner.";
            }
            else if ((string)State["termination"] != "unknown")
                return null;
            else if (observerUnavailable || disposed)
            {
                reason = "test_native_observer_unavailable";
                mode = "unknown";
                message =
                    "The test run is retained, but its native observer is unavailable. Inspect Test Runner and restore supported observation before retrying.";
            }
            else
            {
                reason = lastSnapshotError != null ? "test_native_snapshot_unavailable" : "test_final_witness_pending";
                mode = "recoverable";
                message =
                    lastSnapshotError != null
                        ? "The retained test observer could not read a native snapshot. It will reconcile later observations; keep waiting for native cleanup."
                        : "The retained test observer has not received this run's final completion witness. Idle snapshots alone cannot release the owner.";
            }
            return new Transport.NativeRecoveryDetails(
                "tests",
                "native_cleanup",
                reason,
                mode,
                mode == "recoverable" ? "wait_for_test_cleanup"
                    : mode == "restart_required" ? "inspect_native_work_then_restart_editor"
                    : "inspect_native_work",
                message,
                (string)State["job_id"]
            );
        }

        internal JObject Diagnostics() =>
            new JObject
            {
                ["editor_update_count"] = editorUpdates,
                ["editor_updates_since_final"] = finalEditorUpdates < 0 ? JValue.CreateNull() : editorUpdates - finalEditorUpdates,
                ["last_editor_update_uptime"] = lastEditorUpdateUptime.HasValue ? new JValue(lastEditorUpdateUptime.Value) : JValue.CreateNull(),
                ["tick_count"] = tick,
                ["ticks_since_final"] = finalTick < 0 ? JValue.CreateNull() : tick - finalTick,
                ["final_witness_uptime"] = finalWitnessUptime.HasValue ? new JValue(finalWitnessUptime.Value) : JValue.CreateNull(),
                ["deferred_turn_seen"] = laterTurn,
                ["last_snapshot_uptime"] = lastSnapshotUptime.HasValue ? new JValue(lastSnapshotUptime.Value) : JValue.CreateNull(),
                ["registered_count"] = registeredCount.HasValue ? new JValue(registeredCount.Value) : JValue.CreateNull(),
                ["active_count"] = activeCount.HasValue ? new JValue(activeCount.Value) : JValue.CreateNull(),
                ["serialized_active_count"] = serializedActiveCount.HasValue ? new JValue(serializedActiveCount.Value) : JValue.CreateNull(),
                ["global_active"] = globalActive.HasValue ? new JValue(globalActive.Value) : JValue.CreateNull(),
                ["last_snapshot_error"] = lastSnapshotError == null ? JValue.CreateNull() : new JValue(lastSnapshotError),
                ["restored_after_reload"] = restoredAfterReload,
            };

        internal void NoteEditorUpdate()
        {
            editorUpdates++;
            lastEditorUpdateUptime = clock();
        }

        // Re-read all three sources on every observation. Ownership needs their
        // separate counts and whether all rows share one ID, not a JSON graph.
        internal struct RunnerSnapshot
        {
            internal int Registered,
                Active,
                SerializedActive;
            internal bool GlobalActive;
            private string first;
            private bool mixed;

            internal bool Idle => !GlobalActive && Registered == 0 && Active == 0 && SerializedActive == 0;

            internal bool HasForeign(string owner) => mixed || (first != null && first != owner);

            internal bool Coherent(string owner) => GlobalActive && Registered == 1 && Active == 1 && SerializedActive == 1 && !HasForeign(owner);

            internal void Observe(string id)
            {
                if (id == null || id.Length > 64)
                    throw new InvalidOperationException();
                first ??= id;
                mixed |= first != id;
            }

            private int ReadIds(JToken token)
            {
                if (token is not JArray rows || rows.Count > 32)
                    throw new InvalidOperationException();
                foreach (var row in rows)
                {
                    if (row.Type != JTokenType.String)
                        throw new InvalidOperationException();
                    Observe((string)row);
                }
                return rows.Count;
            }

            internal static RunnerSnapshot FromJson(JObject value)
            {
                if (value?["global_active"]?.Type != JTokenType.Boolean)
                    throw new InvalidOperationException();
                var state = new RunnerSnapshot { GlobalActive = (bool)value["global_active"] };
                state.Registered = state.ReadIds(value["registered"]);
                state.Active = state.ReadIds(value["active"]);
                state.SerializedActive = state.ReadIds(value["serialized_active"]);
                return state;
            }
        }

        internal bool AcceptsCallback()
        {
            if (NativeGuid == null || (bool?)State["ambiguous"] == true || (bool?)State["observation_lost"] == true)
                return false;
            try
            {
                bool coherent = snapshot().Coherent(NativeGuid);
                if (!coherent)
                {
                    State["ambiguous"] = true;
                    State["termination"] = "unknown";
                    Save();
                }
                return coherent;
            }
            catch
            {
                State["termination"] = "unknown";
                return false;
            }
        }

        internal void Tick() => TickCore(fromEditorUpdate: false);

        internal void TickFromEditorUpdate() => TickCore(fromEditorUpdate: true);

        private void TickCore(bool fromEditorUpdate)
        {
            if (disposed || Released)
                return;
            tick++;
            if (
                !Requested
                && State["deadline_uptime"]?.Type != JTokenType.Null
                && State["deadline_uptime"] != null
                && clock() >= (double)State["deadline_uptime"]
            )
                Request("deadline");
            if (Released || NativeGuid == null)
                return;
            try
            {
                var value = snapshot();
                lastSnapshotUptime = clock();
                registeredCount = value.Registered;
                activeCount = value.Active;
                serializedActiveCount = value.SerializedActive;
                globalActive = value.GlobalActive;
                lastSnapshotError = null;
                if (value.HasForeign(NativeGuid))
                    State["ambiguous"] = true;
                bool idle = value.Idle;
                if ((bool?)State["ambiguous"] == true || (bool?)State["observation_lost"] == true || idle && (bool?)State["final_witness"] != true)
                {
                    State["termination"] = "unknown";
                    return;
                }
                // A temporary failed read does not destroy GUID ownership. Restore only
                // an exact coherent running observation; partial snapshots remain unknown.
                bool coherentOwned = value.Coherent(NativeGuid);
                if (coherentOwned && (string)State["termination"] == "unknown")
                    State["termination"] = Requested || (bool?)State["final_witness"] == true ? "cleanup_pending" : "running";
                if (idle && (bool?)State["final_witness"] == true && laterTurn && fromEditorUpdate && editorUpdates > finalEditorUpdates && tick > finalTick)
                {
                    State["released"] = true;
                    State["termination"] = "confirmed";
                    if (!Save())
                    {
                        State["released"] = false;
                        State["termination"] = "unknown";
                    }
                }
            }
            catch (Exception error)
            {
                lastSnapshotError = error.GetType().Name;
                registeredCount = null;
                activeCount = null;
                serializedActiveCount = null;
                globalActive = null;
                State["termination"] = "unknown";
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (scheduledTurn != null)
            {
                EditorApplication.update -= scheduledTurn;
                scheduledTurn = null;
            }
            binding?.Dispose();
        }

        private sealed class ProgressBridge<T>
        {
            internal Action<object> Handler = null;

            public void Invoke(T value) => Handler(value);
        }

        internal sealed class Binding : IDisposable
        {
            private readonly FieldInfo guidField;
            private readonly FieldInfo finishedField;
            private readonly PropertyInfo holderProperty;
            private readonly MethodInfo globalActive;
            private readonly MethodInfo allRunners;
            private readonly FieldInfo testRuns;
            private readonly MethodInfo getData;
            private readonly FieldInfo rowGuid;
            private readonly FieldInfo rowRunning;
            private readonly object progressEvent;
            private readonly MethodInfo add;
            private readonly MethodInfo remove;
            private readonly Delegate listener;
            private readonly object bridge;
            private bool subscribed;
            internal readonly Func<string, bool> Cancel;

            internal Binding(Type api)
            {
                var cancel = api.GetMethod("CancelTestRun", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                var execute = api.GetMethod("Execute", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(ExecutionSettings) }, null);
                if (cancel?.ReturnType != typeof(bool) || execute?.ReturnType != typeof(string))
                    throw new NotSupportedException();
                Cancel = (Func<string, bool>)cancel.CreateDelegate(typeof(Func<string, bool>));
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                var eventField = api.GetField("runProgressChanged", flags) ?? throw new NotSupportedException();
                var eventType = eventField.FieldType;
                while (eventType != null && (!eventType.IsGenericType || eventType.GetGenericTypeDefinition() != typeof(UnityEvent<>)))
                    eventType = eventType.BaseType;
                if (eventType == null)
                    throw new NotSupportedException();
                var progressType = eventType.GetGenericArguments()[0];
                guidField = progressType.GetField("RunGuid", BindingFlags.Instance | BindingFlags.Public);
                finishedField = progressType.GetField("HasFinished", BindingFlags.Instance | BindingFlags.Public);
                holderProperty = api.GetProperty("m_testJobDataHolder", flags);
                globalActive = api.GetMethod("IsRunActive", flags, null, Type.EmptyTypes, null);
                if (
                    guidField?.FieldType != typeof(string)
                    || finishedField?.FieldType != typeof(bool)
                    || holderProperty?.GetGetMethod(true) == null
                    || holderProperty.GetIndexParameters().Length != 0
                    || globalActive?.ReturnType != typeof(bool)
                )
                    throw new NotSupportedException();
                progressEvent = eventField.GetValue(null) ?? throw new NotSupportedException();
                Type listenerType = typeof(UnityAction<>).MakeGenericType(progressType);
                add = eventType.GetMethod("AddListener", new[] { listenerType });
                remove = eventType.GetMethod("RemoveListener", new[] { listenerType });
                Type bridgeType = typeof(ProgressBridge<>).MakeGenericType(progressType);
                bridge = Activator.CreateInstance(bridgeType, true);
                listener = Delegate.CreateDelegate(listenerType, bridge, bridgeType.GetMethod("Invoke"));
                // Check the declared row contract even when both native collections are empty.
                object holder = holderProperty.GetValue(null) ?? throw new NotSupportedException();
                var holderType = holder.GetType();
                allRunners = holderType.GetMethod("GetAllRunners", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                testRuns = holderType.GetField("TestRuns", BindingFlags.Public | BindingFlags.Instance);
                if (allRunners?.ReturnType.IsArray != true || allRunners.ReturnType.GetArrayRank() != 1 || testRuns == null)
                    throw new NotSupportedException();
                var runnerType = allRunners.ReturnType.GetElementType();
                getData = runnerType.GetMethod("GetData", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                var rowType = getData?.ReturnType;
                if (rowType == null || !typeof(IEnumerable<>).MakeGenericType(rowType).IsAssignableFrom(testRuns.FieldType))
                    throw new NotSupportedException();
                rowGuid = rowType.GetField("guid", BindingFlags.Instance | BindingFlags.Public);
                rowRunning = rowType.GetField("isRunning", BindingFlags.Instance | BindingFlags.Public);
                if (rowGuid?.FieldType != typeof(string) || rowRunning?.FieldType != typeof(bool))
                    throw new NotSupportedException();
                Snapshot();
            }

            internal void Subscribe(Action<string> handler)
            {
                bridge
                    .GetType()
                    .GetField("Handler", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(
                        bridge,
                        new Action<object>(value =>
                        {
                            try
                            {
                                if ((bool)finishedField.GetValue(value))
                                    handler((string)guidField.GetValue(value));
                            }
                            catch { }
                        })
                    );
                add.Invoke(progressEvent, new object[] { listener });
                subscribed = true;
            }

            internal RunnerSnapshot Snapshot()
            {
                object holder = holderProperty.GetValue(null);
                var runners = (Array)allRunners.Invoke(holder, null);
                var data = (IEnumerable)testRuns.GetValue(holder);
                var state = new RunnerSnapshot();
                if (runners.Length > 32)
                    throw new NotSupportedException();
                foreach (object runner in runners)
                {
                    object row = getData.Invoke(runner, null);
                    string id = (string)rowGuid.GetValue(row);
                    state.Observe(id);
                    state.Registered++;
                    if ((bool)rowRunning.GetValue(row))
                        state.Active++;
                }
                int count = 0;
                foreach (object row in data)
                {
                    if (++count > 32)
                        throw new NotSupportedException();
                    if ((bool)rowRunning.GetValue(row))
                    {
                        state.Observe((string)rowGuid.GetValue(row));
                        state.SerializedActive++;
                    }
                }
                state.GlobalActive = (bool)globalActive.Invoke(null, null);
                return state;
            }

            public void Dispose()
            {
                if (subscribed)
                {
                    try
                    {
                        remove.Invoke(progressEvent, new object[] { listener });
                    }
                    catch { }
                    subscribed = false;
                }
            }
        }
    }
}
