using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Clients
{
    /// <summary>JSON-file based configurator (Cursor, Windsurf, VS Code, etc.).</summary>
    public abstract class JsonFileMcpConfigurator : McpClientConfiguratorBase
    {
        internal const string LocalServerRequiredReason = "Start the local server before validating its current authentication token.";

        internal bool RequiresLocalServer => client.status == McpStatus.IncorrectPath && client.configStatus == LocalServerRequiredReason;

        internal static string AuthenticationPrerequisite(bool remote, IDictionary<string, string> expectedHeaders) =>
            !remote
            && (expectedHeaders == null || !expectedHeaders.TryGetValue(AuthConstants.LocalTokenHeader, out string token) || string.IsNullOrWhiteSpace(token))
                ? LocalServerRequiredReason
                : null;

        public JsonFileMcpConfigurator(McpClient client)
            : base(client) { }

        public override string GetConfigPath() => CurrentOsPath();

        public override bool IsInstalled => ParentDirectoryExists(GetConfigPath());

        public override McpStatus CheckStatus(bool attemptAutoRewrite = true) => CheckStatus(attemptAutoRewrite, false).Value;

        internal override string StdioMigrationReceiptKey => GeneratedClientConfigOwnership.Key("Json", GetConfigPath());

        internal override McpStatus? RefreshForStdioMigration() => CheckStatus(true, true);

        private McpStatus? CheckStatus(bool attemptAutoRewrite, bool migrationOnly)
        {
            try
            {
                string path = GetConfigPath();
                if (!File.Exists(path))
                {
                    if (migrationOnly)
                        return null;
                    client.SetStatus(McpStatus.NotConfigured);
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return client.status;
                }

                string configJson = McpConfigurationHelper.DecodeJsonConfiguration(File.ReadAllBytes(path), out _);
                string[] args = null;
                string configuredUrl = null;
                bool configExists = false;
                bool writableEntry = true;
                JObject serverConfig = null;

                {
                    var rootConfig =
                        JsonConvert.DeserializeObject<JToken>(configJson, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }) as JObject;
                    JToken unityToken = null;
                    if (rootConfig != null)
                    {
                        string containerKey = string.IsNullOrEmpty(client.ServerContainerKey) ? "mcpServers" : client.ServerContainerKey;
                        unityToken = client.IsVsCodeLayout
                            ? rootConfig["servers"]?["unityMCP"] ?? rootConfig["mcp"]?["servers"]?["unityMCP"]
                            : rootConfig[containerKey]?["unityMCP"];
                        writableEntry = !client.IsVsCodeLayout || rootConfig["servers"]?["unityMCP"] != null;
                    }

                    if (unityToken is JObject unityObj)
                    {
                        configExists = true;
                        serverConfig = unityObj;

                        var argsToken = unityObj["args"];
                        if (argsToken is JArray)
                        {
                            args = argsToken.ToObject<string[]>();
                        }

                        // Match the transport field the client actually consumes. For Qwen
                        // "url" means SSE and cannot validate a streamable HTTP endpoint.
                        var urlToken = unityObj[string.IsNullOrEmpty(client.HttpUrlProperty) ? "url" : client.HttpUrlProperty];
                        if (urlToken != null && urlToken.Type != JTokenType.Null)
                        {
                            configuredUrl = urlToken.ToString();
                        }
                    }
                }

                if (!configExists)
                {
                    if (migrationOnly)
                        return null;
                    client.SetStatus(McpStatus.MissingConfig);
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return client.status;
                }

                // A proxy is a stdio process owned by the client, but its server is the
                // Editor's current local HTTP endpoint. Neither direction is an automatic migration.
                if (client.name == StdioHttpProxy.Desktop)
                {
                    bool isProxy = StdioHttpProxy.IsProxy(serverConfig);
                    if (isProxy || StdioHttpProxy.Enabled(client.name))
                    {
                        if (migrationOnly)
                            return null;
                        client.configuredTransport = isProxy ? ConfiguredTransport.Http : ConfiguredTransport.Stdio;
                        return CheckDesktopProxy(serverConfig);
                    }
                }

                // Determine and set the configured transport type
                bool hasCommand = serverConfig["command"]?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)serverConfig["command"]);
                bool generatedStdio = IsGeneratedStdioEntry(serverConfig);
                var automatic =
                    attemptAutoRewrite && writableEntry && generatedStdio
                        ? GeneratedClientConfigOwnership.AutomaticRefresh.Capture(
                            "Json",
                            path,
                            serverConfig.ToString(Formatting.None),
                            migrationOnly,
                            client.SupportsHttpTransport
                        )
                        : null;
                if (migrationOnly && attemptAutoRewrite && automatic == null)
                    return null;
                if (hasCommand || (args != null && args.Length > 0))
                {
                    client.configuredTransport = Models.ConfiguredTransport.Stdio;
                }
                else if (!string.IsNullOrEmpty(configuredUrl))
                {
                    // Distinguish HTTP Local from HTTP Remote by matching against both URLs
                    string remoteRpcUrl = HttpEndpointUtility.GetStoredRemoteMcpRpcUrl();
                    if (!string.IsNullOrEmpty(remoteRpcUrl) && UrlsEqual(configuredUrl, remoteRpcUrl))
                    {
                        client.configuredTransport = Models.ConfiguredTransport.HttpRemote;
                    }
                    else
                    {
                        client.configuredTransport = Models.ConfiguredTransport.Http;
                    }
                }
                else
                {
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                }

                bool matches = false;
                bool hasVersionMismatch = false;
                string mismatchReason = null;
                bool expectsHttp = !migrationOnly && client.SupportsHttpTransport && EditorConfigurationCache.Instance.UseHttpTransport;

                if (generatedStdio && !expectsHttp && GeneratedExecutableIssue((string)serverConfig["command"]) is string executableIssue)
                {
                    client.SetStatus(McpStatus.IncorrectPath, executableIssue);
                    return client.status;
                }

                if (hasCommand && !generatedStdio && !RecognizesStdioStatus(serverConfig))
                {
                    // An arbitrary executable, wrapper, uv tool run or Python script is a
                    // valid manual stdio entry. Source/version inference cannot validate it.
                    matches =
                        !expectsHttp
                        && string.IsNullOrEmpty(configuredUrl)
                        && (
                            serverConfig["args"] == null
                            || serverConfig["args"] is JArray manualArgs && manualArgs.All(argument => argument.Type == JTokenType.String)
                        );
                }
                else if (args != null && args.Length > 0)
                {
                    // Use beta-aware expected package source for comparison
                    string expectedUvxUrl = GetExpectedPackageSourceForValidation();
                    string configuredUvxUrl = McpConfigurationHelper.ExtractUvxUrl(args);

                    if (!string.IsNullOrEmpty(configuredUvxUrl) && !string.IsNullOrEmpty(expectedUvxUrl))
                    {
                        if (
                            string.Equals(configuredUvxUrl, expectedUvxUrl, StringComparison.Ordinal)
                            || McpConfigurationHelper.PathsEqual(configuredUvxUrl, expectedUvxUrl)
                        )
                        {
                            matches = !expectsHttp && string.IsNullOrEmpty(configuredUrl);
                            if (matches && !StartupToolProfile.MatchesSelection(args))
                            {
                                matches = false;
                                hasVersionMismatch = true;
                                mismatchReason = StartupToolProfile.MismatchReasonFor("Json", path);
                            }
                        }
                        else
                        {
                            hasVersionMismatch = true;
                            mismatchReason = "Configured server source doesn't match the selected source. Re-configure to update.";
                        }
                    }
                }
                else if (!string.IsNullOrEmpty(configuredUrl))
                {
                    // Match against the active scope's URL
                    string expectedUrl = HttpEndpointUtility.GetMcpRpcUrl();
                    matches = expectsHttp && UrlsEqual(configuredUrl, expectedUrl) && serverConfig["command"] == null && serverConfig["args"] == null;
                }

                if (matches)
                {
                    string reason = null;
                    if (serverConfig["disabled"]?.Value<bool>() == true || serverConfig["enabled"]?.Value<bool>() == false)
                    {
                        reason = "The client entry is disabled. Enable it in the client configuration.";
                    }
                    else if (expectsHttp)
                    {
                        var expectedHeaders = HttpEndpointUtility.GetAuthHeaders();
                        if (serverConfig["headersHelper"] != null || serverConfig["http_headers_helper"] != null)
                        {
                            reason = "Custom HTTP authentication requires manual validation. The helper was not executed.";
                        }
                        else if (AuthenticationPrerequisite(HttpEndpointUtility.IsRemoteScope(), expectedHeaders) is string prerequisite)
                        {
                            reason = prerequisite;
                        }
                        else
                        {
                            ConfigJsonBuilder.TryValidateAuthHeaders(serverConfig["headers"], expectedHeaders, out reason);
                        }
                    }
                    if (reason != null)
                    {
                        client.SetStatus(McpStatus.IncorrectPath, reason);
                        return client.status;
                    }
                    client.SetStatus(McpStatus.Configured);
                    return client.status;
                }

                if (hasVersionMismatch)
                {
                    if (automatic != null)
                    {
                        var result = WriteGeneratedConfiguration(path, automatic);
                        if (result == "Configured successfully")
                        {
                            return CheckStatus(false, migrationOnly) ?? McpStatus.NotConfigured;
                        }
                        else
                        {
                            client.SetStatus(McpStatus.VersionMismatch, mismatchReason);
                        }
                    }
                    else
                    {
                        client.SetStatus(McpStatus.VersionMismatch, mismatchReason);
                    }
                }
                else if (automatic != null)
                {
                    var result = WriteGeneratedConfiguration(path, automatic);
                    if (result == "Configured successfully")
                    {
                        return CheckStatus(false, migrationOnly) ?? McpStatus.NotConfigured;
                    }
                    else
                    {
                        client.SetStatus(McpStatus.IncorrectPath);
                    }
                }
                else
                {
                    client.SetStatus(McpStatus.IncorrectPath);
                }
            }
            catch (Exception ex)
            {
                client.SetStatus(McpStatus.Error, ex.Message);
                client.configuredTransport = Models.ConfiguredTransport.Unknown;
            }

            return client.status;
        }

        private McpStatus CheckDesktopProxy(JObject entry)
        {
            JObject expected;
            try
            {
                expected = StdioHttpProxy.Capture(client.name);
            }
            catch (InvalidOperationException ex)
            {
                client.SetStatus(McpStatus.IncorrectPath, ex.Message);
                return client.status;
            }
            if (
                expected == null
                || expected.Properties().Any(property => !JToken.DeepEquals(property.Value, entry[property.Name]))
                || entry["env"] != null
                || entry["url"] != null
                || entry["serverUrl"] != null
                || entry["httpUrl"] != null
                || entry["headers"] != null
                || entry["headersHelper"] != null
                || entry["http_headers_helper"] != null
            )
                client.SetStatus(McpStatus.IncorrectPath, "Claude Desktop does not match the selected stdio or local HTTP proxy settings. Configure again.");
            else if (entry["disabled"]?.Value<bool>() == true || entry["enabled"]?.Value<bool>() == false)
                client.SetStatus(McpStatus.IncorrectPath, "The client entry is disabled. Enable it in the client configuration.");
            else
                client.SetStatus(McpStatus.Configured);
            return client.status;
        }

        // No fingerprint migration is inferred from an existing command shape: legacy
        // entries remain user-owned until an explicit Configure succeeds in this editor.
        internal static string GeneratedOwnershipKey(string path) => GeneratedClientConfigOwnership.Key("Json", path);

        internal static string GeneratedExecutableIssue(string command)
        {
            // Inspect only recognized generated launchers. Never execute a wrapper during status.
            string executable = command;
            if (!string.IsNullOrEmpty(command) && !command.Contains('/') && !command.Contains('\\'))
            {
                executable = null;
                string name =
                    RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? command + ".exe"
                        : command;
                foreach (string path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                {
                    if (string.IsNullOrWhiteSpace(path))
                        continue;
                    string candidate = Path.Combine(path.Trim().Trim('"'), name);
                    if (!File.Exists(candidate))
                        continue;
                    executable = candidate;
                    break;
                }
            }
            if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
                return "Generated stdio executable is missing. Choose the current uv installation, then click Configure to repair the entry.";
            var paths = MCPServiceLocator.Paths;
            if (paths is PathResolverService resolver && resolver.TryGetCheckedUvxPath(out string checkedPath))
            {
                if (checkedPath == null)
                    return PathResolverService.UvxUnavailableMessage;
                if (!McpConfigurationHelper.PathsEqual(executable, checkedPath))
                    return "Generated stdio executable differs from the one verified in Local Setup. Click Configure to repair the entry.";
            }
            else if (paths.HasUvxPathOverride)
            {
                string selected = paths.GetUvxPath();
                if (string.IsNullOrEmpty(selected) || !McpConfigurationHelper.PathsEqual(executable, selected))
                    return "Generated stdio executable differs from the selected override. Click Configure to repair the entry.";
            }
            return null;
        }

        private string WriteGeneratedConfiguration(string path, GeneratedClientConfigOwnership.AutomaticRefresh automatic = null) =>
            McpConfigurationHelper.WriteMcpConfiguration(path, client, null, automatic, recordOwnership: true);

        internal static bool IsGeneratedStdioEntry(JObject entry) => MatchesStdioShape(entry, false);

        // Recognizing a generated argument shape for diagnostics never grants rewrite ownership.
        internal static bool RecognizesStdioStatus(JObject entry) => MatchesStdioShape(entry, true);

        private static bool MatchesStdioShape(JObject entry, bool statusOnly)
        {
            if (
                entry?["command"]?.Type != JTokenType.String
                || entry["disabled"] != null && (entry["disabled"].Type != JTokenType.Boolean || (bool)entry["disabled"])
                || entry["enabled"] != null && (entry["enabled"].Type != JTokenType.Boolean || !(bool)entry["enabled"])
                || !(entry["args"] is JArray array)
                || entry["url"] != null
                || entry["serverUrl"] != null
                || entry["httpUrl"] != null
                || entry["headersHelper"] != null
                || entry["http_headers_helper"] != null
                || entry["env"] != null && (!(entry["env"] is JObject env) || env.HasValues)
                || entry
                    .Properties()
                    .Any(property =>
                        property.Name != "command"
                        && property.Name != "args"
                        && property.Name != "type"
                        && property.Name != "env"
                        && property.Name != "disabled"
                        && property.Name != "enabled"
                        && !(statusOnly && property.Name == "autoApprove" && property.Value is JArray approvals && approvals.Count == 0)
                    )
            )
                return false;
            string command = ((string)entry["command"]).Replace('\\', '/');
            command = command.Substring(command.LastIndexOf('/') + 1);
            if (statusOnly)
                command = command.ToLowerInvariant();
            bool uv = statusOnly && AssetPathUtility.IsUvExecutable(command);
            if (!uv && command != "uvx" && command != "uvx.exe")
                return false;
            if (array.Any(token => token.Type != JTokenType.String))
                return false;
            string[] args = array.ToObject<string[]>();
            if (uv && (args.Length < 2 || args[0] != "tool" || args[1] != "run"))
                return false;
            int index = uv ? 2 : 0;
            while (index < args.Length && (args[index] == "--no-cache" || args[index] == "--refresh" || args[index] == "--offline"))
                index++;
            if (index + 1 < args.Length && args[index] == "--python" && args[index + 1] == ">=3.11")
                index += 2;
            if (index + 1 >= args.Length || args[index++] != "--from")
                return false;
            string source = args[index++];
            bool knownSource =
                source == "mcpforunity"
                || source.StartsWith("mcpforunity==", StringComparison.Ordinal)
                || source.StartsWith("mcpforunity>=", StringComparison.Ordinal)
                || source.StartsWith("git+https://github.com/CoplayDev/unity-mcp@", StringComparison.OrdinalIgnoreCase)
                || System.Text.RegularExpressions.Regex.IsMatch(
                    source,
                    @"\Agit\+https://github\.com/ykh09242/unity-mcp\.git@[0-9a-fA-F]{40}#subdirectory=Server\z"
                )
                || source.StartsWith("https://github.com/ykh09242/unity-mcp/archive/", StringComparison.OrdinalIgnoreCase)
                    && source.EndsWith(".zip#subdirectory=Server", StringComparison.Ordinal)
                || System.Text.RegularExpressions.Regex.IsMatch(source, @"\Ahttps://github\.com/ykh09242/unity-mcp/archive/[0-9a-f]{40}\.zip\z");
            if (
                statusOnly
                && index + 1 < args.Length
                && args[index] == "--with-editable"
                && args[index + 1] == source
                && AssetPathUtility.IsLocalServerSource(source)
            )
                index += 2;
            else if (!knownSource)
                return false;
            if (index + 1 < args.Length && args[index] == "--prerelease" && args[index + 1] == "allow")
                index += 2;
            if (index >= args.Length || args[index++] != "mcp-for-unity")
                return false;
            if (index + 1 < args.Length && args[index] == "--transport" && args[index + 1] == "stdio")
                index += 2;
            if (statusOnly)
            {
                while (index < args.Length)
                {
                    string token = args[index++];
                    if (token == "--tool-profile" || token == "--tool-groups")
                    {
                        // A missing value is a malformed generated option. Keep it on the
                        // validation path so it cannot be treated as a manual wrapper.
                        if (index == args.Length)
                            return true;
                        index++;
                    }
                    else if (!token.StartsWith("--tool-profile=", StringComparison.Ordinal) && !token.StartsWith("--tool-groups=", StringComparison.Ordinal))
                        return false;
                }
                return true;
            }
            if (
                index + 1 < args.Length
                && (
                    args[index] == "--tool-profile" && StartupToolProfile.IsPreset(args[index + 1])
                    || args[index] == "--tool-groups" && StartupToolProfile.IsGroupList(args[index + 1])
                )
            )
                index += 2;
            return index == args.Length;
        }

        public override void Configure()
        {
            // Always idempotent-write. The per-client UI button routes through Unregister
            // when the user clicks while the client is already Configured; the bulk
            // "Configure All" path calls this directly and expects an unconditional write.
            string path = GetConfigPath();
            string result = WriteGeneratedConfiguration(path);
            if (result == "Configured successfully")
            {
                CheckStatus(attemptAutoRewrite: false);
            }
            else
            {
                throw new InvalidOperationException(result);
            }
        }

        internal bool ShouldUnregister => CanUnregister(client);

        internal static bool CanUnregister(McpClient client) =>
            client.status == McpStatus.Configured
            && client.configuredTransport
                == (
                    client.SupportsHttpTransport || client.name == StdioHttpProxy.Desktop && StdioHttpProxy.Enabled(client.name)
                        ? HttpEndpointUtility.GetCurrentServerTransport()
                        : ConfiguredTransport.Stdio
                );

        public override string GetConfigureActionLabel() => ShouldUnregister ? "Unregister" : "Configure";

        /// <summary>
        /// Removes the unityMCP entry from the client's JSON config (VS Code-style
        /// `servers` / `mcp.servers` layouts, the standard `mcpServers` layout, or a
        /// client-specific container such as Kilo's `mcp`). Leaves the file in place so we
        /// don't clobber other servers the user has configured.
        /// </summary>
        public override void Unregister() => RemoveServer(client, GetConfigPath(), StdioMigrationReceiptKey);

        internal static void RemoveServer(McpClient client, string path, string receiptKey)
        {
            try
            {
                ClientConfigurationChangeService.Shared.MutateFile(
                    path,
                    document =>
                        new JsonConfigSource(document).Edit(root =>
                        {
                            if (client.IsVsCodeLayout)
                            {
                                RemoveEntry(root["servers"]);
                                if (root["mcp"] != null && root["mcp"] is not JObject)
                                    throw new FormatException("Invalid MCP configuration container.");
                                RemoveEntry(root["mcp"]?["servers"]);
                            }
                            else
                            {
                                string key = string.IsNullOrEmpty(client.ServerContainerKey) ? "mcpServers" : client.ServerContainerKey;
                                RemoveEntry(root[key]);
                            }
                        }),
                    json: true
                );

                client.SetStatus(McpStatus.NotConfigured);
                client.configuredTransport = Models.ConfiguredTransport.Unknown;
                EditorPrefs.DeleteKey(receiptKey);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to unregister: {ex.Message}", ex);
            }
        }

        private static void RemoveEntry(JToken container)
        {
            if (container == null)
                return;
            if (container is not JObject obj)
                throw new FormatException("Invalid MCP configuration container.");
            obj.Remove("unityMCP");
        }

        public override string GetManualSnippet()
        {
            string uvx = client.SupportsHttpTransport && EditorConfigurationCache.Instance.UseHttpTransport ? null : GetUvxPathOrError();
            return ConfigJsonBuilder.BuildManualConfigJson(uvx, client);
        }

        public override IList<string> GetInstallationSteps() => new List<string> { "Configuration steps not available for this client." };
    }
}
