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
    /// <summary>CLI-based configurator (Claude Code).</summary>
    public abstract class ClaudeCliMcpConfigurator : McpClientConfiguratorBase
    {
        // Only fixed operation/recovery text belongs in this exception, never CLI output.
        public sealed class ConfigurationFailureException : InvalidOperationException
        {
            public bool CanRetry { get; }

            public ConfigurationFailureException(string safeMessage, bool canRetry)
                : base(safeMessage) => CanRetry = canRetry;
        }

        private readonly string capturedUserConfigPath;
        private readonly JObject capturedProxy;
        private string pendingOwnershipProject,
            pendingOwnershipPath,
            pendingOwnershipSnapshot,
            pendingOwnershipEntry;

        public ClaudeCliMcpConfigurator(McpClient client)
            : this(client, null) { }

        private ClaudeCliMcpConfigurator(McpClient client, string userConfigPath, JObject proxy = null)
            : base(client)
        {
            capturedUserConfigPath = userConfigPath;
            capturedProxy = proxy;
        }

        // Window operations own their mutable status. The service instance may be shared
        // by several windows and must not receive a background operation's intermediate state.
        internal ClaudeCliMcpConfigurator CreateOperationClient(string userConfigPath, JObject proxy = null) =>
            new OperationClient(this, userConfigPath, proxy);

        private sealed class OperationClient : ClaudeCliMcpConfigurator
        {
            private readonly ClaudeCliMcpConfigurator owner;

            internal OperationClient(ClaudeCliMcpConfigurator owner, string userConfigPath, JObject proxy)
                : base(new McpClient { name = owner.client.name }, userConfigPath, proxy) => this.owner = owner;

            protected override bool RunCli(
                string executable,
                string arguments,
                string directory,
                out string stdout,
                out string stderr,
                int timeout,
                string pathPrepend
            ) => owner.RunCli(executable, arguments, directory, out stdout, out stderr, timeout, pathPrepend);
        }

        protected virtual bool RunCli(
            string executable,
            string arguments,
            string directory,
            out string stdout,
            out string stderr,
            int timeout,
            string pathPrepend
        )
        {
            bool result = ExecPath.TryRun(executable, arguments, directory, out stdout, out stderr, out bool processMayBeRunning, timeout, pathPrepend);
            if (processMayBeRunning)
                throw new TimeoutException("Claude CLI may still be running.");
            return result;
        }

        public override bool SupportsAutoConfigure => true;
        private bool hasSelectedLocalRegistration;
        internal bool ShouldUnregister => ShouldUnregisterForContext(HasClientProjectDirOverride, HttpEndpointUtility.GetCurrentServerTransport());

        internal bool ShouldUnregisterForContext(bool hasProjectDirOverride, ConfiguredTransport serverTransport) =>
            hasSelectedLocalRegistration && client.status == McpStatus.Configured && (hasProjectDirOverride || client.configuredTransport == serverTransport);

        public override string GetConfigureActionLabel() => ShouldUnregister ? "Unregister" : "Configure";

        public override bool IsCliManaged => true;

        public override string GetConfigPath() => null;

        public override bool IsInstalled => MCPServiceLocator.Paths.IsClaudeCliDetected();

        /// <summary>
        /// Returns the project directory that CLI-based configurators will use as the working directory
        /// for `claude mcp add/remove --scope local`. Checks for an explicit override in EditorPrefs
        /// first, then falls back to the current Unity project directory.
        /// The override is useful when the Claude Code workspace is at a different path than the Unity project
        /// (e.g., plugin developers running CC from the repo root while Unity is open with a test project).
        /// MUST be called from the main Unity thread (accesses Application.dataPath and EditorPrefs).
        /// </summary>
        internal static string GetClientProjectDir() => ResolveProjectDirectory(Path.GetDirectoryName(Application.dataPath));

        internal static string ProjectDirectoryKey(string unityProject)
        {
            string path = NormalizePath(Path.GetFullPath(unityProject));
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                path = path.ToUpperInvariant();
            return EditorPrefKeys.ClientProjectDirOverride + "." + Hash128.Compute(path);
        }

        internal static string CurrentProjectDirectoryKey => ProjectDirectoryKey(Path.GetDirectoryName(Application.dataPath));

        internal static string ResolveProjectDirectory(string unityProject)
        {
            string selected = EditorPrefs.GetString(ProjectDirectoryKey(unityProject), string.Empty);
            return Directory.Exists(selected) ? selected : unityProject;
        }

        internal static bool HasClientProjectDirOverride => Directory.Exists(EditorPrefs.GetString(CurrentProjectDirectoryKey, string.Empty));

        // The legacy global preference has no owner. Each project must explicitly select an external directory.
        internal static bool HasUnscopedDirectoryPreference =>
            !EditorPrefs.HasKey(CurrentProjectDirectoryKey) && EditorPrefs.HasKey(EditorPrefKeys.ClientProjectDirOverride);

        /// Checks the Claude CLI registration status.
        /// MUST be called from the main Unity thread due to EditorPrefs and Application.dataPath access.
        /// </summary>
        public override McpStatus CheckStatus(bool attemptAutoRewrite = true) => CheckCurrentStatus(attemptAutoRewrite, null);

        internal override string StdioMigrationReceiptKey => GeneratedClientConfigOwnership.Key("Claude", OwnershipPath(GetClientProjectDir()));

        internal override McpStatus? RefreshForStdioMigration()
        {
            if (StdioHttpProxy.Enabled(StdioHttpProxy.Code))
                return null;
            bool admitted = false;
            var status = CheckCurrentStatus(true, () => admitted = true);
            return admitted ? status : null;
        }

        private McpStatus CheckCurrentStatus(bool attemptAutoRewrite, Action admitMigration)
        {
            // Capture main-thread-only values before delegating to thread-safe method
            string projectDir = GetClientProjectDir();
            bool useHttpTransport = admitMigration == null && EditorConfigurationCache.Instance.UseHttpTransport;
            // Resolve claudePath on the main thread (EditorPrefs access)
            string claudePath = MCPServiceLocator.Paths.GetClaudeCliPath();
            RuntimePlatform platform = Application.platform;
            bool isRemoteScope = HttpEndpointUtility.IsRemoteScope();
            // Get expected package source for the installed package version (matches what Register() would use)
            string expectedPackageSource = useHttpTransport ? null : GetExpectedPackageSourceForValidation();
            string expectedHttpUrl = useHttpTransport ? HttpEndpointUtility.GetMcpRpcUrl() : null;
            var expectedHeaders = useHttpTransport && isRemoteScope ? HttpEndpointUtility.GetAuthHeaders() : null;
            JObject proxy;
            try
            {
                proxy = useHttpTransport ? StdioHttpProxy.Capture(StdioHttpProxy.Code) : null;
            }
            catch (InvalidOperationException ex)
            {
                client.configuredTransport = ConfiguredTransport.Unknown;
                client.SetStatus(McpStatus.IncorrectPath, ex.Message);
                return client.status;
            }
            return CheckStatusWithProjectDir(
                projectDir,
                useHttpTransport,
                claudePath,
                platform,
                isRemoteScope,
                expectedPackageSource,
                attemptAutoRewrite,
                HasClientProjectDirOverride,
                expectedHttpUrl,
                expectedHeaders,
                admitMigration,
                expectedProxy: proxy
            );
        }

        /// <summary>
        /// Internal thread-safe version of CheckStatus.
        /// Can be called from background threads because all main-thread-only values are passed as parameters.
        /// projectDir, useHttpTransport, claudePath, platform, isRemoteScope, and expectedPackageSource are REQUIRED
        /// (non-nullable where applicable) to enforce thread safety at compile time.
        /// NOTE: attemptAutoRewrite is NOT fully thread-safe because Configure() requires the main thread.
        /// When called from a background thread, pass attemptAutoRewrite=false and handle re-registration
        /// on the main thread based on the returned status.
        /// </summary>
        internal McpStatus CheckStatusWithProjectDir(
            string projectDir,
            bool useHttpTransport,
            string claudePath,
            RuntimePlatform platform,
            bool isRemoteScope,
            string expectedPackageSource,
            bool attemptAutoRewrite = false,
            bool hasProjectDirOverride = false,
            string expectedHttpUrl = null,
            IDictionary<string, string> expectedHttpHeaders = null,
            Action admitMigration = null,
            string expectedStartupProfile = null,
            JObject expectedProxy = null
        )
        {
            try
            {
                if (string.IsNullOrEmpty(claudePath) && admitMigration == null)
                {
                    client.SetStatus(McpStatus.NotConfigured, "Claude CLI not found");
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return client.status;
                }

                // projectDir is required - no fallback to Application.dataPath
                if (string.IsNullOrEmpty(projectDir))
                {
                    throw new ArgumentNullException(nameof(projectDir), "Project directory must be provided for thread-safe execution");
                }

                var selected = ReadSelectedLocalRegistrations(projectDir);
                hasSelectedLocalRegistration = selected.Count > 0;

                // Read Claude Code config directly from ~/.claude.json instead of using slow CLI
                // This is instant vs 15+ seconds for `claude mcp list` which does health checks
                var configResult = ReadClaudeCodeConfig(projectDir);
                if (configResult.error != null)
                {
                    client.SetStatus(McpStatus.NotConfigured, configResult.error);
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return client.status;
                }

                if (configResult.serverConfig == null)
                {
                    // UnityMCP not found in config
                    client.SetStatus(McpStatus.NotConfigured);
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return client.status;
                }

                // UnityMCP is registered - check transport and version
                bool currentUseHttp = useHttpTransport;
                var serverConfig = configResult.serverConfig;
                // Do not auto-migrate either side of an explicit proxy selection. A proxy uses
                // stdio on the Claude side but requires the shared HTTP connection in Unity.
                var proxy = expectedProxy ?? capturedProxy;
                bool registeredProxy = StdioHttpProxy.IsProxy(serverConfig);
                if (registeredProxy || proxy != null)
                {
                    if (admitMigration != null)
                        return client.status;
                    client.configuredTransport = registeredProxy ? ConfiguredTransport.Http : ConfiguredTransport.Unknown;
                    if (useHttpTransport && !isRemoteScope && registeredProxy && JToken.DeepEquals(serverConfig, proxy))
                        client.SetStatus(McpStatus.Configured);
                    else
                        client.SetStatus(
                            McpStatus.IncorrectPath,
                            "Claude Code's stdio proxy selection or launch command changed. Click Configure to update it."
                        );
                    return client.status;
                }
                bool isMainThread = ToolConsentThread.IsMainThread;
                // Older receipts fingerprint only the value. The CLI writes this exact
                // name; a differently cased registration may be displayed but not claimed.
                var automatic =
                    attemptAutoRewrite
                    && isMainThread
                    && selected.Count == 1
                    && selected.TryGetValue("UnityMCP", out var localEntry)
                    && JToken.DeepEquals(localEntry, serverConfig)
                    && (string)serverConfig["type"] == "stdio"
                    && JsonFileMcpConfigurator.IsGeneratedStdioEntry(serverConfig)
                        ? GeneratedClientConfigOwnership.AutomaticRefresh.Capture(
                            "Claude",
                            OwnershipPath(projectDir),
                            localEntry.ToString(Formatting.None),
                            admitMigration != null,
                            selectedTransport: !useHttpTransport ? ConfiguredTransport.Stdio
                                : isRemoteScope ? ConfiguredTransport.HttpRemote
                                : ConfiguredTransport.Http
                        )
                        : null;
                if (admitMigration != null)
                {
                    if (automatic == null)
                        return client.status;
                    admitMigration();
                    if (string.IsNullOrEmpty(claudePath))
                    {
                        client.SetStatus(McpStatus.NotConfigured, "Claude CLI not found");
                        return client.status;
                    }
                }

                // Determine registered transport type
                string registeredType = serverConfig["type"]?.ToString()?.ToLowerInvariant() ?? "";
                bool registeredWithHttp = registeredType == "http";
                bool registeredWithStdio = registeredType == "stdio";

                // Set the configured transport based on what we detected
                if (registeredWithHttp)
                {
                    client.configuredTransport = isRemoteScope ? Models.ConfiguredTransport.HttpRemote : Models.ConfiguredTransport.Http;
                }
                else if (registeredWithStdio)
                {
                    client.configuredTransport = Models.ConfiguredTransport.Stdio;
                }
                else
                {
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    client.SetStatus(McpStatus.IncorrectPath, "Unknown Claude Code transport. Review the registration.");
                    return client.status;
                }

                // Check for transport mismatch.
                // When a project dir override is active, the local UseHttpTransport
                // GUI setting may legitimately differ from the registered transport
                // in the overridden project, so skip this check.
                bool hasTransportMismatch = !hasProjectDirOverride && ((currentUseHttp && registeredWithStdio) || (!currentUseHttp && registeredWithHttp));

                // For stdio transport, also check package version
                bool hasVersionMismatch = false;
                string configuredPackageSource = null;
                string mismatchReason = null;
                if (registeredWithStdio)
                {
                    configuredPackageSource = ExtractPackageSourceFromConfig(serverConfig);
                    if (!string.IsNullOrEmpty(configuredPackageSource) && !string.IsNullOrEmpty(expectedPackageSource))
                    {
                        // A Git ref or URL path can name a different source when only its case changes.
                        if (!string.Equals(configuredPackageSource, expectedPackageSource, StringComparison.Ordinal))
                        {
                            hasVersionMismatch = true;

                            mismatchReason = "Configured server source doesn't match the selected source. Re-configure to update.";
                        }
                        else if (
                            serverConfig["args"] is JArray registeredArgs
                            && !StartupToolProfile.MatchesSelection(registeredArgs.Select(arg => arg?.ToString()).ToArray(), expectedStartupProfile)
                        )
                        {
                            hasVersionMismatch = true;
                            mismatchReason = isMainThread
                                ? StartupToolProfile.MismatchReasonFor("Claude", OwnershipPath(projectDir))
                                : StartupToolProfile.MismatchReason;
                        }
                    }
                }

                // If there's any mismatch and auto-rewrite is enabled, re-register
                if (hasTransportMismatch || hasVersionMismatch)
                {
                    if (automatic != null)
                    {
                        string reason = hasTransportMismatch
                            ? $"Transport mismatch (registered: {(registeredWithHttp ? "HTTP" : "stdio")}, expected: {(currentUseHttp ? "HTTP" : "stdio")})"
                            : mismatchReason ?? $"Package version mismatch";
                        McpLog.Info($"{reason}. Re-registering...");
                        try
                        {
                            // Mark the mismatch before idempotent synchronous re-registration.
                            client.SetStatus(McpStatus.IncorrectPath);
                            Register(projectDir, claudePath, automatic.Transport, selected, automatic, expectedPackageSource);
                            if (admitMigration != null)
                            {
                                var observed = ReadSelectedLocalRegistrations(projectDir);
                                if (
                                    observed.Count != 1
                                    || !observed.TryGetValue("UnityMCP", out var finalEntry)
                                    || (string)finalEntry["type"] != "stdio"
                                    || !string.Equals(ExtractPackageSourceFromConfig(finalEntry), expectedPackageSource, StringComparison.Ordinal)
                                    || !GeneratedClientConfigOwnership.Owns("Claude", OwnershipPath(projectDir), finalEntry.ToString(Formatting.None))
                                )
                                    client.SetStatus(McpStatus.IncorrectPath, "The updated local stdio registration could not be verified.");
                            }
                            return client.status;
                        }
                        catch (Exception ex)
                        {
                            McpLog.Warn($"Auto-reregister failed: {ex.Message}");
                            client.SetStatus(McpStatus.IncorrectPath, $"Configuration mismatch. Click Configure to re-register.");
                            return client.status;
                        }
                    }
                    else
                    {
                        if (hasTransportMismatch)
                        {
                            string errorMsg =
                                $"Transport mismatch: Claude Code is registered with {(registeredWithHttp ? "HTTP" : "stdio")} but current setting is {(currentUseHttp ? "HTTP" : "stdio")}. Click Configure to re-register.";
                            client.SetStatus(McpStatus.Error, errorMsg);
                            McpLog.Warn(errorMsg);
                        }
                        else
                        {
                            client.SetStatus(McpStatus.VersionMismatch, mismatchReason);
                        }
                        return client.status;
                    }
                }

                if (registeredWithHttp && !hasProjectDirOverride)
                {
                    string reason = null;
                    if (!UrlsEqual((string)serverConfig["url"], expectedHttpUrl))
                    {
                        reason = "Claude Code is registered with a different HTTP endpoint. Click Configure to update it.";
                    }
                    else if (isRemoteScope)
                    {
                        if (serverConfig["headersHelper"] != null || serverConfig["oauth"] != null)
                        {
                            reason = "Custom Claude Code authentication requires manual validation.";
                        }
                        else
                        {
                            ConfigJsonBuilder.TryValidateAuthHeaders(serverConfig["headers"], expectedHttpHeaders, out reason);
                        }
                    }
                    else
                    {
                        ClaudeHttpAuth.TryValidateLocalEntry(serverConfig, claudePath, out reason);
                    }

                    if (reason != null)
                    {
                        client.SetStatus(McpStatus.IncorrectPath, reason);
                        return client.status;
                    }
                }

                client.SetStatus(McpStatus.Configured);
                return client.status;
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[Claude Code] CheckStatus exception: {ex.GetType().Name}: {ex.Message}");
                client.SetStatus(McpStatus.Error, ex.Message);
                client.configuredTransport = Models.ConfiguredTransport.Unknown;
            }

            return client.status;
        }

        public override void Configure()
        {
            Register(GetClientProjectDir(), MCPServiceLocator.Paths.GetClaudeCliPath(), HttpEndpointUtility.GetCurrentServerTransport());
        }

        private string OwnershipPath(string projectDir) => (capturedUserConfigPath ?? GetUserConfigPath()) + "|" + LocalRegistrationRoot(projectDir);

        // Captured CLI work may run off-thread. Publish its exact successful snapshot only
        // on the main thread, after verifying that no newer operation/manual edit replaced it.

        // Verify both Setup and individual Configure/Unregister completions.
        internal bool TryCompleteConfigurationOwnership() => PublishConfigurationOwnership(null);

        private bool PublishConfigurationOwnership(GeneratedClientConfigOwnership.AutomaticRefresh automatic)
        {
            if (pendingOwnershipSnapshot == null)
                return false;
            string project = pendingOwnershipProject;
            string path = pendingOwnershipPath;
            string snapshot = pendingOwnershipSnapshot;
            string entry = pendingOwnershipEntry;
            pendingOwnershipSnapshot = null;
            if (
                OwnershipPath(project) == path
                && OwnershipSnapshot(ReadSelectedLocalRegistrations(project)) == snapshot
                && (automatic == null || automatic.MatchesPriorReceipt(path))
            )
            {
                GeneratedClientConfigOwnership.Record("Claude", path, entry);
                return true;
            }
            return false;
        }

        private static string OwnershipSnapshot(Dictionary<string, JObject> entries) =>
            new JObject(entries.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new JProperty(pair.Key, pair.Value.DeepClone()))).ToString(
                Newtonsoft.Json.Formatting.None
            );

        private void CaptureConfigurationOwnership(string projectDir, JObject expected, GeneratedClientConfigOwnership.AutomaticRefresh automatic = null)
        {
            var local = ReadSelectedLocalRegistrations(projectDir);
            // A different entry may already have been written and owned by a newer operation
            // before this worker returns. A mismatch does not authorize revoking its receipt.
            pendingOwnershipSnapshot = null;
            local.TryGetValue("UnityMCP", out var written);
            if (expected == null ? local.Count != 0 : local.Count != 1 || !JToken.DeepEquals(written, expected))
                return;
            pendingOwnershipProject = projectDir;
            pendingOwnershipPath = OwnershipPath(projectDir);
            pendingOwnershipSnapshot = OwnershipSnapshot(local);
            pendingOwnershipEntry =
                expected != null && (string)expected["type"] == "stdio" && !StdioHttpProxy.IsProxy(expected)
                    ? written.ToString(Newtonsoft.Json.Formatting.None)
                    : null;
            if (ToolConsentThread.IsMainThread)
            {
                string observed = pendingOwnershipSnapshot;
                if (PublishConfigurationOwnership(automatic) && automatic == null)
                    pendingOwnershipSnapshot = observed; // A synchronous UI scheduler must also recheck at completion.
            }
        }

        /// <summary>
        /// Thread-safe version of Configure that uses pre-captured main-thread values.
        /// All parameters must be captured on the main thread before calling this method.
        /// </summary>
        public void ConfigureWithCapturedValues(
            string projectDir,
            string claudePath,
            string pathPrepend,
            bool useHttpTransport,
            string httpUrl,
            string uvxPath,
            string fromArgs,
            string packageName,
            string uvxDevFlags,
            string apiKey,
            Models.ConfiguredTransport serverTransport,
            bool unregister,
            string startupToolProfile = null,
            IList<string> capturedFromArguments = null
        )
        {
            pendingOwnershipSnapshot = null;
            try
            {
                if (unregister)
                {
                    UnregisterWithCapturedValues(projectDir, claudePath, pathPrepend);
                }
                else
                {
                    RegisterWithCapturedValues(
                        projectDir,
                        claudePath,
                        pathPrepend,
                        useHttpTransport,
                        httpUrl,
                        uvxPath,
                        fromArgs,
                        packageName,
                        uvxDevFlags,
                        apiKey,
                        serverTransport,
                        startupToolProfile,
                        capturedFromArguments
                    );
                }
            }
            catch
            {
                pendingOwnershipSnapshot = null;
                throw;
            }
        }

        /// <summary>
        /// Thread-safe registration using pre-captured values.
        /// </summary>
        private void RegisterWithCapturedValues(
            string projectDir,
            string claudePath,
            string pathPrepend,
            bool useHttpTransport,
            string httpUrl,
            string uvxPath,
            string fromArgs,
            string packageName,
            string uvxDevFlags,
            string apiKey,
            Models.ConfiguredTransport serverTransport,
            string startupToolProfile,
            IList<string> capturedFromArguments
        )
        {
            if (string.IsNullOrEmpty(claudePath))
            {
                throw new InvalidOperationException("Claude CLI not found. Please install Claude Code first.");
            }

            string args;
            JObject expectedEntry;
            if (capturedProxy != null)
            {
                if (!useHttpTransport || serverTransport != ConfiguredTransport.Http)
                    throw new InvalidOperationException("The stdio proxy requires Local HTTP.");
                GetExistingConfigForRegistration(projectDir);
                expectedEntry = capturedProxy;
                args = ClaudeHttpAuth.BuildRegistrationArguments(expectedEntry);
            }
            else if (useHttpTransport)
            {
                args = BuildHttpRegistrationArguments(
                    projectDir,
                    claudePath,
                    httpUrl,
                    serverTransport == Models.ConfiguredTransport.HttpRemote,
                    apiKey,
                    out expectedEntry
                );
            }
            else
            {
                // Use --scope local to register in the project-local config, avoiding conflicts with user-level config (#664)
                GetExistingConfigForRegistration(projectDir);
                args = BuildStdioRegistrationArguments(
                    uvxPath,
                    capturedFromArguments ?? DecodeLegacyFromArguments(fromArgs),
                    packageName,
                    uvxDevFlags,
                    startupToolProfile
                );
                expectedEntry = BuildStdioRegistrationEntry(
                    uvxPath,
                    capturedFromArguments ?? DecodeLegacyFromArguments(fromArgs),
                    packageName,
                    uvxDevFlags,
                    startupToolProfile
                );
            }

            ReplaceSelectedLocalRegistration(claudePath, projectDir, pathPrepend, args);
            CaptureConfigurationOwnership(projectDir, expectedEntry);

            McpLog.Info(
                $"Successfully registered with Claude Code using {(capturedProxy != null ? "stdio via Local HTTP" : useHttpTransport ? "HTTP" : "stdio")} transport."
            );
            hasSelectedLocalRegistration = true;
            client.SetStatus(McpStatus.Configured);
            client.configuredTransport = serverTransport;
        }

        /// <summary>
        /// Thread-safe unregistration using pre-captured values.
        /// </summary>
        private void UnregisterWithCapturedValues(string projectDir, string claudePath, string pathPrepend)
        {
            if (string.IsNullOrEmpty(claudePath))
            {
                throw new InvalidOperationException("Claude CLI not found. Please install Claude Code first.");
            }

            RemoveSelectedLocalRegistrations(claudePath, projectDir, pathPrepend);
            CaptureConfigurationOwnership(projectDir, null);
            var remaining = ReadClaudeCodeConfig(projectDir);
            if (remaining.error != null)
            {
                client.SetStatus(McpStatus.Error, remaining.error);
                throw new InvalidOperationException(remaining.error);
            }
            client.SetStatus(remaining.serverConfig == null ? McpStatus.NotConfigured : McpStatus.Configured);
            client.configuredTransport = Models.ConfiguredTransport.Unknown;
            if (remaining.serverConfig != null)
                client.configStatus = "Local registration removed; shared or inherited registration remains unchanged.";
        }

        private void Register(
            string projectDir,
            string claudePath,
            ConfiguredTransport transport,
            Dictionary<string, JObject> selected = null,
            GeneratedClientConfigOwnership.AutomaticRefresh automatic = null,
            string expectedSource = null
        )
        {
            pendingOwnershipSnapshot = null;
            automatic?.ValidateOwnership();
            if (string.IsNullOrEmpty(claudePath))
            {
                throw new InvalidOperationException("Claude CLI not found. Please install Claude Code first.");
            }

            string args;
            JObject expectedEntry = transport == ConfiguredTransport.Http && automatic == null ? StdioHttpProxy.Capture(StdioHttpProxy.Code) : null;
            bool useHttpTransport = transport != ConfiguredTransport.Stdio;
            if (expectedEntry != null)
            {
                GetExistingConfigForRegistration(projectDir);
                args = ClaudeHttpAuth.BuildRegistrationArguments(expectedEntry);
            }
            else if (useHttpTransport)
            {
                // Use --scope local to register in the project-local config, avoiding conflicts with user-level config (#664)
                bool remote = transport == ConfiguredTransport.HttpRemote;
                var connection = HttpEndpointUtility.CaptureConnectionSettings(remote);
                string httpUrl = connection.McpRpcUrl;
                string apiKey = connection.ApiKey;
                args = BuildHttpRegistrationArguments(projectDir, claudePath, httpUrl, remote, apiKey, out expectedEntry);
            }
            else
            {
                GetExistingConfigForRegistration(projectDir);
                var (uvxPath, _, packageName) = AssetPathUtility.GetUvxCommandParts();
                string devFlags = AssetPathUtility.GetUvxDevFlags();
                var fromArgs = string.IsNullOrEmpty(expectedSource)
                    ? AssetPathUtility.GetBetaServerFromArgsList()
                    : AssetPathUtility.GetBetaServerFromArgsList(expectedSource, null);
                // Use --scope local to register in the project-local config, avoiding conflicts with user-level config (#664)
                args = BuildStdioRegistrationArguments(uvxPath, fromArgs, packageName, devFlags, StartupToolProfile.Selection);
                expectedEntry = BuildStdioRegistrationEntry(uvxPath, fromArgs, packageName, devFlags, StartupToolProfile.Selection);
            }

            string pathPrepend = null;
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                pathPrepend = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin";
            }
            else if (Application.platform == RuntimePlatform.LinuxEditor)
            {
                pathPrepend = "/usr/local/bin:/usr/bin:/bin";
            }

            try
            {
                string claudeDir = Path.GetDirectoryName(claudePath);
                if (!string.IsNullOrEmpty(claudeDir))
                {
                    pathPrepend = string.IsNullOrEmpty(pathPrepend) ? claudeDir : $"{claudeDir}:{pathPrepend}";
                }
            }
            catch { }

            Action authorize = null;
            if (automatic != null)
            {
                string entry = selected.Values.Single().ToString(Formatting.None);
                authorize = () =>
                {
                    automatic.ValidateEntry(OwnershipPath(GetClientProjectDir()), entry);
                    if (StdioHttpProxy.Enabled(StdioHttpProxy.Code))
                        throw new McpConfigurationHelper.ConfigurationConflictException();
                };
            }
            ReplaceSelectedLocalRegistration(claudePath, projectDir, pathPrepend, args, selected, authorize);
            // The CLI has already written its selected transport. Record the observed
            // result only while the original target and ownership receipt still agree.
            CaptureConfigurationOwnership(projectDir, expectedEntry, automatic);

            McpLog.Info(
                $"Successfully registered with Claude Code using {(StdioHttpProxy.IsProxy(expectedEntry) ? "stdio via Local HTTP" : useHttpTransport ? "HTTP" : "stdio")} transport."
            );

            // Set status to Configured immediately after successful registration
            // The UI will trigger an async verification check separately to avoid blocking
            hasSelectedLocalRegistration = true;
            client.SetStatus(McpStatus.Configured);
            client.configuredTransport = transport;
        }

        public override void Unregister()
        {
            pendingOwnershipSnapshot = null;
            var pathService = MCPServiceLocator.Paths;
            string claudePath = pathService.GetClaudeCliPath();

            if (string.IsNullOrEmpty(claudePath))
            {
                throw new InvalidOperationException("Claude CLI not found. Please install Claude Code first.");
            }

            string projectDir = GetClientProjectDir();
            string pathPrepend = null;
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                pathPrepend = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin";
            }
            else if (Application.platform == RuntimePlatform.LinuxEditor)
            {
                pathPrepend = "/usr/local/bin:/usr/bin:/bin";
            }

            RemoveSelectedLocalRegistrations(claudePath, projectDir, pathPrepend);
            CaptureConfigurationOwnership(projectDir, null);
            var remaining = ReadClaudeCodeConfig(projectDir);
            if (remaining.error != null)
            {
                client.SetStatus(McpStatus.Error, remaining.error);
                throw new InvalidOperationException(remaining.error);
            }
            client.SetStatus(remaining.serverConfig == null ? McpStatus.NotConfigured : McpStatus.Configured);
            client.configuredTransport = Models.ConfiguredTransport.Unknown;
            if (remaining.serverConfig != null)
                client.configStatus = "Local registration removed; shared or inherited registration remains unchanged.";
        }

        public override string GetManualSnippet()
        {
            string uvxPath = MCPServiceLocator.Paths.GetUvxPath();
            bool useHttpTransport = EditorConfigurationCache.Instance.UseHttpTransport;

            if (useHttpTransport)
            {
                var connection = HttpEndpointUtility.CaptureConnectionSettings();
                string httpUrl = connection.McpRpcUrl;
                bool remote = connection.Remote;
                var entry = StdioHttpProxy.Capture(StdioHttpProxy.Code)
                    ?? (
                        remote
                            ? ClaudeHttpAuth.BuildRemoteEntry(httpUrl, connection.ApiKey)
                            : ClaudeHttpAuth.BuildLocalEntry(httpUrl, MCPServiceLocator.Paths.GetClaudeCliPath())
                    );
                return "# JSON argument for: claude mcp add-json --scope local UnityMCP <json>\n"
                    + entry.ToString(Formatting.Indented)
                    + "\n\n# Use Configure for automatic registration and shell-safe argument quoting.";
            }

            if (string.IsNullOrEmpty(uvxPath))
            {
                throw new InvalidOperationException("uvx not found. Install uv/uvx or set the override in Advanced Settings.");
            }

            string devFlags = AssetPathUtility.GetUvxDevFlags();
            string fromArgs = AssetPathUtility.GetBetaServerFromArgs(quoteFromPath: true);
            string prefix = AssetPathUtility.IsUvExecutable(uvxPath) ? "tool run " : "";

            return "# Register the MCP server with Claude Code:\n"
                + $"claude mcp add --scope local --transport stdio UnityMCP -- \"{uvxPath}\" {prefix}{devFlags}{fromArgs} mcp-for-unity{StartupToolProfile.CommandSuffix(StartupToolProfile.Selection)}\n\n"
                + "# Remove the local registration for the selected project:\n"
                + "claude mcp remove --scope local UnityMCP\n\n"
                + "# List registered servers:\n"
                + "claude mcp list";
        }

        public override IList<string> GetInstallationSteps() =>
            StdioHttpProxy.Enabled(StdioHttpProxy.Code)
                ? new List<string>
                {
                    "Start Local HTTP in the Unity MCP window and connect this Editor.",
                    "Select the folder you open in Claude Code under Client Project Dir, then click Configure.",
                    "Open a local Code session in that folder. Approve it if prompted and reconnect UnityMCP in /mcp after server restarts.",
                }
                : new List<string>
                {
                    "Ensure Claude CLI is installed",
                    "Use Configure to add UnityMCP (or run claude mcp add UnityMCP)",
                    "Local HTTP uses automatic token-file lookup on verified Claude Code 2.1.193+. Older or unknown CLIs should use stdio.",
                    "Approve the local helper when Claude Code requests project trust. Start the server, then reconnect from /mcp if necessary; do not copy rotating tokens.",
                    "Restart Claude Code",
                };

        // The CLI owns configuration writes. Never rewrite the shared user document to clean up other scopes.
        private void ReplaceSelectedLocalRegistration(
            string claudePath,
            string projectDir,
            string pathPrepend,
            string arguments,
            Dictionary<string, JObject> expected = null,
            Action authorize = null
        )
        {
            var previous = expected ?? ReadSelectedLocalRegistrations(projectDir);
            bool dispatched = false;
            string failure = "Claude CLI could not remove the selected local registration.";
            try
            {
                RemoveSelectedLocalRegistrations(
                    claudePath,
                    projectDir,
                    pathPrepend,
                    previous,
                    () =>
                    {
                        authorize?.Invoke();
                        dispatched = true;
                    },
                    requireExactEntry: authorize != null
                );
                failure = "Failed to register with Claude Code.";
                authorize?.Invoke();
                if (authorize != null && ReadSelectedLocalRegistrations(projectDir).Count != 0)
                    throw new McpConfigurationHelper.ConfigurationConflictException();
                dispatched = true;
                if (!RunCli(claudePath, arguments, projectDir, out _, out _, 15000, pathPrepend))
                    throw new InvalidOperationException(failure);
            }
            catch (Exception error)
            {
                bool canRetry = error is not TimeoutException;
                string recovery =
                    !canRetry ? UncertainRecoveryMessage
                    : !dispatched ? "The selected registration was not changed."
                    : RecoverSelectedLocalRegistrations(claudePath, projectDir, pathPrepend, previous, authorize, out canRetry);
                // CLI output/configuration can contain credentials. Report only the operation and recovery state.
                string message = failure + " " + recovery;
                client.SetStatus(McpStatus.Error, message);
                throw new ConfigurationFailureException(message, canRetry);
            }
        }

        private const string UncertainRecoveryMessage =
            "The CLI may still be running; automatic recovery was not attempted. Wait for it to stop, then inspect the selected local registration before retrying.";

        private string RecoverSelectedLocalRegistrations(
            string claudePath,
            string projectDir,
            string pathPrepend,
            Dictionary<string, JObject> previous,
            Action authorize,
            out bool canRetry
        )
        {
            canRetry = false;
            try
            {
                foreach (var entry in previous)
                {
                    var current = ReadSelectedLocalRegistrations(projectDir);
                    if (current.Any(pair => !previous.TryGetValue(pair.Key, out var old) || !JToken.DeepEquals(old, pair.Value)))
                        return "The local registration changed; its current entries were preserved. Inspect them before retrying.";
                    if (current.ContainsKey(entry.Key))
                        continue;
                    // Restore only a missing exact entry, through the CLI, preserving other scopes and settings.
                    authorize?.Invoke();
                    RunCli(claudePath, ClaudeHttpAuth.BuildRegistrationArguments(entry.Value, entry.Key), projectDir, out _, out _, 15000, pathPrepend);
                    current = ReadSelectedLocalRegistrations(projectDir);
                    if (!current.TryGetValue(entry.Key, out var restored) || !JToken.DeepEquals(restored, entry.Value))
                        return "Claude CLI could not restore the previous local registration. Inspect configuration permissions and repair it before retrying.";
                }
                var final = ReadSelectedLocalRegistrations(projectDir);
                if (final.Any(pair => !previous.TryGetValue(pair.Key, out var old) || !JToken.DeepEquals(old, pair.Value)))
                    return "The local registration changed; its current entries were preserved. Inspect them before retrying.";
                if (previous.Keys.Any(name => !final.ContainsKey(name)))
                    return "Claude CLI could not restore the previous local registration. Inspect the selected configuration before retrying.";
                canRetry = true;
                return previous.Count == 0 ? "No previous local registration needed recovery." : "Previous local registrations were preserved or restored.";
            }
            catch (TimeoutException)
            {
                return "The recovery CLI may still be running; further recovery was not attempted. Wait for it to stop, then inspect the selected local registration.";
            }
            catch
            {
                return "Claude CLI could not restore the previous local registration. Inspect the selected configuration before retrying.";
            }
        }

        private void RemoveSelectedLocalRegistrations(
            string claudePath,
            string projectDir,
            string pathPrepend,
            Dictionary<string, JObject> expected = null,
            Action beforeDispatch = null,
            bool requireExactEntry = false
        )
        {
            try
            {
                var registrations = ReadSelectedLocalRegistrations(projectDir);
                var remaining = new Dictionary<string, JObject>(expected ?? registrations, StringComparer.Ordinal);
                if (
                    registrations.Count != remaining.Count
                    || registrations.Any(pair => !remaining.TryGetValue(pair.Key, out var old) || !JToken.DeepEquals(old, pair.Value))
                )
                    throw new InvalidOperationException("Local registration changed before configuration. Inspect it before retrying.");
                foreach (var name in registrations.Keys)
                {
                    var current = ReadSelectedLocalRegistrations(projectDir);
                    if (
                        current.Count != remaining.Count
                        || current.Any(pair =>
                            !remaining.TryGetValue(pair.Key, out var old)
                            || (requireExactEntry ? old.ToString(Formatting.None) != pair.Value.ToString(Formatting.None) : !JToken.DeepEquals(old, pair.Value))
                        )
                    )
                        throw new InvalidOperationException("Local registration changed during configuration. Inspect it before retrying.");
                    beforeDispatch?.Invoke();
                    if (!RunCli(claudePath, $"mcp remove --scope local {name}", projectDir, out _, out _, 5000, pathPrepend))
                        throw new InvalidOperationException(
                            "Claude CLI could not remove the selected local registration. Other scopes were preserved; check configuration permissions and retry."
                        );
                    remaining.Remove(name);
                }
                hasSelectedLocalRegistration = ReadSelectedLocalRegistrations(projectDir).Count > 0;
                if (hasSelectedLocalRegistration)
                    throw new InvalidOperationException("Claude CLI returned success but the selected local registration remains. Review it before retrying.");
            }
            catch (Exception error)
            {
                client.SetStatus(McpStatus.Error, error.Message);
                throw;
            }
        }

        private Dictionary<string, JObject> ReadSelectedLocalRegistrations(string projectDir)
        {
            var result = new Dictionary<string, JObject>(StringComparer.Ordinal);
            string path = capturedUserConfigPath ?? GetUserConfigPath();
            GuardedFileSystem.CheckPath(path);
            if (!File.Exists(path))
                return result;
            var projects = JObject.Parse(File.ReadAllText(path))["projects"] as JObject;
            if (projects == null)
                return result;
            string selected = NormalizePath(LocalRegistrationRoot(projectDir));
            var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var project in projects.Properties())
            {
                if (!string.Equals(NormalizePath(Path.GetFullPath(project.Name)), selected, comparison))
                    continue;
                if (project.Value?["mcpServers"] == null)
                    continue;
                if (!(project.Value["mcpServers"] is JObject servers))
                    throw new FormatException("Claude Code mcpServers must be an object.");
                foreach (var server in servers.Properties())
                {
                    if (!string.Equals(server.Name, "UnityMCP", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!(server.Value is JObject entry))
                        throw new FormatException("Claude Code registration must be an object.");
                    if (result.TryGetValue(server.Name, out var previous) && !JToken.DeepEquals(previous, entry))
                        throw new InvalidOperationException("Conflicting local path variants require manual review before changing this registration.");
                    result[server.Name] = entry;
                }
            }
            return result;
        }

        internal static string BuildStdioRegistrationArguments(
            string executable,
            IEnumerable<string> fromArguments,
            string packageName,
            string devFlags,
            string profile
        )
        {
            return ClaudeHttpAuth.BuildRegistrationArguments(BuildStdioRegistrationEntry(executable, fromArguments, packageName, devFlags, profile));
        }

        private static JObject BuildStdioRegistrationEntry(
            string executable,
            IEnumerable<string> fromArguments,
            string packageName,
            string devFlags,
            string profile
        )
        {
            var arguments = AssetPathUtility.UvxArgumentPrefix(executable);
            // These flags are generated internally and contain no path data.
            arguments.AddRange((devFlags ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            arguments.AddRange(fromArguments);
            arguments.Add(packageName);
            arguments.AddRange(StartupToolProfile.Arguments(profile));
            return new JObject
            {
                ["type"] = "stdio",
                ["command"] = executable,
                ["args"] = new JArray(arguments),
            };
        }

        internal static IList<string> DecodeLegacyFromArguments(string arguments)
        {
            if (string.IsNullOrEmpty(arguments))
                return Array.Empty<string>();
            // Compatibility for the public captured-values API's generated format only.
            // Match the editable form first so embedded quotes/backslashes remain literal data.
            const string prefix = "^--python \"(?<python>>=3\\.11)\" --from \"(?<source>.*)\"";
            var match = System.Text.RegularExpressions.Regex.Match(arguments, prefix + " --with-editable \"\\k<source>\"$");
            bool editable = match.Success;
            if (!editable)
                match = System.Text.RegularExpressions.Regex.Match(arguments, prefix + "$");
            if (!match.Success)
                throw new ArgumentException(
                    "Expected generated --python/--from arguments. Pass structured capturedFromArguments for custom arguments.",
                    nameof(arguments)
                );
            var result = new List<string> { "--python", match.Groups["python"].Value, "--from", match.Groups["source"].Value };
            if (editable)
                result.AddRange(new[] { "--with-editable", match.Groups["source"].Value });
            return result;
        }

        private string BuildHttpRegistrationArguments(
            string projectDir,
            string claudePath,
            string httpUrl,
            bool remote,
            string apiKey,
            out JObject expectedEntry
        )
        {
            // Validate capability/configuration before the CLI removal path can change existing registrations.
            if (!remote && !ClaudeHttpAuth.SupportsHeadersHelper(claudePath))
            {
                throw new InvalidOperationException(ClaudeHttpAuth.UnsupportedMessage);
            }
            var existing = GetExistingConfigForRegistration(projectDir);
            if (!remote)
            {
                expectedEntry = ClaudeHttpAuth.BuildLocalEntry(httpUrl, claudePath, existing);
                return ClaudeHttpAuth.BuildRegistrationArguments(expectedEntry);
            }
            // Share add-json encoding with local registration: npm batch shims must never parse
            // URL queries or static header values as cmd.exe syntax. Remote needs no helper probe.
            expectedEntry = ClaudeHttpAuth.BuildRemoteEntry(httpUrl, apiKey);
            return ClaudeHttpAuth.BuildRegistrationArguments(expectedEntry);
        }

        private JObject GetExistingConfigForRegistration(string projectDir)
        {
            JObject existing = null;
            foreach (var entry in ReadSelectedLocalRegistrations(projectDir).Values)
            {
                ClaudeHttpAuth.EnsureManagedAuthentication(entry);
                if (existing == null)
                    existing = entry;
            }
            return existing;
        }

        /// <summary>
        /// Extracts the package source (--from argument value) from claude mcp get output.
        /// The output format includes args like: --from "mcpforunityserver==9.0.1"
        /// </summary>
        private static string ExtractPackageSourceFromCliOutput(string cliOutput)
        {
            if (string.IsNullOrEmpty(cliOutput))
                return null;

            // Look for --from followed by the package source
            // The CLI output may have it quoted or unquoted
            int fromIndex = cliOutput.IndexOf("--from", StringComparison.OrdinalIgnoreCase);
            if (fromIndex < 0)
                return null;

            // Move past "--from" and any whitespace
            int startIndex = fromIndex + 6;
            while (startIndex < cliOutput.Length && char.IsWhiteSpace(cliOutput[startIndex]))
                startIndex++;

            if (startIndex >= cliOutput.Length)
                return null;

            // Check if value is quoted
            char quoteChar = cliOutput[startIndex];
            if (quoteChar == '"' || quoteChar == '\'')
            {
                startIndex++;
                int endIndex = cliOutput.IndexOf(quoteChar, startIndex);
                if (endIndex > startIndex)
                    return cliOutput.Substring(startIndex, endIndex - startIndex);
            }
            else
            {
                // Unquoted - read until whitespace or end of line
                int endIndex = startIndex;
                while (endIndex < cliOutput.Length && !char.IsWhiteSpace(cliOutput[endIndex]))
                    endIndex++;

                if (endIndex > startIndex)
                    return cliOutput.Substring(startIndex, endIndex - startIndex);
            }

            return null;
        }

        /// <summary>
        /// Reads Claude Code configuration from both local-scope (.claude/mcp.json in the project)
        /// and user-scope (~/.claude.json). Local scope takes precedence, matching Claude Code's
        /// own config resolution order.
        /// This is much faster than running `claude mcp list` which does health checks on all servers.
        /// </summary>
        private (JObject serverConfig, string error) ReadClaudeCodeConfig(string projectDir)
        {
            try
            {
                // Current CLI precedence: local entries in .claude.json, project .mcp.json, then user entries.
                var local = ReadUserScopeConfig(projectDir);
                if (local.serverConfig != null || local.error != null)
                {
                    return local;
                }
                var project = ReadProjectScopeConfig(projectDir);
                if (project.serverConfig != null || project.error != null)
                {
                    return project;
                }
                var user = ReadUserScopeConfig(projectDir, userOnly: true);
                if (user.serverConfig != null || user.error != null)
                {
                    return user;
                }
                return ReadLocalScopeConfig(projectDir);
            }
            catch (Exception ex)
            {
                return (null, $"Error reading Claude config: {ex.Message}");
            }
        }

        /// <summary>
        /// Reads the legacy {projectDir}/.claude/mcp.json location as a migration fallback.
        /// </summary>
        private static (JObject serverConfig, string error) ReadLocalScopeConfig(string projectDir)
        {
            try
            {
                if (string.IsNullOrEmpty(projectDir))
                    return (null, null);

                string localConfigPath = Path.Combine(projectDir, ".claude", "mcp.json");
                if (!File.Exists(localConfigPath))
                    return (null, null);

                string json = File.ReadAllText(localConfigPath);
                var config = JObject.Parse(json);
                return (FindUnityServer(config["mcpServers"]), null);
            }
            catch (Exception ex)
            {
                return (null, $"Error reading local Claude config: {ex.Message}");
            }
        }

        private static (JObject serverConfig, string error) ReadProjectScopeConfig(string projectDir)
        {
            try
            {
                var directory = string.IsNullOrEmpty(projectDir) ? null : new DirectoryInfo(projectDir);
                while (directory != null)
                {
                    string configPath = Path.Combine(directory.FullName, ".mcp.json");
                    if (File.Exists(configPath))
                    {
                        var config = JObject.Parse(File.ReadAllText(configPath));
                        return (FindUnityServer(config["mcpServers"]), null);
                    }
                    string gitPath = Path.Combine(directory.FullName, ".git");
                    if (Directory.Exists(gitPath) || File.Exists(gitPath))
                    {
                        break;
                    }
                    directory = directory.Parent;
                }
                return (null, null);
            }
            catch (Exception ex)
            {
                return (null, $"Error reading project Claude config: {ex.Message}");
            }
        }

        private static JObject FindUnityServer(JToken token)
        {
            if (token == null)
            {
                return null;
            }
            if (!(token is JObject servers))
            {
                throw new FormatException("Claude Code mcpServers must be an object.");
            }
            foreach (var server in servers.Properties())
            {
                if (string.Equals(server.Name, "UnityMCP", StringComparison.OrdinalIgnoreCase))
                {
                    return server.Value as JObject ?? throw new FormatException("Claude Code UnityMCP registration must be an object.");
                }
            }
            return null;
        }

        /// <summary>
        /// Reads current local registrations from .claude.json's projects section, or its user-level entry.
        /// </summary>
        private (JObject serverConfig, string error) ReadUserScopeConfig(string projectDir, bool userOnly = false)
        {
            try
            {
                string configPath = capturedUserConfigPath ?? GetUserConfigPath();

                if (!File.Exists(configPath))
                    return (null, null);

                string configJson = File.ReadAllText(configPath);
                var config = JObject.Parse(configJson);
                if (userOnly)
                {
                    return (FindUnityServer(config["mcpServers"]), null);
                }

                var projects = config["projects"] as JObject ?? new JObject();

                // Build a dictionary of normalized paths for quick lookup.
                // Duplicate keys (forward/backslash variants of the same path)
                // are merged by preferring the entry that actually carries a
                // UnityMCP registration: JSON property order is not correlated
                // with recency across variants, so blind last-entry-wins lets a
                // stale variant without mcpServers shadow a real registration
                // and CheckStatus reports NotConfigured despite a working
                // `claude mcp add --scope local` setup.
                var normalizedProjects = new Dictionary<string, JObject>(
                    RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
                );
                foreach (var project in projects.Properties())
                {
                    string normalizedPath = NormalizePath(project.Name);
                    var value = project.Value as JObject;
                    if (!normalizedProjects.TryGetValue(normalizedPath, out var existing) || RegistrationRank(value) >= RegistrationRank(existing))
                    {
                        normalizedProjects[normalizedPath] = value;
                    }
                }

                string selected = NormalizePath(LocalRegistrationRoot(projectDir));
                if (normalizedProjects.TryGetValue(selected, out var owner) && FindUnityServer(owner?["mcpServers"]) is JObject registration)
                    return (registration, null);

                // Display older exact-folder/parent entries without authorizing a CLI removal
                // or automatic refresh at a different scope.
                return (FindUnityServerFromWalk(normalizedProjects, NormalizePath(Path.GetFullPath(projectDir))), null);
            }
            catch (Exception ex)
            {
                return (null, $"Error reading user Claude config: {ex.Message}");
            }
        }

        internal static string GetUserConfigPath()
        {
            string configDirectory = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrWhiteSpace(configDirectory))
            {
                configDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            return Path.Combine(configDirectory, ".claude.json");
        }

        /// <summary>
        /// Walks up from startDir (normalized) looking for a project entry with
        /// a UnityMCP registration. Stops at the first project entry found even
        /// if it lacks UnityMCP (a configured project boundary).
        /// </summary>
        private static JObject FindUnityServerFromWalk(Dictionary<string, JObject> normalizedProjects, string startDir)
        {
            string currentDir = startDir;
            while (!string.IsNullOrEmpty(currentDir))
            {
                if (normalizedProjects.TryGetValue(currentDir, out var projectConfig))
                {
                    // Found the project but no UnityMCP - don't continue walking up
                    return FindUnityServer(projectConfig?["mcpServers"]);
                }

                // Move up one directory
                int lastSlash = currentDir.LastIndexOf('/');
                if (lastSlash <= 0)
                    break;
                currentDir = currentDir.Substring(0, lastSlash);
            }
            return null;
        }

        internal static bool TryLocalRegistrationRoot(string projectDir, out string registrationRoot, out string reason)
        {
            try
            {
                registrationRoot = LocalRegistrationRoot(projectDir);
                reason = null;
                return true;
            }
            catch (Exception error)
                when (error
                        is IOException
                            or UnauthorizedAccessException
                            or InvalidOperationException
                            or ArgumentException
                            or NotSupportedException
                            or System.Security.SecurityException
                )
            {
                registrationRoot = null;
                reason = "Registration directory unavailable. Select a readable project directory without symbolic links or junctions.";
                return false;
            }
        }

        internal static string LocalRegistrationRoot(string projectDir)
        {
            var selected = new DirectoryInfo(Path.GetFullPath(projectDir));
            for (var directory = selected; directory != null; directory = directory.Parent)
            {
                string marker = Path.Combine(directory.FullName, ".git");
                if (Directory.Exists(marker))
                    return directory.FullName;
                if (!File.Exists(marker))
                    continue;
                string line = File.ReadAllText(GuardedFileSystem.CheckPath(marker)).Trim();
                if (line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    string path = line.Substring("gitdir:".Length).Trim();
                    var admin = new DirectoryInfo(Path.GetFullPath(Path.Combine(directory.FullName, path)));
                    if (admin.Parent?.Name == "worktrees" && admin.Parent.Parent?.Name == ".git" && admin.Parent.Parent.Parent != null)
                        return admin.Parent.Parent.Parent.FullName;
                }
                // A submodule or an unrelated gitdir pointer is its own boundary.
                return directory.FullName;
            }
            return selected.FullName;
        }

        /// <summary>
        /// Ranks a ~/.claude.json project entry for duplicate-key merging:
        /// 2 = has a UnityMCP registration, 1 = has other mcpServers, 0 = none.
        /// </summary>
        private static int RegistrationRank(JObject projectConfig)
        {
            if (!(projectConfig?["mcpServers"] is JObject servers))
                return 0;
            foreach (var server in servers.Properties())
            {
                if (string.Equals(server.Name, "UnityMCP", StringComparison.OrdinalIgnoreCase))
                    return 2;
            }
            return servers.HasValues ? 1 : 0;
        }

        /// <summary>
        /// Normalizes a file path for comparison (handles forward/back slashes, trailing slashes).
        /// </summary>
        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            // Replace backslashes with forward slashes and remove trailing slashes
            return path.Replace('\\', '/').TrimEnd('/');
        }

        /// <summary>
        /// Extracts the package source from Claude Code JSON config.
        /// For stdio servers, this is in the args array after "--from".
        /// </summary>
        private static string ExtractPackageSourceFromConfig(JObject serverConfig)
        {
            if (serverConfig == null)
                return null;

            var args = serverConfig["args"] as JArray;
            if (args == null)
                return null;

            // Look for --from argument (either "--from VALUE" or "--from=VALUE" format)
            bool foundFrom = false;
            foreach (var arg in args)
            {
                string argStr = arg?.ToString();
                if (argStr == null)
                    continue;

                if (foundFrom)
                {
                    // This is the package source following --from
                    return argStr;
                }

                if (argStr == "--from")
                {
                    foundFrom = true;
                }
                else if (argStr.StartsWith("--from=", StringComparison.OrdinalIgnoreCase))
                {
                    // Handle --from=VALUE format
                    return argStr.Substring(7).Trim('"', '\'');
                }
            }

            return null;
        }
    }
}
