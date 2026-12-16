using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Clients.Configurators
{
    /// <summary>
    /// Configurator for OpenCode (opencode.ai) - a Go-based terminal AI coding assistant.
    /// OpenCode uses ~/.config/opencode/opencode.json with a custom "mcp" format.
    /// </summary>
    public class OpenCodeConfigurator : McpClientConfiguratorBase
    {
        private const string ServerName = "unityMCP";
        private const string SchemaUrl = "https://opencode.ai/config.json";
        private const string RemoteType = "remote";
        private const string LocalType = "local";
        internal const string ManualSourceOnlyStatus = "Package source matches; executable launchability has not been verified.";

        public OpenCodeConfigurator()
            : this(
                new McpClient
                {
                    name = "OpenCode",
                    windowsConfigPath = BuildConfigPath(),
                    macConfigPath = BuildConfigPath(),
                    linuxConfigPath = BuildConfigPath(),
                    ServerContainerKey = "mcp",
                }
            ) { }

        protected OpenCodeConfigurator(McpClient descriptor)
            : base(descriptor) { }

        private static string BuildConfigPath()
        {
            string xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            string configBase = !string.IsNullOrEmpty(xdgConfigHome)
                ? xdgConfigHome
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(configBase, "opencode", "opencode.json");
        }

        public override string GetConfigPath() => CurrentOsPath();

        /// <summary>
        /// Attempts to load and parse the config file.
        /// Returns null only if the file doesn't exist.
        /// Returns parsed JObject if valid JSON found.
        /// Logs warning if file exists but contains malformed JSON.
        /// </summary>
        private JObject TryLoadConfig(string path)
        {
            if (!File.Exists(path))
                return null;

            string content;
            try
            {
                content = McpConfigurationHelper.DecodeJsonConfiguration(File.ReadAllBytes(path), out _);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Could not read the existing OpenCode configuration. It was not changed.", ex);
            }

            try
            {
                return new JsonConfigSource(content).Root;
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("The existing OpenCode configuration is not a JSON object. Fix it manually; it was not changed.", ex);
            }
        }

        public override McpStatus CheckStatus(bool attemptAutoRewrite = true) => CheckStatus(attemptAutoRewrite, false).Value;

        internal override string StdioMigrationReceiptKey => GeneratedClientConfigOwnership.Key("OpenCode", GetConfigPath());

        internal override McpStatus? RefreshForStdioMigration() => CheckStatus(true, true);

        private McpStatus? CheckStatus(bool attemptAutoRewrite, bool migrationOnly)
        {
            client.configuredTransport = ConfiguredTransport.Unknown;
            try
            {
                string path = GetConfigPath();
                var config = TryLoadConfig(path);

                if (config == null)
                {
                    if (migrationOnly)
                        return null;
                    client.SetStatus(McpStatus.NotConfigured);
                    return client.status;
                }

                var unityMcp = config["mcp"]?[ServerName] as JObject;

                if (unityMcp == null)
                {
                    if (migrationOnly)
                        return null;
                    client.SetStatus(McpStatus.NotConfigured);
                    return client.status;
                }

                var expected = migrationOnly ? ConfiguredTransport.Stdio : HttpEndpointUtility.GetCurrentServerTransport();
                var automatic = attemptAutoRewrite
                    ? GeneratedClientConfigOwnership.AutomaticRefresh.Capture("OpenCode", path, GeneratedStdioEntry(unityMcp), migrationOnly)
                    : null;
                if (migrationOnly && attemptAutoRewrite && automatic == null)
                    return null;
                if (
                    expected == ConfiguredTransport.Stdio
                    && GeneratedStdioEntry(unityMcp) != null
                    && JsonFileMcpConfigurator.GeneratedExecutableIssue((string)unityMcp["command"][0]) is string executableIssue
                )
                {
                    client.SetStatus(McpStatus.IncorrectPath, executableIssue);
                    return client.status;
                }

                if (expected == ConfiguredTransport.Stdio && GeneratedStdioEntry(unityMcp) == null)
                {
                    var status = ValidateManualStdio(unityMcp, GetExpectedPackageSourceForValidation(), out string detail);
                    client.SetStatus(status, detail);
                    if (status == McpStatus.Configured)
                        client.configuredTransport = ConfiguredTransport.Stdio;
                    return client.status;
                }
                if (EntryMatchesTransport(unityMcp, expected, out bool profileMismatch))
                {
                    client.SetStatus(McpStatus.Configured);
                    client.configuredTransport = expected;
                }
                else if (automatic != null)
                {
                    WriteGeneratedConfiguration(path, automatic);
                }
                else if (profileMismatch)
                {
                    client.SetStatus(McpStatus.VersionMismatch, StartupToolProfile.MismatchReasonFor("OpenCode", path));
                }
                else
                {
                    client.SetStatus(McpStatus.IncorrectPath);
                }
            }
            catch (Exception ex)
            {
                client.SetStatus(McpStatus.Error, ex.Message);
            }

            return client.status;
        }

        public override void Configure() => WriteGeneratedConfiguration(GetConfigPath(), null);

        internal static McpStatus ValidateManualStdio(JObject entry, string expectedSource, out string detail)
        {
            detail = null;
            if (
                entry?["enabled"]?.Value<bool>() == false
                || !string.Equals((string)entry?["type"], LocalType, StringComparison.OrdinalIgnoreCase)
                || entry?["args"] != null
                || entry?["env"] != null
                || entry?["command"] is not JArray command
                || command.Count == 0
                || command.Any(token => token.Type != JTokenType.String)
                || !McpConfigurationHelper.PathsEqual(McpConfigurationHelper.ExtractUvxUrl(command.ToObject<string[]>()), expectedSource)
            )
                return McpStatus.IncorrectPath;
            string executable = (string)command[0];
            if (Path.IsPathRooted(executable) && !File.Exists(executable))
            {
                detail = "The configured executable path does not exist.";
                return McpStatus.IncorrectPath;
            }
            detail = ManualSourceOnlyStatus;
            return McpStatus.Configured;
        }

        private void WriteGeneratedConfiguration(string path, GeneratedClientConfigOwnership.AutomaticRefresh automatic)
        {
            try
            {
                JObject writtenEntry = null;
                ClientConfigurationChangeService.Shared.MutateFile(
                    path,
                    document =>
                    {
                        JsonConfigSource source;
                        try
                        {
                            source = new JsonConfigSource(document);
                        }
                        catch (JsonException ex)
                        {
                            throw new InvalidOperationException(
                                "The existing OpenCode configuration is not a JSON object. Fix it manually; it was not changed.",
                                ex
                            );
                        }
                        automatic?.ValidateEntry(path, GeneratedStdioEntry(source.Root["mcp"]?[ServerName] as JObject));
                        var inputs = automatic?.MigrationOnly == true ? ClientConfigurationChangeService.CaptureStdioInputs() : null;
                        string updated = source.Edit(config => ApplyConfiguration(config, inputs, document == null, client.SchemaUrl));
                        writtenEntry = (JObject)new JsonConfigSource(updated).Root["mcp"][ServerName];
                        return updated;
                    },
                    createIfMissing: true,
                    json: true,
                    beforeCommit: automatic == null ? null : () => automatic.ValidateProposal((string)writtenEntry["url"])
                );
                GeneratedClientConfigOwnership.Record("OpenCode", path, GeneratedStdioEntry(writtenEntry));
                CheckStatus(false, automatic?.MigrationOnly == true);
            }
            catch (Exception ex)
            {
                client.SetStatus(McpStatus.Error, ex.Message);
                throw;
            }
        }

        internal static void ApplyConfiguration(JObject config, ClientConfigurationInputs inputs, bool addSchema, string schemaUrl = null)
        {
            if (config["mcp"] != null && config["mcp"] is not JObject)
                throw new InvalidOperationException("OpenCode 'mcp' must be an object. The existing configuration was not changed.");
            var servers = config["mcp"] as JObject;
            if (servers?[ServerName] != null && servers[ServerName] is not JObject)
                throw new InvalidOperationException("OpenCode 'mcp.unityMCP' must be an object. The existing configuration was not changed.");
            var existing = servers?[ServerName] as JObject;
            if (existing?["headers"] != null && existing["headers"] is not JObject)
                throw new InvalidOperationException("OpenCode 'headers' must be an object. The existing configuration was not changed.");
            if (existing?["headersHelper"] != null || existing?["http_headers_helper"] != null)
                throw new InvalidOperationException("Custom OpenCode authentication must be migrated manually. The existing configuration was not changed.");

            var generated = BuildServerEntry(inputs);
            var entry = existing?.DeepClone() as JObject ?? new JObject();
            entry.Remove("args");
            entry.Remove("env");
            bool remote = (string)generated["type"] == RemoteType;
            bool sameEndpoint =
                remote
                && string.Equals((string)existing?["type"], RemoteType, StringComparison.OrdinalIgnoreCase)
                && string.Equals((string)existing?["url"], (string)generated["url"], StringComparison.Ordinal);
            if (remote)
            {
                entry.Remove("command");
                entry.Remove("environment");
                // Unknown headers may contain credentials. Only retain them for the exact same recipient.
                var headers = sameEndpoint ? entry["headers"] as JObject ?? new JObject() : new JObject();
                foreach (
                    var property in headers
                        .Properties()
                        .Where(property =>
                            string.Equals(property.Name, AuthConstants.ApiKeyHeader, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(property.Name, AuthConstants.LocalTokenHeader, StringComparison.OrdinalIgnoreCase)
                        )
                        .ToArray()
                )
                    property.Remove();
                foreach (var header in ((JObject)generated["headers"]).Properties())
                    headers[header.Name] = header.Value.DeepClone();
                generated["headers"] = headers;
                if (!sameEndpoint)
                    entry.Remove("oauth");
            }
            else
            {
                entry.Remove("url");
                entry.Remove("headers");
                entry.Remove("oauth");
            }
            foreach (var property in generated.Properties())
                entry[property.Name] = property.Value.DeepClone();
            if (servers == null)
                config["mcp"] = servers = new JObject();
            servers[ServerName] = entry;
            if (addSchema)
                config["$schema"] = schemaUrl ?? SchemaUrl;
        }

        internal static string GeneratedStdioEntry(JObject entry)
        {
            if (
                entry?["type"]?.Value<string>() != LocalType
                || entry["enabled"]?.Type != JTokenType.Boolean
                || !(bool)entry["enabled"]
                || entry.Properties().Any(property => property.Name != "type" && property.Name != "command" && property.Name != "enabled")
                || entry["command"] is not JArray command
                || command.Count == 0
                || command.Any(token => token.Type != JTokenType.String)
            )
                return null;
            var launch = new JObject { ["command"] = command[0].DeepClone(), ["args"] = new JArray(command.Skip(1)) };
            return JsonFileMcpConfigurator.IsGeneratedStdioEntry(launch) ? entry.ToString(Formatting.None) : null;
        }

        public override string GetManualSnippet()
        {
            var snippet = new JObject { ["mcp"] = new JObject { [ServerName] = BuildServerEntry() } };
            if (!string.IsNullOrEmpty(client.SchemaUrl))
                snippet["$schema"] = client.SchemaUrl;
            return JsonConvert.SerializeObject(snippet, Formatting.Indented);
        }

        public override IList<string> GetInstallationSteps() =>
            new List<string>
            {
                "Install OpenCode (https://opencode.ai)",
                "Click Configure to add Unity MCP to ~/.config/opencode/opencode.json",
                "Restart OpenCode",
                "The Unity MCP server should be detected automatically",
            };

        private static JObject BuildServerEntry(ClientConfigurationInputs inputs = null)
        {
            if (inputs != null ? !inputs.UseHttp : HttpEndpointUtility.GetCurrentServerTransport() == ConfiguredTransport.Stdio)
            {
                var parts = inputs == null ? AssetPathUtility.GetUvxCommandParts() : (inputs.Command, (string)null, (string)null);
                string uvxPath = parts.Item1;
                if (string.IsNullOrWhiteSpace(uvxPath))
                {
                    throw new InvalidOperationException("uvx not found. Install uv/uvx or set the override in Advanced Settings.");
                }

                var command = ConfigJsonBuilder.LocalCommand(uvxPath, inputs?.Args ?? ConfigJsonBuilder.BuildUvxArgs(uvxPath, null, parts.Item3).ToArray());

                return new JObject
                {
                    ["type"] = LocalType,
                    ["command"] = command,
                    ["enabled"] = true,
                };
            }

            inputs ??= McpConfigurationHelper.CaptureStaticHttpInputs();
            return new JObject
            {
                ["type"] = RemoteType,
                ["url"] = inputs.Endpoint,
                ["headers"] = JObject.FromObject(inputs.Headers),
                ["enabled"] = true,
            };
        }

        private bool EntryMatchesTransport(JObject entry, ConfiguredTransport expected, out bool profileMismatch)
        {
            profileMismatch = false;
            if (entry["enabled"]?.Value<bool>() == false)
            {
                return false;
            }
            string entryType = entry["type"]?.ToString();

            if (expected == ConfiguredTransport.Stdio)
            {
                if (!string.Equals(entryType, LocalType, StringComparison.OrdinalIgnoreCase) || !(entry["command"] is JArray command) || command.Count == 0)
                {
                    return false;
                }
                string[] arguments = command.ToObject<string[]>();
                string source = McpConfigurationHelper.ExtractUvxUrl(arguments);
                if (!McpConfigurationHelper.PathsEqual(source, GetExpectedPackageSourceForValidation()))
                    return false;
                profileMismatch = !StartupToolProfile.MatchesSelection(arguments);
                return !profileMismatch;
            }

            var expectedHeaders = HttpEndpointUtility.GetAuthHeaders();
            return string.Equals(entryType, RemoteType, StringComparison.OrdinalIgnoreCase)
                && UrlsEqual(entry["url"]?.ToString(), HttpEndpointUtility.GetMcpRpcUrl())
                && (HttpEndpointUtility.IsRemoteScope() || expectedHeaders.ContainsKey(Constants.AuthConstants.LocalTokenHeader))
                && ConfigJsonBuilder.TryValidateAuthHeaders(entry["headers"], expectedHeaders, out _);
        }
    }
}
