using System;
using System.Linq;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Tools.Build;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Windows
{
    internal static class McpDiagnosticBundle
    {
        internal const int Versions = 1,
            Connection = 2,
            Capabilities = 4,
            Graph = 8,
            Operation = 16,
            All = 31;

        internal const string RefreshGraphStatus = "refresh_reference_graph_status";
        internal const string SelectActivityJob = "select_job_in_activity";
        internal const string OpenTools = "open_tools_panel";
        internal const string OpenResources = "open_resources_panel";

        private static JToken Count(JToken token)
        {
            if (token?.Type != JTokenType.Integer)
                return JValue.CreateNull();
            try
            {
                long value = token.Value<long>();
                return value >= 0 ? new JValue(value) : JValue.CreateNull();
            }
            catch (OverflowException)
            {
                return JValue.CreateNull();
            }
            catch (InvalidCastException)
            {
                return JValue.CreateNull();
            }
        }

        private static JToken UnixSeconds(JToken token)
        {
            if (token?.Type == JTokenType.Integer)
                return Count(token);
            if (token?.Type != JTokenType.Float)
                return JValue.CreateNull();
            double value = token.Value<double>();
            return !double.IsNaN(value) && !double.IsInfinity(value) && value > 0 && value <= 253402300799d ? new JValue((long)value) : JValue.CreateNull();
        }

        private static JToken Boolean(JToken token) => token?.Type == JTokenType.Boolean ? new JValue(token.Value<bool>()) : JValue.CreateNull();

        private static string Allowed(JToken token, params string[] values)
        {
            string value = token?.Type == JTokenType.String ? token.Value<string>() : null;
            return value != null && values.Contains(value, StringComparer.Ordinal) ? value : "unknown";
        }

        private static string Version(JToken token, bool unity)
        {
            string value = token?.Type == JTokenType.String ? token.Value<string>() : null;
            string pattern = unity
                ? @"\A[0-9]{1,8}\.[0-9]{1,8}\.[0-9]{1,8}[abfp][0-9]{1,8}\z"
                : @"\A[0-9]{1,8}\.[0-9]{1,8}\.[0-9]{1,8}(-(alpha|beta|rc)(\.[0-9]{1,8})?)?\z";
            return value != null && value.Length <= 64 && Regex.IsMatch(value, pattern) ? value : "unknown";
        }

        internal static JObject Build(JObject snapshot, int categories, DateTimeOffset now, bool graphReadFailed = false)
        {
            snapshot ??= new JObject();
            categories &= All;
            var result = new JObject { ["schema_version"] = 1, ["created_at"] = now.ToUniversalTime().ToString("O") };
            if ((categories & Versions) != 0)
            {
                var source = snapshot["versions"] as JObject;
                result["versions"] = new JObject { ["unity"] = Version(source?["unity"], true), ["package"] = Version(source?["package"], false) };
            }
            if ((categories & Connection) != 0)
            {
                var source = snapshot["connection"] as JObject;
                var check = source?["last_check"] as JObject;
                result["connection"] = new JObject
                {
                    ["available"] = source != null,
                    ["selected_transport"] = Allowed(source?["selected_transport"], "http", "stdio"),
                    ["selected_scope"] = Allowed(source?["selected_scope"], "local", "remote", "unspecified"),
                    ["existing_client_connected"] = Boolean(source?["existing_client_connected"]),
                    ["observation"] = "existing_client_only",
                    ["last_check"] =
                        check == null
                            ? null
                            : new JObject
                            {
                                ["status"] = Allowed(check["status"], HealthStatus.Healthy, HealthStatus.PingFailed, HealthStatus.Unhealthy),
                                ["age_seconds"] = Count(check["age_seconds"]),
                                ["current_session"] = Boolean(check["current_session"]),
                            },
                };
            }
            if ((categories & Capabilities) != 0)
            {
                var source = snapshot["capabilities"] as JObject;
                result["capabilities"] = new JObject
                {
                    ["tools"] = Catalog(source?["tools"] as JObject, true, source?["tool_application"] as JObject),
                    ["resources"] = Catalog(source?["resources"] as JObject, false),
                };
            }
            if ((categories & Graph) != 0)
            {
                bool stdio = Allowed(snapshot["graph_transport"], "stdio") == "stdio";
                result["graph"] =
                    graphReadFailed && !stdio
                        ? Missing("graph_status_unavailable", RefreshGraphStatus)
                        : GraphSummary(snapshot["graph"] as JObject)
                            ?? (
                                stdio
                                    ? Missing("graph_panel_requires_http", "inspect_graph_from_mcp_client")
                                    : Missing("no_status_for_current_connection", RefreshGraphStatus)
                            );
                if (result["graph"].Value<long?>("observed_at_unix_seconds") is long observed)
                    result["graph"]["age_seconds"] = Math.Max(0L, now.ToUnixTimeSeconds() - observed);
            }
            if ((categories & Operation) != 0)
            {
                var operation = OperationSummary(snapshot["operation"] as JObject);
                bool selected = operation != null || Boolean(snapshot["operation_selected"]).Value<bool?>() == true;
                operation ??= Missing(selected ? "selected_operation_no_longer_listed" : "no_operation_selected", SelectActivityJob);
                operation["selected"] = selected;
                result["operation"] = operation;
            }
            return result;
        }

        private static JObject Missing(string reason, string nextAction) =>
            new()
            {
                ["available"] = false,
                ["reason"] = reason,
                ["next_action"] = nextAction,
            };

        private static JObject Catalog(JObject source, bool tools, JObject application = null)
        {
            var result = new JObject
            {
                ["available"] = source != null,
                ["known"] = Count(source?["known"]),
                ["enabled"] = Count(source?["enabled"]),
                ["selection"] = "saved_local",
            };
            if (source == null)
            {
                result["reason"] = "catalog_not_loaded";
                result["next_action"] = tools ? OpenTools : OpenResources;
            }
            if (!tools)
            {
                result["server_confirmation"] = "unavailable";
                result["server_confirmation_reason"] = "editor_access_enforced_locally";
                return result;
            }
            application ??= source?["application"] as JObject;
            result["application"] = new JObject
            {
                ["available"] = application != null,
                ["stage"] = Allowed(
                    application?["stage"],
                    "saved",
                    "applied",
                    "pending",
                    "sending",
                    "awaiting_ack",
                    "rejected",
                    "disconnected",
                    "preparation_failed",
                    "send_failed",
                    "unconfirmed"
                ),
                ["desired_revision"] = Count(application?["desired_revision"]),
                ["confirmed_revision"] = Count(application?["confirmed_revision"]),
                ["server_catalog_revision"] = Count(application?["server_catalog_revision"]),
            };
            if (source != null && application == null)
                result["application"]["reason"] = "no_tool_catalog_receipt";
            return result;
        }

        internal static JObject GraphSummary(JObject graph)
        {
            if (graph == null)
                return null;
            var result = new JObject
            {
                ["available"] = true,
                ["observation"] = "last_graph_status_for_connection",
                ["observed_at_unix_seconds"] = UnixSeconds(graph["observed_at_unix_seconds"]),
                ["revision"] = Count(graph["revision"]),
                ["ready"] = Count(graph["ready"]),
                ["pending"] = Count(graph["pending"]),
                ["errors"] = Count(graph["errors"]),
                ["initialized"] = Boolean(graph["initialized"]),
                ["watching"] = Boolean(graph["watching"]),
                ["native_current"] = Boolean(graph["native_current"]),
                ["coverage"] = Allowed(graph["coverage"], "partial_static", "partial_runtime", "partial_static_and_runtime"),
                ["provider_count"] = Count(graph["provider_count"]),
                ["providers_failed"] = Count(graph["providers_failed"]),
                ["oldest_verification_unix_seconds"] = Count(graph["oldest_verification_unix_seconds"]),
            };
            if (graph["providers"] is JObject providers)
            {
                int count = 0,
                    failed = 0;
                long? oldest = null;
                foreach (var property in providers.Properties())
                {
                    count++;
                    if (property.Value is not JObject provider)
                        continue;
                    if (Allowed(provider["state"], "failed") == "failed")
                        failed++;
                    var verified = UnixSeconds(provider["last_verified_at"]);
                    if (verified.Type == JTokenType.Integer)
                    {
                        long value = verified.Value<long>();
                        if (value > 0 && (!oldest.HasValue || value < oldest))
                            oldest = value;
                    }
                }
                result["provider_count"] = count;
                result["providers_failed"] = failed;
                result["oldest_verification_unix_seconds"] = oldest;
            }
            return result;
        }

        private static JToken OperationId(string owner, string value)
        {
            if (value == null || value.Length > 40)
                return JValue.CreateNull();
            // BuildJobStore creates short IDs locally. Mutation requests carry full IDs.
            string pattern = owner switch
            {
                "build" => @"\Abuild-(?:[0-9a-f]{10}|[0-9a-f]{32})\z",
                "batch" => @"\Abatch-(?:[0-9a-f]{10}|[0-9a-f]{32})\z",
                "package" => @"\A(?:package-)?[0-9a-f]{32}\z",
                "test" or "scenario" or "generation" => @"\A[0-9a-f]{32}\z",
                _ => null,
            };
            return pattern != null && Regex.IsMatch(value, pattern) ? new JValue(value) : JValue.CreateNull();
        }

        private static string[] ActivityStates<T>() => Enum.GetNames(typeof(T)).Select(name => name.ToLowerInvariant()).ToArray();

        private static readonly string[] BuildStates = ActivityStates<BuildJobState>();
        private static readonly string[] BatchStates = BuildStates.Append("cancelling").ToArray();
        private static readonly string[] PackageStates = ActivityStates<PackageJobStatus>();
        private static readonly string[] TestStates = ActivityStates<TestJobStatus>();
        private static readonly string[] GenerationStates = ActivityStates<AssetGenJobState>();

        private static string OperationState(string owner, JToken state) =>
            owner switch
            {
                "build" => Allowed(state, BuildStates),
                "batch" => Allowed(state, BatchStates),
                "package" => Allowed(state, PackageStates),
                "test" => Allowed(state, TestStates),
                "generation" => Allowed(state, GenerationStates),
                "scenario" => Allowed(state, "running", "succeeded", "failed", "cancelled", "interrupted", "timed_out"),
                _ => "unknown",
            };

        private static JObject OperationSummary(JObject row)
        {
            if (row == null)
                return null;
            string rawId = row["job_id"]?.Type == JTokenType.String ? row.Value<string>("job_id") : null;
            string owner = Allowed(row["owner"], "test", "build", "batch", "scenario", "package", "generation");
            return new JObject
            {
                ["available"] = true,
                ["observation"] = "selected_activity_row",
                ["owner"] = owner,
                ["job_id"] = OperationId(owner, rawId),
                ["state"] = OperationState(owner, row["state"]),
                ["active"] = Boolean(row["active"]),
                ["can_cancel"] = Boolean(row["can_cancel"]),
                ["evidence_available"] = Boolean(row["evidence_available"]),
            };
        }

        internal static JObject OperationSummary(OperationActivityRow row) =>
            row == null
                ? null
                : OperationSummary(
                    new JObject
                    {
                        ["owner"] = row.Owner,
                        ["job_id"] = row.Id,
                        ["state"] = row.State,
                        ["active"] = row.Active,
                        ["can_cancel"] = row.CanCancel,
                        ["evidence_available"] = row.EvidenceId != null,
                    }
                );
    }
}
