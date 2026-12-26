#if MCP_FOR_UNITY_PLAY_SCENARIOS && !UNITY_EDITOR
using System;
using System.IO;
using System.Diagnostics;
using Debug = UnityEngine.Debug;
using MCPForUnity.Editor.Services.PlayScenarios;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Runtime.PlayScenarios
{
    /// <summary>Compiled and activated only by an explicit scenario test build.</summary>
    public sealed class PlayScenarioPlayerRunner : MonoBehaviour
    {
        private PlayScenarioPlayerBundle bundle;
        private PlayScenarioPlayerRequest request;
        private PlayScenarioRun run;
        private PlayScenarioEngine engine;
        private PlayScenarioLogBuffer logs;
        private Application.LogCallback logCallback;
        private string directory;
        private bool outputDirectoryApproved;
        private PlayScenarioPlayerCancellation cancellation;
        private bool subscribed;
        private bool finished;
        private int processedUnexpectedLogs;
        private PlayScenarioPlayerProgress progress;
        private readonly Stopwatch elapsed = new Stopwatch();
        private long mainLoopSequence;
        private string progressError;
        private PlayScenarioPlayerSoakJournal soak;
        private string soakStopStatus;
        private string soakStopError;
        private bool iterationRecorded;
        private int delayedFrames;
        private bool replaySeedApplied;
        private long checkpointBytes;
        private PlayScenarioEnvironment environment;
        private readonly PlayScenarioPlayerPersistence persistence = new PlayScenarioPlayerPersistence();
        private PlayScenarioLoaderCapture loaderCapture;
        private static long Now => PlayScenarioClock.Player.Now;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Bootstrap()
        {
            var owner = new GameObject("MCP Scenario Player Runner");
            DontDestroyOnLoad(owner);
            var runner = owner.AddComponent<PlayScenarioPlayerRunner>();
            if (Environment.GetEnvironmentVariable("UNITY_MCP_PLAYER_REFERENCE_CAPTURE") == "1")
                runner.loaderCapture = new PlayScenarioLoaderCapture();
        }

        private void Start()
        {
            Application.runInBackground = true;
            try
            {
                string[] arguments = Environment.GetCommandLineArgs();
                string requestPath = null;
                for (int index = 0; index < arguments.Length; index++)
                {
                    if (arguments[index] != "--mcp-scenario-request")
                        continue;
                    if (requestPath != null || index + 1 >= arguments.Length)
                        throw new ArgumentException("Provide exactly one --mcp-scenario-request file.");
                    requestPath = arguments[++index];
                }
                requestPath = PlayScenarioPlayerFiles.CheckedAbsolute(requestPath);
                directory = Path.GetDirectoryName(requestPath);
                if (
                    File.Exists(Path.Combine(directory, "run.json"))
                    || File.Exists(Path.Combine(directory, "run.json.tmp"))
                    || File.Exists(Path.Combine(directory, "progress.json"))
                    || File.Exists(Path.Combine(directory, "progress.json.tmp"))
                )
                    throw new IOException("Player run directory contains stale output or cancellation evidence.");
                request = PlayScenarioPlayerRequest.Parse(PlayScenarioPlayerFiles.Read(requestPath, 4096));
                cancellation = new PlayScenarioPlayerCancellation(directory, request.JobId);
                cancellation.RejectForeignMarkers();
                cancellation.Poll(0);
                outputDirectoryApproved = PlayScenarioPlayerFiles.CanWriteRunDirectory(
                    Path.GetDirectoryName(Application.dataPath),
                    directory,
                    request.SchemaVersion
                );
                if (!outputDirectoryApproved)
                    throw new ArgumentException("Version-2 Player requests and reports must be outside the immutable build root.");
                environment = new PlayScenarioEnvironmentCapture().CaptureOnce();
                TextAsset asset = Resources.Load<TextAsset>(PlayScenarioPlayerBundle.ResourceName);
                if (asset == null)
                    throw new ArgumentException("Embedded Player scenario bundle is missing.");
                try
                {
                    bundle = PlayScenarioPlayerBundle.Parse(asset.text);
                }
                finally
                {
                    Resources.UnloadAsset(asset);
                }
                bundle.SelectChild(request.ScenarioName, request.DefinitionHash);
                BeginLogCapture();
                // Heartbeats measure native execution, even when the launcher
                // misses the initial zero-progress snapshot during startup.
                elapsed.Start();
                run = PlayScenarioReportBudget.CreateRun(bundle.Definition, request.JobId, request.RepeatCount, request.TimeoutSeconds, Now);
                run.Reproduction.UnityVersion = Application.unityVersion;
                run.Reproduction.PackageVersion = bundle.PackageVersion;
                run.Reproduction.SourceRevision = request.SourceRevision;
                run.Reproduction.Environment = environment;
                request.ValidateBundle(bundle);
                int processId;
                using (Process process = Process.GetCurrentProcess())
                    processId = process.Id;
                progress = new PlayScenarioPlayerProgress(directory, request, bundle, processId);
                try
                {
                    progress.PublishInitial(run);
                }
                catch (Exception error)
                {
                    RecordProgressError(error);
                    throw;
                }
                PlayScenarioPlayerCapabilities.Validate(bundle.Definition, PlayScenarioPlayerInput.Backend != null);
                foreach (string path in bundle.ScenePaths)
                {
                    bool included = false;
                    for (int index = 0; index < SceneManager.sceneCountInBuildSettings; index++)
                        included |= SceneUtility.GetScenePathByBuildIndex(index) == path;
                    if (!included)
                        throw new ArgumentException("Frozen Player scene is absent from the executable: " + path);
                }
                if (request.Soak != null)
                    soak = new PlayScenarioPlayerSoakJournal(directory, request, bundle, processId, run.StartedUnixMs, persistence);
                if (cancellation.Poll(elapsed.ElapsedMilliseconds, true))
                {
                    PlayScenarioPlayerCancellation.FinishBeforeStart(run, Now);
                    soakStopStatus = "cancelled";
                    soakStopError = run.Error;
                    Complete(1);
                    return;
                }
            }
            catch (Exception error)
            {
                StartupFailure(error);
            }
        }

        private void BeginLogCapture()
        {
            iterationRecorded = false;
            processedUnexpectedLogs = 0;
            logs = new PlayScenarioLogBuffer(bundle.Definition.LogPolicy);
            logCallback = PlayScenarioPlayerLogDrain.Capture(logs);
            Application.logMessageReceivedThreaded += logCallback;
            subscribed = true;
        }

        private void StartEngine()
        {
            engine = new PlayScenarioEngine(
                run,
                new PlayScenarioPlayerHost(
                    bundle.ScenePaths,
                    () => subscribed ? 1 : 0,
                    bundle.Definition.UsesExplicitSceneSemantics,
                    bundle.Definition.LogPolicy
                ),
                onEvaluationCompleted: Drain,
                stepObserver: new PlayScenarioStepObserver(SaveCheckpoint)
            );
            engine.EnteredPlayMode();
        }

        private string SaveCheckpoint(PlayScenarioStepResult step, byte[] png) =>
            soak == null
                ? PlayScenarioPlayerFiles.WriteCheckpoint(directory, 1, step, png, ref checkpointBytes)
                : soak.SaveCheckpoint(step, png, ref checkpointBytes);

        private void Drain() => PlayScenarioPlayerLogDrain.Apply(logs, run, engine, ref processedUnexpectedLogs, Now);

        private void Update()
        {
            if (finished || run == null)
                return;
            try
            {
                if (engine == null)
                {
                    if (cancellation.Poll(elapsed.ElapsedMilliseconds, true))
                    {
                        PlayScenarioPlayerCancellation.FinishBeforeStart(run, Now);
                        soakStopStatus = "cancelled";
                        soakStopError = run.Error;
                        Complete(1);
                        return;
                    }
                    if (delayedFrames < request.StartDelayFrames)
                    {
                        delayedFrames++;
                        return;
                    }
                    if (request.ReplaySeed.HasValue)
                    {
                        UnityEngine.Random.InitState(request.ReplaySeed.Value);
                        replaySeedApplied = true;
                    }
                    StartEngine();
                }
                Drain();
                PlayScenarioPlayerStop.Observe(
                    cancellation.Poll(elapsed.ElapsedMilliseconds, mainLoopSequence == 0),
                    soak != null && soak.DeadlineReached(Now),
                    engine,
                    Now,
                    ref soakStopStatus,
                    ref soakStopError
                );
                engine.Tick(Now, true);
                Drain();
                mainLoopSequence++;
                try
                {
                    if (progress.PublishMainLoop(run, mainLoopSequence, Now, elapsed.ElapsedMilliseconds, soak?.CurrentIteration))
                        Debug.Log("PLAYER_MAIN_LOOP_HEARTBEAT:" + mainLoopSequence);
                }
                catch (Exception error)
                {
                    RecordProgressError(error);
                    engine.Interrupt(progressError, Now);
                    Complete(2);
                    return;
                }
                if (!engine.Running)
                {
                    if (soak != null)
                        CompleteSoakIteration();
                    else
                        Complete(PlayScenarioPlayerLogDrain.ExitCode(run));
                }
            }
            catch (Exception error)
            {
                if (engine == null)
                {
                    StartupFailure(error);
                    return;
                }
                engine.Interrupt("Player runner failed: " + error.GetType().Name + ": " + error.Message, Now);
                soakStopStatus = soakStopStatus ?? "failed";
                soakStopError = soakStopError ?? PlayScenarioEngine.Bounded(error.GetType().Name + ": " + error.Message, 2048);
                Complete(2);
            }
        }

        private void RecordProgressError(Exception error)
        {
            progressError = progressError
                ?? PlayScenarioEngine.Bounded("Player progress publication failed: " + error.GetType().Name + ": " + error.Message, 2048);
            if (run == null)
                return;
            run.ReportError = run.ReportError ?? progressError;
            if (engine == null || !engine.Running)
            {
                if (run.Status == "running" || run.Status == "succeeded")
                    run.Status = "failed";
                run.Error = run.Error ?? progressError;
                run.Failure = run.Failure ?? new PlayScenarioFailure { Code = "player_progress_failed", Message = progressError };
                run.FinishedUnixMs = Now;
            }
        }

        private void StartupFailure(Exception error)
        {
            string message = PlayScenarioEngine.Bounded(error.GetType().Name + ": " + error.Message, 4096);
            if (!outputDirectoryApproved)
                Debug.LogError(message);
            if (run == null && request != null)
            {
                long started = Now;
                run = new PlayScenarioRun
                {
                    JobId = request.JobId,
                    Scenario = bundle?.Definition,
                    RepeatCount = request.RepeatCount,
                    StartedUnixMs = started,
                    DeadlineUnixMs = started + request.TimeoutSeconds * 1000L,
                    ExecutionEnvironment = "player",
                    Reproduction = new PlayScenarioReproduction
                    {
                        DefinitionHash = request.DefinitionHash,
                        SourceRevision = request.SourceRevision,
                        UnityVersion = Application.unityVersion,
                        PackageVersion = bundle?.PackageVersion,
                        Environment = environment,
                    },
                };
            }
            if (run != null)
            {
                run.Status = "failed";
                run.Phase = "finished";
                run.Error = run.Error ?? message;
                run.FinishedUnixMs = Now;
                run.RunnerResourcesReleased = true;
                run.Failure = run.Failure
                    ?? (
                        error is PlayScenarioException scenario
                            ? scenario.Failure
                            : new PlayScenarioFailure { Code = "player_preflight_failed", Message = message }
                    );
                foreach (PlayScenarioStepResult step in run.Steps)
                {
                    step.Status = "skipped";
                    step.FinishedUnixMs = run.FinishedUnixMs;
                }
                if (run.IterationResults != null)
                    foreach (PlayScenarioIterationResult iteration in run.IterationResults)
                    {
                        iteration.Status = "skipped";
                        iteration.FinishedUnixMs = run.FinishedUnixMs;
                    }
            }
            Complete(2);
        }

        private void Close()
        {
            if (subscribed)
            {
                Application.logMessageReceivedThreaded -= logCallback;
                logCallback = null;
                subscribed = false;
            }
            logs?.Close();
            Drain();
            engine?.Release();
            if (run != null)
                run.RunnerResourcesReleased = run.RunnerResourcesReleased != false && !subscribed;
        }

        private void CompleteSoakIteration()
        {
            Close();
            int iteration = soak.CurrentIteration;
            bool continueRunning;
            try
            {
                continueRunning = soak.Append(run, Report(PlayScenarioPlayerLogDrain.ExitCode(run)));
            }
            finally
            {
                iterationRecorded = soak.CurrentIteration > iteration;
            }
            PlayScenarioPlayerStop.CompleteIteration(run, continueRunning, soak.DeadlineReached(Now), ref soakStopStatus, ref soakStopError);
            if (!continueRunning || soakStopStatus != null)
            {
                Complete(PlayScenarioPlayerLogDrain.ExitCode(run));
                return;
            }
            engine = null;
            run = null;
            BeginLogCapture();
            run = PlayScenarioReportBudget.CreateRun(bundle.Definition, request.JobId, 1, request.TimeoutSeconds, Now);
            run.Reproduction.UnityVersion = Application.unityVersion;
            run.Reproduction.PackageVersion = bundle.PackageVersion;
            run.Reproduction.SourceRevision = request.SourceRevision;
            run.Reproduction.Environment = environment;
            StartEngine();
        }

        private JObject Report(int exitCode)
        {
            if (run == null || directory == null)
                throw new InvalidOperationException("Player startup identity is unavailable; no report can be attributed.");
            if (run.Status == "running")
                throw new InvalidOperationException("A running Player cannot export a completed report.");
            run.ReportPath = "run.json";
            JObject report = JObject.FromObject(
                run,
                JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Include, TypeNameHandling = TypeNameHandling.None })
            );
            request.AddReproduction(report, bundle, replaySeedApplied, delayedFrames);
            report["progress_error"] = progressError;
            report["finalization_state"] = "completed";
            report["exit_code"] = exitCode;
            report["timeout_seconds"] = request.TimeoutSeconds;
            return report;
        }

        private void Complete(int exitCode)
        {
            if (finished)
                return;
            finished = true;
            Close();
            if (!outputDirectoryApproved)
            {
                soak?.Dispose();
                Application.Quit(exitCode);
                return;
            }
            if (exitCode == 0)
                exitCode = PlayScenarioPlayerLogDrain.ExitCode(run);
            try
            {
                JObject report = null;
                persistence.Execute("final_report", soak?.CurrentIteration, () => report = Report(exitCode));
                if (soak != null)
                {
                    try
                    {
                        if (!iterationRecorded && !persistence.Failed)
                        {
                            int iteration = soak.CurrentIteration;
                            try
                            {
                                soak.Append(run, report);
                            }
                            finally
                            {
                                iterationRecorded = soak.CurrentIteration > iteration;
                            }
                        }
                        JObject summary = soak.Finish(
                            exitCode == 2 ? "failed" : soakStopStatus,
                            soakStopError ?? progressError,
                            run.RunnerResourcesReleased == true,
                            Now
                        );
                        exitCode =
                            exitCode == 2 || persistence.Failed ? 2
                            : (string)summary["status"] == "succeeded" ? 0
                            : 1;
                        report["soak"] = summary;
                    }
                    catch (Exception error)
                    {
                        persistence.Record("journal_verify", null, error);
                        exitCode = 2;
                    }
                    if (soak.SelectedReportFile != null)
                    {
                        try
                        {
                            JObject selected = soak.SelectedReport();
                            selected["soak"] = report["soak"];
                            report = selected;
                        }
                        catch (Exception error)
                        {
                            persistence.Record("final_report", null, error);
                            exitCode = 2;
                        }
                    }
                    report["exit_code"] = exitCode;
                }
                if (loaderCapture != null && bundle?.BuildId != null)
                    report["loader_capture"] = loaderCapture.Snapshot(request.JobId, bundle.BuildId, bundle.BuildSourceRevision, request.PayloadHash);
                persistence.Attach(report);
                persistence.Execute("final_report", null, () =>
                    PlayScenarioPlayerFiles.WriteNew(
                        Path.Combine(directory, "run.json"),
                        report.ToString(Formatting.None),
                        PlayScenarioDefinition.MaximumReportBytes
                    )
                );
            }
            catch (Exception error)
            {
                persistence.Record("final_report", null, error);
                exitCode = 2;
            }
            finally
            {
                soak?.Dispose();
                if (persistence.Failed)
                {
                    Debug.LogError(persistence.Message);
                    exitCode = 2;
                }
            }
            Application.Quit(exitCode);
        }

        private void OnDestroy()
        {
            try
            {
                if (!finished && outputDirectoryApproved && request != null)
                {
                    if (engine == null || run == null)
                        StartupFailure(new InvalidOperationException("Player runner was destroyed before execution."));
                    else
                    {
                        PlayScenarioPlayerStop.Destroyed(engine, Now, ref soakStopStatus, ref soakStopError);
                        Complete(2);
                    }
                }
                else if (!finished)
                {
                    Close();
                    soak?.Dispose();
                }
            }
            finally
            {
                loaderCapture?.Dispose();
            }
        }
    }
}
#endif

