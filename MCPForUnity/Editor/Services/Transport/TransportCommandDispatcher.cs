using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Services.Transport
{
    /// <summary>
    /// Centralised command execution pipeline shared by all transport implementations.
    /// Guarantees that MCP commands are executed on the Unity main thread while preserving
    /// the legacy response format expected by the server.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    internal static class TransportCommandDispatcher
    {
        private static SynchronizationContext _mainThreadContext;
        private static int _mainThreadId;
        private static int _processingFlag;
        private static readonly SemaphoreSlim ResumePreparationSlots = new(2, 2);

        // Child handlers may yield until well after the transport timer should
        // have fired. Propagate only observation, never dispatch authority.
        private static readonly AsyncLocal<HandlerGuard> ActiveGuard = new();
        internal static HandlerGuard CurrentGuard => ActiveGuard.Value;

        internal sealed class HandlerGuard
        {
            private Func<bool> stopped;

            internal HandlerGuard(Func<bool> stopped) => this.stopped = stopped;

            internal bool Interrupted => Volatile.Read(ref stopped)?.Invoke() ?? true;

            internal void ThrowIfInterrupted()
            {
                if (Interrupted)
                    throw new OperationCanceledException("Command interrupted before execution.");
            }

            // Detached user tasks must not retain a command or its transport.
            internal void Close() => Interlocked.Exchange(ref stopped, null);
        }

        private sealed class PendingCommand
        {
            public PendingCommand(
                string commandJson,
                Command command,
                CancellationToken cancellationToken,
                CancellationTokenRegistration registration,
                TransportMode? origin,
                CommandPhaseTiming timing,
                bool ownsTiming,
                ICommandProgress progress,
                CancellationToken admissionCancellation,
                CancellationToken requestCancellation,
                Func<Task> settleCancellation,
                Func<bool> deadlineExpired
            )
            {
                CommandJson = commandJson;
                if (commandJson != null)
                    JsonResponseSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Command = command;
                Origin = origin;
                Timing = timing;
                OwnsTiming = ownsTiming;
                Progress = progress;
                CancellationToken = cancellationToken;
                AdmissionCancellation = admissionCancellation;
                RequestCancellation = requestCancellation;
                SettleCancellation = settleCancellation;
                DeadlineExpired = deadlineExpired;
                CancellationRegistration = registration;
                QueuedAt = DateTime.UtcNow;
            }

            public string CommandJson { get; }
            public Command Command { get; }
            public TransportMode? Origin { get; }
            public CommandPhaseTiming Timing { get; }
            public bool OwnsTiming { get; }
            public ICommandProgress Progress { get; }
            public TaskCompletionSource<(TransportCommandResponse Response, string Json)> CompletionSource { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<TransportCommandResponse> ResponseSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> ExecutionSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<string> JsonResponseSource { get; }
            public CancellationToken CancellationToken { get; }

            // A transport/request may retire admission before its callback worker runs.
            // These tokens are observed only; they are never registered or given to a handler.
            public CancellationToken AdmissionCancellation { get; }
            public CancellationToken RequestCancellation { get; }
            public Func<bool> DeadlineExpired { get; }
            public CancellationTokenRegistration CancellationRegistration { get; }
            public bool IsExecuting { get; set; }
            public LinkedListNode<string> QueueNode { get; set; }
            public CommandOutcome Outcome { get; set; }
            public string LogTool { get; set; }
            public string LogType { get; set; }
            public System.Diagnostics.Stopwatch LogWatch { get; set; }
            public DateTime QueuedAt { get; }
            public JObject Arbitration { get; set; }
            public NativeCommandArbitrator.Lease Lease { get; set; }
            public Func<Task> SettleCancellation { get; }
            public int SettlementStarted;
            public HandlerGuard Guard;

            public bool Interrupted() =>
                CancellationToken.IsCancellationRequested
                || AdmissionCancellation.IsCancellationRequested
                || RequestCancellation.IsCancellationRequested
                || DeadlineExpired?.Invoke() == true;

            public void Dispose()
            {
                Guard?.Close();
                CancellationRegistration.Dispose();
            }

            public void TrySetResult(object payload, bool notStarted = false, NativeAdmissionBlocker blocker = default, string json = null)
            {
                Timing?.Start(CommandPhaseTiming.Phase.Prepare);
                TransportCommandResponse response;
                try
                {
                    response =
                        json != null
                            ? TransportCommandResponse.FromJson(json)
                            : payload as TransportCommandResponse ?? TransportCommandResponse.FromObject(payload);
                    if (Command?.ResumeTicket != null)
                    {
                        var receipt =
                            notStarted && blocker.Retryable
                                ? Command.ResumeTicket.Owner.Inspect(Command.ResumeTicket)
                                : Command.ResumeTicket.Owner.Complete(Command.ResumeTicket, response.BusinessPayload, notStarted, blocker.Reason);
                        if (receipt.State == "unavailable" || receipt.State == "canceled")
                            response = receipt.Response(null);
                        response.WithResume(receipt.Receipt);
                    }
                    response.WithAdmission(Arbitration, notStarted, blocker);
                }
                finally
                {
                    Timing?.Stop(CommandPhaseTiming.Phase.Prepare);
                }
                ResponseSource.TrySetResult(response);
                if (JsonResponseSource != null)
                {
                    Timing?.Start(CommandPhaseTiming.Phase.Serialization);
                    try
                    {
                        JsonResponseSource.TrySetResult(json != null && Arbitration == null && Command?.ResumeTicket == null ? json : response.ToJson());
                    }
                    finally
                    {
                        Timing?.Stop(CommandPhaseTiming.Phase.Serialization);
                    }
                }
                if (OwnsTiming)
                    Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Unobserved);
            }

            public void TrySetCanceled()
            {
                ResponseSource.TrySetCanceled(CancellationToken);
                JsonResponseSource?.TrySetCanceled(CancellationToken);
                if (OwnsTiming)
                    Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Canceled);
            }
        }

        private static readonly Dictionary<string, PendingCommand> Pending = new();
        private static readonly LinkedList<string> ReadyCommands = new();
        private static readonly object PendingLock = new();
        private static readonly LinkedList<Action> MainThreadCallbacks = new();
        private static bool updateHooked;
        private static bool initialised;

        static TransportCommandDispatcher()
        {
            // Ensure this runs on the Unity main thread at editor load.
            _mainThreadContext = SynchronizationContext.Current;
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;

            EnsureInitialised();
            EditorMainThreadWakeup.Pump += ProcessQueue;

            // Always keep the update hook installed so commands arriving from background
            // websocket tasks don't depend on a background-thread event subscription.
            if (!updateHooked)
            {
                updateHooked = true;
                EditorApplication.update += ProcessQueue;
            }
        }

        /// <summary>
        /// Schedule a command for execution on the Unity main thread and await its JSON response.
        /// </summary>
        public static Task<string> ExecuteCommandJsonAsync(string commandJson, CancellationToken cancellationToken)
        {
            if (commandJson is null)
            {
                throw new ArgumentNullException(nameof(commandJson));
            }

            var operation = Enqueue(commandJson, null, cancellationToken);
            return operation.JsonResponse;
        }

        internal static TransportCommandOperation ExecuteCommandAsync(Command command, CancellationToken cancellationToken, TransportMode? origin = null)
        {
            if (command == null)
                throw new ArgumentNullException(nameof(command));
            return Enqueue(null, command, cancellationToken, origin);
        }

        internal static TransportCommandOperation ExecuteTimedCommandAsync(
            Command command,
            CancellationToken cancellationToken,
            TransportMode? origin,
            CommandPhaseTiming timing
        ) => ExecuteTimedCommandAsync(command, cancellationToken, origin, timing, null);

        internal static TransportCommandOperation ExecuteTimedCommandAsync(
            Command command,
            CancellationToken cancellationToken,
            TransportMode? origin,
            CommandPhaseTiming timing,
            ICommandProgress progress
        ) => ExecuteTimedCommandAsync(command, cancellationToken, origin, timing, progress, CancellationToken.None);

        internal static TransportCommandOperation ExecuteTimedCommandAsync(
            Command command,
            CancellationToken cancellationToken,
            TransportMode? origin,
            CommandPhaseTiming timing,
            ICommandProgress progress,
            CancellationToken admissionCancellation,
            CancellationToken requestCancellation = default,
            Func<Task> settleCancellation = null,
            Func<bool> deadlineExpired = null
        )
        {
            if (command == null)
                throw new ArgumentNullException(nameof(command));
            return Enqueue(
                null,
                command,
                cancellationToken,
                origin,
                timing,
                true,
                progress,
                admissionCancellation,
                requestCancellation,
                settleCancellation,
                deadlineExpired
            );
        }

        private static TransportCommandOperation Enqueue(
            string commandJson,
            Command command,
            CancellationToken cancellationToken,
            TransportMode? origin = null,
            CommandPhaseTiming timing = null,
            bool transportOwnsTiming = false,
            ICommandProgress progress = null,
            CancellationToken admissionCancellation = default,
            CancellationToken requestCancellation = default,
            Func<Task> settleCancellation = null,
            Func<bool> deadlineExpired = null
        )
        {
            EnsureInitialised();

            var id = Guid.NewGuid().ToString("N");

            var registration = cancellationToken.CanBeCanceled ? cancellationToken.Register(() => CancelPending(id, cancellationToken)) : default;

            bool ownsTiming = !transportOwnsTiming;
            if (ownsTiming)
                timing = CommandPhaseTiming.Create(McpLogRecord.IsEnabled, CommandPhaseTiming.Transport.Direct);
            timing?.Start(CommandPhaseTiming.Phase.Queue);
            var pending = new PendingCommand(
                commandJson,
                command,
                cancellationToken,
                registration,
                origin,
                timing,
                ownsTiming,
                progress,
                admissionCancellation,
                requestCancellation,
                settleCancellation,
                deadlineExpired
            );
            var operation = new TransportCommandOperation(pending.ResponseSource.Task, pending.ExecutionSource.Task, pending.JsonResponseSource?.Task);

            lock (PendingLock)
            {
                Pending[id] = pending;
                pending.QueueNode = ReadyCommands.AddLast(id);
            }

            // Register can invoke cancellation before the pending entry is inserted.
            // Recheck after insertion so cancellation never depends on an editor frame.
            if (cancellationToken.IsCancellationRequested || admissionCancellation.IsCancellationRequested || requestCancellation.IsCancellationRequested)
            {
                CancelPending(id, cancellationToken);
                return operation;
            }

            // Proactively wake up the main thread execution loop. This improves responsiveness
            // in scenarios where EditorApplication.update is throttled or temporarily not firing
            // (e.g., Unity unfocused, compiling, or during domain reload transitions).
            RequestMainThreadPump();

            return operation;
        }

        // The transport owns this decoded frame exclusively until admission completes.
        // Nothing hands its parameters to a handler (or mutates them) while the worker reads them.
        internal static async Task<CommandResumeJournal.Admission> AdmitResumeAsync(
            Command command,
            CancellationToken cancellationToken,
            CommandResumeJournal journal = null
        )
        {
            var request = command.resume;
            var name = command.type;
            var parameters = command.@params;
            CommandResumeJournal.PreparedCommand prepared;
            await ResumePreparationSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                prepared = await Task.Run(() => new CommandResumeJournal.PreparedCommand(name, parameters, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                ResumePreparationSlots.Release();
            }
            return await RunOnMainThreadCore(
                    () => (journal ?? CommandResumeState.Journal).Admit(request, prepared),
                    cancellationToken,
                    abandoned => abandoned.Ticket?.Owner.Release(abandoned.Ticket)
                )
                .ConfigureAwait(false);
        }

        internal static Task<T> RunOnMainThreadAsync<T>(Func<T> func, CancellationToken cancellationToken) =>
            RunOnMainThreadCore(func, cancellationToken, null);

        // Neither queue can retract the other queue's callback. Drop its payload on the first claim.
        private sealed class PendingInvocation
        {
            private Action _callback;

            internal PendingInvocation(Action callback) => _callback = callback;

            internal void Invoke() => Interlocked.Exchange(ref _callback, null)?.Invoke();

            internal void Clear() => Interlocked.Exchange(ref _callback, null);
        }

        private static Task<T> RunOnMainThreadCore<T>(Func<T> func, CancellationToken cancellationToken, Action<T> releaseAbandoned)
        {
            if (func is null)
            {
                throw new ArgumentNullException(nameof(func));
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            LinkedListNode<Action> queuedCallback = null;
            CancellationTokenRegistration registration = default;
            var invocation = new PendingInvocation(Invoke);
            registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() =>
                {
                    lock (PendingLock)
                    {
                        if (queuedCallback?.List != null)
                            MainThreadCallbacks.Remove(queuedCallback);
                        // A posted context callback cannot be removed; release its captured work now.
                        invocation.Clear();
                        Interlocked.Exchange(ref func, null);
                        tcs.TrySetCanceled(cancellationToken);
                    }
                    registration.Dispose();
                })
                : default;
            // Register invokes synchronously for an already-canceled token, before assigning registration.
            if (tcs.Task.IsCompleted)
            {
                registration.Dispose();
                return tcs.Task;
            }

            void Invoke()
            {
                lock (PendingLock)
                {
                    if (queuedCallback?.List != null)
                        MainThreadCallbacks.Remove(queuedCallback);
                    queuedCallback = null;
                }
                try
                {
                    // Claim once so cancellation and a late editor callback cannot retain or rerun work.
                    var callback = Interlocked.Exchange(ref func, null);
                    if (callback == null || tcs.Task.IsCompleted)
                    {
                        return;
                    }

                    var result = callback();
                    if (!tcs.TrySetResult(result))
                        releaseAbandoned?.Invoke(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    registration.Dispose();
                }
            }

            if (Thread.CurrentThread.ManagedThreadId != _mainThreadId)
            {
                lock (PendingLock)
                {
                    if (!tcs.Task.IsCompleted)
                        queuedCallback = MainThreadCallbacks.AddLast(invocation.Invoke);
                }
                // Both routes claim the same callback once. Native ticks do not depend on
                // UnitySynchronizationContext being drained by an Inspector/player update.
                _mainThreadContext?.Post(state => ((PendingInvocation)state).Invoke(), invocation);
                if (tcs.Task.IsCompleted)
                    registration.Dispose();
                EditorMainThreadWakeup.Request();
                return tcs.Task;
            }
            invocation.Invoke();
            return tcs.Task;
        }

        private static void RequestMainThreadPump()
        {
            void Pump()
            {
                try
                {
                    // Hint Unity to run a loop iteration soon.
                    EditorApplication.QueuePlayerLoopUpdate();
                }
                catch
                {
                    // Best-effort only.
                }

                ProcessQueue();
            }

            if (_mainThreadContext != null && Thread.CurrentThread.ManagedThreadId != _mainThreadId)
            {
                _mainThreadContext.Post(_ => Pump(), null);
                EditorMainThreadWakeup.Request();
                return;
            }

            if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
                Pump();
            else
                EditorMainThreadWakeup.Request();
        }

        private static void EnsureInitialised()
        {
            if (initialised)
            {
                return;
            }

            CommandRegistry.Initialize();
            initialised = true;
        }

        private static void HookUpdate()
        {
            // Deprecated: we keep the update hook installed permanently (see static ctor).
            if (updateHooked)
                return;
            updateHooked = true;
            EditorApplication.update += ProcessQueue;
        }

        private static void UnhookUpdateIfIdle()
        {
            // Intentionally no-op: keep update hook installed so background commands always process.
            // This avoids "must focus Unity to re-establish contact" edge cases.
            return;
        }

        private static void ProcessQueue()
        {
            if (Thread.CurrentThread.ManagedThreadId != _mainThreadId)
                return;
            if (Interlocked.Exchange(ref _processingFlag, 1) == 1)
            {
                return;
            }

            try
            {
                long sliceStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                long sliceTicks = Math.Max(1, System.Diagnostics.Stopwatch.Frequency / 250);
                while (true)
                {
                    Action callback;
                    lock (PendingLock)
                    {
                        if (MainThreadCallbacks.Count == 0)
                            break;
                        callback = MainThreadCallbacks.First.Value;
                        MainThreadCallbacks.RemoveFirst();
                    }
                    callback();
                    if (System.Diagnostics.Stopwatch.GetTimestamp() - sliceStarted >= sliceTicks)
                        break;
                }
                while (true)
                {
                    string id;
                    PendingCommand pending;
                    lock (PendingLock)
                    {
                        if (ReadyCommands.First == null)
                            return;
                        // Admission order survives yields and dictionary slot reuse.
                        id = ReadyCommands.First.Value;
                        pending = Pending[id];
                        ReadyCommands.RemoveFirst();
                        pending.QueueNode = null;
                        pending.IsExecuting = true;
                    }
                    ProcessCommand(id, pending);
                    // Always admit at least one ready command, even when callbacks used the slice.
                    // Leave unstarted commands cancellable and eligible for the next update.
                    if (System.Diagnostics.Stopwatch.GetTimestamp() - sliceStarted >= sliceTicks)
                        break;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _processingFlag, 0);
                lock (PendingLock)
                    if (ReadyCommands.Count > 0 || MainThreadCallbacks.Count > 0)
                        EditorMainThreadWakeup.Request();
            }
        }

        private static void ProcessCommand(string id, PendingCommand pending)
        {
            if (pending.Interrupted())
            {
                RemovePending(id, pending);
                pending.TrySetCanceled();
                return;
            }

            string commandText = pending.CommandJson?.Trim();
            if (pending.Command == null && string.IsNullOrEmpty(commandText))
            {
                pending.TrySetResult(SerializeError("Empty command received"));
                RemovePending(id, pending);
                return;
            }

            if (string.Equals(commandText, "ping", StringComparison.OrdinalIgnoreCase))
            {
                var pingResponse = new { status = "success", result = new { message = "pong" } };
                pending.TrySetResult(pingResponse);
                RemovePending(id, pending);
                return;
            }

            if (pending.Command == null && !IsValidJson(commandText))
            {
                var invalidJsonResponse = new
                {
                    status = "error",
                    error = "Invalid JSON format",
                    receivedText = commandText.Length > 50 ? commandText[..50] + "..." : commandText,
                };
                pending.TrySetResult(invalidJsonResponse);
                RemovePending(id, pending);
                return;
            }

            try
            {
                var command = pending.Command ?? TransportJson.DeserializeCommand(commandText);
                if (command == null)
                {
                    pending.TrySetResult(SerializeError("Command deserialized to null", "Unknown", commandText));
                    RemovePending(id, pending);
                    return;
                }

                if (string.IsNullOrWhiteSpace(command.type))
                {
                    pending.TrySetResult(SerializeError("Command type cannot be empty"));
                    RemovePending(id, pending);
                    return;
                }

                pending.Arbitration = command.arbitration;
                ServerVersionDiagnostics.Observe(command.server_info, pending.Origin, DateTime.UtcNow);

                if (string.Equals(command.type, "ping", StringComparison.OrdinalIgnoreCase))
                {
                    var pingResponse = new { status = "success", result = new { message = "pong" } };
                    pending.TrySetResult(pingResponse);
                    RemovePending(id, pending);
                    return;
                }

                if (command.arbitration != null && !TransportCommandResponse.IsBoundRequest(command.arbitration))
                {
                    pending.TrySetResult(
                        new
                        {
                            status = "error",
                            error = "Native arbitration request binding is stale or invalid",
                            code = "native_generation_changed",
                        }
                    );
                    RemovePending(id, pending);
                    return;
                }

                var parameters = command.@params ?? new JObject();

                // An unknown command is the caller's mistake or a version mismatch (a server or
                // CLI newer than this package), not an Editor fault: answer it without logging
                // an error and a stack trace to the user's console.
                if (!CommandRegistry.HasHandler(command.type))
                {
                    string unknown =
                        $"Unity has no tool or resource named '{command.type}'. If the MCP server "
                        + "or CLI is newer than the MCP for Unity package in this project, update the package.";
                    McpLog.Warn(unknown);
                    pending.TrySetResult(SerializeError(unknown, command.type));
                    RemovePending(id, pending);
                    return;
                }

                string admissionName = CommandRegistry.GetAdmissionName(command.type);

                // Block execution of disabled resources
                var resourceMeta = MCPServiceLocator.ResourceDiscovery.GetResourceMetadata(admissionName);
                if (resourceMeta != null && !MCPServiceLocator.ResourceDiscovery.IsResourceEnabled(admissionName))
                {
                    pending.TrySetResult(SerializeError($"Resource '{command.type}' is disabled in the Unity Editor."));
                    RemovePending(id, pending);
                    return;
                }

                // Block execution of disabled tools
                var toolMeta = MCPServiceLocator.ToolDiscovery.GetToolMetadata(admissionName);
                if (toolMeta != null && !MCPServiceLocator.ToolDiscovery.IsToolEnabled(admissionName))
                {
                    pending.TrySetResult(SerializeError($"Tool '{command.type}' is disabled in the Unity Editor."));
                    RemovePending(id, pending);
                    return;
                }

                bool trustedBuiltIn = CommandRegistry.IsTrustedBuiltInHandler(command.type);
                var policy = ToolOperationPolicy.Resolve(command.type, parameters, trustedBuiltIn);
                if (
                    !NativeCommandArbitrator.Shared.TryAcquire(
                        policy.Mode,
                        NativeCommandArbitrator.BarrierCandidate(command.type, policy.Mode, trustedBuiltIn),
                        parameters,
                        null,
                        out var lease,
                        out NativeAdmissionBlocker blocker
                    )
                )
                {
                    pending.TrySetResult(
                        new
                        {
                            status = "error",
                            error = "Native operation is busy",
                            code = blocker.Reason,
                        },
                        true,
                        blocker
                    );
                    RemovePending(id, pending);
                    return;
                }
                pending.Lease = lease;
                lease.Describe(command.type, trustedBuiltIn, pending.CancellationToken);

                var logType =
                    resourceMeta != null ? "resource"
                    : toolMeta != null ? "tool"
                    : "unknown";
                var logName = resourceMeta?.Name ?? toolMeta?.Name ?? "unknown";
                var sw = McpLogRecord.IsEnabled ? System.Diagnostics.Stopwatch.StartNew() : null;
                pending.LogTool = logName;
                pending.LogType = logType;
                pending.LogWatch = sw;
                pending.Timing?.Stop(CommandPhaseTiming.Phase.Queue);
                pending.Timing?.Start(CommandPhaseTiming.Phase.Handler);
                object result;
                using (CommandPhaseTiming.EnterHandler(pending.Timing))
                using (McpLog.EnterHandler(pending.Lease))
                using (NativeCommandArbitrator.EnterComposition(CommandRegistry.IsTrustedCompositionHandler(command.type) ? pending.Lease : null))
                {
                    // Only a handler about to execute receives this attempt's clock
                    // request. Journal identity and cached results retain their original data.
                    if (command.EditorClockRequest != null)
                    {
                        parameters = (JObject)parameters.DeepClone();
                        parameters["_editor_clock_request"] = command.EditorClockRequest;
                    }
                    if (pending.Interrupted())
                    {
                        pending.Timing?.Stop(CommandPhaseTiming.Phase.Handler);
                        pending.TrySetCanceled();
                        RemovePending(id, pending);
                        return;
                    }
                    if (command.ResumeTicket != null && !command.ResumeTicket.Owner.TryStart(command.ResumeTicket))
                    {
                        pending.ResponseSource.TrySetResult(command.ResumeTicket.Owner.Inspect(command.ResumeTicket).Response(command.arbitration));
                        RemovePending(id, pending);
                        return;
                    }
                    // Persisting the executing checkpoint can block past the deadline.
                    // This owner knows the handler never ran. Keep a terminal refusal
                    // so a reconnect cannot repeat this invocation.
                    if (command.ResumeTicket != null && pending.Interrupted())
                    {
                        pending.Timing?.Stop(CommandPhaseTiming.Phase.Handler);
                        pending.TrySetResult(
                            new
                            {
                                status = "error",
                                code = "command_interrupted",
                                error = "Command interrupted before handler dispatch.",
                            },
                            true,
                            new NativeAdmissionBlocker("command_interrupted", false)
                        );
                        RemovePending(id, pending);
                        return;
                    }
                    var previousGuard = ActiveGuard.Value;
                    if (pending.DeadlineExpired != null || pending.AdmissionCancellation.CanBeCanceled || pending.RequestCancellation.CanBeCanceled)
                        pending.Guard = new HandlerGuard(pending.Interrupted);
                    ActiveGuard.Value = pending.Guard;
                    try
                    {
                        result = CommandRegistry.ExecuteCommand(
                            command.type,
                            parameters,
                            new CommandRegistry.AsyncCompletion(pending.CompletionSource),
                            pending.CancellationToken,
                            pending.Progress,
                            McpLogRecord.IsEnabled ? outcome => pending.Outcome = outcome : null
                        );
                    }
                    finally
                    {
                        ActiveGuard.Value = previousGuard;
                    }
                }

                if (result == null)
                {
                    // Async cleanup only touches locked managed state; no editor frame is needed.
                    var capturedType = logName;
                    var capturedLogType = logType;
                    void CompleteOnMain(Task<(TransportCommandResponse Response, string Json)> t)
                    {
                        pending.Timing?.Stop(CommandPhaseTiming.Phase.Handler);
                        if (t.IsCanceled)
                        {
                            if (command.ResumeTicket != null)
                                pending.TrySetResult(new { status = "error", error = "Command execution canceled" });
                            else
                                pending.TrySetCanceled();
                        }
                        else if (t.IsFaulted)
                        {
                            if (command.ResumeTicket != null)
                                pending.TrySetResult(new { status = "error", error = t.Exception.GetBaseException().Message });
                            else
                            {
                                pending.ResponseSource.TrySetException(t.Exception.InnerExceptions);
                                pending.JsonResponseSource?.TrySetException(t.Exception.InnerExceptions);
                                if (pending.OwnsTiming)
                                    pending.Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Failed);
                            }
                        }
                        else
                            pending.TrySetResult(t.Result.Response, json: t.Result.Json);
                        sw?.Stop();
                        if (McpLogRecord.IsEnabled)
                        {
                            string logStatus =
                                t.IsCanceled ? "CANCELED"
                                : t.IsFaulted ? "ERROR"
                                : OutcomeStatus(pending.Outcome);
                            McpLogRecord.Log(capturedType, null, capturedLogType, logStatus, sw?.ElapsedMilliseconds ?? 0);
                        }
                        RemovePending(id, pending);
                    }
                    var task = pending.CompletionSource.Task;
                    void Complete(Task<(TransportCommandResponse Response, string Json)> t)
                    {
                        if (command.ResumeTicket != null && Thread.CurrentThread.ManagedThreadId != _mainThreadId)
                            _ = RunOnMainThreadAsync(
                                () =>
                                {
                                    CompleteOnMain(t);
                                    return true;
                                },
                                CancellationToken.None
                            );
                        else
                            CompleteOnMain(t);
                    }
                    if (task.IsCompleted)
                        Complete(task);
                    else
                        _ = task.ContinueWith(Complete, TaskScheduler.Default);
                    return;
                }

                pending.Timing?.Stop(CommandPhaseTiming.Phase.Handler);
                sw?.Stop();

                var response = new { status = "success", result };
                pending.TrySetResult(response);
                if (McpLogRecord.IsEnabled)
                    McpLogRecord.Log(logName, null, logType, OutcomeStatus(CommandOutcomeMetadata.FromResult(result)), sw?.ElapsedMilliseconds ?? 0);
                RemovePending(id, pending);
            }
            catch (OperationCanceledException) when (pending.Interrupted())
            {
                pending.Timing?.Stop(CommandPhaseTiming.Phase.Handler);
                pending.TrySetCanceled();
                LogThrownOutcome(pending, "CANCELED");
                RemovePending(id, pending);
            }
            catch (Exception ex)
            {
                pending.Timing?.Stop(CommandPhaseTiming.Phase.Handler);
                using (McpLog.EnterHandler(pending.Lease))
                    McpLog.Error($"Error processing command: {ex.Message}\n{ex.StackTrace}");
                pending.TrySetResult(SerializeError(ex.Message, "Unknown (error during processing)", ex.StackTrace));
                LogThrownOutcome(pending, "ERROR");
                RemovePending(id, pending);
            }
        }

        private static string OutcomeStatus(CommandOutcome outcome) =>
            outcome == CommandOutcome.Error ? "ERROR"
            : outcome == CommandOutcome.Success ? "SUCCESS"
            : "UNKNOWN";

        private static void LogThrownOutcome(PendingCommand pending, string status)
        {
            pending.LogWatch?.Stop();
            if (pending.LogTool != null)
                McpLogRecord.Log(pending.LogTool, null, pending.LogType, status, pending.LogWatch?.ElapsedMilliseconds ?? 0);
        }

        private static void CancelPending(string id, CancellationToken token)
        {
            PendingCommand pending = null;
            lock (PendingLock)
            {
                if (Pending.Remove(id, out pending))
                {
                    if (pending.QueueNode != null)
                    {
                        ReadyCommands.Remove(pending.QueueNode);
                        pending.QueueNode = null;
                    }
                    if (!pending.IsExecuting)
                    {
                        pending.ExecutionSource.TrySetResult(true);
                        pending.Timing?.ExecutionDone();
                    }
                    UnhookUpdateIfIdle();
                }
            }

            pending?.TrySetCanceled();
            pending?.Dispose();
        }

        private static void RemovePending(string id, PendingCommand pending)
        {
            lock (PendingLock)
            {
                Pending.Remove(id);
                UnhookUpdateIfIdle();
            }

            // Delivery may finish first. Keep the Editor-wide lease until the handler
            // and its cancellation owner have both settled, without blocking the pump.
            if (Interlocked.Exchange(ref pending.SettlementStarted, 1) == 0)
                _ = SettlePendingAsync(pending);
        }

        private static async Task SettlePendingAsync(PendingCommand pending)
        {
            try
            {
                pending.Lease?.HandlerSettled();
                if (pending.SettleCancellation != null)
                    await pending.SettleCancellation().ConfigureAwait(false);
            }
            catch (Exception) { /* A failed cancellation callback has still settled. */ }
            finally
            {
                pending.Lease?.Dispose();
                pending.Dispose();
                pending.ExecutionSource.TrySetResult(true);
                pending.Timing?.ExecutionDone();
            }
        }

        private static object SerializeError(string message, string commandType = null, string stackTrace = null)
        {
            var errorResponse = new
            {
                status = "error",
                error = message,
                command = commandType ?? "Unknown",
                stackTrace,
            };
            return errorResponse;
        }

        private static bool IsValidJson(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            text = text.Trim();
            if ((text.StartsWith("{") && text.EndsWith("}")) || (text.StartsWith("[") && text.EndsWith("]")))
            {
                try
                {
                    JToken.Parse(text);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }
    }
}
