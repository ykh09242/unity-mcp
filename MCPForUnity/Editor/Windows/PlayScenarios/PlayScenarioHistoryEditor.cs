using System;
using System.Linq;
using MCPForUnity.Editor.Services.PlayScenarios;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor.UIElements;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows.PlayScenarios
{
    internal sealed class PlayScenarioHistoryEditor
    {
        private readonly PlayScenarioStore store;
        private readonly Func<string> scenarioName;
        private readonly Action<string, bool> message;
        private readonly VisualElement controls;
        private readonly ScrollView comparison;

        internal PlayScenarioHistoryEditor(VisualElement parent, PlayScenarioStore store, Func<string> scenarioName, Action<string, bool> message)
        {
            this.store = store;
            this.scenarioName = scenarioName;
            this.message = message;
            var section = new Foldout { text = "Previous runs and comparison", name = "reportHistory" };
            section.Add(new Button(Refresh) { text = "Refresh history", name = "refreshReports" });
            controls = new VisualElement { name = "reportHistoryControls" };
            comparison = new ScrollView { name = "reportComparison" };
            comparison.AddToClassList("scenario-history-comparison");
            section.Add(controls);
            section.Add(comparison);
            parent.Add(section);
            controls.Add(new Label("Refresh to read up to 20 saved terminal reports for this scenario."));
        }

        internal void Refresh()
        {
            try
            {
                var reports = store.ListReportSummaries(scenarioName());
                controls.Clear();
                comparison.Clear();
                if (reports.Count == 0)
                {
                    controls.Add(new Label("No saved terminal reports for this scenario."));
                    return;
                }
                var choices = reports.Select(report => report.JobId + " • " + report.Status).ToList();
                var baseline = new PopupField<string>("Baseline", choices, Math.Min(1, choices.Count - 1)) { name = "baselineReport" };
                var candidate = new PopupField<string>("Candidate", choices, 0) { name = "candidateReport" };
                controls.Add(baseline);
                controls.Add(candidate);
                controls.Add(
                    new Button(() => ReadSelection(reports[candidate.index].JobId, reports[baseline.index].JobId))
                    {
                        text = "Compare reports",
                        name = "compareReports",
                    }
                );
                controls.Add(new Button(() => ReadSelection(reports[candidate.index].JobId)) { text = "View candidate details", name = "viewReportDetails" });
                controls.Add(new Label("Newest reports first. Comparing stored data does not query the scene or running job."));
            }
            catch (Exception exception)
            {
                message(exception.Message, true);
            }
        }

        private void ReadSelection(string candidateId, string baselineId = null)
        {
            comparison.Clear();
            if (candidateId == baselineId)
            {
                Add("Choose two different reports to compare.");
                return;
            }
            try
            {
                var candidate = store.GetReport(candidateId);
                if (baselineId == null)
                    ShowDetails(candidate);
                else
                    Compare(store.GetReport(baselineId), candidate);
            }
            catch (Exception exception)
            {
                message(exception.Message, true);
            }
        }

        private void Add(string text)
        {
            var label = new Label(text);
            label.AddToClassList("scenario-note");
            comparison.Add(label);
        }

        private static string Key(PlayScenarioStepResult step) => (step.Stage ?? "main") + "." + step.Iteration + "." + (step.StepIndex + 1);

        private static string Duration(PlayScenarioStepResult step) =>
            step?.StartedUnixMs != null && step.FinishedUnixMs != null ? (step.FinishedUnixMs.Value - step.StartedUnixMs.Value) + " ms" : "n/a";

        internal static void AppendStructuredDetails(JObject data, Action<string> add)
        {
            if (data["query_counts"] is JObject counts)
                add("Run queries: " + QuerySummary(counts));
            if (data["timeline"] is JArray timeline && timeline.Count > 0)
            {
                add("State change timeline (last 128 events):");
                foreach (JObject item in timeline.OfType<JObject>().Take(128))
                    add(
                        "#"
                            + item["sequence"]
                            + " @ "
                            + item["timestamp_unix_ms"]
                            + " ms; "
                            + item["stage"]
                            + "."
                            + item["iteration"]
                            + "."
                            + item["step_index"]
                            + " "
                            + item["event"]
                            + ": "
                            + Bounded(item["detail"], 512)
                    );
            }
            if ((long?)data["dropped_timeline_count"] > 0)
                add("Earlier timeline events omitted: " + data["dropped_timeline_count"]);
            if ((long?)data["omitted_passed_step_details"] > 0)
                add("Passed-step details omitted by the report size budget: " + data["omitted_passed_step_details"]);
            if (data["failure"] is JObject failure)
                AppendFailure("Failure", failure, add);
            if (data["cleanup_failures"] is JArray cleanup)
                foreach (JObject item in cleanup.OfType<JObject>())
                    AppendFailure("Cleanup failure", item, add);
            if (data["resource_checks"] is JArray resources)
                foreach (JObject item in resources.OfType<JObject>())
                {
                    add(
                        "Resource release check, iteration "
                            + item["iteration"]
                            + ": "
                            + ((bool?)item["passed"] == true ? "passed" : "failed")
                            + "; new runtime ScriptableObjects "
                            + (item["new_scriptable_objects"]?.Type == JTokenType.Integer ? item["new_scriptable_objects"].ToString() : "unavailable")
                            + "; subscriptions "
                            + (item["new_subscriptions"]?.Type == JTokenType.Integer ? item["new_subscriptions"].ToString() : "unavailable")
                            + "; handles "
                            + (item["new_handles"]?.Type == JTokenType.Integer ? item["new_handles"].ToString() : "unavailable")
                    );
                    if (item["retained_resources"] is JArray retained)
                        foreach (JObject resource in retained.OfType<JObject>().Take(32))
                            add(
                                "Retained resource #"
                                    + resource["id"]
                                    + " ("
                                    + Bounded(resource["kind"], 64)
                                    + "); owner: "
                                    + Bounded(resource["owner"], 128)
                                    + "; type: "
                                    + Bounded(resource["type_name"], 256)
                                    + "; name: "
                                    + Bounded(resource["resource_name"], 128)
                                    + "; registered at "
                                    + Bounded(resource["source_file"], 128)
                                    + ":"
                                    + resource["source_line"]
                                    + " "
                                    + Bounded(resource["source_member"], 128)
                            );
                    if ((long?)item["omitted_resource_count"] > 0)
                        add("Additional retained resources omitted: " + item["omitted_resource_count"]);
                    if (item["error"]?.Type == JTokenType.String)
                        add("Resource check error: " + item["error"]);
                }
            if (data["cleanup_error"]?.Type == JTokenType.String)
                add("Cleanup error: " + data["cleanup_error"]);
            if (data["runner_resources_released"]?.Type == JTokenType.Boolean)
                add("Runner resources released: " + data["runner_resources_released"]);
            if (data["reproduction"] is JObject reproduction)
            {
                add("Definition hash: " + reproduction["definition_hash"]);
                add("Unity: " + reproduction["unity_version"] + "; package: " + reproduction["package_version"]);
                if (reproduction["source_revision"]?.Type == JTokenType.String)
                    add("Source revision (caller-provided): " + reproduction["source_revision"]);
            }
        }

        private static string Bounded(JToken value, int limit)
        {
            string text = value?.Type == JTokenType.String ? (string)value : "";
            return text.Length <= limit ? text : text.Substring(0, limit);
        }

        internal static string QuerySummary(JObject counts) =>
            "target searches " + counts["target_searches"] + "; hierarchy visits " + counts["hierarchy_visits"];

        private void ShowDetails(PlayScenarioRun selected)
        {
            Add(selected.JobId + ": " + selected.Status);
            foreach (var step in selected.Steps)
                Add(Key(step) + " " + step.Name + ": " + step.Status + "; " + QuerySummary(JObject.FromObject(step.QueryCounts, JsonSerializer.Create())));
            AppendStructuredDetails(JObject.FromObject(selected, JsonSerializer.Create()), Add);
        }

        private static void AppendFailure(string label, JObject failure, Action<string> add)
        {
            add(
                label
                    + " code: "
                    + failure["code"]
                    + "; stage: "
                    + failure["stage"]
                    + "; iteration: "
                    + failure["iteration"]
                    + "; step: "
                    + failure["step_index"]
            );
            add(label + " detail: " + failure["message"]);
            foreach (string field in new[] { "target", "component", "property_path", "expected", "actual" })
                if (failure[field] != null && failure[field].Type != JTokenType.Null)
                    add(field.Replace('_', ' ') + ": " + failure[field]);
        }

        private void Compare(PlayScenarioRun baseline, PlayScenarioRun candidate)
        {
            Add($"Baseline {baseline.JobId}: {baseline.Status}; candidate {candidate.JobId}: {candidate.Status}");
            if (
                JObject.FromObject(baseline.Scenario, JsonSerializer.Create()).ToString(Formatting.None)
                != JObject.FromObject(candidate.Scenario, JsonSerializer.Create()).ToString(Formatting.None)
            )
                Add("Definitions differ. Rows align by stage, iteration and step index; review changed step names/actions.");
            var previous = baseline.Steps.GroupBy(Key).ToDictionary(group => group.Key, group => group.First());
            var current = candidate.Steps.GroupBy(Key).ToDictionary(group => group.Key, group => group.First());
            if (previous.Count != baseline.Steps.Count || current.Count != candidate.Steps.Count)
                Add("A report contains duplicate step result keys. The first result for each key is shown.");
            foreach (string key in previous.Keys.Union(current.Keys))
            {
                previous.TryGetValue(key, out var left);
                current.TryGetValue(key, out var right);
                Add(
                    $"{key} {left?.Name ?? "(absent)"} ({left?.Action ?? "n/a"}) → {right?.Name ?? "(absent)"} ({right?.Action ?? "n/a"}): {left?.Status ?? "absent"} → {right?.Status ?? "absent"}; duration {Duration(left)} → {Duration(right)}; polls {left?.PollCount.ToString() ?? "n/a"} → {right?.PollCount.ToString() ?? "n/a"}"
                );
            }
            Add("Baseline queries: " + QuerySummary(JObject.FromObject(baseline.QueryCounts, JsonSerializer.Create())));
            Add("Candidate queries: " + QuerySummary(JObject.FromObject(candidate.QueryCounts, JsonSerializer.Create())));
            Add("Baseline metrics: " + (baseline.MetricsSummary ?? "No summary"));
            foreach (string warning in baseline.MetricWarnings)
                Add("Baseline warning: " + warning);
            Add("Candidate metrics: " + (candidate.MetricsSummary ?? "No summary"));
            foreach (string warning in candidate.MetricWarnings)
                Add("Candidate warning: " + warning);
            Add("Baseline structured details:");
            AppendStructuredDetails(JObject.FromObject(baseline, JsonSerializer.Create()), Add);
            Add("Candidate structured details:");
            AppendStructuredDetails(JObject.FromObject(candidate, JsonSerializer.Create()), Add);
            if (!string.IsNullOrEmpty(baseline.Error))
                Add("Baseline error: " + baseline.Error);
            if (!string.IsNullOrEmpty(candidate.Error))
                Add("Candidate error: " + candidate.Error);
        }
    }
}
