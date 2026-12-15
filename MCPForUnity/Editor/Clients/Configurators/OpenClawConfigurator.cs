using System;
using System.Collections.Generic;
using System.IO;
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
    /// Configurator for OpenClaw via the openclaw-mcp-bridge plugin.
    /// OpenClaw stores config at ~/.openclaw/openclaw.json.
    /// </summary>
    public class OpenClawConfigurator : McpClientConfiguratorBase
    {
        private const string PluginName = "openclaw-mcp-bridge";
        private const string ServerName = "unityMCP";
        private const string HttpTransportName = "http";
        private const string StdioTransportName = "stdio";
        private const string StdioUrl = "stdio://local";

        public OpenClawConfigurator()
            : base(
                new McpClient
                {
                    name = "OpenClaw",
                    windowsConfigPath = BuildConfigPath(),
                    macConfigPath = BuildConfigPath(),
                    linuxConfigPath = BuildConfigPath(),
                }
            ) { }

        private static string BuildConfigPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openclaw", "openclaw.json");
        }

        public override string GetConfigPath() => CurrentOsPath();

        public override McpStatus CheckStatus(bool attemptAutoRewrite = true)
        {
            try
            {
                string path = GetConfigPath();
                if (!File.Exists(path))
                {
                    client.SetStatus(McpStatus.NotConfigured);
                    client.configuredTransport = ConfiguredTransport.Unknown;
                    return client.status;
                }

                JObject root = LoadConfig(path);
                JObject pluginEntry = root["plugins"]?["entries"]?[PluginName] as JObject;
                JObject unityServer = FindUnityServer(pluginEntry?["config"]?["servers"]);

                if (pluginEntry == null || unityServer == null)
                {
                    client.SetStatus(McpStatus.MissingConfig);
                    client.configuredTransport = ConfiguredTransport.Unknown;
                    return client.status;
                }

                if (!IsEnabled(pluginEntry) || !IsEnabled(unityServer))
                {
                    client.SetStatus(McpStatus.NotConfigured);
                    client.configuredTransport = ConfiguredTransport.Unknown;
                    return client.status;
                }

                bool matches = ServerMatchesCurrentEndpoint(unityServer);
                if (matches)
                {
                    client.SetStatus(McpStatus.Configured);
                    client.configuredTransport = ResolveTransport(unityServer);
                    return client.status;
                }

                // OpenClaw entries have no generated-owner receipt. Endpoint repair is an
                // explicit Configure action, even for callers using the legacy default flag.
                client.SetStatus(McpStatus.IncorrectPath);
                client.configuredTransport = ConfiguredTransport.Unknown;
            }
            catch (Exception ex)
            {
                client.SetStatus(McpStatus.Error, ex.Message);
                client.configuredTransport = ConfiguredTransport.Unknown;
            }

            return client.status;
        }

        public override void Configure()
        {
            if (EditorPrefs.GetBool(EditorPrefKeys.LockCursorConfig, false))
                return;

            string path = GetConfigPath();
            ClientConfigurationChangeService.Shared.MutateFile(
                path,
                document =>
                {
                    var source = ParseConfig(document);
                    if (source.Root.SelectToken("plugins.entries." + PluginName + ".config.servers") is JArray legacy)
                        source = new JsonConfigSource(source.KeyObjectsByName(legacy));
                    return source.Edit(root =>
                    {
                        JObject plugins = EnsureConfigObject(root, "plugins");
                        JObject entries = EnsureConfigObject(plugins, "entries");
                        JObject pluginEntry = EnsureConfigObject(entries, PluginName);
                        pluginEntry["enabled"] = true;

                        JObject pluginConfig = EnsureConfigObject(pluginEntry, "config");
                        pluginConfig.Remove("timeout"); // removed in openclaw-mcp-bridge v2+
                        pluginConfig.Remove("retries"); // removed in openclaw-mcp-bridge v2+
                        pluginConfig["servers"] = UpsertUnityServer(pluginConfig["servers"]);
                    });
                },
                createIfMissing: true,
                json: true
            );
            CheckStatus(attemptAutoRewrite: false);
        }

        private static JObject EnsureConfigObject(JObject parent, string key)
        {
            if (parent[key] is JObject existing)
            {
                return existing;
            }
            if (parent[key] != null)
            {
                throw new FormatException($"OpenClaw '{key}' must be an object. The existing configuration was not changed.");
            }
            var created = new JObject();
            parent[key] = created;
            return created;
        }

        public override string GetManualSnippet()
        {
            JObject snippet = new JObject
            {
                ["plugins"] = new JObject
                {
                    ["entries"] = new JObject
                    {
                        [PluginName] = new JObject
                        {
                            ["enabled"] = true,
                            ["config"] = new JObject { ["servers"] = new JObject { [ServerName] = BuildUnityServerEntry() } },
                        },
                    },
                },
            };

            return snippet.ToString(Formatting.Indented);
        }

        public override IList<string> GetInstallationSteps() =>
            new List<string>
            {
                "Install OpenClaw",
                "Install the bridge plugin: npm install -g openclaw-mcp-bridge (or pnpm add -g openclaw-mcp-bridge)",
                "In MCP for Unity, choose OpenClaw and click Configure",
                "OpenClaw uses the currently selected MCP for Unity transport (HTTP or stdio)",
                "OpenClaw exposes a proxy tool such as unityMCP__call for Unity MCP access",
                "Restart OpenClaw if the plugin does not hot-reload the new config",
            };

        private JObject LoadConfig(string path) => ParseConfig(McpConfigurationHelper.DecodeJsonConfiguration(File.ReadAllBytes(path), out _)).Root;

        private static JsonConfigSource ParseConfig(string text)
        {
            try
            {
                return new JsonConfigSource(text);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("OpenClaw config must be a JSON object without duplicate properties. It was not changed.", ex);
            }
        }

        internal static JObject SavedUnityServer(JObject root)
        {
            var plugin = root["plugins"]?["entries"]?[PluginName] as JObject;
            var config = plugin?["config"];
            var server = FindUnityServer(config?["servers"]);
            if (server == null)
                return null;
            return new JObject
            {
                ["enabled"] = plugin["enabled"],
                ["timeout"] = config["timeout"],
                ["retries"] = config["retries"],
                ["server"] = server,
            };
        }

        private static JObject FindUnityServer(JToken serversToken)
        {
            JObject owned = null;
            void Consider(string key, JToken value)
            {
                if (!string.Equals(key, ServerName, StringComparison.OrdinalIgnoreCase))
                    return;
                if (owned != null || value is not JObject server)
                    throw new FormatException("OpenClaw has ambiguous or invalid Unity server entries. Inspect the configuration before retrying.");
                owned = server;
            }
            if (serversToken is JObject map)
                foreach (var property in map.Properties())
                    Consider(property.Name, property.Value);
            else if (serversToken is JArray legacy)
            {
                foreach (var child in legacy)
                    if (child is JObject row)
                        Consider(row["name"]?.ToString(), row);
            }
            else if (serversToken != null)
                throw new FormatException("OpenClaw servers must be a map or legacy array.");
            return owned;
        }

        private JObject UpsertUnityServer(JToken serversToken)
        {
            var current = FindUnityServer(serversToken);
            JObject servers = serversToken as JObject ?? new JObject();
            string key = (current?.Parent as JProperty)?.Name ?? ServerName;
            JObject entry = current ?? new JObject();
            JObject desiredEntry = BuildUnityServerEntry();

            entry.Remove("name");
            entry.Remove("prefix");
            entry.Remove("healthCheck");
            entry.Remove("command");
            entry.Remove("args");
            entry.Remove("env");
            entry.Remove("headers");
            entry.Remove("connectTimeoutMs");

            foreach (var property in desiredEntry.Properties())
            {
                entry[property.Name] = property.Value.DeepClone();
            }

            servers[key] = entry;

            return servers;
        }

        private static JObject BuildUnityServerEntry()
        {
            ConfiguredTransport transport = HttpEndpointUtility.GetCurrentServerTransport();
            if (transport == ConfiguredTransport.Stdio)
            {
                var (uvxPath, _, packageName) = AssetPathUtility.GetUvxCommandParts();
                if (string.IsNullOrWhiteSpace(uvxPath))
                {
                    throw new InvalidOperationException("uvx not found. Install uv/uvx or set the override in Advanced Settings.");
                }

                var args = new JArray();
                foreach (string value in ConfigJsonBuilder.BuildUvxArgs(uvxPath, null, packageName))
                {
                    args.Add(value);
                }

                return new JObject
                {
                    ["enabled"] = true,
                    ["url"] = StdioUrl,
                    ["transport"] = StdioTransportName,
                    ["command"] = uvxPath,
                    ["args"] = args,
                    ["toolPrefix"] = ServerName,
                    ["requestTimeoutMs"] = 60000,
                    ["connectTimeoutMs"] = 15000,
                };
            }

            var inputs = McpConfigurationHelper.CaptureStaticHttpInputs();
            return new JObject
            {
                ["enabled"] = true,
                ["url"] = inputs.Endpoint,
                ["headers"] = JObject.FromObject(inputs.Headers),
                ["transport"] = HttpTransportName,
                ["toolPrefix"] = ServerName,
                ["requestTimeoutMs"] = 30000,
            };
        }

        private bool ServerMatchesCurrentEndpoint(JObject server)
        {
            if (server == null)
            {
                return false;
            }

            ConfiguredTransport expectedTransport = HttpEndpointUtility.GetCurrentServerTransport();
            ConfiguredTransport configuredTransport = ResolveTransport(server);
            if (configuredTransport != expectedTransport)
            {
                return false;
            }

            if (configuredTransport == ConfiguredTransport.Stdio)
            {
                string configuredUrl = server["url"]?.ToString();
                string command = server["command"]?.ToString();
                if (!UrlsEqual(configuredUrl, StdioUrl) || string.IsNullOrWhiteSpace(command))
                {
                    return false;
                }

                // Validate the --from package source hasn't drifted (e.g. stable vs prerelease switch)
                string[] args = (server["args"] as JArray)?.ToObject<string[]>();
                if (!StartupToolProfile.MatchesSelection(args))
                    return false;
                string configuredSource = McpConfigurationHelper.ExtractUvxUrl(args);
                string expectedSource = GetExpectedPackageSourceForValidation();
                if (
                    !string.IsNullOrEmpty(configuredSource)
                    && !string.IsNullOrEmpty(expectedSource)
                    && !McpConfigurationHelper.PathsEqual(configuredSource, expectedSource)
                )
                {
                    return false;
                }
            }
            else
            {
                string configuredUrl = server["url"]?.ToString();
                if (string.IsNullOrWhiteSpace(configuredUrl) || !UrlsEqual(configuredUrl, HttpEndpointUtility.GetMcpRpcUrl()))
                {
                    return false;
                }
                var expectedHeaders = HttpEndpointUtility.GetAuthHeaders();
                if (
                    (!HttpEndpointUtility.IsRemoteScope() && !expectedHeaders.ContainsKey(Constants.AuthConstants.LocalTokenHeader))
                    || !ConfigJsonBuilder.TryValidateAuthHeaders(server["headers"], expectedHeaders, out _)
                )
                {
                    return false;
                }
            }

            string toolPrefix = server["toolPrefix"]?.ToString();
            return string.IsNullOrWhiteSpace(toolPrefix) || string.Equals(toolPrefix, ServerName, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsEnabled(JObject entry)
        {
            JToken enabledToken = entry["enabled"];
            return enabledToken == null || enabledToken.Type != JTokenType.Boolean || enabledToken.Value<bool>();
        }

        private ConfiguredTransport ResolveTransport(JObject server)
        {
            string configuredTransport = server?["transport"]?.ToString();
            string configuredUrl = server?["url"]?.ToString();

            if (string.Equals(configuredTransport, StdioTransportName, StringComparison.OrdinalIgnoreCase) || UrlsEqual(configuredUrl, StdioUrl))
            {
                return ConfiguredTransport.Stdio;
            }

            // Checking a local registration must not validate an unused remote URL.
            if (UrlsEqual(configuredUrl, HttpEndpointUtility.GetMcpRpcUrl()))
                return HttpEndpointUtility.GetCurrentServerTransport();

            return ConfiguredTransport.Unknown;
        }
    }
}
