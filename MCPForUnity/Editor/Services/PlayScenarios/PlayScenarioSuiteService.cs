using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    public static class PlayScenarioSuiteService
    {
        private const string SessionKey = "MCPForUnity.PlayScenarioSuite.V1";
        private static PlayScenarioSuiteRunner _runner;
        private static bool _attached;
        private static bool _finalized;
        private static long _nextPoll;
        private static PlayScenarioSuiteEditorProjection _editorProjection = new PlayScenarioSuiteEditorProjection();
        internal static int ActiveSubscriptionCount => _attached ? 3 : 0;
        internal static bool IsBusy => _runner != null && (_runner.Running || !_finalized);
        private static long Now => PlayScenarioEditorClock.Now;
        private static string _storeRoot;
        private static string StoreRoot => _storeRoot ??= Path.GetDirectoryName(Application.dataPath);
        private static PlayScenarioSuiteStore Store => new PlayScenarioSuiteStore(StoreRoot);

        static PlayScenarioSuiteService() => Restore();

        internal static bool HasForeignNativeOwner(string childId) =>
            IsBusy && !(childId != null && _runner.Running && _runner.Current?.Status == "running" && _runner.Current.JobId == childId);

        public static object Handle(JObject parameters)
        {
            try
            {
                string action = PlayScenarioDefinition.Text(parameters, "action", 32);
                switch (action)
                {
                    case "suite_save":
                        Allow(parameters, "action", "suite");
                        PlayScenarioSuiteDefinition definition = PlayScenarioSuiteDefinition.Parse(parameters["suite"] as JObject);
                        Store.Save(definition);
                        return new SuccessResponse("Suite saved.", definition);
                    case "suite_get":
                        Allow(parameters, "action", "name");
                        return new SuccessResponse("Suite definition.", Store.Get(Name(parameters)));
                    case "suite_list":
                        Allow(parameters, "action");
                        return new SuccessResponse("Saved suite names.", new { suites = Store.List() });
                    case "suite_delete":
                        Allow(parameters, "action", "name");
                        return new SuccessResponse("Suite deletion processed.", new { deleted = Store.Delete(Name(parameters)) });
                    case "suite_reports":
                        Allow(parameters, "action", "name", "page_size", "offset");
                        string filter = parameters.Property("name") == null ? null : Name(parameters);
                        if (PlayScenarioReportSummary.PageRequested(parameters))
                            return new SuccessResponse(
                                "Saved suite report summaries.",
                                PlayScenarioReportSummary.Page(parameters, () => Store.ListReportSummaries(filter), "suite_id")
                            );
                        return new SuccessResponse("Saved suite reports.", new { reports = Store.ListReports(filter) });
                    case "suite_run":
                        Allow(parameters, "action", "name", "suite_id", "repeat_count", "timeout_seconds", "source_revision");
                        return Start(
                            Name(parameters),
                            PlayScenarioDefinition.Integer(parameters, "repeat_count", 1, PlayScenarioDefinition.MaximumRepeats, 1),
                            PlayScenarioDefinition.Integer(parameters, "timeout_seconds", 1, 86400, 300),
                            Revision(parameters),
                            parameters.Property("suite_id") == null ? null : Id(parameters)
                        );
                    case "suite_status":
                        Allow(parameters, "action", "suite_id", "job_id");
                        if (parameters.Property("job_id") != null)
                        {
                            string suiteId = Id(parameters);
                            string jobId = PlayScenarioDefinition.Text(parameters, "job_id", 32);
                            var parent = _runner?.State.Report.SuiteId == suiteId ? _runner.State.Report : Store.GetReport(suiteId);
                            return new SuccessResponse("Suite child report.", Store.ReadChild(parent, jobId));
                        }
                        return Status(Id(parameters));
                    case "suite_cancel":
                        Allow(parameters, "action", "suite_id");
                        string id = Id(parameters);
                        if (_runner?.Running == true && _runner.State.Report.SuiteId == id)
                        {
                            _runner.RequestStop("cancelled", "Suite cancelled by request.", Now);
                            Tick();
                        }
                        return Status(id);
                    default:
                        throw new ArgumentException("Unsupported suite action.");
                }
            }
            catch (Exception exception)
                when (exception is ArgumentException
                    || exception is IOException
                    || exception is InvalidDataException
                    || exception is UnauthorizedAccessException
                    || exception is InvalidOperationException
                    || exception is JsonException
                )
            {
                return new ErrorResponse(exception.Message);
            }
        }

        private static object Start(string name, int repeats, int timeout, string revision, string suiteId)
        {
            PlayScenarioService.ValidateSourceRevision(revision);
            if (suiteId != null)
            {
                PlayScenarioSuiteReport previous = _runner?.State.Report.SuiteId == suiteId ? _runner.State.Report : Store.FindReportForStart(suiteId);
                if (previous != null)
                {
                    if (
                        previous.Suite.Name != name
                        || previous.RepeatCount != repeats
                        || previous.TimeoutSeconds != timeout
                        || previous.SourceRevision != revision
                    )
                        return new ErrorResponse("suite_id already belongs to a different run request.");
                    return new SuccessResponse("Existing suite.", Snapshot(previous));
                }
            }
            if (IsBusy || PlayScenarioService.IsBusy)
                return new ErrorResponse("play_scenario_busy", new { suite_id = _runner?.State.Report.SuiteId });
            if (!EditorReady)
                return new ErrorResponse("Wait for the editor to finish compiling, importing or changing Play Mode.");
            if (NativeOperationBarriers.TryGetScenarioBlocker(null, null, out var blocker))
                return new ErrorResponse(blocker.Reason, blocker.Recovery);
            // Until the receipt is durable the terminal checkpoint is the only record of this run.
            var completed = _runner?.State.Report;
            if (completed?.ReportError != null && completed.ReportPath == null && RememberUnpublishedSuite(completed) is string storageError)
                return new ErrorResponse(
                    storageError,
                    new
                    {
                        suite_created = false,
                        requested_suite_id = suiteId,
                        completed_suite_id = completed.SuiteId,
                    }
                );
            PlayScenarioSuiteDefinition suite = Store.Get(name);
            PlayScenarioSuiteState state = PlayScenarioSuiteRunner.Create(
                suite,
                suite.Resolve(new PlayScenarioStore(StoreRoot)),
                repeats,
                timeout,
                revision,
                Now,
                suiteId
            );
            ReplaceRunner(CreateRunner(state));
            _finalized = false;
            _nextPoll = 0;
            try
            {
                Persist();
                Attach();
            }
            catch
            {
                ReplaceRunner(null);
                _finalized = true;
                Detach();
                throw;
            }
            // The persisted queue owns admission before any child can request Play Mode.
            return new SuccessResponse("Suite started.", Snapshot(state.Report));
        }

        private static PlayScenarioSuiteReport FindReport(string suiteId)
        {
            try
            {
                return Store.GetReport(suiteId);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
        }

        private static PlayScenarioSuiteRunner CreateRunner(PlayScenarioSuiteState state) =>
            new PlayScenarioSuiteRunner(
                state,
                (definition, repeats, timeout, id, revision) => Data(PlayScenarioService.Start(definition, repeats, timeout, id, revision)),
                id => Data(PlayScenarioService.CoordinationStatus(id)),
                CancelChild,
                Persist,
                () => PlayScenarioService.IsBusy,
                Store.RetainChild
            );

        private static JObject CancelChild(string id)
        {
            object response = PlayScenarioService.Cancel(id);
            if (response is ErrorResponse error && error.Error == "play_scenario_job_not_found")
                throw new PlayScenarioCancellationNotAttemptedException(error.Error);
            return Data(response);
        }

        private static void ReplaceRunner(PlayScenarioSuiteRunner runner)
        {
            _runner = runner;
            _editorProjection = new PlayScenarioSuiteEditorProjection();
        }

        private static bool EditorReady => PlayModeReadiness.IsEditorStable;

        private static JObject Data(object response)
        {
            if (response is SuccessResponse success)
                return success.Data as JObject ?? JObject.FromObject(success.Data, PlayScenarioSuiteStore.Serializer());
            if (response is ErrorResponse error)
                throw new InvalidOperationException(error.Error);
            throw new InvalidOperationException("Unexpected child service response.");
        }

        private static object Status(string id)
        {
            if (_runner?.State.Report.SuiteId == id)
                return new SuccessResponse("Suite status.", Snapshot(_runner.State.Report));
            try
            {
                return new SuccessResponse("Suite status.", Snapshot(Store.GetReport(id)));
            }
            catch (FileNotFoundException)
            {
                return new ErrorResponse("play_scenario_suite_not_found");
            }
            catch (DirectoryNotFoundException)
            {
                return new ErrorResponse("play_scenario_suite_not_found");
            }
        }

        internal static object EditorStatus(string id)
        {
            bool current = _runner?.State.Report.SuiteId == id;
            PlayScenarioSuiteReport report = current ? _runner.State.Report : FindReport(id);
            if (report == null)
                return new ErrorResponse("play_scenario_suite_not_found");
            string status = ReferenceEquals(report, _runner?.State.Report) && !_finalized && !_runner.Running ? "running" : report.Status;
            // Only the current runner owns a reusable cache. A historical terminal read is
            // on demand and must not keep another full suite alive after its window closes.
            PlayScenarioSuiteEditorProjection projection = current ? _editorProjection : new PlayScenarioSuiteEditorProjection();
            return new SuccessResponse("Suite status.", projection.Read(report, status));
        }

        private static JObject Snapshot(PlayScenarioSuiteReport report)
        {
            JObject snapshot = JObject.FromObject(report, PlayScenarioSuiteStore.Serializer());
            if (ReferenceEquals(report, _runner?.State.Report) && !_finalized && !_runner.Running)
                snapshot["status"] = "running";
            return snapshot;
        }

        private static void Tick()
        {
            if (_runner == null || _finalized || Now < _nextPoll)
                return;
            _nextPoll = Now + 100;
            try
            {
                if (_runner.Running)
                    _runner.Tick(Now, EditorReady && !PlayScenarioService.IsBusy, () => Now);
                if (!_runner.Running)
                    FinalizeReport();
            }
            catch (Exception exception)
            {
                if (_finalized)
                {
                    UnityEngine.Debug.LogWarning("Could not checkpoint the finalized play scenario suite. " + exception.Message);
                    return;
                }
                _runner.State.Report.ReportError = Bounded("Suite coordination failed: " + exception.Message);
                _runner.RequestStop("failed", _runner.State.Report.ReportError, Now);
                // Keep observing the reserved child; publishing a terminal parent before its cleanup is unsafe.
                if (_runner.Current?.Status != "running")
                {
                    _runner.Tick(Now, false);
                    FinalizeReport();
                }
            }
        }

        private static string RememberUnpublishedSuite(PlayScenarioSuiteReport report)
        {
            try
            {
                Store.RememberUnpublishedSuite(report.SuiteId);
                return null;
            }
            catch (Exception exception)
            {
                return PlayScenarioEngine.Bounded("Could not retain completed suite_id " + report.SuiteId + ": " + exception.Message, 1024);
            }
        }

        private static void FinalizeReport()
        {
            PlayScenarioSuiteReport report = _runner.State.Report;
            try
            {
                Store.SaveReport(report, deferCleanupError: true);
            }
            catch (PlayScenarioSuiteStore.EvidenceBusy)
            {
                _nextPoll = Now + 1000;
                return;
            }
            catch (Exception exception)
            {
                report.ReportError = Bounded("Suite report persistence failed: " + exception.Message);
                if (report.ReportPath == null && RememberUnpublishedSuite(report) is string storageError)
                    report.ReportError = PlayScenarioEngine.Bounded(report.ReportError, 3071) + " " + storageError;
                report.Error = report.Error ?? report.ReportError;
                if (report.Status == "succeeded")
                    report.Status = "failed";
            }
            _finalized = true;
            Detach();
            Persist();
        }

        private static readonly PlayScenarioSessionCheckpoint Checkpoint = new(SessionKey, typeof(PlayScenarioSuiteState), "definitions", 40 * 1024 * 1024);

        private static void Persist()
        {
            if (_runner == null)
                return;
            Checkpoint.Write(_runner.State, _runner.State.Definitions);
        }

        private static void Restore()
        {
            string saved = SessionState.GetString(SessionKey, "");
            if (string.IsNullOrEmpty(saved))
                return;
            try
            {
                if (Encoding.UTF8.GetByteCount(saved) > 40 * 1024 * 1024)
                    throw new InvalidDataException("Suite session snapshot exceeds its limit.");
                JObject value = Checkpoint.Read(saved);
                PlayScenarioDefinition.Fields(
                    value,
                    "report",
                    "definitions",
                    "repeat_count",
                    "deadline_unix_ms",
                    "cursor",
                    "requested_status",
                    "first_failure_status",
                    "cancel_sent",
                    "cancel_attempts",
                    "cancel_attempt_state",
                    "finalization_deadline_unix_ms"
                );
                List<PlayScenarioDefinition> definitions = ReadFrozenDefinitions(value);
                PlayScenarioSuiteStore.ValidateReport(value["report"] as JObject);
                PlayScenarioDefinition.Integer(value, "repeat_count", 1, PlayScenarioDefinition.MaximumRepeats, 0);
                PlayScenarioDefinition.Integer(value, "cursor", 0, definitions.Count, -1);
                if (
                    value["cancel_sent"]?.Type != JTokenType.Boolean
                    || (
                        value["cancel_attempts"] != null
                        && (value["cancel_attempts"].Type != JTokenType.Integer || (long)value["cancel_attempts"] < 0 || (long)value["cancel_attempts"] > 3)
                    )
                    || (
                        value["cancel_attempt_state"] != null
                        && value["cancel_attempt_state"].Type != JTokenType.Null
                        && (
                            value["cancel_attempt_state"].Type != JTokenType.String
                            || !new[] { "attempted", "accepted", "other_outcome", "not_attempted", "unknown", "interrupted" }.Contains(
                                (string)value["cancel_attempt_state"],
                                StringComparer.Ordinal
                            )
                        )
                    )
                    || value["deadline_unix_ms"]?.Type != JTokenType.Integer
                    || !long.TryParse(value["deadline_unix_ms"].ToString(), out _)
                )
                    throw new InvalidDataException("Invalid suite snapshot scalar fields.");
                foreach (string key in new[] { "requested_status", "first_failure_status" })
                    if (value[key]?.Type != JTokenType.Null && value[key]?.Type != JTokenType.String)
                        throw new InvalidDataException("Invalid suite snapshot outcome field.");
                JToken cleanupDeadline = value["finalization_deadline_unix_ms"];
                if (
                    cleanupDeadline?.Type != JTokenType.Null
                    && (cleanupDeadline?.Type != JTokenType.Integer || !long.TryParse(cleanupDeadline.ToString(), out _))
                )
                    throw new InvalidDataException("Invalid suite finalization deadline.");
                PlayScenarioSuiteState state = value.ToObject<PlayScenarioSuiteState>(PlayScenarioSuiteStore.Serializer());
                state.Definitions = definitions;
                if (
                    state.Definitions == null
                    || state.Definitions.Count != state.Report.Scenarios.Count
                    || state.Cursor < 0
                    || state.Cursor > state.Definitions.Count
                    || state.RepeatCount < 1
                    || state.RepeatCount > PlayScenarioDefinition.MaximumRepeats
                    || state.RepeatCount != state.Report.RepeatCount
                    || state.DeadlineUnixMs - state.Report.StartedUnixMs != state.Report.TimeoutSeconds * 1000L
                    || state.DeadlineUnixMs < state.Report.StartedUnixMs
                    || state.DeadlineUnixMs - state.Report.StartedUnixMs > 86400000
                )
                    throw new InvalidDataException("Invalid restored suite queue.");
                for (int index = 0; index < state.Definitions.Count; index++)
                {
                    if (state.Definitions[index].Name != state.Report.Scenarios[index].Name)
                        throw new InvalidDataException("Restored suite queue does not match the frozen definitions.");
                    string status = state.Report.Scenarios[index].Status;
                    if (
                        state.Report.Status == "running"
                        && ((index < state.Cursor && (status == "pending" || status == "running")) || (index > state.Cursor && status != "pending"))
                    )
                        throw new InvalidDataException("Restored suite cursor does not match child statuses.");
                }
                if (
                    (state.RequestedStatus != null && !new[] { "failed", "timed_out", "cancelled" }.Contains(state.RequestedStatus, StringComparer.Ordinal))
                    || (
                        state.FirstFailureStatus != null
                        && !new[] { "failed", "timed_out", "cancelled" }.Contains(state.FirstFailureStatus, StringComparer.Ordinal)
                    )
                    || (
                        state.RequestedStatus != null
                        && (
                            // A shutdown report is terminal immediately, without a child cleanup wait.
                            (state.Report.Status == "running" && !state.FinalizationDeadlineUnixMs.HasValue)
                            || state.FinalizationDeadlineUnixMs < state.Report.StartedUnixMs
                            || state.FinalizationDeadlineUnixMs > Now + 1860000
                        )
                    )
                )
                    throw new InvalidDataException("Invalid restored suite stop status.");
                ReplaceRunner(CreateRunner(state));
                // A previous publication attempt can have committed only the terminal
                // retirement receipt. Its checkpoint stays authoritative on reload.
                _finalized =
                    !_runner.Running
                    && (state.Report.ReportPath != null || (state.Report.ReportError != null && Store.KeepFailedCheckpoint(state.Report.SuiteId)));
                if (!_finalized)
                    Attach();
            }
            catch (Exception exception)
            {
                Detach();
                ReplaceRunner(null);
                SessionState.EraseString(SessionKey);
                Debug.LogWarning("MCP play scenario suite restore failed: " + exception.Message);
            }
        }

        internal static List<PlayScenarioDefinition> ReadFrozenDefinitions(JObject checkpoint)
        {
            if (
                !(checkpoint["definitions"] is JArray definitions)
                || definitions.Count < 1
                || definitions.Count > PlayScenarioDefinition.MaximumSuiteScenarios
                || !(checkpoint["report"]?["scenarios"] is JArray children)
                || children.Count != definitions.Count
            )
                throw new InvalidDataException("Invalid frozen suite definitions.");
            var frozen = new List<PlayScenarioDefinition>(definitions.Count);
            for (int index = 0; index < definitions.Count; index++)
            {
                var definition = PlayScenarioDefinition.Parse(definitions[index] as JObject);
                if (definition.Parameters != null)
                {
                    // Older checkpoints froze the template but launched the default case. Verify its admission hash before migrating either value.
                    if (PlayScenarioReproduction.Hash(definition) != (string)children[index]?["definition_hash"])
                        throw new InvalidDataException("Frozen suite template does not match its admission hash.");
                    definition = PlayScenarioParameters.Materialize(definition);
                    children[index]["definition_hash"] = PlayScenarioReproduction.Hash(definition);
                }
                frozen.Add(definition);
            }
            return frozen;
        }

        private static void BeforeReload()
        {
            Persist();
            Detach();
        }

        private static void Quit()
        {
            if (_runner == null || _finalized)
                return;
            _runner.InterruptForShutdown(Now);
            FinalizeReport();
            if (!_finalized && !Store.HasPublishedReport(_runner.State.Report.SuiteId))
            {
                string error = RememberUnpublishedSuite(_runner.State.Report);
                if (error != null)
                    Debug.LogWarning(error);
            }
        }

        private static void Attach()
        {
            if (_attached)
                return;
            _attached = true;
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            EditorApplication.quitting += Quit;
        }

        private static void Detach()
        {
            if (!_attached)
                return;
            _attached = false;
            EditorApplication.update -= Tick;
            AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
            EditorApplication.quitting -= Quit;
        }

        private static void Allow(JObject value, params string[] fields) => PlayScenarioDefinition.Fields(value, fields);

        private static string Name(JObject value)
        {
            string name = PlayScenarioDefinition.Text(value, "name", 64);
            PlayScenarioDefinition.ValidateName(name);
            return name;
        }

        private static string Id(JObject value)
        {
            string id = PlayScenarioDefinition.Text(value, "suite_id", 32);
            PlayScenarioSuiteStore.ValidateId(id);
            return id;
        }

        private static string Revision(JObject value)
        {
            if (value.Property("source_revision") == null)
                return null;
            if (value["source_revision"]?.Type != JTokenType.String)
                throw new ArgumentException("source_revision must be a string.");
            string revision = (string)value["source_revision"];
            PlayScenarioService.ValidateSourceRevision(revision);
            return revision;
        }

        private static string Bounded(string value) => PlayScenarioEngine.Bounded(value, 4096);
    }
}
