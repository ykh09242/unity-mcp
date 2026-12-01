using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    internal sealed class PlayScenarioReportSummary
    {
        private static readonly string[] HeaderFields = { "job_id", "status", "started_unix_ms", "finished_unix_ms", "requested_name" };

        internal string JobId { get; }
        internal string Status { get; }
        internal long SortTime { get; }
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
            SortTime = (long?)fields["finished_unix_ms"] ?? (long)fields["started_unix_ms"];
            ScenarioName = (string)fields["scenario.name"];
            PlayScenarioDefinition.ValidateName(ScenarioName);
            RequestedName = (string)fields["requested_name"];
            if (RequestedName != null)
                PlayScenarioDefinition.ValidateName(RequestedName);
        }

        // Place the existing scalar fields at the front of the report's single atomic publication.
        // Explicit null disambiguates an unrequested name without searching the rest of the JSON.
        internal static void PutHeaderFirst(JObject report)
        {
            report["requested_name"] = report["requested_name"] ?? JValue.CreateNull();
            MoveFirst((JObject)report["scenario"], "name");
            MoveFirst(report, "scenario");
            for (int i = HeaderFields.Length - 1; i >= 0; i--)
                MoveFirst(report, HeaderFields[i]);
        }

        private static void MoveFirst(JObject value, string key)
        {
            JProperty property = value.Property(key);
            property.Remove();
            value.AddFirst(property);
        }

        internal static PlayScenarioReportSummary Read(Stream stream, string id)
        {
            if (stream.Length > PlayScenarioDefinition.MaximumReportBytes)
                throw new InvalidDataException("Stored JSON exceeds its byte limit.");
            using (var text = new StreamReader(stream, new UTF8Encoding(false, true), false, 1024, true))
            using (var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, MaxDepth = 32 })
            {
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                    throw new InvalidDataException("Expected a stored report object.");
                var fields = new JObject();
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.PropertyName)
                        continue;
                    string path = reader.Path;
                    if (!reader.Read())
                        throw new InvalidDataException("Incomplete stored report.");
                    if (path == "scenario" && reader.TokenType == JsonToken.StartObject)
                        continue;
                    if (path != "scenario.name" && Array.IndexOf(HeaderFields, path) < 0)
                    {
                        reader.Skip();
                        continue;
                    }
                    bool nullable = path == "finished_unix_ms" || path == "requested_name";
                    JsonToken expected = path == "finished_unix_ms" || path == "started_unix_ms" ? JsonToken.Integer : JsonToken.String;
                    if (reader.TokenType != expected && !(nullable && reader.TokenType == JsonToken.Null))
                        throw new InvalidDataException("Invalid report history field: " + path);
                    fields.Add(path, new JValue(reader.Value));
                    if (Complete(fields))
                        return new PlayScenarioReportSummary(id, fields);
                }
                // Legacy reports can omit requested_name entirely, including names containing "--".
                if (fields.Count == HeaderFields.Length && fields.Property("requested_name") == null)
                    return new PlayScenarioReportSummary(id, fields);
                throw new InvalidDataException("Incomplete stored report history fields.");
            }
        }

        private static bool Complete(JObject fields)
        {
            if (fields.Count == HeaderFields.Length + 1)
                return true;
            // A differing requested name always yields a materialized "name--dataset".
            // For an unsuffixed legacy name, the exact scenario name covers both filter cases.
            return fields.Count == HeaderFields.Length && fields.Property("requested_name") == null && !((string)fields["scenario.name"]).Contains("--");
        }
    }
}
