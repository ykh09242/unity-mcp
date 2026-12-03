using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Security;
using MCPForUnity.Editor.Services.Server;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Service for managing MCP server lifecycle
    /// </summary>
    public class ServerManagementService
        : IServerManagementService,
            IAsyncLocalHttpServerProbe,
            ILocalHttpServerStatus,
            IPendingLocalHttpLaunch,
            ILocalHttpLaunchDiagnostics,
            IOtherLocalHttpLaunch
    {
        private readonly IProcessDetector _processDetector;
        private readonly IPidFileManager _pidFileManager;
        private readonly IServerCommandBuilder _commandBuilder;
        private readonly ITerminalLauncher _terminalLauncher;
        private readonly Func<Uri, string, (bool Accepted, string Error)> _shutdownRequester;
        private Func<Uri, CancellationToken, Task<(bool Occupied, string ServerId)>> _probeEndpoint = ProbeEndpointAsync;
        private static readonly HttpClient HealthClient = new(
            new HttpClientHandler
            {
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
            }
        )
        {
            Timeout = TimeSpan.FromSeconds(1),
            MaxResponseContentBufferSize = 16 * 1024,
        };
        private string _probeUrl;
        private Task<LocalHttpServerState> _probeTask;
        private CancellationTokenSource _probeCancellation;
        private (string ServerId, string LaunchToken, int Pid, DateTime CheckedAt, bool Owned) _listenerIdentity;

        /// <summary>Actionable explanation of the last refused or failed stop. Never contains credentials.</summary>
        public string LastStopFailure { get; private set; }

        private System.Diagnostics.Process _lastLaunchedProcess;
        private const string LaunchLogOwnerKey = "MCPForUnity.LocalHttpLaunchLogOwner";
        private string _lastLaunchEndpoint;
        private string _lastLaunchToken;
        private bool _lastLaunchHasLog;
        private (string Endpoint, string Reason, string Log) _lastLaunchFailure;
        private static readonly Regex LaunchLogCredential = new(
            @"\b(Authorization|X-API-Key|X-Unity-MCP-Token)([""']?\s*[:=][ \t]*)[^\r\n]+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100)
        );

        /// <summary>
        /// Creates a new ServerManagementService with default dependencies.
        /// </summary>
        public ServerManagementService()
            : this(null, null, null, null, null) { }

        /// <summary>
        /// Creates a new ServerManagementService with injected dependencies (for testing).
        /// </summary>
        /// <param name="processDetector">Process detector implementation (null for default)</param>
        /// <param name="pidFileManager">PID file manager implementation (null for default)</param>
        /// <param name="processTerminator">Retained for constructor compatibility; stop never terminates processes</param>
        /// <param name="commandBuilder">Server command builder implementation (null for default)</param>
        /// <param name="terminalLauncher">Terminal launcher implementation (null for default)</param>
        /// <param name="shutdownRequester">Authenticated atomic shutdown request (null for default; failures leave the server running)</param>
        public ServerManagementService(
            IProcessDetector processDetector,
            IPidFileManager pidFileManager = null,
            IProcessTerminator processTerminator = null,
            IServerCommandBuilder commandBuilder = null,
            ITerminalLauncher terminalLauncher = null,
            Func<Uri, string, (bool Accepted, string Error)> shutdownRequester = null
        )
        {
            _processDetector = processDetector ?? new ProcessDetector();
            _pidFileManager = pidFileManager ?? new PidFileManager();
            _commandBuilder = commandBuilder ?? new ServerCommandBuilder();
            _terminalLauncher = terminalLauncher ?? new TerminalLauncher();
            _shutdownRequester = shutdownRequester ?? RequestAtomicShutdown;
        }

        private string QuoteIfNeeded(string s)
        {
            return _commandBuilder.QuoteIfNeeded(s);
        }

        private string NormalizeForMatch(string s)
        {
            return _processDetector.NormalizeForMatch(s);
        }

        private void ClearLocalServerPidTracking()
        {
            if (_pidFileManager is PidFileManager && TryGetLocalHttpServerHandshake(out var pidFile, out var token))
            {
                string gate = GetLaunchGatePath(pidFile, token);
                if (File.Exists(gate))
                    DeletePidFile(gate);
                if (File.Exists(gate + ".cancelled"))
                    DeletePidFile(gate + ".cancelled");
            }
            _pidFileManager.ClearTracking();
        }

        private string GetLaunchGatePath(string pidFile, string token) =>
            Path.Combine(Path.GetDirectoryName(pidFile) ?? string.Empty, "launch-" + _pidFileManager.ComputeShortHash(token) + ".pending");

        private void StoreLocalHttpServerHandshake(string pidFilePath, string instanceToken)
        {
            _pidFileManager.StoreHandshake(pidFilePath, instanceToken);
        }

        private bool TryGetLocalHttpServerHandshake(out string pidFilePath, out string instanceToken)
        {
            return _pidFileManager.TryGetHandshake(out pidFilePath, out instanceToken);
        }

        private string GetLocalHttpServerPidFilePath(int port)
        {
            return _pidFileManager.GetPidFilePath(port);
        }

        private bool TryReadPidFromPidFile(string pidFilePath, out int pid)
        {
            return _pidFileManager.TryReadPid(pidFilePath, out pid);
        }

        private bool TryProcessCommandLineContainsInstanceToken(int pid, string instanceToken, out bool containsToken)
        {
            containsToken = false;
            if (pid <= 1 || string.IsNullOrWhiteSpace(instanceToken))
                return false;
            var ownedPids = _pidFileManager as PidFileManager;
            DateTime? creationBefore = ownedPids?.GetProcessCreationUtc(pid);
            if (!_processDetector.TryGetProcessCommandLine(pid, out string args))
                return false;
            string expected = NormalizeForMatch("--unity-instance-token " + instanceToken);
            string normalized = NormalizeForMatch(args);
            int index = normalized.IndexOf(expected, StringComparison.Ordinal);
            int end = index + expected.Length;
            containsToken =
                index >= 0
                && (
                    end == normalized.Length
                    || normalized.Substring(end).StartsWith("--", StringComparison.Ordinal)
                    || normalized[end] == '"'
                    || normalized[end] == '\''
                );
            DateTime? creationAfter = creationBefore.HasValue ? ownedPids.GetProcessCreationUtc(pid) : null;
            if (creationBefore.HasValue && creationAfter != creationBefore)
            {
                containsToken = false;
                return false;
            }
            if (
                containsToken
                && creationBefore.HasValue
                && TryGetLocalHttpServerHandshake(out string pidFile, out string launchToken)
                && launchToken == instanceToken
                && TryReadPidFromPidFile(pidFile, out int recordedPid)
                && recordedPid == pid
                && TryGetPortFromPidFilePath(pidFile, out int port)
            )
                ownedPids.RememberOwnedServerCreation(pid, port, instanceToken, creationBefore.Value);
            return true;
        }

        private bool TryGetStoredLocalServerPid(int expectedPort, out int pid)
        {
            return _pidFileManager.TryGetStoredPid(expectedPort, out pid);
        }

        /// <summary>
        /// Clear the local uvx cache for the MCP server package
        /// </summary>
        /// <returns>True if successful, false otherwise</returns>
        public bool ClearUvxCache()
        {
            try
            {
                string uvxPath = MCPServiceLocator.Paths.GetUvxPath();
                string uvCommand = BuildUvPathFromUvx(uvxPath);

                // Get the package name
                string packageName = "mcp-for-unity";

                // Run uvx cache clean command
                string args = $"cache clean {packageName}";

                bool success;
                string stdout;
                string stderr;

                success = ExecuteUvCommand(uvCommand, args, out stdout, out stderr);

                if (success)
                {
                    McpLog.Info($"uv cache cleared successfully: {stdout}");
                    return true;
                }
                string combinedOutput = string.Join(
                    Environment.NewLine,
                    new[] { stderr, stdout }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())
                );

                string lockHint =
                    (!string.IsNullOrEmpty(combinedOutput) && combinedOutput.IndexOf("currently in-use", StringComparison.OrdinalIgnoreCase) >= 0)
                        ? "Another uv process may be holding the cache lock; wait a moment and try again or clear with '--force' from a terminal."
                        : string.Empty;

                if (string.IsNullOrEmpty(combinedOutput))
                {
                    combinedOutput = "Command failed with no output. Ensure uv is installed, on PATH, or set an override in Advanced Settings.";
                }

                McpLog.Error(
                    $"Failed to clear uv cache using '{uvCommand} {args}'. "
                        + $"Details: {combinedOutput}{(string.IsNullOrEmpty(lockHint) ? string.Empty : " Hint: " + lockHint)}"
                );
                return false;
            }
            catch (Exception ex)
            {
                McpLog.Error($"Error clearing uv cache: {ex.Message}");
                return false;
            }
        }

        private bool ExecuteUvCommand(string uvCommand, string args, out string stdout, out string stderr)
        {
            // Keep the resolved executable separate from its arguments. ExecPath also owns
            // Windows batch-shim compatibility; another shell would re-parse literal paths.
            return ExecPath.TryRun(uvCommand, args, Application.dataPath, out stdout, out stderr, 30000, GetPlatformSpecificPathPrepend());
        }

        private string BuildUvPathFromUvx(string uvxPath)
        {
            return _commandBuilder.BuildUvPathFromUvx(uvxPath);
        }

        private string GetPlatformSpecificPathPrepend()
        {
            return _commandBuilder.GetPlatformSpecificPathPrepend();
        }

        /// <summary>
        /// Start the local HTTP server headless (no terminal window), redirecting its
        /// stdout/stderr to Library/MCPForUnity/Logs/server-launch-{port}.log.
        /// Refuses occupied ports and validates the launch command before starting.
        /// </summary>
        public bool StartLocalHttpServer(bool quiet = false)
        {
            if (!TryPreparePreviousManagedLaunch(out string ownershipError))
            {
                McpLog.Warn("Cannot start local HTTP server: " + ownershipError);
                if (!quiet)
                    EditorUtility.DisplayDialog("Managed Server Launch Still Pending", ownershipError, "OK");
                return false;
            }

            string executable = null;
            string displayCommand = null;
            string error;
            IReadOnlyList<string> literalArguments = null;
            bool literalLaunch = _commandBuilder is ILiteralServerCommandBuilder && _terminalLauncher is ILiteralTerminalLauncher;
            // Keep the original command-string contracts for explicitly injected legacy adapters.
            // The production builder and launcher carry literal values all the way to the OS boundary.
            bool commandBuilt = literalLaunch
                ? ((ILiteralServerCommandBuilder)_commandBuilder).TryBuildLaunchCommand(out executable, out literalArguments, out error)
                : TryGetLocalHttpServerCommandParts(out executable, out _, out displayCommand, out error);
            if (!commandBuilt)
            {
                if (!quiet)
                {
                    EditorUtility.DisplayDialog(
                        "Cannot Start HTTP Server",
                        error ?? "The server command could not be constructed with the current settings.",
                        "OK"
                    );
                }
                return false;
            }

            // A listener may serve several projects. Starting this project must never
            // implicitly stop it; the explicit Stop action validates ownership first.

            // If the port is still occupied, don't start and explain why (avoid confusing "refusing to stop" warnings).
            try
            {
                string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
                if (Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri) && uri.Port > 0)
                {
                    var remaining = GetListeningProcessIdsForPort(uri.Port);
                    if (remaining.Count > 0)
                    {
                        if (!quiet)
                        {
                            EditorUtility.DisplayDialog(
                                "Port In Use",
                                $"Cannot start the local HTTP server because port {uri.Port} is already in use by PID(s): "
                                    + $"{string.Join(", ", remaining)}\n\n"
                                    + $"{ProductInfo.ProductName} will not terminate unrelated processes. Stop the owning process manually or change the HTTP URL.",
                                "OK"
                            );
                        }
                        return false;
                    }
                }
            }
            catch { }

            // Note: Dev mode cache-busting is handled by `uvx --no-cache --refresh` in the generated command.

            // Create a per-launch token + pidfile path so Stop can be deterministic without relying on port/PID heuristics.
            string baseUrlForPid = HttpEndpointUtility.GetLocalBaseUrl();
            Uri.TryCreate(baseUrlForPid, UriKind.Absolute, out var uriForPid);
            int portForPid = uriForPid?.Port ?? 0;
            string instanceToken = Guid.NewGuid().ToString("N");
            string pidFilePath = portForPid > 0 ? GetLocalHttpServerPidFilePath(portForPid) : null;
            bool cancellable = literalLaunch && pidFilePath != null && _terminalLauncher is ICancellableTerminalLauncher;
            if (cancellable)
                pidFilePath = Path.ChangeExtension(pidFilePath, _pidFileManager.ComputeShortHash(instanceToken) + ".pid");

            string launchCommand = displayCommand;
            var launchArguments = literalLaunch ? new List<string>(literalArguments) : null;
            if (!string.IsNullOrEmpty(pidFilePath))
            {
                if (literalLaunch)
                    launchArguments.AddRange(new[] { "--pidfile", pidFilePath, "--unity-instance-token", instanceToken });
                else
                    launchCommand = $"{displayCommand} --pidfile {QuoteIfNeeded(pidFilePath)} --unity-instance-token {instanceToken}";
            }

            // First-time-only confirmation. Subsequent launches (and the quiet auto-start path) skip the dialog.
            if (!quiet && !EditorPrefs.GetBool(EditorPrefKeys.HttpServerLaunchConfirmed, false))
            {
                if (
                    !EditorUtility.DisplayDialog(
                        "Start Local HTTP Server",
                        "Start the local MCP server in the background?\n\n"
                            + "It launches headless (no terminal window) and logs progress to the Unity Console. "
                            + "This confirmation is shown only once.",
                        "Start",
                        "Cancel"
                    )
                )
                {
                    return false;
                }
                try
                {
                    EditorPrefs.SetBool(EditorPrefKeys.HttpServerLaunchConfirmed, true);
                }
                catch { }
            }

            string launchLog = portForPid > 0 ? GetLocalHttpServerLaunchLogPath(portForPid) : null;
            string gate = cancellable ? GetLaunchGatePath(pidFilePath, instanceToken) : null;
            _lastLaunchEndpoint = baseUrlForPid;
            _lastLaunchToken = instanceToken;
            _lastLaunchHasLog = false;
            if (string.Equals(_lastLaunchFailure.Endpoint, baseUrlForPid, StringComparison.Ordinal))
                _lastLaunchFailure = default;

            try
            {
                // Clear any stale handshake state from prior launches.
                ClearLocalServerPidTracking();
                _lastLaunchedProcess = null;

                // Best-effort: delete stale pidfile if it exists.
                try
                {
                    if (!string.IsNullOrEmpty(pidFilePath) && File.Exists(pidFilePath))
                    {
                        DeletePidFile(pidFilePath);
                    }
                }
                catch { }

                // Truncate the launch log so the tail always reflects the current launch.
                if (!string.IsNullOrEmpty(launchLog))
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(launchLog));
                        File.WriteAllText(launchLog, string.Empty);
                        _lastLaunchHasLog = true;
                    }
                    catch { }
                }

                McpLog.Info("Starting local HTTP server… (first run may take a minute while dependencies install)");

                // Launch the server headless (no terminal window); stdout+stderr go to the launch log.
                string effectiveLog = launchLog ?? Path.Combine(Path.GetTempPath(), "mcp-for-unity-server-launch.log");
                var startInfo =
                    gate != null ? ((ICancellableTerminalLauncher)_terminalLauncher).CreateManagedStartInfo(executable, launchArguments, effectiveLog, gate)
                    : literalLaunch ? ((ILiteralTerminalLauncher)_terminalLauncher).CreateHeadlessProcessStartInfo(executable, launchArguments, effectiveLog)
                    : CreateHeadlessProcessStartInfo(launchCommand, effectiveLog);

                // The headless shell is not a login shell, so it does not inherit the user's
                // profile PATH (on macOS, GUI-launched Unity has a minimal PATH). Prepend the
                // platform uv/uvx locations so a bare `uvx`/`uv` resolves the same way the old
                // terminal (login shell) launch did.
                string extraPathPrepend = GetPlatformSpecificPathPrepend();
                if (!string.IsNullOrEmpty(extraPathPrepend))
                {
                    string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                    ExecPath.SetPathVariable(
                        startInfo,
                        string.IsNullOrEmpty(currentPath) ? extraPathPrepend : (extraPathPrepend + Path.PathSeparator + currentPath)
                    );
                }

                if (gate != null)
                {
                    using var marker = new FileStream(gate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }
                _lastLaunchedProcess = System.Diagnostics.Process.Start(startInfo);
                if (_lastLaunchedProcess == null)
                    throw new InvalidOperationException("The server launcher did not return a process handle.");
                if (!string.IsNullOrEmpty(pidFilePath))
                {
                    StoreLocalHttpServerHandshake(pidFilePath, instanceToken);
                    // The launcher owns the bootstrap period before Python writes its PID.
                    if (_pidFileManager is PidFileManager ownedPids)
                        ownedPids.StoreOwnedLaunchProcess(_lastLaunchedProcess, portForPid, instanceToken);
                    if (_lastLaunchHasLog)
                        SessionState.SetString(LaunchLogOwnerKey, GetLaunchLogOwner(instanceToken, baseUrlForPid));
                }
                return true;
            }
            catch (Exception ex)
            {
                if (gate != null && _lastLaunchedProcess == null)
                    DeletePidFile(gate);
                string detail = RedactLaunchLog(ex.Message, instanceToken);
                _lastLaunchFailure = (baseUrlForPid, "The local HTTP server launcher could not start.", GetRedactedLaunchLog(baseUrlForPid));
                McpLog.Error($"Failed to start server: {detail}");
                if (!quiet)
                {
                    EditorUtility.DisplayDialog("Error", $"Failed to start server: {detail}", "OK");
                }
                return false;
            }
        }

        public PendingLaunchState GetPendingLaunchState(string localUrl)
        {
            if (
                !IsLocalUrl(localUrl)
                || !Uri.TryCreate(localUrl, UriKind.Absolute, out var uri)
                || !TryGetLocalHttpServerHandshake(out string pidFile, out string token)
                || !TryGetPortFromPidFilePath(pidFile, out int port)
                || port != uri.Port
            )
                return PendingLaunchState.None;
            try
            {
                bool serverKnown = TryReadPidFromPidFile(pidFile, out int serverPid) && serverPid > 1;
                if (!(_pidFileManager is PidFileManager pids) || !pids.TryGetOwnedLaunchProcess(port, token, out int pid))
                    return !serverKnown || IsTrackedProcessPossiblyAlive(serverPid, port, token, launcher: false)
                        ? PendingLaunchState.Waiting
                        : PendingLaunchState.None;
                if (!IsTrackedProcessPossiblyAlive(pid, port, token, launcher: true))
                    return serverKnown && IsTrackedProcessPossiblyAlive(serverPid, port, token, launcher: false)
                        ? PendingLaunchState.Waiting
                        : PendingLaunchState.None;
                string gate = GetLaunchGatePath(pidFile, token);
                if (
                    pid == GetCurrentProcessIdSafe()
                    || !pids.TryGetLauncherCreation(pid, port, token, out long creation)
                    || pids.GetProcessCreationUtc(pid)?.Ticks != creation
                )
                    return PendingLaunchState.Waiting;
                if (File.Exists(gate + ".cancelled"))
                    return PendingLaunchState.Cancelling;
                if (
                    !File.Exists(gate)
                    || (!serverKnown && File.Exists(pidFile))
                    || (serverKnown && !VerifyInitializingServer(pids, gate, port, serverPid, token))
                )
                    return PendingLaunchState.Waiting;
                return PendingLaunchState.Cancellable;
            }
            catch
            {
                return PendingLaunchState.Waiting;
            }
        }

        private (string Endpoint, string Identity) GetTrackedEndpoint()
        {
            if (!TryGetLocalHttpServerHandshake(out string pidFile, out string token) || !TryGetPortFromPidFilePath(pidFile, out int port))
                return default;
            string identity = _pidFileManager.ComputeShortHash(token);
            string stored = SessionState.GetString(LaunchLogOwnerKey, "");
            string prefix = identity + "|";
            string endpoint =
                token == _lastLaunchToken ? _lastLaunchEndpoint
                : stored.StartsWith(prefix, StringComparison.Ordinal) ? stored.Substring(prefix.Length)
                : null;
            if (!IsLocalUrl(endpoint) || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Port != port)
                endpoint = "http://127.0.0.1:" + port;
            return (endpoint, identity);
        }

        async Task<OtherLocalLaunch> IOtherLocalHttpLaunch.InspectOtherLaunchAsync(string selectedUrl)
        {
            var tracked = GetTrackedEndpoint();
            if (tracked.Endpoint == null || tracked.Endpoint == selectedUrl)
                return default;
            var pending = GetPendingLaunchState(tracked.Endpoint);
            if (pending == PendingLaunchState.None)
                return default;
            // Inspecting the previous launch must not cancel the selected endpoint's active probe.
            bool ready =
                pending == PendingLaunchState.Waiting
                && await InspectAsync(new Uri(tracked.Endpoint), CancellationToken.None) == LocalHttpServerState.OwnedServer;
            return tracked == GetTrackedEndpoint() ? new OtherLocalLaunch(tracked.Endpoint, tracked.Identity, pending, ready) : default;
        }

        Task<bool> IOtherLocalHttpLaunch.RetireOtherLaunchAsync(OtherLocalLaunch launch)
        {
            if (launch.Endpoint == null || GetTrackedEndpoint() != (launch.Endpoint, launch.Identity))
                return Task.FromResult(false);
            if (launch.Ready)
                return Task.FromResult(StopLocalHttpServerInternal(quiet: true, endpointOverride: launch.Endpoint));
            return CancelPendingLaunchAsync(launch.Endpoint);
        }

        private bool VerifyInitializingServer(PidFileManager pids, string gate, int port, int pid, string token, bool recheckToken = false)
        {
            if (!TryReadPidFromPidFile(gate, out int recorded) || recorded != pid || pid == GetCurrentProcessIdSafe())
                return false;
            if (recheckToken || !pids.HasOwnedServerCreation(pid, port, token))
            {
                if (!TryProcessCommandLineContainsInstanceToken(pid, token, out bool matches) || !matches)
                    return false;
            }
            return pids.MatchesServerCreation(pid, port, token);
        }

        public async Task<bool> CancelPendingLaunchAsync(string localUrl)
        {
            try
            {
                var state = GetPendingLaunchState(localUrl);
                if (
                    (state != PendingLaunchState.Cancellable && state != PendingLaunchState.Cancelling)
                    || !TryGetLocalHttpServerHandshake(out string pidFile, out string token)
                    || !TryGetPortFromPidFilePath(pidFile, out int port)
                    || port != new Uri(localUrl).Port
                    || !(_pidFileManager is PidFileManager pids)
                    || !pids.TryGetOwnedLaunchProcess(port, token, out int pid)
                    || !pids.TryGetLauncherCreation(pid, port, token, out long creation)
                    || pid <= 1
                    || pid == GetCurrentProcessIdSafe()
                )
                    return false;
                string gate = GetLaunchGatePath(pidFile, token);
                if (
                    state == PendingLaunchState.Cancellable
                    && File.Exists(pidFile)
                    && (!TryReadPidFromPidFile(pidFile, out int serverPid) || !VerifyInitializingServer(pids, gate, port, serverPid, token, recheckToken: true))
                )
                    return false;
                return await Task.Run(() => CancelVerifiedBootstrap(state, pid, creation, gate));
            }
            catch
            {
                // A concurrent server claim, process exit or access failure needs a fresh observation.
                return false;
            }
        }

        private static bool CancelVerifiedBootstrap(PendingLaunchState state, int pid, long creation, string gate)
        {
            // Hold the exact OS process during revalidation and dispatch. On Windows this also pins
            // the PID against reuse until taskkill finishes inspecting this launcher's descendants.
            using var process = System.Diagnostics.Process.GetProcessById(pid);
#if UNITY_EDITOR_WIN
            _ = process.Handle;
#endif
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != creation)
                return false;
            if (state == PendingLaunchState.Cancellable)
            {
#if UNITY_EDITOR_WIN
                File.Move(gate, gate + ".cancelled");
#else
                // rename(2) and Python unlink(2) compete for the same directory entry.
                // A copy/link followed by an unlink cannot provide that exclusion.
                if (RenameLaunchGate(gate, gate + ".cancelled") != 0)
                    return false;
#endif
            }
