using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    public static class ConfigJsonBuilder
    {
        public static string BuildManualConfigJson(string uvPath, McpClient client)
        {
            var root = new JObject();
            bool isVSCode = client?.IsVsCodeLayout == true;
            if (!string.IsNullOrEmpty(client?.SchemaUrl))
                root["$schema"] = client.SchemaUrl;
            JObject container = EnsureObject(root, GetContainerKey(client, isVSCode));

            var unity = new JObject();
            PopulateUnityNode(unity, uvPath, client, isVSCode);

            container["unityMCP"] = unity;

            return root.ToString(Formatting.Indented);
        }

        internal static JArray LocalCommand(string executable, IEnumerable<string> arguments) => new JArray(new[] { executable }.Concat(arguments));

        public static JObject ApplyUnityServerToExistingConfig(JObject root, string uvPath, McpClient client) =>
            ApplyUnityServerToExistingConfig(root, uvPath, client, null, true);

        internal static JObject ApplyUnityServerToExistingConfig(
            JObject root,
            string uvPath,
            McpClient client,
            ClientConfigurationInputs inputs,
            bool addSchema
        )
        {
            if (root == null)
                root = new JObject();
            bool isVSCode = client?.IsVsCodeLayout == true;
            string containerKey = GetContainerKey(client, isVSCode);
            JObject existingUnity = ExistingUnityNode(root, client);

            // Generate on a detached entry so validation or endpoint failures cannot alter the caller's document.
            JObject unity = existingUnity?.DeepClone() as JObject ?? new JObject();
            PopulateUnityNode(unity, uvPath, client, isVSCode, inputs);

            if (addSchema && !string.IsNullOrEmpty(client?.SchemaUrl) && root["$schema"] == null)
                root["$schema"] = client.SchemaUrl;
            JObject container = EnsureObject(root, containerKey);
            container["unityMCP"] = unity;
            return root;
        }

        internal static JObject ExistingUnityNode(JObject root, McpClient client)
        {
            string key = GetContainerKey(client, client?.IsVsCodeLayout == true);
            JToken container = root[key];
            if (container != null && container is not JObject)
                throw new FormatException($"Configuration '{key}' must be an object.");
            JToken unity = (container as JObject)?["unityMCP"];
            if (unity != null && unity is not JObject)
                throw new FormatException($"Configuration '{key}.unityMCP' must be an object.");
            return unity as JObject;
        }

        internal static void ValidatePreviewConfiguration(JObject root, McpClient client)
        {
            var unity = ExistingUnityNode(root, client);
            if (unity == null)
                return;
            ValidateCustomAuthentication(unity);
            ValidateHeaderObject(unity["headers"]);
        }

        private static void ValidateCustomAuthentication(JObject unity)
        {
            if (unity["headersHelper"] != null || unity["http_headers_helper"] != null)
                throw new InvalidOperationException("Custom HTTP authentication must be migrated manually. The existing configuration was not changed.");
        }

        private static void ValidateHeaderObject(JToken headers)
        {
            if (headers != null && headers is not JObject)
                throw new FormatException("Configuration 'unityMCP.headers' must be an object.");
        }

        /// <summary>
        /// Centralized builder that applies all caveats consistently.
        /// - Sets command/args with uvx and package version
        /// - Ensures env exists
        /// - Adds transport configuration (HTTP or stdio)
        /// - Adds disabled:false for Windsurf/Kiro only when missing
        /// </summary>
        private static void PopulateUnityNode(JObject unity, string uvPath, McpClient client, bool isVSCode, ClientConfigurationInputs inputs = null)
        {
            ValidateCustomAuthentication(unity);
            inputs ??= ClientConfigurationChangeService.CaptureDesktopProxyInputs(client);
            // Get transport preference (default to HTTP)
            bool prefValue = inputs?.UseHttp ?? EditorConfigurationCache.Instance.UseHttpTransport;
            bool clientSupportsHttp = client?.SupportsHttpTransport != false;
            bool useHttpTransport = clientSupportsHttp && prefValue;
            string httpProperty = string.IsNullOrEmpty(client?.HttpUrlProperty) ? "url" : client.HttpUrlProperty;
            var urlPropsToRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "url", "serverUrl", "httpUrl" };
            urlPropsToRemove.Remove(httpProperty);

            if (useHttpTransport)
            {
                JToken existingHeaders = unity["headers"];
                ValidateHeaderObject(existingHeaders);
                inputs ??= McpConfigurationHelper.CaptureStaticHttpInputs();
                if (
                    (existingHeaders as JObject)?.Properties().Any(p => !IsManagedAuthHeader(p.Name)) == true
                    || unity["env_http_headers"] != null
                    || unity["envHttpHeaders"] != null
                )
                {
                    // A client may have changed URL field names since the entry was written.
                    // Every recorded endpoint must agree before retaining user-owned headers.
                    var endpoints = urlPropsToRemove.Append(httpProperty).Select(name => unity[name]).Where(value => value != null);
                    foreach (var endpoint in endpoints.DefaultIfEmpty())
                        HttpEndpointUtility.RequireSameAuthenticationOrigin(endpoint?.Type == JTokenType.String ? (string)endpoint : null, inputs.Endpoint);
                }

                // HTTP mode: Use URL, no command
                unity[httpProperty] = inputs.Endpoint;

                foreach (var prop in urlPropsToRemove)
                {
                    if (unity[prop] != null)
                        unity.Remove(prop);
                }

                // Remove command/args if they exist from previous config
                if (unity["command"] != null)
                    unity.Remove("command");
                if (unity["args"] != null)
                    unity.Remove("args");

                var headers = existingHeaders as JObject ?? new JObject();
                foreach (var property in headers.Properties().Where(p => IsManagedAuthHeader(p.Name)).ToArray())
                    property.Remove();
                foreach (var header in inputs.Headers)
                    headers[header.Key] = header.Value;
                if (headers.HasValues)
                {
                    unity["headers"] = headers;
                }
                else
                {
                    unity.Remove("headers");
                }

                // Per-client override of the HTTP "type" value: Cline/Roo expect "streamableHttp"
                // and Kilo expects "remote"; both fall back to stdio when they see the generic
                // "http". Defaults to "http" (standard MCP protocol field) when unset, so clients
                // don't default to SSE on seeing a URL without a type.
                unity["type"] = string.IsNullOrEmpty(client?.HttpTypeValue) ? "http" : client.HttpTypeValue;
            }
            else
            {
                // Stdio mode: Use uvx command
                string uvxPath;
                IList<string> toolArgs;
                if (inputs != null)
                {
                    uvxPath = inputs.Command;
                    toolArgs = inputs.Args;
                }
                else
                {
                    var parts = AssetPathUtility.GetUvxCommandParts();
                    uvxPath = parts.Item1;
                    toolArgs = BuildUvxArgs(parts.Item1, parts.Item2, parts.Item3);
                }

                if (client?.StdioTypeValue == "local")
                {
                    unity["command"] = LocalCommand(uvxPath, toolArgs);
                    unity.Remove("args");
                }
                else
                {
                    unity["command"] = uvxPath;
                    unity["args"] = JArray.FromObject(toolArgs.ToArray());
                }

                // Remove all supported HTTP endpoint aliases when switching to stdio.
                if (unity["url"] != null)
                    unity.Remove("url");
                if (unity["serverUrl"] != null)
                    unity.Remove("serverUrl");
                if (unity["httpUrl"] != null)
                    unity.Remove("httpUrl");
                unity.Remove("headers");

                // Include type for all clients — standard MCP protocol field. A few clients use a
                // different token for local transport (e.g. Kilo uses "local").
                unity["type"] = string.IsNullOrEmpty(client?.StdioTypeValue) ? "stdio" : client.StdioTypeValue;
            }

            bool requiresEnv = client?.EnsureEnvObject == true;
            bool stripEnv = client?.StripEnvWhenNotRequired == true || client?.StdioTypeValue == "local";

            if (requiresEnv)
            {
                if (unity["env"] == null)
                {
                    unity["env"] = new JObject();
                }
            }
            else if (stripEnv && unity["env"] != null)
            {
                unity.Remove("env");
            }

            if (client?.DefaultUnityFields != null)
            {
                foreach (var kvp in client.DefaultUnityFields)
                {
                    if (unity[kvp.Key] == null)
                    {
                        unity[kvp.Key] = kvp.Value != null ? JToken.FromObject(kvp.Value) : JValue.CreateNull();
                    }
                }
            }
        }

        internal static bool IsManagedAuthHeader(string key) =>
            string.Equals(key, AuthConstants.ApiKeyHeader, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, AuthConstants.LocalTokenHeader, StringComparison.OrdinalIgnoreCase);

        internal static bool TryValidateAuthHeaders(JToken configuredHeaders, IDictionary<string, string> expectedHeaders, out string reason)
        {
            reason = null;
            if (expectedHeaders == null)
            {
                reason = "HTTP authentication could not be verified. Check the server settings and configure again.";
                return false;
            }
            if (configuredHeaders != null && !(configuredHeaders is JObject))
            {
                reason = "HTTP headers must be an object.";
                return false;
            }

            var headers = configuredHeaders as JObject;
            foreach (string name in new[] { AuthConstants.LocalTokenHeader, AuthConstants.ApiKeyHeader })
            {
                var properties = headers?.Properties().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
                int count = properties?.Length ?? 0;
                if (expectedHeaders.TryGetValue(name, out string expected))
                {
                    if (
                        string.IsNullOrEmpty(expected)
                        || count != 1
                        || properties[0].Value.Type != JTokenType.String
                        || !string.Equals((string)properties[0].Value, expected, StringComparison.Ordinal)
                    )
                    {
                        reason = "HTTP authentication is missing or stale. Start the server, configure again and reconnect the client.";
                        return false;
                    }
                }
                else if (count != 0)
                {
                    reason = "HTTP authentication belongs to a different transport scope. Configure again.";
                    return false;
                }
            }
            return true;
        }

        private static string GetContainerKey(McpClient client, bool isVSCode)
        {
            if (isVSCode)
                return "servers";
            return string.IsNullOrEmpty(client?.ServerContainerKey) ? "mcpServers" : client.ServerContainerKey;
        }

        private static JObject EnsureObject(JObject parent, string name)
        {
            if (parent[name] is JObject o)
                return o;
            if (parent[name] != null)
                throw new FormatException($"Configuration '{name}' must be an object.");
            var created = new JObject();
            parent[name] = created;
            return created;
        }

        internal static IList<string> BuildUvxArgs(string executable, string fromUrl, string packageName)
        {
            // Dev mode: force a fresh install/resolution (avoids stale cached builds while iterating).
            // `--no-cache` avoids reading from cache; `--refresh` ensures metadata is revalidated.
            // Note: --reinstall is not supported by uvx and will cause a warning.
            // Keep ordering consistent with other uvx builders: dev flags first, then --from <url>, then package name.
            var args = AssetPathUtility.UvxArgumentPrefix(executable);

            foreach (var flag in AssetPathUtility.GetUvxDevFlagsList())
                args.Add(flag);

            // Use centralized helper for beta server / prerelease args
            foreach (var arg in AssetPathUtility.GetBetaServerFromArgsList())
            {
                args.Add(arg);
            }
            args.Add(packageName);

            args.Add("--transport");
            args.Add("stdio");
            args.AddRange(StartupToolProfile.Arguments(StartupToolProfile.Selection));

            return args;
        }
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class StartupToolProfile
    {
        internal const string GroupPrefix = "groups:";

        /// <summary>Human-friendly names for tool groups shown in the UI.</summary>
        internal static readonly IReadOnlyDictionary<string, string> GroupDisplayNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "core", "Essentials" },
            { "scene", "Scene Layout & Diagnostics" },
            { "assets", "Asset Management" },
            { "prefabs", "Prefab Editing" },
            { "legacy", "Compatibility" },
            { "camera", "Cameras & Capture" },
            { "graphics", "Rendering & Lighting" },
            { "physics", "Physics" },
            { "docs", "API Reference" },
            { "vfx", "VFX & Shaders" },
            { "animation", "Animation" },
            { "ui", "User Interface" },
            { "scripting_ext", "Scripting Extensions" },
            { "testing", "Testing" },
            { "probuilder", "ProBuilder — Experimental" },
            { "profiling", "Profiling & Frame Debugger" },
            { "asset_gen", "Asset Generation" },
        };

        internal static string PreferenceKey(string projectHash) => EditorPrefKeys.StartupToolProfilePrefix + projectHash;

        internal static string Selection
        {
            get
            {
                string value = EditorPrefs.GetString(PreferenceKey(ProjectIdentityUtility.GetProjectHash()), "");
                return IsPreset(value) || IsGroupSelection(value) ? value : "";
            }
            set
            {
                string key = PreferenceKey(ProjectIdentityUtility.GetProjectHash());
                if (string.IsNullOrEmpty(value))
                    EditorPrefs.DeleteKey(key);
                else
                {
                    Arguments(value);
                    EditorPrefs.SetString(key, value);
                }
            }
        }

        internal static bool IsPreset(string selection) => selection is "core" or "full" or "minimal";

        internal static bool IsGroupList(string groups) => groups != null && groups.Split(',').All(GroupDisplayNames.ContainsKey);

        internal static bool IsGroupSelection(string selection) =>
            selection != null && selection.StartsWith(GroupPrefix, StringComparison.Ordinal) && IsGroupList(selection.Substring(GroupPrefix.Length));

        internal static string[] Arguments(string selection)
        {
            if (string.IsNullOrEmpty(selection))
                return Array.Empty<string>();
            if (IsPreset(selection))
                return new[] { "--tool-profile", selection };
            if (IsGroupSelection(selection))
                return new[] { "--tool-groups", selection.Substring(GroupPrefix.Length) };
            throw new ArgumentException("Select a startup preset or one or more registered tool groups.", nameof(selection));
        }

        internal const string MismatchReason = "Configured tool profile doesn't match the selected startup profile. Re-configure to update.";

        internal const string SharedMismatchReason =
            "Another project last configured this shared client file with its own startup profile. Configure here to switch it to this project's profile; the other project will then differ.";

        // A user-level client file is shared by every project; name the other owner instead of a plain mismatch.
        internal static string MismatchReasonFor(string format, string path)
        {
            string receipt = GeneratedClientConfigOwnership.Receipt(format, path);
            return receipt != null && !GeneratedClientConfigOwnership.IsCurrentProjectReceipt(receipt) ? SharedMismatchReason : MismatchReason;
        }

        // Generated stdio arguments carry the startup profile; status compares it like the server source.
        internal static bool MatchesSelection(IReadOnlyList<string> args, string selection = null)
        {
            string option = null;
            string value = null;
            for (int i = 0; args != null && i < args.Count; i++)
            {
                string token = args[i] ?? "";
                if (token == "--")
                    break;
                int equals = token.IndexOf('=');
                string key = equals < 0 ? token : token.Substring(0, equals);
                if (key != "--tool-profile" && key != "--tool-groups")
                    continue;
                if (option != null && option != key)
                    return false;
                option = key;
                value =
                    equals >= 0 ? token.Substring(equals + 1)
                    : ++i < args.Count ? args[i]
                    : null;
                // argparse checks each profile choice, but only parses the final group list.
                if (value == null || (equals < 0 && value.StartsWith("--", StringComparison.Ordinal)) || (option == "--tool-profile" && !IsPreset(value)))
                    return false;
            }
            var expected = Arguments(selection ?? Selection);
            if (option == null)
                return expected.Length == 0;
            if (expected.Length != 2 || expected[0] != option)
                return false;
            return option == "--tool-profile"
                ? expected[1] == value
                : new HashSet<string>(expected[1].Split(','), StringComparer.Ordinal).SetEquals(value.Split(',').Select(group => group.Trim()));
        }

        internal static string CommandSuffix(string selection) => string.IsNullOrEmpty(selection) ? "" : " " + string.Join(" ", Arguments(selection));
    }
}
