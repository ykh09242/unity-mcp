using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    /// <summary>Bounded saved suite definitions and reports in checked project-local paths.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public sealed class PlayScenarioSuiteStore
    {
        private const int MaximumDefinitions = 256;
        private const string Definitions = "ProjectSettings/MCPForUnity/PlayScenarioSuites";
        internal const string Reports = "Library/MCPForUnity/PlayScenarioSuiteRuns";
        internal const int ReportLimit = PlayScenarioDefinition.MaximumReportBytes;

        // Covers the escaped primary failure, error, 100 iteration rows and reference envelope.
        internal const int ChildSummaryReserve = 160 * 1024;
        private static readonly string[] SummaryFields =
        {
            "job_id",
            "status",
            "started_unix_ms",
            "finished_unix_ms",
            "repeat_count",
            "iteration_results_version",
            "iteration_results",
            "error",
            "failure",
        };
        private const int DefinitionLimit = 64 * 1024;
        private static readonly object Gate = new object();
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly string root;
        private readonly PlayScenarioReportHistory history;

        public PlayScenarioSuiteStore(string projectRoot)
        {
            if (string.IsNullOrWhiteSpace(projectRoot))
                throw new ArgumentException("Project root is required.");
            root = Path.GetFullPath(projectRoot);
            SafePathUtility.ResolveWithinRoot(Path.GetPathRoot(root), root);
            history = new PlayScenarioReportHistory(root, Reports);
        }

        internal string Version(string name)
        {
            lock (Gate)
                return PlayScenarioStore.FileVersion(DefinitionPath(name), DefinitionLimit);
        }

        internal PlayScenarioSuiteDefinition OpenDraft(string name, out string version)
        {
            lock (Gate)
            {
                version = Version(name);
                var result = Get(name);
                if (version != Version(name))
                    throw new IOException("Definition changed while loading. Reload it.");
                return result;
            }
        }

        internal string SaveDraft(PlayScenarioSuiteDefinition definition, string expected)
        {
            lock (Gate)
            {
                if (Version(definition.Name) != expected)
                    throw new IOException("Definition changed again. Reload before saving.");
                return SaveCore(definition, expected == null, expected);
            }
        }

        public void Save(PlayScenarioSuiteDefinition definition) => SaveCore(definition, false);

        private string SaveCore(PlayScenarioSuiteDefinition definition, bool createOnly, string expected = null)
        {
            if (definition == null)
                throw new ArgumentNullException(nameof(definition));
            PlayScenarioSuiteDefinition validated = PlayScenarioSuiteDefinition.Parse(JObject.FromObject(definition, JsonSerializer.Create()));
            byte[] bytes = Encode(JObject.FromObject(validated, JsonSerializer.Create()), DefinitionLimit);
            lock (Gate)
            {
                string path = DefinitionPath(validated.Name);
                string[] saved = Files(Definitions, MaximumDefinitions);
                if (!File.Exists(path) && saved.Length >= MaximumDefinitions)
                    throw new InvalidOperationException("At most 256 suites may be saved.");
                using var sha = System.Security.Cryptography.SHA256.Create();
                string version = Convert.ToBase64String(sha.ComputeHash(bytes));
                Write(path, bytes, createOnly, expected);
                return version;
            }
        }

        public PlayScenarioSuiteDefinition Get(string name)
        {
            lock (Gate)
            {
                PlayScenarioSuiteDefinition suite = PlayScenarioSuiteDefinition.Parse(Read(DefinitionPath(name), DefinitionLimit));
                if (suite.Name != name)
                    throw new InvalidDataException("Stored suite name does not match its filename.");
                return suite;
            }
        }

        public IReadOnlyList<string> List()
        {
            lock (Gate)
            {
                var names = Files(Definitions, MaximumDefinitions).Select(Path.GetFileNameWithoutExtension).ToList();
                foreach (string name in names)
                    PlayScenarioDefinition.ValidateName(name);
                names.Sort(StringComparer.Ordinal);
                return names.AsReadOnly();
            }
        }

        internal bool DeleteDraft(string name, string expected)
        {
            lock (Gate)
            {
                if (expected == null || Version(name) != expected)
                    throw new IOException("Suite changed. Reload before deleting.");
                return Delete(name);
            }
        }

        public bool Delete(string name)
        {
            lock (Gate)
            {
                string path = DefinitionPath(name);
                if (!File.Exists(path))
                    return false;
                File.Delete(Checked(path));
                return true;
            }
        }

        public string SaveReport(PlayScenarioSuiteReport report) => SaveReport(report, deferCleanupError: false);

        internal sealed class EvidenceBusy : IOException
        {
            internal EvidenceBusy(IOException inner)
                : base("Suite publication evidence is busy.", inner) { }
        }

        internal string SaveReport(PlayScenarioSuiteReport report, bool deferCleanupError)
        {
            ValidateId(report?.SuiteId);
            string relative = Reports + "/" + report.SuiteId + ".json";
            JObject value = JObject.FromObject(report, JsonSerializer.Create());
            value["report_path"] = relative;
            ValidateReport(value);
            byte[] bytes = Encode(value, ReportLimit);
            lock (Gate)
            {
                bool published;
                try
                {
                    // Check identities before any trim or publication. A sharing
                    // conflict is not evidence of a damaged or missing report.
                    foreach (var child in report.Scenarios.Where(entry => entry.ReportRef != null))
                        ReadChild(report, child.JobId);
                    published = deferCleanupError && history.AlreadyPublished(report.SuiteId, Checked(relative), bytes);
                }
                catch (IOException error) when (deferCleanupError && (error.HResult & 0xffff) is 32 or 33)
                {
                    throw new EvidenceBusy(error);
                }
                if (!published)
                {
                    history.Trim(Files(Reports, PlayScenarioReportHistory.ReportLimit + 1), report.SuiteId, DeleteReport);
                    Write(Checked(relative), bytes);
                }
                report.ReportPath = relative;
                PlayScenarioReportHistory.AfterPublication(
                    () => history.Trim(Files(Reports, PlayScenarioReportHistory.ReportLimit + 1), report.SuiteId, DeleteReport),
                    deferCleanupError
                );
            }
            return relative;
        }

        public PlayScenarioSuiteReport GetReport(string suiteId)
        {
            ValidateId(suiteId);
            lock (Gate)
            {
                JObject value = Read(Checked(Reports + "/" + suiteId + ".json"), ReportLimit);
                ValidateReport(value);
                if ((string)value["suite_id"] != suiteId)
                    throw new InvalidDataException("Stored suite_id does not match its filename.");
                return value.ToObject<PlayScenarioSuiteReport>(Serializer());
            }
        }

        // One in-progress suite may publish sidecars before its terminal manifest exists.
        // Fence those IDs first so an interrupted Editor leaves at most one abandoned set.
        private const int ReceiptLimit = 16384;

        private void ReserveChildFile(string suiteId, string jobId, int size, string digest)
        {
            string receiptPath = Checked(Reports + "/pending-children");
            JObject receipt = File.Exists(receiptPath) ? Read(receiptPath, ReceiptLimit) : null;
            var proofs = receipt?["proofs"] as JObject ?? new JObject();
            var proof = new JObject { ["bytes"] = size, ["sha256"] = digest };
            var jobs = new HashSet<string>(StringComparer.Ordinal);
            if (receipt != null)
            {
                string previous = (string)receipt["suite_id"];
                ValidateId(previous);
                if (!(receipt["jobs"] is JArray ids) || ids.Count > PlayScenarioDefinition.MaximumSuiteScenarios)
                    throw new InvalidDataException("Invalid suite child storage receipt.");
                foreach (JToken token in ids)
                {
                    string id = (string)token;
                    ValidateId(id);
                    if (!jobs.Add(id))
                        throw new InvalidDataException("Duplicate job ID in suite child storage receipt.");
                }
                if (previous != suiteId)
                {
                    // The parent manifest owns every committed reference. Remove only claims
                    // in this receipt that never reached the manifest or outlived its eviction.
                    if (File.Exists(Checked(Reports + "/" + previous + ".json")))
                        jobs.ExceptWith(GetReport(previous).Scenarios.Where(entry => entry.ReportRef != null).Select(entry => entry.JobId));
                    string directory = Checked(Reports + "/" + previous);
                    if (Directory.Exists(directory))
                    {
                        foreach (string id in jobs)
                        {
                            var old = proofs[id] as JObject;
                            string path = Checked(ChildPath(previous, id));
                            if (old != null && PlayScenarioReportHistory.Matches(path, (long?)old["bytes"] ?? 0, (string)old["sha256"], ReportLimit))
                                File.Delete(Checked(path));
                        }
                        if (!Directory.EnumerateFileSystemEntries(directory).Any())
                            Directory.Delete(directory);
                    }
                    jobs.Clear();
                    proofs = new JObject();
                }
            }
            if (!jobs.Add(jobId))
            {
                if (!JToken.DeepEquals(proofs[jobId], proof))
                    throw new InvalidDataException("The pending suite child has different or missing publication evidence.");
                return;
            }
            if (jobs.Count > PlayScenarioDefinition.MaximumSuiteScenarios || File.Exists(Checked(ChildPath(suiteId, jobId))))
                throw new InvalidDataException("Suite child storage already contains an unowned report or has reached its limit.");
            proofs[jobId] = proof;
            Write(
                receiptPath,
                Encode(
                    new JObject
                    {
                        ["suite_id"] = suiteId,
                        ["jobs"] = new JArray(jobs),
                        ["proofs"] = proofs,
                    },
                    ReceiptLimit
                )
            );
        }

        private static string ChildPath(string suiteId, string jobId)
        {
            ValidateId(suiteId);
            ValidateId(jobId);
            return Reports + "/" + suiteId + "/" + jobId + ".json";
        }

        private static JObject Summarize(JObject report)
        {
            var result = new JObject
            {
                ["scenario"] = new JObject { ["name"] = (string)report["scenario"]["name"] },
                ["reproduction"] = new JObject { ["definition_hash"] = (string)report["reproduction"]["definition_hash"] },
            };
            foreach (string key in SummaryFields)
                if (report[key] != null)
                    result[key] = report[key].DeepClone();
            return result;
        }

        private static void CheckChildIdentity(JObject report, string id, string name, string status, string hash)
        {
            if (
                (string)report["job_id"] != id
                || (string)report["scenario"]?["name"] != name
                || (string)report["status"] != status
                || (string)report["reproduction"]?["definition_hash"] != hash
            )
                throw new ArgumentException("Child report does not match its suite entry.");
        }

        internal void RetainChild(string suiteId, PlayScenarioSuiteChild child, JObject observed)
        {
            string relative = ChildPath(suiteId, child.JobId);
            string original = PlayScenarioStore.ReportPath(child.JobId);
            if ((string)observed["report_path"] != original || !string.IsNullOrEmpty((string)observed["report_error"]))
                throw new InvalidDataException("Child report was not published.");
            lock (Gate)
            {
                // Read the checked source file while the coordinator still owns this child.
                JObject report = Read(Checked(original), ReportLimit);
                PlayScenarioStore.ValidateReport(report);
                CheckChildIdentity(report, child.JobId, child.Name, child.Status, child.DefinitionHash);
                var summary = Summarize(report);
                if ((string)report["report_path"] != original || !JToken.DeepEquals(report, observed))
                    throw new InvalidDataException("Published child report differs from the observed child outcome.");
                byte[] bytes = Encode(report, ReportLimit);
                string digest = PlayScenarioReportHistory.Digest(bytes, bytes.Length);
                ReserveChildFile(suiteId, child.JobId, bytes.Length, digest);
                string path = Checked(relative);
                if (File.Exists(path))
                {
                    if (!PlayScenarioReportHistory.Matches(path, bytes.Length, digest, ReportLimit))
                        throw new InvalidDataException("Suite child report already contains different evidence.");
                }
                else
                    Write(path, bytes, createOnly: true);
                child.ReportBytes = bytes.Length;
                child.ReportSha256 = digest;
                child.ReportSummary = summary;
                child.ReportRef = relative;
            }
        }

        internal JObject ReadChild(PlayScenarioSuiteReport suite, string jobId)
        {
            string relative = ChildPath(suite.SuiteId, jobId);
            var child = suite.Scenarios.SingleOrDefault(row => row.JobId == jobId);
            if (child == null)
                throw new ArgumentException("The job is not a child of the requested suite.");
            if (child.Report != null)
            {
                CheckChildIdentity(child.Report, jobId, child.Name, child.Status, child.DefinitionHash);
                return child.Report;
            }
            if (child.ReportRef != relative)
                throw new InvalidDataException("The suite has no retained report for this child.");
            lock (Gate)
            {
                JObject report = Read(Checked(relative), ReportLimit, child.ReportBytes, child.ReportSha256);
                PlayScenarioStore.ValidateReport(report);
                CheckChildIdentity(report, jobId, child.Name, child.Status, child.DefinitionHash);
                if ((string)report["report_path"] != PlayScenarioStore.ReportPath(jobId) || !JToken.DeepEquals(child.ReportSummary, Summarize(report)))
                    throw new InvalidDataException("Retained child report differs from its suite summary.");
                return report;
            }
        }

        private void DeleteReport(string file)
        {
            string suiteId = Path.GetFileNameWithoutExtension(file);
            ValidateId(suiteId);
            string directory = Checked(Reports + "/" + suiteId);
            PlayScenarioReportHistory.CheckRemoval(Checked(file));
            if (Directory.Exists(directory))
            {
                // Only remove the checked, suite-owned references from this report.
                var report = GetReport(suiteId);
                var removals = new List<(string Path, PlayScenarioSuiteChild Child)>();
                foreach (var child in report.Scenarios.Where(entry => entry.ReportRef != null && entry.ReportBytes.HasValue))
                {
                    string path = Checked(ChildPath(suiteId, child.JobId));
                    if (!File.Exists(path))
                        continue;
                    ReadChild(report, child.JobId);
                    PlayScenarioReportHistory.CheckRemoval(path);
                    removals.Add((path, child));
                }
                foreach (var (path, child) in removals)
                {
                    if (!PlayScenarioReportHistory.Matches(Checked(path), child.ReportBytes.Value, child.ReportSha256, ReportLimit))
                        throw new InvalidDataException("Suite child changed during cleanup.");
                    File.Delete(Checked(path));
                }
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(Checked(directory));
            }
            File.Delete(Checked(file));
        }

        internal bool HasPublishedReport(string id)
        {
            ValidateId(id);
            return File.Exists(Checked(Reports + "/" + id + ".json"));
        }

        internal PlayScenarioSuiteReport FindReportForStart(string suiteId)
        {
            lock (Gate)
                return history.FindForStart(suiteId, GetReport, "suite_id");
        }

        internal bool KeepFailedCheckpoint(string suiteId)
        {
            lock (Gate)
                try
                {
                    return history.ReadRetired().Contains(suiteId);
                }
                catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
                {
                    // A locked retirement receipt cannot invalidate a valid terminal
                    // checkpoint. The next start must still confirm retirement.
                    return true;
                }
        }

        internal void RememberUnpublishedSuite(string suiteId)
        {
            lock (Gate)
                history.Retire(suiteId);
        }

        public IReadOnlyList<PlayScenarioSuiteReport> ListReports(string name = null)
        {
            if (name != null)
                PlayScenarioDefinition.ValidateName(name);
            lock (Gate)
                return history
                    .Visible(Files(Reports, PlayScenarioReportHistory.ReportLimit + 1))
                    .Select(file => GetReport(Path.GetFileNameWithoutExtension(file)))
                    .Where(report => report.Status != "running" && (name == null || report.Suite.Name == name))
                    .OrderByDescending(report => report.FinishedUnixMs ?? report.StartedUnixMs)
                    .ThenBy(report => report.SuiteId, StringComparer.Ordinal)
                    .Take(PlayScenarioReportHistory.ReportLimit)
                    .ToList()
                    .AsReadOnly();
        }

        internal IReadOnlyList<PlayScenarioReportSummary> ListReportSummaries(string name)
        {
            if (name != null)
                PlayScenarioDefinition.ValidateName(name);
            lock (Gate)
            {
                var reports = new List<PlayScenarioReportSummary>();
                foreach (string file in history.Visible(Files(Reports, PlayScenarioReportHistory.ReportLimit + 1)))
                {
                    string id = Path.GetFileNameWithoutExtension(file);
                    ValidateId(id);
                    using (var stream = new FileStream(Checked(file), FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        var summary = PlayScenarioReportSummary.ReadSuite(stream, id);
                        if (summary.Status != "running" && summary.Matches(name))
                            reports.Add(summary);
                    }
                }
                return reports
                    .OrderByDescending(run => run.SortTime)
                    .ThenBy(run => run.JobId, StringComparer.Ordinal)
                    .Take(PlayScenarioReportHistory.ReportLimit)
                    .ToList()
                    .AsReadOnly();
            }
        }

        internal static JsonSerializer Serializer() =>
            new JsonSerializer { TypeNameHandling = TypeNameHandling.None, DateParseHandling = DateParseHandling.None };

        internal static void ValidateId(string id)
        {
            if (id == null || !Regex.IsMatch(id, @"\A[a-f0-9]{32}\z"))
                throw new ArgumentException("suite_id/job_id must be 32 lowercase hexadecimal characters.");
        }

        internal static void ValidateReport(JObject value)
        {
            PlayScenarioDefinition.Fields(
                value,
                "suite_id",
                "suite",
                "status",
                "repeat_count",
                "timeout_seconds",
                "started_unix_ms",
                "finished_unix_ms",
                "scenarios",
                "error",
                "report_path",
                "report_error",
                "source_revision"
            );
            ValidateId(RequiredText(value, "suite_id", 32));
            PlayScenarioSuiteDefinition suite = PlayScenarioSuiteDefinition.Parse(value["suite"] as JObject);
            State(RequiredText(value, "status", 16), "running", "succeeded", "failed", "timed_out", "cancelled");
            if (
                PlayScenarioDefinition.Integer(value, "repeat_count", 1, PlayScenarioDefinition.MaximumRepeats, 0) == 0
                || PlayScenarioDefinition.Integer(value, "timeout_seconds", 1, 86400, 0) == 0
            )
                throw new ArgumentException("Suite report requires original repeat_count and timeout_seconds.");
            Timestamp(value, "started_unix_ms", false);
            Timestamp(value, "finished_unix_ms", true);
            OptionalText(value, "error", 4096);
            OptionalText(value, "report_error", 4096);
            PlayScenarioService.ValidateSourceRevision(OptionalText(value, "source_revision", 128));
            string path = OptionalText(value, "report_path", 256);
            if (path != null && path != Reports + "/" + (string)value["suite_id"] + ".json")
                throw new ArgumentException("Suite report path does not belong to its suite.");
            if (!(value["scenarios"] is JArray entries) || entries.Count < 1 || entries.Count > PlayScenarioDefinition.MaximumSuiteScenarios)
                throw new ArgumentException("Suite report must contain 1-64 child entries.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (JToken token in entries)
            {
                if (!(token is JObject child))
                    throw new ArgumentException("Suite child must be an object.");
                PlayScenarioDefinition.Fields(
                    child,
                    "name",
                    "status",
                    "definition_hash",
                    "job_id",
                    "report",
                    "report_ref",
                    "report_summary",
                    "report_bytes",
                    "report_sha256",
                    "skip_reason"
                );
                string name = RequiredText(child, "name", 64);
                PlayScenarioDefinition.ValidateName(name);
                string id = RequiredText(child, "job_id", 32);
                ValidateId(id);
                if (!names.Add(name) || !ids.Add(id))
                    throw new ArgumentException("Suite children require unique names and job IDs.");
                string hash = RequiredText(child, "definition_hash", 64);
                if (!Regex.IsMatch(hash, @"\A[a-f0-9]{64}\z"))
                    throw new ArgumentException("Child definition_hash must be 64 lowercase hexadecimal characters.");
                string status = RequiredText(child, "status", 16);
                State(status, "pending", "running", "succeeded", "failed", "timed_out", "cancelled", "skipped", "unknown");
                if (status == "unknown" && (string)value["status"] == "running")
                    throw new ArgumentException("An unknown child outcome requires a terminal suite.");
                OptionalText(child, "skip_reason", 4096);
                if (child["report"] is JObject report)
                {
                    PlayScenarioStore.ValidateReport(report);
                    if (
                        (string)report["status"] == "running"
                        || (
                            report.Value<bool?>("runner_resources_released") == false
                            && ((string)value["status"] != "failed" || string.IsNullOrEmpty((string)value["report_error"]))
                        )
                    )
                        throw new ArgumentException("Embedded child reports must be finalized.");
                    CheckChildIdentity(report, id, name, status, hash);
                }
                else if (child["report"] == null || child["report"].Type != JTokenType.Null)
                    throw new ArgumentException("Child report must be an object or null.");
                if (child.Property("report_bytes") != null || child.Property("report_sha256") != null)
                {
                    PlayScenarioDefinition.Integer(child, "report_bytes", 1, ReportLimit, 0);
                    if (
                        child["report_bytes"]?.Type != JTokenType.Integer
                        || child["report_ref"]?.Type != JTokenType.String
                        || !Regex.IsMatch(RequiredText(child, "report_sha256", 64), @"\A[a-f0-9]{64}\z")
                    )
                        throw new ArgumentException("Invalid suite attachment receipt.");
                }
                if (child.Property("report_ref") != null || child.Property("report_summary") != null)
                {
                    if (
                        child["report"].Type != JTokenType.Null
                        || (string)child["report_ref"] != ChildPath((string)value["suite_id"], id)
                        || !(child["report_summary"] is JObject summary)
                        || Utf8.GetByteCount(summary.ToString(Formatting.None)) > ChildSummaryReserve - 1024
                    )
                        throw new ArgumentException("Invalid suite child report reference.");
                    State(status, "succeeded", "failed", "timed_out", "cancelled");
                    CheckChildIdentity(summary, id, name, status, hash);
                    if (!JToken.DeepEquals(summary, Summarize(summary)))
                        throw new ArgumentException("Invalid suite child summary fields.");
                    Timestamp(summary, "started_unix_ms", false);
                    Timestamp(summary, "finished_unix_ms", false);
                    OptionalText(summary, "error", 4096);
                    int repeatCount = PlayScenarioDefinition.Integer(summary, "repeat_count", 1, PlayScenarioDefinition.MaximumRepeats, 0);
                    if (repeatCount != (int)value["repeat_count"])
                        throw new ArgumentException("The child repeat count differs from its suite.");
                    PlayScenarioStore.ValidateIterationResults(summary, repeatCount);
                    if (summary["failure"] is JObject failure)
                        PlayScenarioStore.ValidateFailureEvidence(failure, repeatCount);
                    else if (summary["failure"]?.Type != JTokenType.Null)
                        throw new ArgumentException("Invalid suite child failure summary.");
                }
            }
            if (
                (string)value["status"] != "running"
                && (
                    value["finished_unix_ms"].Type == JTokenType.Null
                    || entries.Any(child => (string)child["status"] == "running" || (string)child["status"] == "pending")
                )
            )
                throw new ArgumentException("Terminal suites require finalized children and a finished timestamp.");
            if (
                (string)value["status"] == "succeeded"
                && (entries.Any(child => (string)child["status"] != "succeeded") || value["report_error"].Type != JTokenType.Null)
            )
                throw new ArgumentException("Succeeded suites cannot contain unsuccessful children or persistence errors.");
        }

        private static void Timestamp(JObject value, string key, bool nullable)
        {
            JToken token = value[key];
            if (nullable && token?.Type == JTokenType.Null)
                return;
            if (token?.Type != JTokenType.Integer || !long.TryParse(token.ToString(), out long number) || number < 0)
                throw new ArgumentException(key + " must be a nonnegative timestamp.");
        }

        private static string RequiredText(JObject value, string key, int maximum) => PlayScenarioDefinition.Text(value, key, maximum);

        private static string OptionalText(JObject value, string key, int maximum)
        {
            JToken token = value[key];
            if (token?.Type == JTokenType.Null)
                return null;
            if (token?.Type != JTokenType.String || ((string)token).Length > maximum)
                throw new ArgumentException(key + " must be a bounded string or null.");
            return (string)token;
        }

        private static void State(string value, params string[] allowed)
        {
            if (!allowed.Contains(value, StringComparer.Ordinal))
                throw new ArgumentException("Invalid suite report status.");
        }

        private string DefinitionPath(string name)
        {
            PlayScenarioDefinition.ValidateName(name);
            return Checked(Definitions + "/" + name + ".json");
        }

        private string Checked(string path) => SafePathUtility.ResolveWithinRoot(root, path);

        private string[] Files(string directory, int maximum)
        {
            string path = Checked(directory);
            if (!Directory.Exists(path))
                return Array.Empty<string>();
            var files = new List<string>();
            foreach (string file in Directory.EnumerateFiles(path, "*.json", SearchOption.TopDirectoryOnly))
            {
                if (directory == Definitions && !PlayScenarioStore.IsDefinitionFile(file))
                    continue;
                files.Add(Checked(file));
                if (files.Count > maximum)
                    throw new InvalidDataException("Stored suite file count exceeds its limit.");
            }
            return files.ToArray();
        }

        private void Write(string path, byte[] bytes, bool createOnly = false, string expected = null)
        {
            string directory = Checked(Path.GetDirectoryName(path));
            Directory.CreateDirectory(directory);
            Checked(directory);
            string temporary = Checked(Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp"));
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
                Checked(path);
                Checked(temporary);
                // Enumeration may have run user log callbacks since admission.
                // A missing expected file must never fall back to creation.
                if (expected != null && PlayScenarioStore.FileVersion(path, DefinitionLimit) != expected)
                    throw new IOException("Definition changed during save. Reload before saving.");
                if (expected != null || (!createOnly && File.Exists(path)))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(Checked(temporary));
            }
        }

        private JObject Read(string path, int maximum, int? expectedLength = null, string expectedDigest = null)
        {
            using (var stream = new FileStream(Checked(path), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new MemoryStream())
            {
                if (stream.Length > maximum)
                    throw new InvalidDataException("Stored suite JSON exceeds its byte limit.");
                var buffer = new byte[8192];
                int count;
                while ((count = stream.Read(buffer, 0, Math.Min(buffer.Length, maximum - (int)output.Length + 1))) != 0)
                {
                    if (output.Length + count > maximum)
                        throw new InvalidDataException("Stored suite JSON exceeds its byte limit.");
                    output.Write(buffer, 0, count);
                }
                if (
                    (expectedLength.HasValue || expectedDigest != null)
                    && (output.Length != expectedLength || PlayScenarioReportHistory.Digest(output.GetBuffer(), (int)output.Length) != expectedDigest)
                )
                    throw new ArgumentException("Retained child bytes do not match the published receipt.");
                using (
                    var reader = new JsonTextReader(new StringReader(Utf8.GetString(output.GetBuffer(), 0, (int)output.Length)))
                    {
                        DateParseHandling = DateParseHandling.None,
                        MaxDepth = 48,
                    }
                )
                {
                    JObject value = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                    if (reader.Read())
                        throw new InvalidDataException("Stored suite JSON has trailing content.");
                    return value;
                }
            }
        }

        private static byte[] Encode(JObject value, int maximum)
        {
            string json = value.ToString(Formatting.None);
            if (Utf8.GetByteCount(json) > maximum)
                throw new ArgumentException("Suite JSON exceeds its byte limit.");
            return Utf8.GetBytes(json);
        }
    }
}
