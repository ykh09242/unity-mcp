using System;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Server;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Windows;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Starts HTTP globally or attaches this project to an existing local server on opt-in.
    /// This complements HttpBridgeReloadHandler (which only resumes after domain reloads).
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    internal static class HttpAutoStartHandler
    {
        internal const string SessionInitKey = "HttpAutoStartHandler.SessionInitialized";

        // Set while AutoStartAsync is in flight. A domain reload kills the in-flight task but
        // leaves this set, so the next domain load can finish the connect phase without
        // re-spawning the server (StartLocalHttpServer would first stop a still-booting process).
        internal const string ConnectPendingKey = "HttpAutoStartHandler.ConnectPending";
        internal const string DestinationKey = ConnectPendingKey + ".Destination";
        internal static bool IsConnectPending => SessionState.GetBool(ConnectPendingKey, false);
        internal static bool IsManualLaunchPending { get; private set; }
        internal static string ManualResumeDestination { get; private set; }

        // A reload during the first local probe still owes the launch decision.
        private const string InspectionKey = "HttpAutoStartHandler.LocalInspection";

        internal static readonly string ProjectReconnectKey = PidFileManager.ProjectPreferenceKey("MCPForUnity.ReconnectLocal");

        // A failed project hash must never turn an opt-in into a shared preference.
        private static bool HasProjectIdentity => !ProjectReconnectKey.EndsWith(".", StringComparison.Ordinal);
        private static bool GlobalStartup => EditorPrefs.GetBool(EditorPrefKeys.AutoStartOnLoad, false);
        private static string SavedDestination => HasProjectIdentity ? EditorPrefs.GetString(ProjectReconnectKey, "") : "";

        internal static bool HasProjectReconnect => !string.IsNullOrEmpty(SavedDestination);

        internal static bool CanReconnectLocally
        {
            get
            {
                if (!HasProjectIdentity || !EditorConfigurationCache.Instance.UseHttpTransport || HttpEndpointUtility.IsRemoteScope())
                    return false;
                string url = HttpEndpointUtility.GetLocalBaseUrl();
                return HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(url, out _) && new Uri(url).IsLoopback;
            }
        }

        internal static bool ProjectReconnectEnabled
        {
            get
            {
                string destination = SavedDestination;
                return !string.IsNullOrEmpty(destination) && CanReconnectLocally && destination == HttpEndpointUtility.ConnectionIdentity();
            }
            set
            {
                if (!HasProjectIdentity)
                    return;
                if (!value)
                    EditorPrefs.DeleteKey(ProjectReconnectKey);
                else if (CanReconnectLocally)
                    EditorPrefs.SetString(ProjectReconnectKey, HttpEndpointUtility.ConnectionIdentity());
            }
        }

        private static void ClearPending()
        {
            IsManualLaunchPending = false;
            ManualResumeDestination = null;
            SessionState.EraseString(DestinationKey);
            SessionState.EraseString(InspectionKey);
            SessionState.EraseBool(ConnectPendingKey);
        }

        // Bounds the per-frame retry when editor services keep throwing on a fresh launch.
        // Plain static, so every domain reload grants a fresh budget.
        private const int MaxServiceNotReadyRetries = 300;
        private static int _serviceNotReadyRetries;
        private static int _connectGeneration;
        internal static int ConnectGeneration => _connectGeneration;

        internal enum TickDecision
        {
            DeferBusy,
            DeferToResume,
            Skip,
            ShouldStart,
            ShouldReconnect,
        }

        static HttpAutoStartHandler()
        {
            if (Application.isBatchMode && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UNITY_MCP_ALLOW_BATCH")))
            {
                return;
            }

            bool latched = SessionState.GetBool(SessionInitKey, false);
            bool connectPending = SessionState.GetBool(ConnectPendingKey, false);

            // Defer transport and endpoint checks until the Editor is ready.
            if (!latched && !connectPending && !GlobalStartup && !HasProjectReconnect)
            {
                return;
            }

            // Latched with nothing pending: this session already auto-started.
            if (latched && !connectPending)
            {
                return;
            }

            // Pending EditorApplication.delayCall/update delegates are wiped by domain reloads,
            // so the deferred work must NOT latch up front — latching eagerly killed auto-start
            // for the whole session whenever startup included a compile (#1229). An update tick
            // is reload-safe because this ctor re-arms it on every domain load.
            EditorApplication.update += WaitForEditorReady;
        }

        /// <summary>
        /// Drops a reload-interrupted auto-start connect. Called when the user takes manual
        /// control of the bridge lifecycle, so no later domain load revives the connect.
        /// </summary>
        internal static void StopForSession()
        {
            // An explicit stop can precede the first successful auto-start tick.
            SessionState.SetBool(SessionInitKey, true);
            CancelPendingReconnect();
        }

        internal static void CancelPendingReconnect()
        {
            _connectGeneration++;
            ClearPending();
            EditorApplication.update -= WaitForEditorReady;
        }

        private static void WaitForEditorReady()
        {
            switch (TickCore(HttpBridgeReloadHandler.IsEditorBusy()))
            {
                case TickDecision.DeferBusy:
                case TickDecision.DeferToResume:
                    return; // stay registered, try again next tick

                case TickDecision.Skip:
                    EditorApplication.update -= WaitForEditorReady;
                    return;

                case TickDecision.ShouldStart:
                    if (!TryBeginAutoStart())
                    {
                        DeferOrGiveUp();
                        return;
                    }
                    SessionState.SetBool(SessionInitKey, true);
                    EditorApplication.update -= WaitForEditorReady;
                    return;

                case TickDecision.ShouldReconnect:
                    if (!TryBeginReconnect())
                    {
                        DeferOrGiveUp();
                        return;
                    }
                    EditorApplication.update -= WaitForEditorReady;
                    return;
            }
        }

        // Services may not be initialized on the first frames of a fresh launch; retry next
        // tick, but not forever — a persistently broken environment shouldn't churn exceptions
        // every frame for the whole session. A later domain reload retries with a fresh budget.
        private static void DeferOrGiveUp()
        {
            if (++_serviceNotReadyRetries < MaxServiceNotReadyRetries)
                return;
            EditorApplication.update -= WaitForEditorReady;
            McpLog.Warn("[HTTP Auto-Start] Editor services unavailable; giving up until the next domain reload");
        }

        /// <summary>
        /// Decision core for the editor-ready tick, separated so EditMode tests can drive it
        /// without spawning servers. Never writes the session latch — the caller latches only
        /// after the start work actually dispatches.
        /// </summary>
        internal static TickDecision TickCore(bool editorBusy)
        {
            if (editorBusy)
                return TickDecision.DeferBusy;

            bool connectPending = SessionState.GetBool(ConnectPendingKey, false);
            if (!connectPending)
            {
                if (SessionState.GetBool(SessionInitKey, false))
                    return TickDecision.Skip;

                if (!GlobalStartup && !HasProjectReconnect)
                    return TickDecision.Skip;
            }

            // A pending reload-resume owns bridge revival — checked only when we would
            // otherwise act, so a plain Skip never waits out the resume window.
            if (HttpBridgeReloadHandler.IsResumePending)
                return TickDecision.DeferToResume;

            return connectPending ? TickDecision.ShouldReconnect : TickDecision.ShouldStart;
        }

        /// <summary>
        /// Returns true when the auto-start decision was actually made (including deliberate
        /// early-outs). Returns false when services were not ready yet, so the caller leaves
        /// the session latch unset and retries instead of consuming it.
        /// </summary>
        private static bool TryBeginAutoStart()
        {
            try
            {
                if (!EditorConfigurationCache.Instance.UseHttpTransport)
                    return true;

                // Don't auto-start if bridge is already running.
                if (MCPServiceLocator.TransportManager.HasHttpSessionOrIntent)
                    return true;

                if (GlobalStartup)
                    _ = AutoStartAsync();
                else if (ProjectReconnectEnabled)
                {
                    SessionState.SetString(DestinationKey, SavedDestination);
                    SessionState.SetBool(ConnectPendingKey, true);
                    _ = ReconnectAsync();
                }
                return true;
            }
            catch (Exception ex)
            {
                McpLog.Debug($"[HTTP Auto-Start] Services not ready: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Returns false when services were not ready yet (caller retries). On true the
        /// pending reconnect was either dispatched or deliberately dropped (auto-start
        /// disabled, transport switched, bridge already running).
        /// </summary>
        internal static bool TryBeginReconnect()
        {
            bool proceed;
            try
            {
                proceed =
                    (GlobalStartup || ProjectReconnectEnabled)
                    && EditorConfigurationCache.Instance.UseHttpTransport
                    && SessionState.GetString(DestinationKey, string.Empty) == HttpEndpointUtility.ConnectionIdentity()
                    && !MCPServiceLocator.TransportManager.HasHttpSessionOrIntent;
            }
            catch (Exception ex)
            {
                McpLog.Debug($"[HTTP Auto-Start] Services not ready: {ex.Message}");
                return false;
            }

            if (!proceed)
            {
                ClearPending();
                return true;
            }

            string inspection = SessionState.GetString(InspectionKey, "");
            if (GlobalStartup && !string.IsNullOrEmpty(inspection))
            {
                // Recheck only the same endpoint. An in-flight launch must never be repeated.
                if (HttpEndpointUtility.IsRemoteScope() || inspection != Hash128.Compute(HttpEndpointUtility.GetLocalBaseUrl()).ToString())
                    ClearPending();
                else
                    _ = AutoStartAsync();
                return true;
            }
            _ = ReconnectAsync();
            return true;
        }

        private static async Task AutoStartAsync()
        {
            int generation = _connectGeneration;
            SessionState.SetString(DestinationKey, HttpEndpointUtility.ConnectionIdentity());
            SessionState.SetBool(ConnectPendingKey, true);
            try
            {
                bool isLocal = !HttpEndpointUtility.IsRemoteScope();

                if (isLocal)
                {
                    // For HTTP Local: launch the server process first, then connect the bridge.
                    // This mirrors what the UI "Start Server" button does.
                    string url = HttpEndpointUtility.GetLocalBaseUrl();
                    if (!HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(url, out string policyError))
                    {
                        McpLog.Debug($"[HTTP Auto-Start] Local URL blocked by security policy: {policyError}");
                        return;
                    }

                    // Check if server is already reachable (e.g. user started it externally).
                    SessionState.SetString(InspectionKey, Hash128.Compute(url).ToString());
                    var owner = MCPServiceLocator.TransportManager;
                    var server = MCPServiceLocator.Server;
                    var state = await server.InspectLocalHttpServerAsync(url);
                    if (
                        !IsLocalConnectContextCurrent(generation, url)
                        || !ReferenceEquals(owner, MCPServiceLocator.ExistingTransportManager)
                        || owner.HasHttpSessionOrIntent
                    )
                        return;
                    SessionState.EraseString(InspectionKey);
                    // A listener can bind before /health is ready, or another Editor can
                    // win the port between inspection and launch. Never launch a second time.
                    if (state == LocalHttpServerState.Unavailable && GlobalStartup && !server.StartLocalHttpServer(quiet: true))
                    {
                        McpLog.Warn("[HTTP Auto-Start] Local launch was not confirmed. Waiting for a compatible server.");
                    }

                    // Wait for the server to become reachable, then connect.
                    await WaitForServerAndConnectAsync(generation);
                }
                else
                {
                    // For HTTP Remote: server is external, just connect the bridge.
                    await ConnectBridgeAsync(generation);
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[HTTP Auto-Start] Failed: {HttpEndpointUtility.RedactUrls(ex.Message)}");
            }
            finally
            {
                // Reached on every terminal outcome. A domain reload that kills the task
                // mid-flight skips this, leaving the key set for the reconnect path.
                if (generation == _connectGeneration)
                    ClearPending();
            }
        }

        /// <summary>
        /// Finishes an auto-start whose connect phase was killed by a domain reload.
        /// Connect-only: never spawns a server — the previous domain already did.
        /// </summary>
        private static async Task ReconnectAsync()
        {
            int generation = _connectGeneration;
            try
            {
                if (HttpEndpointUtility.IsRemoteScope())
                {
                    await ConnectBridgeAsync(generation);
                    return;
                }

                await WaitForServerAndConnectAsync(generation);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[HTTP Auto-Start] Post-reload reconnect failed: {HttpEndpointUtility.RedactUrls(ex.Message)}");
            }
            finally
            {
                if (generation == _connectGeneration)
                    ClearPending();
            }
        }

        /// <summary>
        /// Waits for the local HTTP server to accept connections, then connects the bridge.
        /// Automatic starts require a compatible server even after a launch race or reload.
        /// </summary>
        private static async Task WaitForServerAndConnectAsync(int generation)
        {
            string url = HttpEndpointUtility.GetLocalBaseUrl();
            if (await WaitForLocalServerAsync(url, () => IsLocalConnectContextCurrent(generation, url), manualLaunch: false))
                MCPForUnityEditorWindow.RequestHealthVerification();
        }

        internal static async Task<bool> WaitForLocalServerAsync(string url, Func<bool> isCurrent, bool manualLaunch)
        {
            if (!manualLaunch)
                return await WaitForLocalServerCoreAsync(url, isCurrent, manualLaunch, stopOnLauncherExit: false);

            // Only a dispatched manual launch can take over. Retire the old callbacks
            // but keep their connect-only checkpoint visible to every Editor window.
            bool recovering = IsConnectPending || HttpBridgeReloadHandler.IsResumePending;
            bool resume = HttpBridgeReloadHandler.IsResumePending && HttpBridgeReloadHandler.SameDestination();
            HttpBridgeReloadHandler.CancelPendingResume();
            CancelPendingReconnect();
            int generation = _connectGeneration;
            IsManualLaunchPending = true;
            try
            {
                if (recovering)
                {
                    string destination = HttpEndpointUtility.ConnectionIdentity();
                    ManualResumeDestination = resume ? destination : null;
                    SessionState.SetString(DestinationKey, destination);
                    SessionState.SetBool(ConnectPendingKey, true);
                }
                return await WaitForLocalServerCoreAsync(url, isCurrent, manualLaunch, stopOnLauncherExit: !recovering);
            }
            finally
            {
                if (generation == _connectGeneration)
                    ClearPending();
            }
        }

        private static async Task<bool> WaitForLocalServerCoreAsync(string url, Func<bool> isCurrent, bool manualLaunch, bool stopOnLauncherExit)
        {
            var server = MCPServiceLocator.Server;
            var owner = MCPServiceLocator.TransportManager;
            var bridge = MCPServiceLocator.Bridge;
            int generation = _connectGeneration;
            bool StillCurrent() =>
                generation == _connectGeneration
                && isCurrent()
                && ReferenceEquals(owner, MCPServiceLocator.ExistingTransportManager)
                && ReferenceEquals(bridge, MCPServiceLocator.ExistingBridge);
            bool CanStart() => StillCurrent() && !owner.HasHttpSessionOrIntent;
            var pollDelay = TimeSpan.FromMilliseconds(500);
            var hardCap = TimeSpan.FromMinutes(5);
            double startTime = EditorApplication.timeSinceStartup;
            bool allowFallback = stopOnLauncherExit;

            // A successful manual launch takes over the previous retry loop, but a
            // registration it already dispatched can still succeed or fail independently.
            if (manualLaunch && owner.PendingHttpStart is Task<bool> pendingStart)
            {
                try
                {
                    if (await pendingStart)
                        return StillCurrent() && owner.IsRunning(TransportMode.Http);
                }
                catch (Exception ex)
                {
                    McpLog.Debug($"[HTTP] Previous connection attempt failed ({ex.GetType().Name}).");
                }
            }

            while (CanStart())
            {
                var state = await server.InspectLocalHttpServerAsync(url);
                if (!CanStart())
                    return false;
                if (state == LocalHttpServerState.PortOccupied)
                    allowFallback = false;

                double elapsed = EditorApplication.timeSinceStartup - startTime;
                // Preserve the explicit Start Server fallback when reachability was inconclusive.
                // An occupied port must never receive a blind connection attempt.
                bool expired = elapsed >= hardCap.TotalSeconds;
                bool finalProbe = expired || (stopOnLauncherExit && elapsed > 1 && !server.IsManagedServerLaunchProcessAlive());
                bool fallback =
                    finalProbe
                    && allowFallback
                    && !(server is IPendingLocalHttpLaunch pending && pending.GetPendingLaunchState(url) != PendingLaunchState.None);
                if (!expired && (state.IsCompatible() || fallback))
                {
                    if (state.IsCompatible())
                        McpLog.Info($"Server ready on {HttpEndpointUtility.GetDisplayUrl(url)}");
                    if (!CanStart())
                        return false;
                    bool started = await bridge.StartAsync();
                    if (!StillCurrent())
                        return false;
                    if (started)
                    {
                        McpLog.Info("Session connected");
                        return true;
                    }
                }

                if (finalProbe)
                {
                    if (manualLaunch || server.HasManagedServerLaunchHandle)
                        server.LogLocalHttpServerLaunchFailure();
                    else
                        McpLog.Warn("[HTTP Auto-Start] No compatible session was established. Check the local server and reconnect manually.");
                    return false;
                }
                await Task.Delay(pollDelay);
                pollDelay = TimeSpan.FromSeconds(Math.Min(10, pollDelay.TotalSeconds * 2));
            }
            return false;
        }

        private static bool IsConnectContextCurrent(int generation) =>
            generation == _connectGeneration
            && SessionState.GetBool(ConnectPendingKey, false)
            && SessionState.GetString(DestinationKey, string.Empty) == HttpEndpointUtility.ConnectionIdentity()
            && (GlobalStartup || ProjectReconnectEnabled)
            && EditorConfigurationCache.Instance.UseHttpTransport;

        private static bool IsLocalConnectContextCurrent(int generation, string url) =>
            IsConnectContextCurrent(generation)
            && !HttpEndpointUtility.IsRemoteScope()
            && string.Equals(url, HttpEndpointUtility.GetLocalBaseUrl(), StringComparison.Ordinal);

        /// <summary>
        /// Connects the bridge directly (for remote HTTP where the server is already running).
        /// </summary>
        private static async Task ConnectBridgeAsync(int generation)
        {
            string url = HttpEndpointUtility.GetRemoteBaseUrl();
            McpLog.Info($"Connecting to {HttpEndpointUtility.GetDisplayUrl(url)}…");
            if (!IsConnectContextCurrent(generation) || MCPServiceLocator.TransportManager.HasHttpSessionOrIntent)
                return;
            if (!HttpEndpointUtility.IsRemoteUrlAllowed(url, out string error))
            {
                McpLog.Warn(error);
                return;
            }
            bool started = await MCPServiceLocator.Bridge.StartAsync();
            if (!IsConnectContextCurrent(generation))
                return;
            if (started)
            {
                McpLog.Info("Connected");
                MCPForUnityEditorWindow.RequestHealthVerification();
            }
            else
            {
                McpLog.Warn("Connection failed: could not connect to remote HTTP server");
            }
        }
    }
}
