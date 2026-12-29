using System;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using UnityEditor;

internal static class HttpRecoveryHarness
{
    private static void Check(bool value, string message)
    {
        if (!value)
            throw new Exception(message);
    }

    internal static async Task RunAsync(string scenario)
    {
        using var client = new DroppedConnection();
        using var manager = new TransportManager();
        manager.Configure(() => client, () => throw new Exception("Unexpected stdio start."));
        MCPServiceLocator.Register(manager);
        if (scenario.StartsWith("reconnect-"))
        {
            await manager.StartAsync(TransportMode.Http);
            await client.RecoverAsync(scenario);
            if (scenario == "reconnect-exhausted")
            {
                Check(client.Attempts < 32 && client.Waited <= TimeSpan.FromMinutes(5), "Reconnect continued after the bounded recovery window.");
                Check(!manager.HasConnectionIntent(TransportMode.Http), "A completed retry loop still reports Reconnecting.");
                Check(!string.IsNullOrEmpty(manager.GetState(TransportMode.Http).Error), "Exhaustion lost the failure reason.");
                HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(manager);
                Check(!HttpBridgeReloadHandler.IsResumePending, "Reload resurrected exhausted retries.");
                Check(await MCPServiceLocator.Bridge.StartAsync() && client.Starts == 2 && manager.IsRunning(TransportMode.Http), "Manual reconnect failed.");
            }
            else if (scenario == "reconnect-late-success")
                Check(client.Attempts == 7 && manager.IsRunning(TransportMode.Http), "Server returning after the initial schedule did not reconnect.");
            else
                Check(client.Attempts == 1 && !manager.HasConnectionIntent(TransportMode.Http), "Disconnect during backoff did not cancel retries.");
            return;
        }

        if (scenario.EndsWith("existing-owner"))
        {
            await manager.StartAsync(TransportMode.Http);
            client.Drop();
        }
        if (scenario == "resume-existing-owner")
        {
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());
            await HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(new[] { TimeSpan.Zero });
            Check(client.Starts == 1 && !HttpBridgeReloadHandler.IsResumePending, "Reload replaced an active reconnect owner.");
            return;
        }

