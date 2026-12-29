using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Runtime;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    /// <summary>UTC attribution with deadlines and ordering driven by the monotonic process clock.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class PlayScenarioClock
    {
        internal static readonly PlayScenarioClock Player = new PlayScenarioClock();
        private readonly Func<long> monotonic;
        internal long Offset { get; }
        internal long Now => monotonic() + Offset;

        internal PlayScenarioClock(long? offset = null, Func<long> utc = null, Func<long> monotonic = null)
        {
            this.monotonic = monotonic ?? MonotonicMilliseconds;
            Offset = offset ?? ((utc?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - this.monotonic());
        }

        private static long MonotonicMilliseconds() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (1000.0 / System.Diagnostics.Stopwatch.Frequency));
    }

    /// <summary>Bounded clock-driven execution; evaluation, cleanup and sampling never replay a dispatched step.</summary>
    public sealed partial class PlayScenarioEngine
    {
        private readonly IPlayScenarioHost _host;
        private readonly IPlayScenarioStepObserver _stepObserver;
        private bool _stepReady;
        private readonly Action<PlayScenarioRun, PlayScenarioStep, long> _onFailure;
        private readonly Action _onEvaluationCompleted;
        private readonly IPlayScenarioResourceHost _resources;
        private PlayScenarioRegisteredResources _resourceBaseline;
        private long _resourceBaselineAt;
        private int _resourceIteration;
        private PlayScenarioFailure _observationFailure;
        private bool _released;
        private bool _failureCaptured;
        private int? _completingIteration;
        public PlayScenarioRun State { get; }
        public int Revision { get; private set; }
        internal long PollRevision { get; private set; }
        public bool Running => State.Status == "running";

        public PlayScenarioEngine(
            PlayScenarioRun state,
            IPlayScenarioHost host,
            Action<PlayScenarioRun, PlayScenarioStep, long> onFailure = null,
            Action onEvaluationCompleted = null,
            IPlayScenarioResourceHost resources = null,
            IPlayScenarioStepObserver stepObserver = null
        )
        {
            State = state ?? throw new ArgumentNullException(nameof(state));
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _onFailure = onFailure;
            _onEvaluationCompleted = onEvaluationCompleted;
            _resources = resources ?? host as IPlayScenarioResourceHost;
            _stepObserver = stepObserver ?? new PlayScenarioStepObserver();
            MCPForUnity.Runtime.PlayScenarios.PlayScenarioInputSession.BindRecordedHolds(state.Scenario);
        }

        public static PlayScenarioRun Create(PlayScenarioDefinition scenario, string jobId, int repeatCount, int timeoutSeconds, long now)
        {
            if (scenario?.Draft == true)
                throw new ArgumentException("Recorded scenario drafts must be reviewed and saved with draft=false before execution.");
            if (scenario == null)
                throw new ArgumentNullException(nameof(scenario));
            if (repeatCount < 1 || repeatCount > PlayScenarioDefinition.MaximumRepeats || timeoutSeconds < 1 || timeoutSeconds > 86400)
                throw new ArgumentException("repeat_count must be 1-100 and timeout_seconds must be 1-86400.");
            var run = new PlayScenarioRun
            {
                JobId = jobId,
                Scenario = scenario,
                RepeatCount = repeatCount,
                IterationResultsVersion = 1,
                IterationResults = new List<PlayScenarioIterationResult>(repeatCount),
                Steps = CreatePendingSteps(scenario, repeatCount),
                StartedUnixMs = now,
                DeadlineUnixMs = now + timeoutSeconds * 1000L,
                Reproduction = new PlayScenarioReproduction { DefinitionHash = PlayScenarioReproduction.Hash(scenario) },
            };
            for (int iteration = 1; iteration <= repeatCount; iteration++)
                run.IterationResults.Add(new PlayScenarioIterationResult { Iteration = iteration });
            RecordTimeline(run, now, null, "run_started", "Scenario execution created.");
            return run;
        }

        internal static List<PlayScenarioStepResult> CreatePendingSteps(PlayScenarioDefinition scenario, int repeatCount)
        {
            var rows = new List<PlayScenarioStepResult>((scenario.SetupSteps.Count + scenario.Steps.Count + scenario.CleanupSteps.Count) * repeatCount);
            for (int iteration = 1; iteration <= repeatCount; iteration++)
            {
                AddSteps(rows, scenario.SetupSteps, "setup", iteration);
                AddSteps(rows, scenario.Steps, "main", iteration);
                AddSteps(rows, scenario.CleanupSteps, "cleanup", iteration);
            }
            return rows;
        }

        private static void AddSteps(List<PlayScenarioStepResult> rows, List<PlayScenarioStep> steps, string stage, int iteration)
        {
            for (int index = 0; index < steps.Count; index++)
                rows.Add(
                    new PlayScenarioStepResult
                    {
                        Iteration = iteration,
                        Stage = stage,
                        StepIndex = index,
                        Name = steps[index].Name,
                        Action = steps[index].Action,
                    }
                );
        }

        public PlayScenarioStep CurrentStep
        {
            get
            {
                PlayScenarioStepResult result = State.Cursor >= 0 && State.Cursor < State.Steps.Count ? State.Steps[State.Cursor] : null;
                if (
                    _completingIteration.HasValue
                    || (State.IterationResults?.Any(entry => entry.Status == "running") == true && (result == null || result.Iteration != ActiveIteration))
                )
                    result = State.Steps.LastOrDefault(entry => entry.Iteration == ActiveIteration);
                return result == null ? null : DefinitionStep(result);
            }
        }

        private PlayScenarioStep DefinitionStep(PlayScenarioStepResult result)
        {
            List<PlayScenarioStep> steps =
                result.Stage == "setup" ? State.Scenario.SetupSteps
                : result.Stage == "cleanup" ? State.Scenario.CleanupSteps
                : State.Scenario.Steps;
            return steps[result.StepIndex];
        }

        internal bool RequiresPlayerFrameEvaluation
        {
            get
            {
                if (!Running || _stepReady || (State.Phase != "executing" && State.Phase != "cleaning"))
                    return false;
                PlayScenarioPerformanceOptions budget = DefinitionStep(State.Steps[State.Cursor]).Performance;
                return budget?.MaxFrameTimeP95Ms != null || budget?.MaxGcAllocatedBytesPerFrame != null;
            }
        }

        public void EnteredPlayMode()
        {
            if (!Running || State.Phase != "starting")
                return;
            State.Phase = "executing";
            Timeline(State.StartedUnixMs, "run_entered_play", "Execution host is ready.", null);
            Revision++;
        }

        public void Tick(long now, bool ready)
        {
            // Project reset callbacks can synchronously reenter the engine.
            if (_resetCallbackActive)
                return;
            (_host as MCPForUnity.Runtime.PlayScenarios.IPlayScenarioInputHost)?.MaintainInput();
            if (!Running)
                return;
            if (State.Phase == "cleaning")
            {
                // Failure capture may pause service ticks before cleanup can begin. Grant its
                // separate budget once execution resumes, including an unready first tick.
                if (!State.CleanupDeadlineUnixMs.HasValue)
                {
                    State.CleanupDeadlineUnixMs = now + State.Scenario.CleanupTimeoutSeconds * 1000L;
                    Revision++;
                }
                if (now >= State.CleanupDeadlineUnixMs.Value)
                {
                    CleanupFailure(
                        "Cleanup exceeded its wall-clock timeout.",
                        now,
                        true,
                        Failure(ScenarioFailureCode.CleanupTimeout, "Cleanup exceeded its wall-clock timeout.")
                    );
                    return;
                }
                if (now >= State.DeadlineUnixMs && State.PendingStatus == null)
                    RequestOutcome(
                        "timed_out",
                        "Run exceeded its wall-clock timeout during cleanup.",
                        now,
                        Failure(ScenarioFailureCode.RunTimeout, "Run exceeded its wall-clock timeout during cleanup.")
                    );
            }
            else if (now >= State.DeadlineUnixMs)
            {
                bool starting = State.Phase == "starting";
                string error = starting
                    ? "Play Mode startup exceeded the run wall-clock timeout before any scenario step executed."
                    : "Run exceeded its wall-clock timeout.";
                RequestOutcome("timed_out", error, now, Failure(starting ? ScenarioFailureCode.PlayStartTimeout : ScenarioFailureCode.RunTimeout, error));
                return;
            }
            if (!Running || State.Phase == "starting")
                return;
            if (State.Phase == "settling")
            {
                if (now < State.SettleDeadlineUnixMs)
                    return;
                int iteration = State.Cursor > 0 ? State.Steps[State.Cursor - 1].Iteration : 1;
                StartCleanup(iteration, now);
                return;
            }

            // Dispatch adjacent input immediately after the previous wait completes. Each
            // iteration must advance the cursor, so even a chain of release_all is bounded.
            while (true)
            {
                int cursor = State.Cursor;
                PlayScenarioStepResult result = State.Steps[cursor];
                PlayScenarioStep step = DefinitionStep(result);
                TickStep(now, ready, result, step);
                if (
                    !ready
                    || !Running
                    || step.Action != "input"
                    || result.Status != "passed"
                    || State.Cursor != cursor + 1
                    || State.Cursor >= State.Steps.Count
                    || State.Steps[State.Cursor].Stage != result.Stage
                    || State.Steps[State.Cursor].Iteration != result.Iteration
                    || State.Steps[State.Cursor].Action != "input"
                    // The Editor must admit a measured step through its Player frame pump.
                    || RequiresPlayerFrameEvaluation
                )
                    return;
            }
        }

        private void TickStep(long now, bool ready, PlayScenarioStepResult result, PlayScenarioStep step)
        {
            if (_stepReady)
            {
                // The condition was met in time. Observer limits now bound the pending evidence.
                CompleteObservedStep(result, step, now);
                return;
            }
            if (result.StartedUnixMs.HasValue && now >= result.StartedUnixMs.Value + step.TimeoutSeconds * 1000L)
            {
                string error = "Step timed out: " + result.Name + ". Last observation: " + result.Detail;
                if (State.Phase == "cleaning")
                    CleanupFailure(error, now, false, _observationFailure ?? Failure(ScenarioFailureCode.StepTimeout, error), true);
                else
                    RequestOutcome("timed_out", error, now, _observationFailure ?? Failure(ScenarioFailureCode.StepTimeout, error));
                return;
            }
            if (!ready || (step.Action != "input" && now < State.NextPollUnixMs))
                return;
            BeginIteration(result.Iteration, now);
            if (!BeginResourceIteration(result.Iteration, now))
                return;
            bool firstPoll = result.Status == "pending";
            if (firstPoll)
            {
                result.Status = "running";
                result.StartedUnixMs = now;
                _stepReady = false;
                _stepObserver.Begin(step, result, now);
                _observationFailure = null;
                _resetSnapshot = null;
                ClearStateProbe();
                ClearEventProbe();
                _lastObservation = null;
                _hasObservation = false;
                Timeline(now, "step_started", result.Name, result);
                Revision++;
            }
            State.NextPollUnixMs = now + State.Scenario.PollIntervalMs;
            result.PollCount++;
            PollRevision++;
            int cursor = State.Cursor;
            string phase = State.Phase;
            try
            {
                PlayScenarioObservation observation = EvaluateCounted(step, firstPoll, result);
                // Apply logs from this evaluation before attributing effects to a later iteration
                // or sampling a purportedly successful cleanup.
                _onEvaluationCompleted?.Invoke();
                if (ObserveQueryBudget(now))
                    return;
                // A UI listener may cancel, fail or interrupt synchronously during dispatch.
                if (!Running || State.Cursor != cursor || State.Phase != phase)
                    return;
                ObserveTimeline(now, result, observation);
                result.Detail = Bounded(observation.Detail, 2048);
                _observationFailure = observation.Failure == null ? null : Attribute(observation.Failure);
                if (!observation.Ready)
                {
                    if (result.StableSinceUnixMs.HasValue)
                    {
                        result.StableSinceUnixMs = null;
                        Revision++;
                    }
                    return;
                }
                if ((step.StableForMs ?? 0) > 0)
                {
                    if (!result.StableSinceUnixMs.HasValue)
                    {
                        result.StableSinceUnixMs = now;
                        Revision++;
                    }
                    if (now - result.StableSinceUnixMs.Value < step.StableForMs.Value)
                        return;
                }
                _stepReady = true;
                CompleteObservedStep(result, step, now);
            }
            catch (Exception exception)
            {
                if (
                    exception is MCPForUnity.Runtime.PlayScenarios.PlayScenarioInputReleaseException
                    && (!Running || State.Cursor != cursor || State.Phase != phase)
                )
                {
                    RecordInputReleaseFailure(exception);
                    return;
                }
                // Query work is counted even when the evaluation throws.
                if (ObserveQueryBudget(now))
                    return;
                // A partially dispatched click must never be retried.
                string error = exception.GetType().Name + ": " + exception.Message;
                if (!Running || State.Cursor != cursor || State.Phase != phase)
                    return;
                if (State.Phase == "cleaning")
                    CleanupFailure(error, now, false, (exception as PlayScenarioException)?.Failure ?? Failure(ScenarioFailureCode.ActionException, error));
                else
                    RequestOutcome("failed", error, now, (exception as PlayScenarioException)?.Failure ?? Failure(ScenarioFailureCode.ActionException, error));
            }
        }

        private void CompleteObservedStep(PlayScenarioStepResult result, PlayScenarioStep step, long now)
        {
            if (!_stepObserver.Complete(now))
                return;
            string error = result.Performance?.Passed == false ? result.Performance.Error : null;
            string code = ScenarioFailureCode.PerformanceBudgetFailed;
            if (error == null && result.Screenshot != null && result.Screenshot.Status != "captured")
            {
                error = error ?? result.Screenshot.Error ?? "Screenshot checkpoint was unavailable.";
                code = ScenarioFailureCode.ScreenshotCheckpointFailed;
            }
            if (error != null)
            {
                _stepReady = false;
                if (State.Phase == "cleaning")
                    CleanupFailure(error, now, false, Failure(code, error));
                else
                    RequestOutcome("failed", error, now, Failure(code, error));
                return;
            }
            _stepReady = false;
            _observationFailure = null;
            result.Status = "passed";
            result.FinishedUnixMs = now;
            Timeline(now, "step_passed", result.Detail, result);
            MCPForUnity.Runtime.PlayScenarios.PlayScenarioReportBudget.RetainPassedDetail(State, result);
            _resetSnapshot = null;
            ClearStateProbe();
            ClearEventProbe();
            State.Cursor++;
            State.NextPollUnixMs = now;
            Revision++;
            Advance(result, now);
        }

        private void Advance(PlayScenarioStepResult completed, long now)
        {
            if (completed.Stage == "cleanup")
            {
                if (State.Cursor == State.Steps.Count || State.Steps[State.Cursor].Iteration != completed.Iteration)
                    CompleteIteration(completed.Iteration, now);
                return;
            }
            if (completed.Stage == "main" && completed.StepIndex == State.Scenario.Steps.Count - 1)
            {
                State.Phase = "settling";
                State.SettleDeadlineUnixMs = now + State.Scenario.CompletionStableMs;
                Revision++;
                // Even a zero quiet window leaves success open until the next tick's log drain.
            }
        }

        public void Cancel(long now) =>
            RequestOutcome(
                "cancelled",
                "Cancelled by caller. Play Mode and any in-flight scene operation are unchanged.",
                now,
                Failure(ScenarioFailureCode.Cancelled, "Cancelled by caller.")
            );

        public void RequestFailure(string reason, long now)
        {
            if (Running && State.Phase == "cleaning")
            {
                AddCleanupFailure(Failure(ScenarioFailureCode.UnexpectedLog, reason));
                AppendCleanupError(reason);
                if (State.PendingStatus == null)
                {
                    State.PendingStatus = "failed";
                    State.PendingError = Bounded(reason, 4096);
                    State.Failure = Attribute(Failure(ScenarioFailureCode.UnexpectedLog, reason));
                }
                CaptureFailure(now);
                Revision++;
                return;
            }
            RequestOutcome("failed", reason, now, Failure(ScenarioFailureCode.UnexpectedLog, reason));
        }

        /// <summary>Consumes final-evaluation logs before a terminal report is published.</summary>
        public void ObserveUnexpectedError(string reason, long now)
        {
            if (Running)
                RequestFailure(reason, now);
            else if (State.Status == "succeeded")
            {
                State.Error = Bounded(reason, 4096);
                State.Failure = Attribute(Failure(ScenarioFailureCode.UnexpectedLog, reason));
                CaptureFailure(now);
                State.Status = "failed";
                State.FinishedUnixMs = now;
                PlayScenarioIterationResult iteration = State.IterationResults?.LastOrDefault(result => result.Status == "passed");
                if (iteration != null)
                    FinishIteration(iteration.Iteration, "failed", now);
                Revision++;
            }
        }

        public void Interrupt(string reason, long now)
        {
            if (!Running)
                return;
            State.Failure = State.Failure ?? Attribute(Failure(ScenarioFailureCode.Interrupted, reason));
            State.PendingStatus = State.PendingStatus ?? "failed";
            State.PendingError = State.PendingError ?? Bounded(reason, 4096);
            if (_resetCallbackActive)
            {
                _resetSnapshot = null;
                _resetOutcomeAt = now;
                _resetInterrupted = true;
                return;
            }
            CaptureFailure(now);
            if (
                IterationStarted(ActiveIteration)
                && State.Steps.Any(result =>
                    result.Iteration == ActiveIteration && result.Stage == "cleanup" && (result.Status == "pending" || result.Status == "running")
                )
            )
            {
                AddCleanupFailure(Failure(ScenarioFailureCode.Interrupted, "Cleanup unavailable after interruption; effects were not replayed."));
                AppendCleanupError("Cleanup unavailable after interruption; effects were not replayed.");
            }
            VerifyResources(now, "Resource verification unavailable after interruption.");
            Finish(State.PendingStatus ?? "failed", State.PendingError ?? reason, now);
        }

        private void RequestOutcome(string status, string error, long now, PlayScenarioFailure failure = null)
        {
            if (!Running || State.PendingStatus != null)
                return;
            // Releasing devices can synchronously cancel or interrupt through input callbacks.
            State.Failure = State.Failure ?? Attribute(failure ?? Failure(ScenarioFailureCode.ActionException, error));
            State.PendingStatus = status;
            State.PendingError = Bounded(error, 4096);
            Timeline(now, "outcome_requested", status + ": " + State.PendingError);
            ReleaseInputForOutcome();
            if (!Running)
                return;
            _stepObserver.Abort("Step ended with " + status + ": " + error, now);
            _resetSnapshot = null;
            if (State.Phase != "cleaning")
            {
                // Best-effort cleanup keeps its ready latch even if cancellation aborts the observation.
                _stepReady = false;
                ClearStateProbe();
                ClearEventProbe();
            }
            if (_resetCallbackActive)
            {
                _resetOutcomeAt = now;
                return;
            }
            ContinueRequestedOutcome(now);
        }

        private void ContinueRequestedOutcome(long now)
        {
            CaptureFailure(now);
            Revision++;
            if (_completingIteration.HasValue)
                return;
            if (State.Phase == "cleaning")
                return;
            int iteration = ActiveIteration;
            bool began = IterationStarted(iteration);
            if (!began || State.Scenario.CleanupSteps.Count == 0)
            {
                if (began)
                    VerifyResources(now);
                Finish(State.PendingStatus, State.PendingError, now);
                return;
            }
            foreach (PlayScenarioStepResult result in State.Steps.Where(result => result.Iteration == iteration && result.Stage != "cleanup"))
            {
                if (result.Status == "running")
                {
                    result.Status = State.PendingStatus;
                    result.Detail = Bounded(State.PendingError, 2048);
                    result.FinishedUnixMs = now;
                }
                else if (result.Status == "pending")
                {
                    result.Status = "skipped";
                    result.FinishedUnixMs = now;
                }
            }
            StartCleanup(iteration, now);
        }

        private void StartCleanup(int iteration, long now)
        {
            int cleanup = State.Steps.FindIndex(result => result.Iteration == iteration && result.Stage == "cleanup" && result.Status == "pending");
            State.SettleDeadlineUnixMs = null;
            if (cleanup < 0)
            {
                CompleteIteration(iteration, now);
                return;
            }
            _resetSnapshot = null;
            ClearStateProbe();
            ClearEventProbe();
            Timeline(now, "cleanup_started", "Best-effort cleanup started.", State.Steps[cleanup]);
            State.Cursor = cleanup;
            State.Phase = "cleaning";
            State.CleanupDeadlineUnixMs = null;
            State.NextPollUnixMs = now;
            Revision++;
        }

        private void CleanupFailure(string error, long now, bool all, PlayScenarioFailure failure = null, bool timedOut = false)
        {
            failure = Attribute(failure ?? Failure(ScenarioFailureCode.ActionException, error));
            AddCleanupFailure(failure);
            AppendCleanupError(error);
            if (State.PendingStatus == null)
            {
                State.PendingStatus = "failed";
                State.PendingError = Bounded(error, 4096);
                State.Failure = State.Failure ?? failure;
            }
            int iteration = State.Steps[State.Cursor].Iteration;
            PlayScenarioStepResult result = State.Steps[State.Cursor];
            result.Status = all || timedOut ? "timed_out" : "failed";
            result.Detail = Bounded(error, 2048);
            result.FinishedUnixMs = now;
            Timeline(now, "cleanup_failed", result.Detail, result);
            // Preserve the failed step before release callbacks can finalize the run.
            ReleaseInputForOutcome();
            if (!Running)
                return;
            _stepObserver.Abort("Cleanup ended: " + error, now);
            _stepReady = false;
            CaptureFailure(now);
            _resetSnapshot = null;
            ClearStateProbe();
            ClearEventProbe();
            State.Cursor++;
            State.NextPollUnixMs = now;
            Revision++;
            if (all || State.Cursor == State.Steps.Count || State.Steps[State.Cursor].Iteration != iteration)
                CompleteIteration(iteration, now);
        }

        private void AppendCleanupError(string error)
        {
            State.CleanupError = Bounded(State.CleanupError == null ? error : State.CleanupError + "\n" + error, 4096);
        }

        private void ReleaseInputForOutcome()
        {
            try
            {
                (_host as MCPForUnity.Runtime.PlayScenarios.IPlayScenarioInputHost)?.ReleaseInput();
            }
            catch (Exception error)
            {
                RecordInputReleaseFailure(error);
            }
        }

        private void RecordInputReleaseFailure(Exception error)
        {
            string message = Bounded("Input release failed: " + error.GetType().Name + ": " + error.Message, 4096);
            var failure = Failure(ScenarioFailureCode.ActionException, message);
            State.RunnerResourcesReleased = false;
            AddCleanupFailure(failure);
            AppendCleanupError(message);
            Revision++;
            if (State.PendingStatus == null && Running)
            {
                State.PendingStatus = "failed";
                State.PendingError = message;
                State.Failure = State.Failure ?? Attribute(failure);
            }
        }

        private void CompleteIteration(int iteration, long now)
        {
            // The cursor can already point at the next repetition while resource/metric
            // callbacks still belong to the iteration whose cleanup just completed.
            _completingIteration = iteration;
            try
            {
                ReleaseInputForOutcome();
                State.CleanupDeadlineUnixMs = null;
                VerifyResources(now);
                if (State.PendingStatus != null)
                {
                    Finish(State.PendingStatus, State.PendingError, now);
                    return;
                }
                CaptureMetrics(iteration, now);
                if (!Running)
                    return;
                if (State.PendingStatus != null)
                {
                    Finish(State.PendingStatus, State.PendingError, now);
                    return;
                }
                FinishIteration(iteration, "passed", now);
                if (iteration == State.RepeatCount)
                {
                    Finish("succeeded", null, now);
                    return;
                }
                State.Phase = "executing";
                State.NextPollUnixMs = now;
                Revision++;
            }
            finally
            {
                _completingIteration = null;
            }
        }

        private int ActiveIteration =>
            _completingIteration
            ?? State.IterationResults?.FirstOrDefault(result => result.Status == "running")?.Iteration
            ?? (
                State.Phase == "settling" && State.Cursor > 0 ? State.Steps[State.Cursor - 1].Iteration
                : State.Cursor < State.Steps.Count ? State.Steps[State.Cursor].Iteration
                : State.Steps.Last().Iteration
            );

        private bool IterationStarted(int iteration) =>
            State.IterationResults?.Any(result => result.Iteration == iteration && result.StartedUnixMs.HasValue)
            ?? State.Steps.Any(result => result.Iteration == iteration && result.StartedUnixMs.HasValue);

        private void BeginIteration(int iteration, long now)
        {
            PlayScenarioIterationResult result = State.IterationResults?.FirstOrDefault(entry => entry.Iteration == iteration);
            if (result == null || result.Status != "pending")
                return;
            // A ready iteration starts with resource initialization, immediately before
            // its first evaluation. Unready ticks and cancellation do not start it.
            result.Status = "running";
            result.StartedUnixMs = now;
            Revision++;
        }

        private void FinishIteration(int iteration, string status, long now)
        {
            PlayScenarioIterationResult result = State.IterationResults?.FirstOrDefault(entry => entry.Iteration == iteration);
            if (result == null || !result.StartedUnixMs.HasValue)
                return;
            result.Status = status;
            result.FinishedUnixMs = now;
            Revision++;
        }

        private static PlayScenarioFailure Failure(string code, string message) => new PlayScenarioFailure { Code = code, Message = message };

        private PlayScenarioFailure Attribute(PlayScenarioFailure failure)
        {
            if (failure.Code == ScenarioFailureCode.PlayStartTimeout)
                return new PlayScenarioFailure
                {
                    Code = failure.Code,
                    Stage = "starting",
                    Message = Bounded(failure.Message, 4096),
                };
            PlayScenarioStepResult result = State.Cursor < State.Steps.Count ? State.Steps[State.Cursor] : State.Steps.LastOrDefault();
            if (_completingIteration.HasValue)
                result = State.Steps.LastOrDefault(entry => entry.Iteration == _completingIteration.Value);
            else if (State.Phase == "settling" && State.Cursor > 0)
                result = State.Steps[State.Cursor - 1];
            else if (result != null && result.Iteration != ActiveIteration)
                result = State.Steps.LastOrDefault(entry => entry.Iteration == ActiveIteration);
            bool resourceFailure = failure.Code == ScenarioFailureCode.ResourceAssertionFailed || failure.Code == ScenarioFailureCode.ResourceMeasurementFailed;
            PlayScenarioStep step = result == null || resourceFailure ? null : DefinitionStep(result);
            bool fallbackCondition = failure.Code == ScenarioFailureCode.StepTimeout || failure.Code == ScenarioFailureCode.ActionException;
            string expected =
                fallbackCondition && step != null
                    ? (step.Action == "load_scene" || step.Action == "wait_scene" ? step.Scene + " loaded and active" : step.Action + " completed successfully")
                    : null;
            string actual = fallbackCondition
                ? (failure.Code == ScenarioFailureCode.ActionException ? failure.Message : result?.Detail ?? failure.Message)
                : null;
            return new PlayScenarioFailure
            {
                Code = Bounded(failure.Code, 64),
                Stage = failure.Stage ?? result?.Stage,
                Iteration = failure.Iteration ?? result?.Iteration,
                StepIndex = resourceFailure ? null : failure.StepIndex ?? result?.StepIndex,
                Target = Bounded(failure.Target ?? step?.Target ?? step?.TargetId ?? step?.StateId, 4096),
                Component = Bounded(failure.Component ?? step?.Component, 256),
                PropertyPath = Bounded(failure.PropertyPath ?? step?.Property?.Path, 256),
                Expected = Bounded(failure.Expected ?? expected, 2048),
                Actual = Bounded(failure.Actual ?? actual, 2048),
                Message = Bounded(failure.Message, 4096),
            };
        }

        private void AddCleanupFailure(PlayScenarioFailure failure)
        {
            if (State.CleanupFailures.Count < 16)
                State.CleanupFailures.Add(Attribute(failure));
        }

        private bool BeginResourceIteration(int iteration, long now)
        {
            if (State.Scenario.Resources?.Enabled != true || _resourceIteration == iteration)
                return true;
            _resourceIteration = iteration;
            _resourceBaselineAt = now;
            Timeline(now, "resource_baseline", "Resource baseline requested.");
            try
            {
                _resourceBaseline = CaptureResources();
                return true;
            }
            catch (Exception error)
            {
                string message = "Resource baseline unavailable: " + error.Message;
                State.ResourceChecks.Add(
                    new PlayScenarioResourceCheck
                    {
                        Iteration = iteration,
                        BaselineUnixMs = now,
                        CheckedUnixMs = now,
                        Error = Bounded(message, 2048),
                    }
                );
                _resourceBaseline = null;
                RequestOutcome("failed", message, now, Failure(ScenarioFailureCode.ResourceMeasurementFailed, message));
                return false;
            }
        }

        private PlayScenarioRegisteredResources CaptureResources()
        {
            PlayScenarioRegisteredResources snapshot = _resources?.CaptureResources();
            if (snapshot == null || snapshot.Error != null || snapshot.RegistrationFailureCount != 0)
                throw new InvalidOperationException(
                    snapshot?.Error
                        ?? (snapshot?.RegistrationFailureCount > 0 ? "Resource registration capacity was exceeded." : "Resource host is unavailable.")
                );
            long[][] groups = { snapshot.ScriptableObjectIds, snapshot.SubscriptionIds, snapshot.HandleIds };
            if (
                groups.Any(group => group == null)
                || groups.Sum(group => group.Length) > PlayScenarioResourceTracker.RegistrationLimit
                || groups.Any(group => group.Any(id => id <= 0) || group.Distinct().Count() != group.Length)
                || groups.SelectMany(group => group).Distinct().Count() != groups.Sum(group => group.Length)
            )
                throw new InvalidOperationException("Registered resource identities are incomplete or exceed their bound.");
            var identities = new HashSet<long>(groups.SelectMany(group => group));
            PlayScenarioRegisteredResourceInfo[] details = snapshot.ResourceDetails;
            if (
                details == null
                || details.Length > PlayScenarioResourceTracker.RegistrationLimit
                || details.Any(info => info == null || !identities.Contains(info.Id))
                || details.Select(info => info.Id).Distinct().Count() != details.Length
            )
                throw new InvalidOperationException("Registered resource metadata is invalid or exceeds its bound.");
            return new PlayScenarioRegisteredResources
            {
                ScriptableObjectIds = (long[])snapshot.ScriptableObjectIds.Clone(),
                SubscriptionIds = (long[])snapshot.SubscriptionIds.Clone(),
                HandleIds = (long[])snapshot.HandleIds.Clone(),
                ResourceDetails = details,
            };
        }

        private void VerifyResources(long now, string unavailable = null)
        {
            if (State.Scenario.Resources?.Enabled != true)
                return;
            if (_resourceBaseline == null)
            {
                if (unavailable == null)
                    return;
                int? interruptedIteration = State.Steps.LastOrDefault(result => result.StartedUnixMs.HasValue)?.Iteration;
                if (!interruptedIteration.HasValue || State.ResourceChecks.Any(check => check.Iteration == interruptedIteration.Value))
                    return;
                _resourceIteration = interruptedIteration.Value;
                _resourceBaselineAt = now;
            }
            var check = new PlayScenarioResourceCheck
            {
                Iteration = _resourceIteration,
                BaselineUnixMs = _resourceBaselineAt,
                CheckedUnixMs = now,
            };
            try
            {
                if (unavailable != null)
                    throw new InvalidOperationException(unavailable);
                PlayScenarioRegisteredResources snapshot = CaptureResources();
                check.NewScriptableObjects = snapshot.ScriptableObjectIds.Except(_resourceBaseline.ScriptableObjectIds).Count();
                check.NewSubscriptions = snapshot.SubscriptionIds.Except(_resourceBaseline.SubscriptionIds).Count();
                check.NewHandles = snapshot.HandleIds.Except(_resourceBaseline.HandleIds).Count();
                CaptureRetainedResources(check, snapshot, _resourceBaseline);
                PlayScenarioResourceOptions options = State.Scenario.Resources;
                check.Passed =
                    check.NewScriptableObjects <= options.MaxScriptableObjects
                    && check.NewSubscriptions <= options.MaxSubscriptions
                    && check.NewHandles <= options.MaxHandles;
                if (!check.Passed)
                    check.Error = "Registered resources remain alive after cleanup.";
            }
            catch (Exception error)
            {
                check.Error = Bounded(error.Message, 2048);
            }
            finally
            {
                _resourceBaseline = null;
            }
            State.ResourceChecks.Add(check);
            Timeline(
                now,
                "resource_checked",
                check.Passed ? "Resource check passed." : check.Error,
                State.Steps.LastOrDefault(result => result.Iteration == check.Iteration && result.StartedUnixMs.HasValue)
            );
            Revision++;
            if (check.Passed)
                return;
            var failure = new PlayScenarioFailure
            {
                Code = check.NewScriptableObjects.HasValue ? ScenarioFailureCode.ResourceAssertionFailed : ScenarioFailureCode.ResourceMeasurementFailed,
                Stage = "cleanup",
                Iteration = check.Iteration,
                Message = check.Error,
                Expected =
                    "new scriptable_objects <= "
                    + State.Scenario.Resources.MaxScriptableObjects
                    + ", subscriptions <= "
                    + State.Scenario.Resources.MaxSubscriptions
                    + ", handles <= "
                    + State.Scenario.Resources.MaxHandles,
                Actual = check.NewScriptableObjects.HasValue
                    ? "scriptable_objects=" + check.NewScriptableObjects + ", subscriptions=" + check.NewSubscriptions + ", handles=" + check.NewHandles
                    : "unavailable",
            };
            AddCleanupFailure(failure);
            AppendCleanupError(check.Error);
            if (State.PendingStatus == null)
            {
                State.PendingStatus = "failed";
                State.PendingError = check.Error;
                State.Failure = Attribute(failure);
                CaptureFailure(now);
            }
        }

        private void CaptureFailure(long now)
        {
            if (_failureCaptured)
                return;
            _failureCaptured = true;
            Timeline(now, "failure", State.Failure?.Code + ": " + State.Failure?.Message);
            try
            {
                _onFailure?.Invoke(
                    State,
                    State.Phase == "starting" ? null
                        : State.Phase == "settling" && State.Cursor > 0 ? DefinitionStep(State.Steps[State.Cursor - 1])
                        : CurrentStep,
                    now
                );
            }
            catch (Exception error)
            {
                State.ReportError = Bounded("Failure diagnostics unavailable: " + error.GetType().Name + ": " + error.Message, 4096);
            }
        }

        private void CaptureMetrics(int iteration, long now)
        {
            PlayScenarioMetricsOptions options = State.Scenario.Metrics;
            if (!options.Enabled || State.Metrics.Count >= PlayScenarioDefinition.MaximumRepeats)
                return;
            PlayScenarioMetricsSnapshot snapshot;
            try
            {
                snapshot = (_host as IPlayScenarioMetricsHost)?.CaptureMetrics(iteration, now);
                if (snapshot == null)
                    snapshot = new PlayScenarioMetricsSnapshot { Error = "Metrics are unavailable from this host." };
            }
            catch (Exception error)
            {
                snapshot = new PlayScenarioMetricsSnapshot { Error = error.GetType().Name + ": " + error.Message };
            }
            snapshot.Iteration = iteration;
            snapshot.TimestampUnixMs = now;
            snapshot.IgnoredForTrend = iteration <= options.WarmupIterations;
            snapshot.Error = Bounded(snapshot.Error, 2048);
            if (
                snapshot.ManagedBytes < 0
                || snapshot.AllocatedBytes < 0
                || snapshot.ObjectCount < 0
                || snapshot.RunnerSubscriptionCount < 0
                || snapshot.RunnerHandleCount < 0
            )
                snapshot.Error = "Metrics provider returned a negative measurement.";
            State.Metrics.Add(snapshot);
            UpdateTrends(options);
            Revision++;
        }

        private void UpdateTrends(PlayScenarioMetricsOptions options)
        {
            CheckTrend("managed_bytes", snapshot => snapshot.ManagedBytes, options.ManagedGrowthBytes, options);
            CheckTrend("allocated_bytes", snapshot => snapshot.AllocatedBytes, options.AllocatedGrowthBytes, options);
            CheckTrend("object_count", snapshot => snapshot.ObjectCount, options.ObjectGrowthCount, options);
            int usable = State.Metrics.Count(snapshot => !snapshot.IgnoredForTrend && snapshot.Error == null);
            int required = options.ConsecutiveIncreases + 1;
            State.MetricsSummary =
                usable < required
                    ? "Insufficient post-warmup samples for sustained growth: " + usable + " of " + required + " required. This does not establish a leak."
                    : "Sustained growth is diagnostic only; measurements do not establish a leak.";
        }

        private void CheckTrend(string name, Func<PlayScenarioMetricsSnapshot, long?> selector, long threshold, PlayScenarioMetricsOptions options)
        {
            long? previous = null;
            int increases = 0;
            foreach (PlayScenarioMetricsSnapshot snapshot in State.Metrics)
            {
                long? current = snapshot.IgnoredForTrend || snapshot.Error != null ? null : selector(snapshot);
                if (previous.HasValue && current.HasValue && current.Value > previous.Value && current.Value - previous.Value > threshold)
                    increases++;
                else
                    increases = 0;
                if (increases >= options.ConsecutiveIncreases && State.MetricWarnings.Count < 16)
                {
                    string warning =
                        name
                        + " increased by more than "
                        + threshold
                        + " for "
                        + options.ConsecutiveIncreases
                        + " consecutive post-warmup intervals. This is a diagnostic trend, not proof of a leak.";
                    if (!State.MetricWarnings.Contains(warning))
                        State.MetricWarnings.Add(warning);
                }
                previous = current;
            }
        }

        private void Finish(string status, string error, long now)
        {
            if (!Running)
                return;
            _stepObserver.Abort("Run ended with " + status + ".", now);
            _stepReady = false;
            State.Status = status;
            State.Phase = "finished";
            State.Error = Bounded(error, 4096);
            State.FinishedUnixMs = now;
            Timeline(now, "run_finished", status + (error == null ? "" : ": " + error), null);
            if (State.IterationResults != null)
            {
                foreach (PlayScenarioIterationResult iteration in State.IterationResults)
                {
                    if (iteration.Status == "running")
                        FinishIteration(iteration.Iteration, status == "succeeded" ? "passed" : status, now);
                    else if (iteration.Status == "pending")
                    {
                        iteration.Status = "skipped";
                        iteration.FinishedUnixMs = now;
                    }
                }
            }
            foreach (PlayScenarioStepResult result in State.Steps.Where(result => result.Status == "running" || result.Status == "pending"))
            {
                result.Status = result.Status == "running" ? status : "skipped";
                result.FinishedUnixMs = now;
                if (result.Status != "skipped")
                    result.Detail = Bounded(State.Error, 2048);
            }
            Revision++;
            Release();
        }

        public void Release()
        {
            if (_released)
                return;
            _released = true;
            eventMarks.Clear();
            eventConsumed.Clear();
            _resourceBaseline = null;
            _observationFailure = null;
            _resetSnapshot = null;
            ClearStateProbe();
            ClearEventProbe();
            _lastObservation = null;
            try
            {
                try
                {
                    _stepObserver.Dispose();
                }
                finally
                {
                    _host.Release();
                }
                if (State.RunnerResourcesReleased != false)
                    State.RunnerResourcesReleased = true;
            }
            catch (Exception error)
            {
                State.RunnerResourcesReleased = false;
                State.ReportError = Bounded("Host release failed: " + error.GetType().Name + ": " + error.Message, 4096);
            }
        }

        internal static string Bounded(string value, int maxLength)
        {
            if (value == null)
                return null;
            int length = Math.Min(maxLength, value.Length);
            if (length > 0 && length < value.Length && char.IsSurrogatePair(value, length - 1))
                length--;
            char[] repaired = null;
            for (int index = 0; index < length; index++)
            {
                if (!char.IsSurrogate(value[index]))
                    continue;
                if (char.IsSurrogatePair(value, index))
                {
                    index++;
                    continue;
                }
                if (repaired == null)
                    repaired = value.Substring(0, length).ToCharArray();
                repaired[index] = '\uFFFD';
            }
            // The note travels with this diagnostic, including in a detached
            // log tail. Do not rewrite scenario input or identity fields.
            if (repaired != null)
            {
                const string note = "[invalid UTF-16 replaced] ";
                int take = Math.Max(0, maxLength - note.Length);
                take = Math.Min(take, length);
                if (take > 0 && char.IsHighSurrogate(repaired[take - 1]))
                    take--;
                return note.Substring(0, Math.Min(note.Length, maxLength)) + new string(repaired, 0, take);
            }
            return length == value.Length ? value : value.Substring(0, length);
        }
    }
}
