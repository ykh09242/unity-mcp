using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    internal sealed class PlayScenarioReportSummary
    {
        // Both spellings decode to the existing report_path key in every JSON reader.
        private const string WithIterations = @"\u0072eport_path";
        private const string WithoutIterations = @"report_\u0070ath";
        private static readonly string[] HeaderFields = { "job_id", "status", "started_unix_ms", "finished_unix_ms" };

        internal string JobId { get; }
        internal string Status { get; }
        internal long SortTime => FinishedUnixMs ?? StartedUnixMs;
        private long StartedUnixMs { get; }
        private long? FinishedUnixMs { get; }
        private string ScenarioName { get; }
        private string RequestedName { get; }

        internal bool Matches(string name) => name == null || ScenarioName == name || RequestedName == name;

        private PlayScenarioReportSummary(string id, JObject fields)
        {
            if ((string)fields["job_id"] != id)
                throw new InvalidDataException("Stored report job_id does not match its filename.");
            JobId = id;
            Status = (string)fields["status"];
            PlayScenarioStore.ValidateRunStatus(Status);
            int repeats = PlayScenarioDefinition.Integer(fields, "repeat_count", 1, PlayScenarioDefinition.MaximumRepeats, 0);
            if (repeats == 0)
                throw new ArgumentException("Report repeat_count is required.");
            PlayScenarioStore.ValidateIterationResults(fields, repeats);
            StartedUnixMs = (long)fields["started_unix_ms"];
            FinishedUnixMs = (long?)fields["finished_unix_ms"];
            ScenarioName = (string)fields["scenario.name"];
            PlayScenarioDefinition.ValidateName(ScenarioName);
            RequestedName = (string)fields["requested_name"];
            PlayScenarioStore.ValidateRequestedScenario(ScenarioName, RequestedName, (string)fields["requested_dataset"]);
        }

        private PlayScenarioReportSummary(string suiteId, string name, string status, long started, long? finished)
        {
            JobId = suiteId;
            ScenarioName = name;
            Status = status;
            StartedUnixMs = started;
            FinishedUnixMs = finished;
        }

        internal static bool PageRequested(JObject parameters) => parameters.Property("page_size") != null || parameters.Property("offset") != null;

        internal static JObject Page(JObject parameters, Func<IReadOnlyList<PlayScenarioReportSummary>> list, string idField)
        {
            int offset = PlayScenarioDefinition.Integer(parameters, "offset", 0, PlayScenarioReportHistory.ReportLimit, 0);
            int size = PlayScenarioDefinition.Integer(parameters, "page_size", 1, PlayScenarioReportHistory.ReportLimit, PlayScenarioReportHistory.ReportLimit);
            IReadOnlyList<PlayScenarioReportSummary> summaries = list();
            var rows = new JArray();
            foreach (var summary in summaries.Skip(offset).Take(size))
                rows.Add(
                    new JObject
                    {
                        [idField] = summary.JobId,
                        ["name"] = summary.ScenarioName,
                        ["status"] = summary.Status,
                        ["started_unix_ms"] = summary.StartedUnixMs,
                        ["finished_unix_ms"] = summary.FinishedUnixMs,
                    }
                );
            int next = offset + rows.Count;
            return new JObject
            {
                ["reports"] = rows,
                ["total"] = summaries.Count,
                ["next_offset"] = next < summaries.Count ? new JValue(next) : JValue.CreateNull(),
            };
        }

        internal static PlayScenarioReportSummary ReadSuite(Stream stream, string id)
        {
            if (stream.Length > PlayScenarioDefinition.MaximumReportBytes)
                throw new InvalidDataException("Stored suite JSON exceeds its byte limit.");
            using (var text = new StreamReader(stream, new UTF8Encoding(false, true), false, 1024, true))
            using (var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, MaxDepth = 48 })
            {
                var fields = new JObject();
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                    throw new InvalidDataException("Expected a stored suite report object.");
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.PropertyName)
                        continue;
                    string path = reader.Path;
                    if (!reader.Read())
                        break;
                    if (path == "suite" && reader.TokenType == JsonToken.StartObject)
                        continue;
                    if (path == "suite_id" || path == "suite.name" || path == "status")
                    {
                        if (reader.TokenType != JsonToken.String)
                            throw new InvalidDataException("Invalid suite history field: " + path);
                    }
                    else if (path == "started_unix_ms" || path == "finished_unix_ms")
                    {
                        if (
                            !(path == "finished_unix_ms" && reader.TokenType == JsonToken.Null)
                            && (reader.TokenType != JsonToken.Integer || !long.TryParse(reader.Value.ToString(), out long timestamp) || timestamp < 0)
                        )
                            throw new InvalidDataException("Invalid suite history timestamp: " + path);
                    }
                    else
                    {
                        reader.Skip();
                        continue;
                    }
                    fields.Add(path, new JValue(reader.Value));
                    if (fields.Count == 5)
                    {
                        if ((string)fields["suite_id"] != id)
                            throw new InvalidDataException("Stored suite_id does not match its filename.");
                        PlayScenarioDefinition.ValidateName((string)fields["suite.name"]);
                        PlayScenarioStore.ValidateRunStatus((string)fields["status"]);
                        return new PlayScenarioReportSummary(
                            id,
                            (string)fields["suite.name"],
                            (string)fields["status"],
                            (long)fields["started_unix_ms"],
                            (long?)fields["finished_unix_ms"]
                        );
                    }
                }
                throw new InvalidDataException("Incomplete stored suite report history fields.");
            }
        }

        internal static string Serialize(JObject report)
        {
            MoveFirst((JObject)report["scenario"], "name");
            MoveFirst(report, "scenario");
            MoveFirst(report, "repeat_count");
            if (report.Property("requested_name") != null)
                MoveFirst(report, "requested_name");
            if (report.Property("requested_dataset") != null)
                MoveFirst(report, "requested_dataset");
            for (int i = HeaderFields.Length - 1; i >= 0; i--)
                MoveFirst(report, HeaderFields[i]);
            bool hasIterations = report.Property("iteration_results") != null;
            if (hasIterations)
            {
                MoveFirst(report, "iteration_results");
                MoveFirst(report, "iteration_results_version");
            }
            using (var text = new StringWriter(CultureInfo.InvariantCulture))
            using (var writer = new JsonTextWriter(text))
            {
                writer.WriteStartObject();
                foreach (JProperty property in report.Properties())
                    if (property.Name != "report_path")
                        property.WriteTo(writer);
                writer.WritePropertyName(hasIterations ? WithIterations : WithoutIterations, false);
                writer.WriteValue((string)report["report_path"]);
                writer.WriteEndObject();
                return text.ToString();
            }
        }

        private static void MoveFirst(JObject value, string key)
        {
            JProperty property = value.Property(key);
            property.Remove();
            value.AddFirst(property);
        }

        private static bool? ReadIterationMarker(Stream stream, string id)
        {
            string value = "\":\"" + PlayScenarioStore.ReportPath(id) + "\"}";
            string withIterations = ",\"" + WithIterations + value;
            string withoutIterations = ",\"" + WithoutIterations + value;
            int count = (int)Math.Min(stream.Length, withoutIterations.Length);
            byte[] bytes = new byte[count];
            stream.Seek(-count, SeekOrigin.End);
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(bytes, offset, count - offset);
                if (read == 0)
                    break;
                offset += read;
            }
            stream.Position = 0;
            string tail = Encoding.ASCII.GetString(bytes, 0, offset);
            if (tail == withIterations)
                return true;
            if (tail == withoutIterations)
                return false;
            return null;
        }

        internal static PlayScenarioReportSummary Read(Stream stream, string id)
        {
            if (stream.Length > PlayScenarioDefinition.MaximumReportBytes)
                throw new InvalidDataException("Stored JSON exceeds its byte limit.");
            bool? declaredIterations = ReadIterationMarker(stream, id);
            using (var text = new StreamReader(stream, new UTF8Encoding(false, true), false, 1024, true))
            using (var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, MaxDepth = 32 })
            {
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                    throw new InvalidDataException("Expected a stored report object.");
                var fields = new JObject();
                int summaryFields = 0;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonToken.EndObject && reader.Depth == 0)
                    {
                        // Only a complete legacy object establishes that absent launch options were omitted.
                        if (reader.Read())
                            throw new InvalidDataException("Stored JSON has trailing content.");
                        if (summaryFields == HeaderFields.Length + 1)
                            return new PlayScenarioReportSummary(id, fields);
                        break;
                    }
                    if (reader.TokenType != JsonToken.PropertyName)
                        continue;
                    string path = reader.Path;
                    if (!reader.Read())
                        throw new InvalidDataException("Incomplete stored report.");
                    if (path == "scenario" && reader.TokenType == JsonToken.StartObject)
                        continue;
                    if (path == "repeat_count" || path == "iteration_results_version")
                    {
                        if (reader.TokenType != JsonToken.Integer || !int.TryParse(reader.Value.ToString(), out int number))
                            throw new ArgumentException("Invalid report integer: " + path);
                        fields.Add(path, number);
                        continue;
                    }
                    if (path == "iteration_results")
                    {
                        fields.Add(path, ReadIterationRows(reader));
                        continue;
                    }
                    bool launchOption = path == "requested_name" || path == "requested_dataset";
                    if (!launchOption && path != "scenario.name" && Array.IndexOf(HeaderFields, path) < 0)
                    {
                        reader.Skip();
                        continue;
                    }
                    bool nullable = path == "finished_unix_ms" || launchOption;
                    JsonToken expected = path == "finished_unix_ms" || path == "started_unix_ms" ? JsonToken.Integer : JsonToken.String;
                    if (reader.TokenType != expected && !(nullable && reader.TokenType == JsonToken.Null))
                        throw new InvalidDataException("Invalid report history field: " + path);
                    if (reader.TokenType == JsonToken.Integer && !long.TryParse(reader.Value.ToString(), out _))
                        throw new ArgumentException("Invalid report integer: " + path);
                    fields.Add(path, new JValue(reader.Value));
                    if (!launchOption)
                        summaryFields++;
                    if (declaredIterations.HasValue && fields.Property("repeat_count") != null && summaryFields == HeaderFields.Length + 1)
                    {
                        bool hasRows = fields.Property("iteration_results") != null;
                        bool hasVersion = fields.Property("iteration_results_version") != null;
                        if (hasRows == declaredIterations.Value && hasVersion == declaredIterations.Value)
                            return new PlayScenarioReportSummary(id, fields);
                    }
                }
                throw new InvalidDataException("Incomplete stored report history fields.");
            }
        }

        private static JArray ReadIterationRows(JsonTextReader reader)
        {
            var rows = new JArray();
            if (reader.TokenType != JsonToken.StartArray)
                throw new ArgumentException("Iteration results must be an array.");
            while (reader.Read() && reader.TokenType == JsonToken.StartObject)
            {
                if (rows.Count >= PlayScenarioDefinition.MaximumRepeats)
                    throw new ArgumentException("Iteration results exceed the repeat limit.");
                var row = new JObject();
                while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                {
                    string key = (string)reader.Value;
                    if ((key != "iteration" && key != "status" && key != "started_unix_ms" && key != "finished_unix_ms") || !reader.Read())
                        throw new ArgumentException("Invalid iteration result fields.");
                    if (reader.TokenType != JsonToken.Integer && reader.TokenType != JsonToken.Null && reader.TokenType != JsonToken.String)
                        throw new ArgumentException("Iteration results require scalar fields.");
                    if (reader.Value is string text && text.Length > 16)
                        throw new ArgumentException("Invalid iteration result status.");
                    row.Add(key, new JValue(reader.Value));
                }
                if (reader.TokenType != JsonToken.EndObject)
                    throw new ArgumentException("Incomplete iteration result.");
                rows.Add(row);
            }
            if (reader.TokenType != JsonToken.EndArray)
                throw new ArgumentException("Incomplete iteration results.");
            return rows;
        }
    }
}