        var server = new ServerManagementService();
        MCPServiceLocator.Register<IServerManagementService>(server);
        server.Probe = poll =>
        {
            if (scenario == "startup-project-stop")
                MCPServiceLocator.Bridge.StopAsync().GetAwaiter().GetResult();
            if (scenario == "startup-project-disabled")
                EditorPrefs.ProjectDestination = null;
            if (scenario == "startup-project-changed")
                HttpEndpointUtility.Destination = "different";
            if (scenario == "startup-project-unavailable")
            {
                EditorApplication.timeSinceStartup += 310;
                return LocalHttpServerState.Unavailable;
            }
            if (scenario == "startup-project-late" && poll == 1)
                return LocalHttpServerState.Unavailable;
            if (scenario == "startup-public-stop")
                MCPServiceLocator.Bridge.StopAsync().GetAwaiter().GetResult();
            if (scenario == "startup-expired" && poll == 2)
                EditorApplication.timeSinceStartup += 310;
            if (scenario == "startup-occupied-timeout")
            {
                EditorApplication.timeSinceStartup += 310;
                return LocalHttpServerState.PortOccupied;
            }
            if (scenario == "startup-stop")
                MCPServiceLocator.Bridge.StopAsync().GetAwaiter().GetResult();
            if (scenario == "startup-late-owner" && poll == 2)
                manager.StartAsync(TransportMode.Http).GetAwaiter().GetResult();
            if (scenario == "startup-not-ready" && poll == 1)
                return LocalHttpServerState.PortOccupied;
            if (scenario == "startup-lost-launch-race" && poll == 1)
                return LocalHttpServerState.Unavailable;
            return LocalHttpServerState.ExternalServer;
        };
        if (scenario == "startup-public-stop")
        {
            await HttpAutoStartHandler.WaitForLocalServerAsync(HttpEndpointUtility.GetLocalBaseUrl(), () => true, manualLaunch: true);
            Check(client.Starts == 0, "An outstanding Start Server callback revived a public disconnect.");
            return;
        }
        bool project = scenario.StartsWith("startup-project");
        UnityEngine.Application.isBatchMode = scenario.StartsWith("startup-project-batch");
        EditorPrefs.AutoStart = !project && scenario != "startup-off";
        if (project)
        {
            EditorPrefs.ProjectDestination = HttpEndpointUtility.ConnectionIdentity();
            if (scenario == "startup-project-lan")
                HttpEndpointUtility.LocalUrl = "http://0.0.0.0:8080";
            if (scenario == "startup-project-remote")
                HttpEndpointUtility.Remote = true;
            if (scenario == "startup-project-stdio")
                EditorConfigurationCache.Instance.UseHttpTransport = false;
            if (scenario == "startup-project-moved")
                HttpEndpointUtility.Destination = "different";
            if (scenario == "startup-project-no-identity")
            {
                MCPForUnity.Editor.Services.Server.PidFileManager.Identity = "";
                EditorPrefs.ProjectKey = "MCPForUnity.ReconnectLocal.Project.";
                Check(!HttpAutoStartHandler.HasProjectReconnect, "A missing project identity reused a shared preference.");
                EditorPrefs.ProjectDestination = null;
                HttpAutoStartHandler.ProjectReconnectEnabled = true;
                Check(EditorPrefs.ProjectDestination == null, "A missing project identity wrote a shared preference.");
            }
            if (scenario == "startup-project-other")
                EditorPrefs.ProjectKey += "-other";
            if (scenario == "startup-project-preferences")
            {
                HttpAutoStartHandler.ProjectReconnectEnabled = false;
                Check(!HttpAutoStartHandler.HasProjectReconnect, "Opt-out kept the previous server.");
                HttpEndpointUtility.Remote = true;
                HttpAutoStartHandler.ProjectReconnectEnabled = true;
                Check(!HttpAutoStartHandler.HasProjectReconnect, "Remote opt-in was accepted.");
                HttpEndpointUtility.Remote = false;
                HttpAutoStartHandler.ProjectReconnectEnabled = true;
                Check(EditorPrefs.ProjectDestination == HttpEndpointUtility.ConnectionIdentity(), "Destination was not persisted.");
            }
            if (scenario == "startup-project-reload")
            {
                SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);
                SessionState.SetString(HttpAutoStartHandler.DestinationKey, HttpEndpointUtility.ConnectionIdentity());
            }
        }
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(HttpAutoStartHandler).TypeHandle);
        EditorApplication.isUpdating = true;
        EditorApplication.Tick();
        Check(server.Polls == 0, "Busy Editor launched a probe.");
        EditorApplication.isUpdating = false;
        EditorApplication.Tick();
        EditorApplication.Tick();
        if (scenario == "startup-project-late")
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (HttpAutoStartHandler.IsConnectPending)
                await Task.Delay(10, timeout.Token);
        }
        if (project)
        {
            bool attach =
                scenario
                is "startup-project"
                    or "startup-project-preferences"
                    or "startup-project-late"
                    or "startup-project-reload"
                    or "startup-project-batch-opt-in";
            int polls = scenario switch
            {
                "startup-project-late" => 2,
                "startup-project-lan" or "startup-project-no-identity" => 0,
                "startup-project-remote" or "startup-project-stdio" or "startup-project-moved" or "startup-project-other" or "startup-project-batch" => 0,
                _ => 1,
            };
            Check(server.Launches == 0 && !EditorPrefs.AutoStart, "Project reconnect launched a server or changed global startup.");
            Check(server.Polls == polls && client.Starts == (attach ? 1 : 0), $"Unexpected probes {server.Polls} or starts {client.Starts} for {scenario}.");
            Check(!HttpAutoStartHandler.IsConnectPending, "Project reconnect left pending work.");
            if (scenario == "startup-project-stop")
                Check(HttpAutoStartHandler.TickCore(false) == HttpAutoStartHandler.TickDecision.Skip, "Explicit stop was forgotten.");
            return;
        }
        Check(server.Launches == (scenario == "startup-lost-launch-race" ? 1 : 0), "Unexpected launch count.");
        int expected = scenario is "startup-off" or "startup-stop" or "startup-expired" or "startup-occupied-timeout" ? 0 : 1;
        Check(client.Starts == expected, $"Expected {expected} starts after {scenario}, got {client.Starts}.");
        Check(!SessionState.GetBool(HttpAutoStartHandler.ConnectPendingKey, false), "A terminal startup left pending work.");
        if (scenario == "startup-stop")
            Check(EditorPrefs.AutoStart && HttpAutoStartHandler.TickCore(false) == HttpAutoStartHandler.TickDecision.Skip, "Stop did not stay session-local.");
    }

    private sealed class DroppedConnection : IMcpTransportClient, IDisposable
    {
        private const string TransportDisplayName = "websocket";
        private readonly object _ownershipLock = new();
        private readonly CancellationTokenSource _lifecycleCts = new();
        private int _isReconnectingFlag;
        private TransportState _state = TransportState.Disconnected(TransportDisplayName);
        private string scenario;
        public int Starts;
        public int Attempts;
        public TimeSpan Waited;
        private TimeSpan Elapsed => Waited;
        public bool IsConnected => State.IsConnected;
        public string TransportName => TransportDisplayName;
        public TransportState State => _state;

        public Task<bool> StartAsync()
        {
            Starts++;
            _state = TransportState.Connected(TransportName);
            return Task.FromResult(true);
        }

        public void Drop() => _state = TransportState.Disconnected(TransportName);

        public Task StopAsync()
        {
            _lifecycleCts.Cancel();
            Drop();
            return Task.CompletedTask;
        }

        public void Dispose() => _lifecycleCts.Dispose();

        public Task<bool> VerifyAsync() => Task.FromResult(IsConnected);

        public Task ReregisterToolsAsync() => Task.CompletedTask;

        public Task RecoverAsync(string name)
        {
            scenario = name;
            Drop();
            _isReconnectingFlag = 1;
            return AttemptReconnectAsync(_lifecycleCts.Token, _lifecycleCts);
        }

        private Task Delay(TimeSpan delay, CancellationToken token)
        {
            Waited += delay;
            if (scenario == "reconnect-cancelled")
                MCPServiceLocator.Bridge.StopAsync().GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        private Task<CancellationToken?> EstablishConnectionAsync(CancellationToken token)
        {
            if (++Attempts == 32)
                _lifecycleCts.Cancel(); // Detect a runaway worker without hanging the suite.
            return Task.FromResult<CancellationToken?>(scenario == "reconnect-late-success" && Attempts == 7 ? token : null);
        }

        private bool TryPublishConnected(CancellationToken token, bool releaseReconnectWorker)
        {
            _state = TransportState.Connected(TransportName);
            return true;
        }

        private Task StopOwnedAsync(CancellationTokenSource owner, TransportState preservedFailure)
        {
            if (owner != _lifecycleCts)
                throw new Exception("Retired a different lifecycle.");
            _state = preservedFailure;
            return Task.CompletedTask;
        }

        private sealed class ConnectionLoops { }

        private ConnectionLoops CaptureConnectionLoops() => new();

        private Task StopCapturedConnectionLoopsAsync(ConnectionLoops loops) => Task.CompletedTask;

        private Task<bool> ObserveControlAsync(Task drain, CancellationTokenSource owner, CancellationToken token) => Task.FromResult(true);

        private static class ConnectionCommandWork
        {
            internal static Task WaitAsync(Task task, CancellationToken token) => task;
        }

        // RECONNECT_MEMBERS
    }
}