namespace MCPForUnity.Runtime.PlayScenarios
{
    /// <summary>Preserve the first Player stop observation through independent cleanup.</summary>
    internal static class PlayScenarioPlayerStop
    {
        internal static void Destroyed(MCPForUnity.Editor.Services.PlayScenarios.PlayScenarioEngine engine, long now, ref string status, ref string error)
        {
            const string reason = "Player runner was destroyed before finalization.";
            engine.Interrupt(reason, now);
            status = status ?? "failed";
            error = error ?? reason;
        }

        internal static void Observe(
            bool cancelled,
            bool deadlineReached,
            MCPForUnity.Editor.Services.PlayScenarios.PlayScenarioEngine engine,
            long now,
            ref string status,
            ref string error
        )
        {
            if (status != null || (!cancelled && !deadlineReached))
                return;
            status = cancelled ? "cancelled" : "timed_out";
            error = cancelled ? "Cancelled by caller." : "Player soak exceeded its whole-session wall-clock deadline.";
            engine.Cancel(now);
        }

        internal static void CompleteIteration(
            MCPForUnity.Editor.Services.PlayScenarios.PlayScenarioRun run,
            bool continueRunning,
            bool deadlineReached,
            ref string status,
            ref string error
        )
        {
            if (!continueRunning && (run.Status != "cancelled" || status == null))
            {
                status = run.Status == "succeeded" ? null : run.Status;
                error = run.Status == "succeeded" ? null : run.Error;
            }
            else if (status == null && deadlineReached)
            {
                status = "timed_out";
                error = "Player soak exceeded its whole-session wall-clock deadline.";
            }
        }
    }
}
