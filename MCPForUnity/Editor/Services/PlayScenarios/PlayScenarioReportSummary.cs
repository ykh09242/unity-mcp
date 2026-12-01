using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    internal sealed class PlayScenarioReportSummary
    {
        private static readonly string[] HeaderFields = { "job_id", "status", "started_unix_ms", "finished_unix_ms", "requested_name", "requested_dataset" };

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
            PlayScenarioStore.ValidateRequestedScenario(ScenarioName, RequestedName, (string)fields["requested_dataset"]);
        }

        // Place the existing scalar fields at the front of the report's single atomic publication.
        // Explicit nulls distinguish omitted launch options without searching the rest of the JSON.
        internal static void PutHeaderFirst(JObject report)
        {
            report["requested_name"] = report["requested_name"] ?? JValue.CreateNull();
            report["requested_dataset"] = report["requested_dataset"] ?? JValue.CreateNull();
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
                    if (reader.TokenType == JsonToken.EndObject && reader.Depth == 0)
                    {
                        // Only a complete legacy object establishes that absent launch options were omitted.
                        if (reader.Read())
                            throw new InvalidDataException("Stored JSON has trailing content.");
                        fields["requested_name"] = fields["requested_name"] ?? JValue.CreateNull();
                        fields["requested_dataset"] = fields["requested_dataset"] ?? JValue.CreateNull();
                        if (fields.Count == HeaderFields.Length + 1)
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
                    if (path != "scenario.name" && Array.IndexOf(HeaderFields, path) < 0)
                    {
                        reader.Skip();
                        continue;
                    }
                    bool nullable = path == "finished_unix_ms" || path == "requested_name" || path == "requested_dataset";
                    JsonToken expected = path == "finished_unix_ms" || path == "started_unix_ms" ? JsonToken.Integer : JsonToken.String;
                    if (reader.TokenType != expected && !(nullable && reader.TokenType == JsonToken.Null))
                        throw new InvalidDataException("Invalid report history field: " + path);
                    if (reader.TokenType == JsonToken.Integer && !long.TryParse(reader.Value.ToString(), out _))
                        throw new ArgumentException("Invalid report integer: " + path);
                    fields.Add(path, new JValue(reader.Value));
                    if (fields.Count == HeaderFields.Length + 1)
                        return new PlayScenarioReportSummary(id, fields);
                }
                throw new InvalidDataException("Incomplete stored report history fields.");
            }
        }
    }
}