namespace MCPForUnity.Editor.Services
{
    internal class ServerManagementService : IServerManagementService, ILocalHttpServerStatus
    {
        internal Func<int, LocalHttpServerState> Probe;
        internal int Polls;
        internal int Launches;

        public Task<LocalHttpServerState> InspectLocalHttpServerAsync(string url) => Task.FromResult(Probe(++Polls));

        public bool StartLocalHttpServer(bool quiet = false)
        {
            Launches++;
            return false;
        }

        public bool HasManagedServerLaunchHandle => false;

        public bool IsManagedServerLaunchProcessAlive() => false;

        public void LogLocalHttpServerLaunchFailure() => throw new Exception("Unexpected launch failure.");

        public bool VerifyListenerOwnership(string url) => false;

        public bool ClearUvxCache() => false;

        public string GetLocalHttpServerLaunchLogPath() => null;

        public bool StopLocalHttpServer() => throw new Exception();

        public bool StopManagedLocalHttpServer() => throw new Exception();

        public bool IsLocalHttpServerRunning() => false;

        public bool IsLocalHttpServerReachable() => throw new Exception();

        public bool TryGetLocalHttpServerCommand(out string command, out string error) => throw new Exception();

        public bool IsLocalUrl() => true;

        public bool CanStartLocalServer() => true;
    }
}