#if UNITY_EDITOR_WIN
            using var stop = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                    Arguments = $"/F /T /PID {pid}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                }
            );
            if (stop == null)
                return false;
            stop.WaitForExit();
            if (stop.ExitCode != 0 && !process.HasExited)
                return false;
#endif
            return true;
        }

#if !UNITY_EDITOR_WIN
        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "rename")]
        private static extern int RenameLaunchGate(string source, string destination);
#endif

        private bool TryPreparePreviousManagedLaunch(out string error)
        {
            error = null;
            try
            {
                bool launcherHandleExited = false;
                if (_lastLaunchedProcess != null)
                {
                    if (!_lastLaunchedProcess.HasExited)
                    {
                        error = "The previous managed launcher is still running. Wait for startup or shutdown to finish before starting again.";
                        return false;
                    }
                    launcherHandleExited = true;
                }
                if (!TryGetLocalHttpServerHandshake(out string previousPidFile, out string previousToken))
                    return true;
                if (!TryGetPortFromPidFilePath(previousPidFile, out int previousPort))
                {
                    error = "The previous managed launch identity has an invalid port. Its exit cannot be verified; inspect its owning launch before retrying.";
                    return false;
                }

                bool serverPidKnown = TryReadPidFromPidFile(previousPidFile, out int serverPid) && serverPid > 1;
                if (serverPidKnown && IsTrackedProcessPossiblyAlive(serverPid, previousPort, previousToken, launcher: false))
                {
                    error = "The previous managed server process is still running. Wait for startup or shutdown to finish before starting again.";
                    return false;
                }
                int launcherPid = 0;
                bool launcherPidKnown =
                    _pidFileManager is PidFileManager ownedPids && ownedPids.TryGetOwnedLaunchProcess(previousPort, previousToken, out launcherPid);
                if (launcherPidKnown && IsTrackedProcessPossiblyAlive(launcherPid, previousPort, previousToken, launcher: true))
                {
                    error = "The previous managed launcher is still running. Wait for startup or shutdown to finish before starting again.";
                    return false;
                }
                if (!serverPidKnown && !launcherPidKnown && !launcherHandleExited)
                {
                    error =
                        "The previous managed launch has no readable server PID or matching launcher record. Its exit cannot be verified. "
                        + "Let startup finish, or restore its PID file after inspecting the owning process before retrying.";
                    return false;
                }

                // A free port alone does not prove exit. Clear only after all
                // known owned processes are gone, including a pre-bind launcher.
                DeletePidFile(previousPidFile);
                ClearLocalServerPidTracking();
                _lastLaunchedProcess = null;
                return true;
            }
            catch
            {
                error = "The previous managed launch could not be inspected. Its ownership is preserved; check process-query permissions before retrying.";
                return false;
            }
        }

        private bool IsOwnedLauncherExitConfirmed(string pidFilePath, string instanceToken)
        {
            try
            {
                if (_lastLaunchedProcess != null && !_lastLaunchedProcess.HasExited)
                    return false;
                if (
                    TryGetPortFromPidFilePath(pidFilePath, out int port)
                    && _pidFileManager is PidFileManager ownedPids
                    && ownedPids.TryGetOwnedLaunchProcess(port, instanceToken, out int launcherPid)
                )
                    return !IsTrackedProcessPossiblyAlive(launcherPid, port, instanceToken, launcher: true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool IsTrackedProcessPossiblyAlive(int pid, int port, string instanceToken, bool launcher) =>
            _processDetector.ProcessExists(pid)
            && !(_pidFileManager is PidFileManager ownedPids && ownedPids.HasProcessCreationMismatch(pid, port, instanceToken, launcher));

        /// <summary>
        /// Stop only this project's managed, idle HTTP server after identity verification.
        /// </summary>
        public bool StopLocalHttpServer()
        {
            return StopLocalHttpServerInternal(quiet: false);
        }

        public bool StopManagedLocalHttpServer()
        {
            if (!TryGetLocalHttpServerHandshake(out var pidFilePath, out _))
            {
                return RefuseStop("This project has no managed local server launch identity.", quiet: true);
            }

            int port = 0;
            if (!TryGetPortFromPidFilePath(pidFilePath, out port) || port <= 0)
            {
                string baseUrl = HttpEndpointUtility.GetLocalBaseUrl();
                if (IsLocalUrl(baseUrl) && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Port > 0)
                {
                    port = uri.Port;
                }
            }

            if (port <= 0)
            {
                return RefuseStop("The managed local server port could not be determined.", quiet: true);
            }

            return StopLocalHttpServerInternal(quiet: true, portOverride: port, allowNonLocalUrl: true);
        }

        public bool IsLocalHttpServerRunning()
        {
            try
            {
                string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
                if (!IsLocalUrl(httpUrl))
                {
                    return false;
                }

                if (!Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri) || uri.Port <= 0)
                {
                    return false;
                }

                int port = uri.Port;

                // Handshake path: if we have a pidfile+token and the PID is still the listener, treat as running.
                if (
                    TryGetLocalHttpServerHandshake(out var pidFilePath, out var instanceToken)
                    && TryReadPidFromPidFile(pidFilePath, out var pidFromFile)
                    && pidFromFile > 0
                )
                {
                    var pidsNow = GetListeningProcessIdsForPort(port);
                    if (pidsNow.Contains(pidFromFile))
                    {
                        // The PID file alone does not establish a creation identity after reload.
                        // A verified launch token and stable creation reads can preserve one for recovery.
                        if (_pidFileManager is PidFileManager ownedPids && !ownedPids.HasOwnedServerCreation(pidFromFile, port, instanceToken))
                            TryProcessCommandLineContainsInstanceToken(pidFromFile, instanceToken, out _);
                        return true;
                    }
                }

                var pids = GetListeningProcessIdsForPort(port);
                if (pids.Count == 0)
                {
                    return false;
                }

                // Strong signal: stored PID is still the listener.
                if (TryGetStoredLocalServerPid(port, out int storedPid) && storedPid > 0)
                {
                    if (pids.Contains(storedPid))
                    {
                        return true;
                    }
                }

                // Best-effort: if anything listening looks like our server, treat as running.
                foreach (var pid in pids)
                {
                    if (pid <= 0)
                        continue;
                    if (LooksLikeMcpServerProcess(pid))
                    {
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        public bool IsLocalHttpServerReachable()
        {
            try
            {
                string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
                if (!IsLocalUrl(httpUrl))
                {
                    return false;
                }

                if (!Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri) || uri.Port <= 0)
                {
                    return false;
                }

                // 250ms, not 50ms: on a machine busy with test runs or domain reloads a 50ms
                // connect wait produces false "server gone" readings that tore down healthy
                // sessions via the orphaned-session detector (#1207).
                return TryConnectToLocalPort(uri.Host, uri.Port, timeoutMs: 250);
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> ProbeLocalHttpServerAsync(string localUrl) => (await InspectLocalHttpServerAsync(localUrl)).IsCompatible();

        public Task<LocalHttpServerState> InspectLocalHttpServerAsync(string localUrl)
        {
            if (_probeTask != null && !_probeTask.IsCompleted && string.Equals(localUrl, _probeUrl, StringComparison.Ordinal))
                return _probeTask;

            _probeCancellation?.Cancel();
            _probeCancellation?.Dispose();
            _probeCancellation = null;
            _probeTask = null;
            _probeUrl = localUrl;
            if (!IsLocalUrl(localUrl) || !Uri.TryCreate(localUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                return Task.FromResult(LocalHttpServerState.Unavailable);

            _probeCancellation = new CancellationTokenSource();
            return _probeTask = InspectAsync(uri, _probeCancellation.Token);
        }

        private async Task<LocalHttpServerState> InspectAsync(Uri uri, CancellationToken token)
        {
            (bool Occupied, string ServerId) endpoint;
            try
            {
                endpoint = await _probeEndpoint(uri, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return LocalHttpServerState.Unavailable;
            }
            if (token.IsCancellationRequested)
                return LocalHttpServerState.Unavailable;
            if (endpoint.ServerId == null)
                return endpoint.Occupied ? LocalHttpServerState.PortOccupied : LocalHttpServerState.Unavailable;
            if (!TryGetListenerIdentity(uri.Port, out int pid, out string launchToken))
                return LocalHttpServerState.ExternalServer;

            // Reuse expensive OS inspection only for the same process-frozen /health identity and launch.
            // Retry an inaccessible process, and always independently verify again at the stop action.
            if (
                _listenerIdentity.ServerId != endpoint.ServerId
                || _listenerIdentity.Pid != pid
                || _listenerIdentity.LaunchToken != launchToken
                || ((!_listenerIdentity.Owned || endpoint.ServerId.Length == 0) && DateTime.UtcNow - _listenerIdentity.CheckedAt > TimeSpan.FromSeconds(5))
            )
                _listenerIdentity = (endpoint.ServerId, launchToken, pid, DateTime.UtcNow, VerifyListenerProcess(uri.Port, pid, launchToken));
            return _listenerIdentity.Owned ? LocalHttpServerState.OwnedServer : LocalHttpServerState.ExternalServer;
        }

        private static async Task<(bool Occupied, string ServerId)> ProbeEndpointAsync(Uri uri, CancellationToken token)
        {
            string host = HttpEndpointUtility.IsBindAllInterfacesHost(uri.Host) ? (uri.Host.Contains(":") ? "::1" : "127.0.0.1") : uri.Host;
            var health = new UriBuilder(uri.Scheme, host, uri.Port, "/health").Uri;
            try
            {
                using var response = await HealthClient.GetAsync(health, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return (true, null);
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return (true, ReadCompatibleServerId(body));
            }
            catch when (!token.IsCancellationRequested)
            {
                return (await Task.Run(() => TryConnectToLocalPort(host, uri.Port, 250, token), token).ConfigureAwait(false), null);
            }
        }

        internal static string ReadCompatibleServerId(string body)
        {
            try
            {
                var health = JObject.Parse(body);
                string message = (string)health["message"];
                if ((string)health["status"] == "healthy" && (message == "Unity MCP (ykh09242) server is running" || message == "Unity MCP server is running"))
                    return (string)health["server_build"]?["server_id"] ?? string.Empty;
            }
            catch (Exception) { /* Another application may return arbitrary content. */ }
            return null;
        }

        private bool TryGetListenerIdentity(int port, out int pid, out string launchToken)
        {
            pid = 0;
            return TryGetLocalHttpServerHandshake(out var pidFile, out launchToken)
                && TryGetPortFromPidFilePath(pidFile, out int recordedPort)
                && recordedPort == port
                && TryReadPidFromPidFile(pidFile, out pid)
                && pid > 1
                && pid != GetCurrentProcessIdSafe();
        }

        private bool VerifyListenerProcess(int port, int pid, string launchToken) =>
            IsOnlyListener(GetListeningProcessIdsForPort(port), pid)
            && !(_pidFileManager is PidFileManager pids && pids.HasProcessCreationMismatch(pid, port, launchToken, launcher: false))
            && TryProcessCommandLineContainsInstanceToken(pid, launchToken, out bool matches)
            && matches;

        public bool VerifyListenerOwnership(string localUrl)
        {
            bool verified =
                IsLocalUrl(localUrl)
                && Uri.TryCreate(localUrl, UriKind.Absolute, out var uri)
                && TryGetListenerIdentity(uri.Port, out int pid, out string launchToken)
                && VerifyListenerProcess(uri.Port, pid, launchToken);
            if (!verified)
                _listenerIdentity = default;
            return verified;
        }

        // Process discovery spans all local addresses on the port. Multiple rows for a
        // single process are normal, but distinct PIDs cannot identify this endpoint.
        private static bool IsOnlyListener(List<int> listeners, int pid) => listeners.Count > 0 && listeners.All(listener => listener == pid);

        private static bool TryConnectToLocalPort(string host, int port, int timeoutMs, CancellationToken token = default)
        {
            try
            {
                // timeoutMs is an overall budget shared across candidate hosts, so a
                // filtered/dropped first candidate cannot multiply the worst-case wait
                // across IPv4 and IPv6 loopback candidates.
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                foreach (string target in BuildLocalProbeHosts(host))
                {
                    int remainingMs = timeoutMs - (int)elapsed.ElapsedMilliseconds;
                    if (remainingMs <= 0 || token.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        using (var client = new TcpClient())
                        {
                            var connectTask = client.ConnectAsync(target, port);
                            if (connectTask.Wait(remainingMs, token) && client.Connected)
                            {
                                return true;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore per-host failures.
                    }
                }
            }
            catch
            {
                // Ignore probe failures and treat as unreachable.
            }

            return false;
        }

        private static IReadOnlyList<string> BuildLocalProbeHosts(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                host = "127.0.0.1";
            }
            else
            {
                host = host.Trim();
            }

            var hosts = new List<string>();
            AddHostCandidate(hosts, host);

            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                // Probe both loopback families for localhost to avoid false negatives on systems where
                // localhost resolution prefers an address family different from the server bind.
                AddHostCandidate(hosts, "127.0.0.1");
                AddHostCandidate(hosts, "::1");
            }
            else if (string.Equals(host, "0.0.0.0", StringComparison.OrdinalIgnoreCase))
            {
                AddHostCandidate(hosts, "127.0.0.1");
            }
            else if (
                string.Equals(host, "::", StringComparison.OrdinalIgnoreCase) || string.Equals(host, "0:0:0:0:0:0:0:0", StringComparison.OrdinalIgnoreCase)
            )
            {
                AddHostCandidate(hosts, "::1");
            }

            return hosts;
        }

        private static void AddHostCandidate(List<string> hosts, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            if (hosts.Any(existing => string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            hosts.Add(candidate);
        }

        private bool StopLocalHttpServerInternal(bool quiet, int? portOverride = null, bool allowNonLocalUrl = false, string endpointOverride = null)
        {
            LastStopFailure = null;
            try
            {
                string httpUrl = endpointOverride ?? HttpEndpointUtility.GetLocalBaseUrl();
                if (!allowNonLocalUrl && !IsLocalUrl(httpUrl))
                    return RefuseStop("The configured HTTP URL is not local.", quiet);
                if (!Uri.TryCreate(httpUrl, UriKind.Absolute, out var configuredUri))
                    return RefuseStop("The configured HTTP URL is invalid.", quiet);
                int port = portOverride ?? configuredUri.Port;
                if (port <= 0 || port > 65535)
                    return RefuseStop("The local HTTP port is invalid.", quiet);

                // Machine-global legacy preferences cannot prove this project's ownership.
                // Never fall back to killing an arbitrary MCP-looking process on the port.
                if (!TryGetLocalHttpServerHandshake(out string pidFilePath, out string instanceToken))
                    return RefuseStop(
                        "This project has no managed launch identity. The server may belong to another project, "
                            + "a manual launch, or an older package version. End its Unity sessions, then stop it from its owning editor/terminal. "
                            + "Reopen the owning project if its editor was closed.",
                        quiet
                    );
                if (!TryGetPortFromPidFilePath(pidFilePath, out int ownedPort) || ownedPort != port)
                    return RefuseStop("The managed launch identity belongs to a different port. Restore the launch URL before stopping it.", quiet);
                if (!TryReadPidFromPidFile(pidFilePath, out int pid) || pid <= 1)
                    return RefuseStop("The managed server PID file is unavailable or invalid. Wait for startup to finish and retry.", quiet);
                if (pid == GetCurrentProcessIdSafe())
                    return RefuseStop("The PID file identifies the Unity Editor; refusing to terminate it.", quiet);
                var listeningPids = GetListeningProcessIdsForPort(port);
                if (!listeningPids.Contains(pid))
                {
                    if (!IsTrackedProcessPossiblyAlive(pid, port, instanceToken, launcher: false))
                    {
                        if (IsOwnedLauncherExitConfirmed(pidFilePath, instanceToken))
                        {
                            DeletePidFile(pidFilePath);
                            ClearLocalServerPidTracking();
                        }
                        if (listeningPids.Count > 0)
                            return RefuseStop(
                                "This project's server process has exited, but another process is listening on this port. "
                                    + "End its Unity sessions, then use Stop Server in its owning editor. Reopen the owning project if its editor was closed.",
                                quiet
                            );
                        return true;
                    }
                    return RefuseStop("The managed PID is no longer the listener. The port may have been reused; stop its owner manually.", quiet);
                }
                if (!IsOnlyListener(listeningPids, pid))
                    return RefuseStop(
                        "Multiple processes listen on different addresses at this port. The configured endpoint's ownership could not be verified.",
                        quiet
                    );
                if (_pidFileManager is PidFileManager ownedPids && ownedPids.HasProcessCreationMismatch(pid, port, instanceToken, launcher: false))
                    return RefuseStop("The listener no longer matches the managed process creation identity. Refusing to stop a reused PID.", quiet);
                if (!TryProcessCommandLineContainsInstanceToken(pid, instanceToken, out bool tokenMatches))
                    return RefuseStop("The server command line could not be inspected. Check OS process-query permissions and retry.", quiet);
                if (!tokenMatches)
                    return RefuseStop(
                        "The listener does not match this project's launch identity. Refusing to terminate a reused or unrelated process.",
                        quiet
                    );

                // Always use loopback when sending a local launch credential. A bind-all
                // address is a listener setting, never a credential destination.
                string host =
                    configuredUri.Host == "::" || configuredUri.Host == "[::]" ? "::1"
                    : configuredUri.IsLoopback ? configuredUri.Host
                    : "127.0.0.1";
                var endpoint = new UriBuilder(configuredUri.Scheme, host, port).Uri;
                var result = _shutdownRequester(endpoint, instanceToken);
                if (!result.Accepted)
                    return RefuseStop(result.Error ?? "Atomic shutdown was not confirmed. Check server status before retrying.", quiet);

                // Acknowledgement means graceful shutdown was requested, not that the
                // runner has exited. Retain ownership while it still holds the port.
                if (
                    !GetListeningProcessIdsForPort(port).Contains(pid)
                    && !IsTrackedProcessPossiblyAlive(pid, port, instanceToken, launcher: false)
                    && IsOwnedLauncherExitConfirmed(pidFilePath, instanceToken)
                )
                {
                    DeletePidFile(pidFilePath);
                    ClearLocalServerPidTracking();
                }
                if (!quiet)
                    McpLog.Info($"Requested graceful local HTTP server shutdown on port {port} (PID: {pid})");
                return true;
            }
            catch (Exception ex)
            {
                // Exception messages from HTTP/auth providers can contain sensitive URLs.
                return RefuseStop($"Shutdown outcome could not be confirmed ({ex.GetType().Name}). Check server status before retrying.", quiet);
            }
        }

        private bool RefuseStop(string reason, bool quiet)
        {
            LastStopFailure = reason;
            if (!quiet)
                McpLog.Warn("Cannot stop local HTTP server: " + reason);
            return false;
        }

        private static (bool Accepted, string Error) RequestAtomicShutdown(Uri endpoint, string instanceToken)
        {
            try
            {
                string token = HttpEndpointUtility.ReadLocalAuthToken(endpoint);
                if (string.IsNullOrWhiteSpace(token))
                    return (false, "Local authentication is unavailable. The server remains running; check the local token file and retry.");
                using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(750), MaxResponseContentBufferSize = 64 * 1024 };
                client.DefaultRequestHeaders.Add(AuthConstants.LocalTokenHeader, token);
                using var content = new StringContent(
                    new JObject { ["instance_token"] = instanceToken }.ToString(Newtonsoft.Json.Formatting.None),
                    System.Text.Encoding.UTF8,
                    "application/json"
                );
                using var response = client.PostAsync(new Uri(endpoint, "/api/server/shutdown"), content).ConfigureAwait(false).GetAwaiter().GetResult();
                string body = response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
                return ParseShutdownResponse((int)response.StatusCode, body);
            }
            catch
            {
                return (false, "Shutdown outcome is unknown because acknowledgement was lost. Check server status before retrying.");
            }
        }

        internal static (bool Accepted, string Error) ParseShutdownResponse(int statusCode, string body)
        {
            if (statusCode == 404)
                return (
                    false,
                    "This server version does not support atomic shutdown. Stop it from its owning terminal, then restart it with the current package."
                );
            if (statusCode == 409)
                return (
                    false,
                    "The server still has connected or connecting Unity sessions. End those sessions, then retry Stop Server in this editor (the owning project). "
                        + "Reopen this project if its editor was closed; ownership is retained."
                );
            if (statusCode == 401 || statusCode == 403)
                return (
                    false,
                    "The server rejected local authentication or this project's launch identity. It remains running; check its owning launch and retry."
                );
            if (statusCode != 200)
                return (false, "The owned HTTP runner is unavailable for atomic shutdown. It remains running; stop it from its owning terminal if necessary.");
            try
            {
                var json = JObject.Parse(body);
                if (json["success"]?.Type == JTokenType.Boolean && (bool)json["success"] && (string)json["status"] == "shutdown_requested")
                    return (true, null);
            }
            catch { }
            return (false, "The server did not acknowledge atomic shutdown. Its shutdown outcome is unknown; check server status before retrying.");
        }

        private bool TryGetUnixProcessArgs(int pid, out string argsLower)
        {
            return _processDetector.TryGetProcessCommandLine(pid, out argsLower);
        }

        private bool TryGetPortFromPidFilePath(string pidFilePath, out int port)
        {
            return _pidFileManager.TryGetPortFromPidFilePath(pidFilePath, out port);
        }

        private void DeletePidFile(string pidFilePath)
        {
            _pidFileManager.DeletePidFile(pidFilePath);
        }

        private List<int> GetListeningProcessIdsForPort(int port)
        {
            return _processDetector.GetListeningProcessIdsForPort(port);
        }

        private int GetCurrentProcessIdSafe()
        {
            return _processDetector.GetCurrentProcessId();
        }

        private bool LooksLikeMcpServerProcess(int pid)
        {
            return _processDetector.LooksLikeMcpServerProcess(pid);
        }

        /// <summary>
        /// Attempts to build the command used for starting the local HTTP server
        /// </summary>
        public bool TryGetLocalHttpServerCommand(out string command, out string error)
        {
            command = null;
            error = null;
            if (!TryGetLocalHttpServerCommandParts(out var fileName, out var args, out var displayCommand, out error))
            {
                return false;
            }

            // Maintain existing behavior: return a single command string suitable for display/copy.
            command = displayCommand;
            return true;
        }

        private bool TryGetLocalHttpServerCommandParts(out string fileName, out string arguments, out string displayCommand, out string error)
        {
            return _commandBuilder.TryBuildCommand(out fileName, out arguments, out displayCommand, out error);
        }

        /// <summary>
        /// Check if the configured HTTP URL is a local address
        /// </summary>
        public bool IsLocalUrl()
        {
            string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
            return IsLocalUrl(httpUrl);
        }

        /// <summary>
        /// Check if a URL is local or bind-all (localhost/loopback and 0.0.0.0/::).
        /// This helper is intentionally broader than local-launch policy checks.
        /// </summary>
        private static bool IsLocalUrl(string url)
        {
            if (string.IsNullOrEmpty(url))
                return false;

            try
            {
                var uri = new Uri(url);
                string host = uri.Host;
                return HttpEndpointUtility.IsLoopbackHost(host) || HttpEndpointUtility.IsBindAllInterfacesHost(host);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Check if the local HTTP server can be started
        /// </summary>
        public bool CanStartLocalServer()
        {
            bool useHttpTransport = EditorConfigurationCache.Instance.UseHttpTransport;
            if (!useHttpTransport)
            {
                return false;
            }

            string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
            return HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(httpUrl, out _);
        }

        private System.Diagnostics.ProcessStartInfo CreateTerminalProcessStartInfo(string command)
        {
            return _terminalLauncher.CreateTerminalProcessStartInfo(command);
        }

        private System.Diagnostics.ProcessStartInfo CreateHeadlessProcessStartInfo(string command, string logFilePath)
        {
            return _terminalLauncher.CreateHeadlessProcessStartInfo(command, logFilePath);
        }

        public string GetLocalHttpServerLaunchLogPath()
        {
            string baseUrl = HttpEndpointUtility.GetLocalBaseUrl();
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Port > 0)
            {
                return GetLocalHttpServerLaunchLogPath(uri.Port);
            }
            return null;
        }

        private string GetLocalHttpServerLaunchLogPath(int port)
        {
            string dir = Path.Combine(_terminalLauncher.GetProjectRootPath(), "Library", "MCPForUnity", "Logs");
            return Path.Combine(dir, $"server-launch-{port}.log");
        }

        public bool HasManagedServerLaunchHandle => _lastLaunchedProcess != null;

        public bool IsManagedServerLaunchProcessAlive()
        {
            try
            {
                var proc = _lastLaunchedProcess;
                return proc != null && !proc.HasExited;
            }
            catch
            {
                // If we cannot query the process (e.g. it was disposed), assume it is no longer alive
                // so callers stop waiting on a dead handle.
                return false;
            }
        }

        public void LogLocalHttpServerLaunchFailure()
        {
            string endpoint = HttpEndpointUtility.GetLocalBaseUrl();
            bool trackedLaunch = string.Equals(_lastLaunchEndpoint, endpoint, StringComparison.Ordinal);
            if (trackedLaunch && string.Equals(_lastLaunchFailure.Endpoint, endpoint, StringComparison.Ordinal))
                return;
            string logPath = GetCurrentLaunchLogPath(endpoint, out _);
            string tail = GetRedactedLaunchLog(endpoint);
            string reason =
                trackedLaunch && HasManagedServerLaunchHandle && !IsManagedServerLaunchProcessAlive()
                    ? "The local HTTP server launcher exited before the server became reachable."
                    : "The local HTTP server did not become reachable.";
            if (trackedLaunch)
                _lastLaunchFailure = (endpoint, reason, tail);

            string copyHint;
            if (TryGetLocalHttpServerCommand(out var command, out _) && !string.IsNullOrEmpty(command))
            {
                copyHint = $"To run it yourself, copy this command into a terminal:\n{RedactLaunchLog(command, _lastLaunchToken)}";
            }
            else
            {
                copyHint = "Use the \"Manual Server Launch\" foldout to copy the command and run it yourself.";
            }

            string logRef = string.IsNullOrEmpty(logPath) ? "(launch log unavailable)" : logPath;
            string body = string.IsNullOrEmpty(tail) ? "(no output captured)" : tail;

            McpLog.Error(reason + $" Launch log: {logRef}\n{body}\n{copyHint}");
        }

        (string Reason, string Log) ILocalHttpLaunchDiagnostics.GetLastLaunchFailure(string localUrl) =>
            string.Equals(_lastLaunchFailure.Endpoint, localUrl, StringComparison.Ordinal) ? (_lastLaunchFailure.Reason, _lastLaunchFailure.Log) : default;

        string ILocalHttpLaunchDiagnostics.GetCurrentLaunchLogPath(string localUrl) => GetCurrentLaunchLogPath(localUrl, out _);

        private string GetLaunchLogOwner(string launchToken, string endpoint) => _pidFileManager.ComputeShortHash(launchToken) + "|" + endpoint;

        private string GetCurrentLaunchLogPath(string localUrl, out string launchToken)
        {
            launchToken = null;
            if (!Uri.TryCreate(localUrl, UriKind.Absolute, out var uri))
                return null;

            if (_lastLaunchEndpoint != null)
            {
                if (!_lastLaunchHasLog || !string.Equals(_lastLaunchEndpoint, localUrl, StringComparison.Ordinal))
                    return null;
                launchToken = _lastLaunchToken;
            }
            else if (
                !TryGetLocalHttpServerHandshake(out _, out launchToken)
                || SessionState.GetString(LaunchLogOwnerKey, string.Empty) != GetLaunchLogOwner(launchToken, localUrl)
            )
                return null;

            string path = GetLocalHttpServerLaunchLogPath(uri.Port);
            return File.Exists(path) ? path : null;
        }

        private string GetRedactedLaunchLog(string localUrl)
        {
            string path = GetCurrentLaunchLogPath(localUrl, out string launchToken);
            if (path == null)
                return null;

            string tail = RedactLaunchLog(TailFile(path, 40), launchToken);
            const int maxDialogCharacters = 6000;
            if (tail.Length > maxDialogCharacters)
                tail = "[Earlier output omitted]\n" + tail.Substring(tail.Length - maxDialogCharacters);
            return string.IsNullOrEmpty(tail) ? "(no output captured)" : tail;
        }

        private static string RedactLaunchLog(string text, string launchToken)
        {
            try
            {
                return LaunchLogCredential.Replace(HttpEndpointUtility.RedactUrls(SecretRedactor.Scrub(text, launchToken)), "$1$2***REDACTED***");
            }
            catch (RegexMatchTimeoutException)
            {
                return "[Launch output omitted because credential redaction exceeded its time limit.]";
            }
        }

        internal static string TailFile(string path, int maxLines)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || maxLines <= 0 || !File.Exists(path))
                {
                    return string.Empty;
                }

                const int maxBytes = 64 * 1024;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long offset = Math.Max(0, stream.Length - maxBytes);
                stream.Seek(offset, SeekOrigin.Begin);
                var buffer = new byte[maxBytes];
                int count = 0;
                int read;
                while (count < buffer.Length && (read = stream.Read(buffer, count, buffer.Length - count)) > 0)
                    count += read;
                string tail = System.Text.Encoding.UTF8.GetString(buffer, 0, count).TrimEnd('\r', '\n');
                // A seek can land inside a line or UTF-8 character. Drop that fragment
                // when a complete following line exists, but retain giant-line tails.
                int firstNewline = tail.IndexOf('\n');
                if (offset > 0 && firstNewline >= 0)
                    tail = tail.Substring(firstNewline + 1);
                var lines = tail.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
                if (lines.Length <= maxLines)
                {
                    return string.Join(Environment.NewLine, lines).Trim();
                }

                return string.Join(Environment.NewLine, lines.Skip(lines.Length - maxLines)).Trim();
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
