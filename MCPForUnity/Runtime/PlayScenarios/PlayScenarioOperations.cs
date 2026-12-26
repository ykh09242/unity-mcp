using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MCPForUnity.Runtime;
using MCPForUnity.Runtime.PlayScenarios;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    public sealed class PlayScenarioResourceOptions
    {
        [JsonProperty("enabled")]
        public bool Enabled;

        [JsonProperty("max_scriptable_objects")]
        public int MaxScriptableObjects;

        [JsonProperty("max_subscriptions")]
        public int MaxSubscriptions;

        [JsonProperty("max_handles")]
        public int MaxHandles;
    }

    internal static class ScenarioFailureCode
    {
        internal const string TargetMissing = "target_missing";
        internal const string TargetAmbiguous = "target_ambiguous";
        internal const string ConditionUnmet = "condition_unmet";
        internal const string PropertyMismatch = "property_mismatch";
        internal const string InputBlocked = "input_blocked";
        internal const string CapabilityUnavailable = "capability_unavailable";
        internal const string ActionException = "action_exception";
        internal const string StepTimeout = "step_timeout";
        internal const string RunTimeout = "run_timeout";
        internal const string PlayStartTimeout = "play_start_timeout";
        internal const string UnexpectedLog = "unexpected_log";
        internal const string Cancelled = "cancelled";
        internal const string Interrupted = "interrupted";
        internal const string CleanupTimeout = "cleanup_timeout";
        internal const string ResourceAssertionFailed = "resource_assertion_failed";
        internal const string ResourceMeasurementFailed = "resource_measurement_failed";
        internal const string QueryBudgetExceeded = "query_budget_exceeded";
        internal const string ResetParticipantUnavailable = "reset_participant_unavailable";
        internal const string StateProviderUnavailable = "state_provider_unavailable";
        internal const string StateProviderError = "state_provider_error";
        internal const string PerformanceBudgetFailed = "performance_budget_failed";
        internal const string ScreenshotCheckpointFailed = "screenshot_checkpoint_failed";
        internal const string EventStreamUnavailable = "event_stream_unavailable";
        internal const string EventSequenceExhausted = "event_sequence_exhausted";
        internal const string EventHistoryUnavailable = "event_history_unavailable";
        internal const string EventJournalOverflow = "event_journal_overflow";
        internal const string InputLeaseExpired = "input_lease_expired";

        internal static bool IsKnown(string code) =>
            code
                is TargetMissing
                    or TargetAmbiguous
                    or ConditionUnmet
                    or PropertyMismatch
                    or InputBlocked
                    or CapabilityUnavailable
                    or ActionException
                    or StepTimeout
                    or RunTimeout
                    or PlayStartTimeout
                    or UnexpectedLog
                    or Cancelled
                    or Interrupted
                    or CleanupTimeout
                    or ResourceAssertionFailed
                    or ResourceMeasurementFailed
                    or QueryBudgetExceeded
                    or ResetParticipantUnavailable
                    or StateProviderUnavailable
                    or StateProviderError
                    or PerformanceBudgetFailed
                    or ScreenshotCheckpointFailed
                    or EventStreamUnavailable
                    or EventSequenceExhausted
                    or EventHistoryUnavailable
                    or EventJournalOverflow
                    or InputLeaseExpired;
    }

    public sealed class PlayScenarioFailure
    {
        [JsonProperty("code")]
        public string Code;

        [JsonProperty("stage")]
        public string Stage;

        [JsonProperty("iteration")]
        public int? Iteration;

        [JsonProperty("step_index")]
        public int? StepIndex;

        [JsonProperty("target")]
        public string Target;

        [JsonProperty("component")]
        public string Component;

        [JsonProperty("property_path")]
        public string PropertyPath;

        [JsonProperty("expected")]
        public string Expected;

        [JsonProperty("actual")]
        public string Actual;

        [JsonProperty("message")]
        public string Message;
    }

    public sealed class PlayScenarioException : InvalidOperationException
    {
        public PlayScenarioFailure Failure { get; }

        public PlayScenarioException(PlayScenarioFailure failure)
            : base(failure?.Message ?? "Scenario capability failed.")
        {
            Failure = failure ?? throw new ArgumentNullException(nameof(failure));
        }
    }

    public sealed class PlayScenarioReproduction
    {
        [JsonProperty("definition_hash")]
        public string DefinitionHash;

        [JsonProperty("unity_version")]
        public string UnityVersion;

        [JsonProperty("package_version")]
        public string PackageVersion;

        [JsonProperty("source_revision")]
        public string SourceRevision;

        [JsonProperty("environment", NullValueHandling = NullValueHandling.Ignore)]
        public PlayScenarioEnvironment Environment;

        internal static void ValidateSourceRevision(string sourceRevision)
        {
            if (sourceRevision != null && (string.IsNullOrWhiteSpace(sourceRevision) || sourceRevision.Length > 128 || sourceRevision.Any(char.IsControl)))
                throw new ArgumentException("source_revision must be a nonblank control-free label of at most 128 characters.");
        }

        public static string Hash(PlayScenarioDefinition definition)
        {
            return HashSerializedDefinition(JObject.FromObject(definition, JsonSerializer.Create()));
        }

        internal static string HashSerializedDefinition(JObject definition)
        {
            JToken normalized = Sort(definition);
            using (SHA256 hash = SHA256.Create())
                return string.Concat(hash.ComputeHash(Encoding.UTF8.GetBytes(normalized.ToString(Formatting.None))).Select(value => value.ToString("x2")));
        }

        private static JToken Sort(JToken value)
        {
            if (value is JObject objectValue)
                return new JObject(
                    objectValue
                        .Properties()
                        .OrderBy(property => property.Name, StringComparer.Ordinal)
                        .Select(property => new JProperty(property.Name, Sort(property.Value)))
                );
            if (value is JArray array)
                return new JArray(array.Select(Sort));
            return value.DeepClone();
        }
    }

    public sealed class PlayScenarioResourceCheck
    {
        [JsonProperty("iteration")]
        public int Iteration;

        [JsonProperty("baseline_unix_ms")]
        public long BaselineUnixMs;

        [JsonProperty("checked_unix_ms")]
        public long CheckedUnixMs;

        [JsonProperty("new_scriptable_objects")]
        public int? NewScriptableObjects;

        [JsonProperty("new_subscriptions")]
        public int? NewSubscriptions;

        [JsonProperty("new_handles")]
        public int? NewHandles;

        [JsonProperty("retained_resources")]
        public List<PlayScenarioRetainedResource> RetainedResources = new List<PlayScenarioRetainedResource>();

        [JsonProperty("omitted_resource_count")]
        public int OmittedResourceCount;

        [JsonProperty("passed")]
        public bool Passed;

        [JsonProperty("error")]
        public string Error;
    }

    public interface IPlayScenarioResourceHost
    {
        PlayScenarioRegisteredResources CaptureResources();
    }

    internal sealed class UnityPlayScenarioResources : IPlayScenarioResourceHost
    {
        public PlayScenarioRegisteredResources CaptureResources() => PlayScenarioResourceTracker.Capture();
    }
}
