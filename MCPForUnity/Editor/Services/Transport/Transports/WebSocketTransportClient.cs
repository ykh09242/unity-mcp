using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services.Transport.Transports
{
    /// <summary>
    /// Maintains a persistent WebSocket connection to the MCP server plugin hub.
    /// Handles registration, keep-alives, and command dispatch back into Unity via
    /// <see cref="TransportCommandDispatcher"/>.
    /// </summary>
    public class WebSocketTransportClient : IMcpTransportClient, IToolSettingsStatusSource, IDisposable
    {
        private const string TransportDisplayName = "websocket";
        internal const string HeartbeatCapability = "heartbeat_challenge_v1";
        private static readonly TimeSpan[] ReconnectSchedule =
        {
            TimeSpan.Zero,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(30),
        };
        private static readonly TimeSpan ReconnectTailInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ReconnectWindow = TimeSpan.FromMinutes(5);

        private static readonly TimeSpan DefaultKeepAliveInterval = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(300);
        private static readonly TimeSpan FinalResultDeliveryTimeout = TimeSpan.FromSeconds(2);

        private readonly IToolDiscoveryService _toolDiscoveryService;
        private readonly object _ownershipLock = new object();
        private long _startVersion;
        private readonly ConditionalWeakTable<CancellationTokenSource, CancellationCleanup> _cancellations = new();

        // Mono can retain an upgrade read after public socket disposal. Keep physical
        // admission until the actual task settles, including across Stop/Start reuse.
        private const int MaxPendingConnectionAttempts = 3;
        private readonly Dictionary<Uri, ClientWebSocket> _pendingConnectionAttempts = new Dictionary<Uri, ClientWebSocket>();
        private ClientWebSocket _socket;
        private CancellationTokenSource _lifecycleCts;
        private CancellationTokenSource _connectionCts;
        private CommandAdmission _commandAdmission;
        private Task _receiveTask;
        private Task _keepAliveTask;
        private Task _registrationTask;
        private long _registrationGeneration;
        private ToolSettingsRegistration _toolSettingsRegistration;
        private ToolSettingsState _toolSettingsState;
        private bool _toolSettingsNegotiated;
        private ConnectionCommandWork _commandWork;
        private Task _forcedCommandSettlement = Task.CompletedTask;
        private Task _stopSettlement = Task.CompletedTask;
        private CancellationTokenSource _stoppingLifecycle;
        private static TimeSpan ControlObservationTimeout =>
            TimeSpan.FromSeconds(OperationTimeouts.EnvironmentSeconds("UNITY_MCP_WEBSOCKET_CONTROL_TIMEOUT_SECONDS", 10));
        private EditorStatePublisher _statePublisher;
        private Task _statePublisherCompletion = Task.CompletedTask;
        private bool _largeResultNegotiated;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private int _activeSends;
        private TaskCompletionSource<bool> _sendCompletion;
        private Task _disposeSettlement = Task.CompletedTask;

        private Uri _endpointUri;
        private string _sessionId;
        private string _projectHash;
        private string _projectName;
        private string _projectPath;
        private string _unityVersion;
        private TimeSpan _keepAliveInterval = DefaultKeepAliveInterval;
        private TimeSpan _socketKeepAliveInterval = DefaultKeepAliveInterval;
        private volatile bool _isConnected;
        private int _isReconnectingFlag;
        private volatile TransportState _state = TransportState.Disconnected(TransportDisplayName, "Transport not started");
        private string _apiKey;
        private bool _useLocalAuth;
        private bool _disposed;
        private readonly OwnedConnectionOptions _ownedConnection;
        private bool _commandCancellationNegotiated;
        private bool _compressionNegotiated;
        private bool _phaseTimingOffered;
        private bool _phaseTimingNegotiated;
        private bool _arbitrationOffered;
        private bool _arbitrationNegotiated;
        private bool _resumeNegotiated;
        private bool _resumeOffered;
        private bool _resumeOriginOffered;
        private bool _resumeOriginNegotiated;
        private bool _commandProgressOffered;
        private bool _commandProgressNegotiated;
        private TaskCompletionSource<bool> _registrationAck;
        private bool _heartbeatNegotiated;
        private TaskCompletionSource<bool> _probe;
        private string _probeChallenge;
        private bool RegistrationConfirmed => _registrationAck?.Task.Status == TaskStatus.RanToCompletion && _registrationAck.Task.Result;

        // An explicitly owned connection keeps batch integration tests and embedded
        // callers independent of the user's saved endpoint, identity and session.
        internal sealed class OwnedConnectionOptions
        {
            internal readonly Uri Endpoint;
            internal readonly string LaunchToken;
            internal readonly string ProjectName;
            internal readonly string ProjectHash;
            internal readonly string ProjectPath;
            internal readonly string UnityVersion;
            internal readonly bool AllowCompression;

            internal OwnedConnectionOptions(
                Uri endpoint,
                string launchToken,
                string projectName,
                string projectHash,
                string projectPath,
                string unityVersion,
                bool allowCompression = false
            )
            {
                if (
                    endpoint == null
                    || !endpoint.IsAbsoluteUri
                    || !endpoint.IsLoopback
                    || (endpoint.Scheme != "ws" && endpoint.Scheme != "wss")
                    || !string.IsNullOrEmpty(endpoint.UserInfo)
                )
                    throw new ArgumentException("Owned connections require a loopback WebSocket endpoint", nameof(endpoint));
                if (string.IsNullOrWhiteSpace(launchToken))
                    throw new ArgumentException("An owned launch token is required", nameof(launchToken));
                if (
                    string.IsNullOrWhiteSpace(projectName)
                    || string.IsNullOrWhiteSpace(projectHash)
                    || string.IsNullOrWhiteSpace(projectPath)
                    || string.IsNullOrWhiteSpace(unityVersion)
                )
                    throw new ArgumentException("Owned project identity must be provided explicitly");
                Endpoint = endpoint;
                LaunchToken = launchToken;
                ProjectName = projectName;
                ProjectHash = projectHash;
                ProjectPath = projectPath;
                UnityVersion = unityVersion;
                AllowCompression = allowCompression;
            }
        }

        public WebSocketTransportClient(IToolDiscoveryService toolDiscoveryService = null)
            : this(toolDiscoveryService, null) { }

        internal WebSocketTransportClient(IToolDiscoveryService toolDiscoveryService, OwnedConnectionOptions options)
        {
            _toolDiscoveryService = toolDiscoveryService;
            _ownedConnection = options;
            _toolSettingsState = options == null ? ToolSettingsState.Current : new ToolSettingsState();
        }

        public ToolSettingsStatus Status => _toolSettingsState.Status;
        public event Action StatusChanged
        {
            add => _toolSettingsState.StatusChanged += value;
            remove => _toolSettingsState.StatusChanged -= value;
        }

        public void NotifyToolSettingsChanged() => _toolSettingsState.NotifyToolSettingsChanged();

        public Task RetryToolSettingsAsync() => _toolSettingsState.RetryToolSettingsAsync();

        public bool IsConnected => _isConnected;
        public string TransportName => TransportDisplayName;
        public TransportState State => _state;

        private Task<List<ToolMetadata>> GetEnabledToolsOnMainThreadAsync(CancellationToken token)
        {
            return TransportCommandDispatcher.RunOnMainThreadAsync(() => _toolDiscoveryService?.GetEnabledTools() ?? new List<ToolMetadata>(), token);
        }

        public async Task<bool> StartAsync()
        {
            long startVersion;
            lock (_ownershipLock)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(WebSocketTransportClient));
                startVersion = ++_startVersion;
            }

            // Capture identity values on the main thread before any async context switching
            _projectName = _ownedConnection?.ProjectName ?? ProjectIdentityUtility.GetProjectName();
            _projectHash = _ownedConnection?.ProjectHash ?? ProjectIdentityUtility.GetProjectHash();
            _unityVersion = _ownedConnection?.UnityVersion ?? Application.unityVersion;
            HttpEndpointUtility.ConnectionSettings settings;
            Uri endpointUri;
            try
            {
                settings = _ownedConnection == null ? HttpEndpointUtility.CaptureConnectionSettings() : null;
                endpointUri = _ownedConnection?.Endpoint ?? BuildWebSocketUri(settings.BaseUrl);
            }
            catch (Exception ex)
            {
                string message = HttpEndpointUtility.RedactUrls(ex.Message);
                _state = TransportState.Disconnected(TransportDisplayName, message);
                McpLog.Error($"[WebSocket] {message}");
                return false;
            }

            // Get project root path (strip /Assets from dataPath) for focus nudging
            _projectPath = _ownedConnection?.ProjectPath;
            string dataPath = _ownedConnection == null ? Application.dataPath : null;
            if (!string.IsNullOrEmpty(dataPath))
            {
                string normalized = dataPath.TrimEnd('/', '\\');
                if (string.Equals(System.IO.Path.GetFileName(normalized), "Assets", StringComparison.Ordinal))
                {
                    _projectPath = System.IO.Path.GetDirectoryName(normalized) ?? normalized;
                }
                else
                {
                    _projectPath = normalized; // Fallback if path doesn't end with Assets
                }
            }

            Task previousStop;
            lock (_ownershipLock)
            {
                if (startVersion != _startVersion)
                    return false;
                // Internal restart cleanup must not invalidate this or a newer start intent.
                previousStop = StopOwnedAsync(null);
            }
            await previousStop;

            CancellationTokenSource lifecycleCts;
            CancellationToken lifecycleToken;
            lock (_ownershipLock)
            {
                // Stop can run while the old drain or this continuation is pending.
                if (startVersion != _startVersion)
                    return false;
                if (!_stopSettlement.IsCompletedSuccessfully || !_forcedCommandSettlement.IsCompletedSuccessfully)
                {
                    PublishUnsettledState();
                    return false;
                }
                lifecycleCts = new CancellationTokenSource();
                lifecycleToken = lifecycleCts.Token;
                _lifecycleCts = lifecycleCts;
                _isReconnectingFlag = 0;
                _endpointUri = endpointUri;
                // Publish the endpoint and credential only when this lifecycle owns the connection.
                // Pending starts must not change the credential used by an older reconnect worker.
                _apiKey = settings?.ApiKey ?? string.Empty;
                _useLocalAuth = settings == null || !settings.Remote;
                _sessionId = null;
            }

            var registeredConnection = await EstablishConnectionAsync(lifecycleToken);
            if (!registeredConnection.HasValue)
            {
                TransportState failure;
                lock (_ownershipLock)
                {
                    if (startVersion != _startVersion || !ReferenceEquals(_lifecycleCts, lifecycleCts))
                        return false;
                    failure = TransportState.Disconnected(TransportDisplayName, HttpEndpointUtility.RedactUrls(_state.Error ?? "Failed to start"));
                }
                await StopOwnedAsync(lifecycleCts, preservedFailure: failure, expectedStartVersion: startVersion);
                return false;
            }

            lock (_ownershipLock)
            {
                if (startVersion != _startVersion || !ReferenceEquals(_lifecycleCts, lifecycleCts) || lifecycleCts.IsCancellationRequested)
                    return false;
                // A close after the register send already handed recovery to a worker.
                return TryPublishConnected(registeredConnection.Value);
            }
        }

        public Task StopAsync() => StopOwnedAsync(null, invalidateStart: true);

        private async Task StopOwnedAsync(
            CancellationTokenSource expectedLifecycle,
            bool invalidateStart = false,
            TransportState preservedFailure = null,
            long? expectedStartVersion = null
        )
        {
            CancellationTokenSource lifecycleCts;
            Task observation;
            lock (_ownershipLock)
            {
                if (expectedStartVersion.HasValue && expectedStartVersion.Value != _startVersion)
                    return;
                if (invalidateStart)
                {
                    ++_startVersion;
                    if (_lifecycleCts == null && _stopSettlement.IsCompletedSuccessfully && _forcedCommandSettlement.IsCompletedSuccessfully)
                        _state = TransportState.Disconnected(TransportDisplayName);
                }
                lifecycleCts = _lifecycleCts;
                if (expectedLifecycle != null && !ReferenceEquals(lifecycleCts, expectedLifecycle))
                    return;
                if (lifecycleCts != null && !ReferenceEquals(_stoppingLifecycle, lifecycleCts))
                {
                    var socket = _socket;
                    var loops = CaptureConnectionLoops();
                    loops.Admission?.Retire();
                    var previous = _stopSettlement;
                    var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _stoppingLifecycle = lifecycleCts;
                    _stopSettlement = completion.Task;
                    _isConnected = false;
                    _state = preservedFailure ?? TransportState.Disconnected(TransportDisplayName);
                    // Publish ownership before cancellation can reenter Start/Stop.
                    // User cancellation callbacks must not block the Editor thread.
                    long stopVersion = _startVersion;
                    _ = Task.Run(() => CompleteOwnedStopAsync(previous, lifecycleCts, loops, socket, completion, preservedFailure, stopVersion));
                }
                observation = Task.WhenAll(_stopSettlement, _forcedCommandSettlement);
            }
            await ObserveControlAsync(observation, lifecycleCts).ConfigureAwait(false);
        }

        private async Task CompleteOwnedStopAsync(
            Task previous,
            CancellationTokenSource lifecycleCts,
            ConnectionLoops loops,
            ClientWebSocket socket,
            TaskCompletionSource<bool> completion,
            TransportState preservedFailure,
            long stopVersion
        )
        {
            try
            {
                await CancelOwnedAsync(loops.Cts).ConfigureAwait(false);
                await CancelOwnedAsync(lifecycleCts).ConfigureAwait(false);
                await Task.WhenAll(previous, StopCapturedConnectionLoopsAsync(loops)).ConfigureAwait(false);
                if (socket != null)
                {
                    try
                    {
                        using var closeBudget = new CancellationTokenSource(ControlObservationTimeout);
                        if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Shutdown", closeBudget.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        try
                        {
                            socket.Abort();
                        }
                        catch { }
                    }
                    finally
                    {
                        socket.Dispose();
                        Interlocked.CompareExchange(ref _socket, null, socket);
                    }
                }
                DisposeOwned(lifecycleCts);
                lock (_ownershipLock)
                {
                    if (ReferenceEquals(_lifecycleCts, lifecycleCts))
                    {
                        _lifecycleCts = null;
                        _isConnected = false;
                        _state =
                            stopVersion == _startVersion && preservedFailure != null ? preservedFailure : TransportState.Disconnected(TransportDisplayName);
                    }
                    if (ReferenceEquals(_stopSettlement, completion.Task))
                    {
                        _stopSettlement = Task.CompletedTask;
                        _stoppingLifecycle = null;
                    }
                    completion.TrySetResult(true);
                    ClearSettledState();
                }
            }
            catch (Exception error)
            {
                // A failed cleanup is not proof that the old owner stopped.
                completion.TrySetException(error);
                _ = completion.Task.Exception;
                lock (_ownershipLock)
                    if (ReferenceEquals(_lifecycleCts, lifecycleCts) || _lifecycleCts == null)
                        PublishUnsettledState();
            }
        }

        private async Task<bool> ObserveControlAsync(Task settlement, CancellationTokenSource owner, CancellationToken cancellation = default)
        {
            using var observation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            observation.CancelAfter(ControlObservationTimeout);
            try
            {
                await ConnectionCommandWork.WaitAsync(settlement, observation.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                lock (_ownershipLock)
                {
                    if (settlement.IsCompletedSuccessfully)
                        return true;
                    if (ReferenceEquals(_lifecycleCts, owner) || _lifecycleCts == null)
                        PublishUnsettledState();
                }
                return false;
            }
        }

        // Caller holds _ownershipLock. An observation limit never releases execution ownership.
        private void PublishUnsettledState()
        {
            _isConnected = false;
            _state = TransportState.Disconnected(
                TransportDisplayName,
                "execution_unsettled: previous connection work is still settling. New commands remain blocked until it finishes."
            );
        }

        private void ClearSettledState()
        {
            if (
                _lifecycleCts == null
                && _stopSettlement.IsCompletedSuccessfully
                && _forcedCommandSettlement.IsCompletedSuccessfully
                && _state.Error?.StartsWith("execution_unsettled:", StringComparison.Ordinal) == true
            )
                _state = TransportState.Disconnected(TransportDisplayName);
        }

        /// <summary>
        /// Synchronous teardown for use in beforeAssemblyReload where async is not possible.
        /// Skips the graceful close handshake and aborts the socket immediately. Live tasks retain their cancellation owners.
        /// The server handles ungraceful disconnects via its ping timeout.
        /// </summary>
        public void ForceStop()
        {
            CancellationTokenSource lifecycleCts;
            ConnectionLoops loops;
            ClientWebSocket socket;
            Task previousSettlement = null;
            TaskCompletionSource<bool> settlement = null;
            lock (_ownershipLock)
            {
                ++_startVersion;
                lifecycleCts = _lifecycleCts;
                loops = CaptureConnectionLoops();
                loops.Admission?.Retire();
                if (
                    lifecycleCts != null
                    || loops.Cts != null
                    || loops.Commands != null
                    || loops.Receive != null
                    || loops.KeepAlive != null
                    || loops.Registration != null
                    || loops.ToolSettings != null
                    || loops.Publisher != null
                )
                {
                    previousSettlement = Task.WhenAll(_forcedCommandSettlement, _stopSettlement);
                    settlement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    // Publish before cancellation callbacks can attempt a restart.
                    _forcedCommandSettlement = settlement.Task;
                }
                socket = _socket;
                _lifecycleCts = null;
                _connectionCts = null;
                _commandAdmission = null;
                _socket = null;
                _receiveTask = null;
                _keepAliveTask = null;
                _registrationTask = null;
                _toolSettingsRegistration = null;
                _toolSettingsNegotiated = false;
                _commandWork = null;
                _statePublisher = null;
                _largeResultNegotiated = false;
                _arbitrationOffered = false;
                _arbitrationNegotiated = false;
                _resumeNegotiated = false;
                _resumeOffered = false;
                _resumeOriginOffered = false;
                _resumeOriginNegotiated = false;
                _phaseTimingOffered = false;
                _phaseTimingNegotiated = false;
                _commandProgressOffered = false;
                _commandProgressNegotiated = false;
                Interlocked.Exchange(ref _isReconnectingFlag, 0);
                _isConnected = false;
                _state = TransportState.Disconnected(TransportDisplayName);
            }
            try
            {
                socket?.Abort();
            }
            catch { }
            try
            {
                socket?.Dispose();
            }
            catch { }
            if (settlement != null)
                _ = Task.Run(() => CompleteForcedStopAsync(previousSettlement, loops, lifecycleCts, settlement));
        }

        private async Task CompleteForcedStopAsync(
            Task previous,
            ConnectionLoops loops,
            CancellationTokenSource lifecycle,
            TaskCompletionSource<bool> settlement
        )
        {
            try
            {
                await CancelOwnedAsync(loops.Cts).ConfigureAwait(false);
                await CancelOwnedAsync(lifecycle).ConfigureAwait(false);
                await Task.WhenAll(previous, StopCapturedConnectionLoopsAsync(loops)).ConfigureAwait(false);
                DisposeOwned(lifecycle);
                lock (_ownershipLock)
                {
                    if (ReferenceEquals(_forcedCommandSettlement, settlement.Task))
                        _forcedCommandSettlement = Task.CompletedTask;
                    settlement.TrySetResult(true);
                    ClearSettledState();
                }
            }
            catch (Exception ex)
            {
                settlement.TrySetException(ex);
                _ = settlement.Task.Exception;
            }
        }

        // Stop, ForceStop and a reconnect can capture the same generation. Keep its
        // completed cancellation visible to late snapshots without retaining old sources.
        private Task CancelOwnedAsync(CancellationTokenSource source)
        {
            if (source == null)
                return Task.CompletedTask;
            var cleanup = _cancellations.GetValue(source, _ => new CancellationCleanup());
            lock (cleanup)
            {
                return cleanup.Cancellation ??= Task.Run(() =>
                {
                    try
                    {
                        source.Cancel();
                    }
                    catch { }
                });
            }
        }

        private sealed class CancellationCleanup
        {
            internal Task Cancellation;
            internal bool Disposed;
        }

        // Every caller has awaited CancelOwnedAsync and drained its captured work.
        private void DisposeOwned(CancellationTokenSource source)
        {
            if (source == null)
                return;
            if (!_cancellations.TryGetValue(source, out var cleanup))
                throw new InvalidOperationException("Missing cancellation owner.");
            lock (cleanup)
            {
                if (cleanup.Disposed)
                    return;
                cleanup.Disposed = true;
                source.Dispose();
            }
        }

        public Task<bool> VerifyAsync()
        {
            lock (_ownershipLock)
            {
                try
                {
                    return _connectionCts == null ? Task.FromResult(false) : VerifyConnectionAsync(_connectionCts.Token);
                }
                catch (ObjectDisposedException)
                {
                    return Task.FromResult(false);
                }
            }
        }

        private Task<bool> VerifyConnectionAsync(CancellationToken ownerToken)
        {
            lock (_ownershipLock)
            {
                if (!IsCurrentConnectionToken(ownerToken) || !RegistrationConfirmed || _socket?.State != WebSocketState.Open)
                    return Task.FromResult(false);
                if (_probe != null && !_probe.Task.IsCompleted)
                    return _probe.Task;
                var probe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                string challenge = _heartbeatNegotiated ? Guid.NewGuid().ToString("N") : null;
                _probe = probe;
                _probeChallenge = challenge;
                _ = ObserveProbeAsync(probe, challenge, ownerToken);
                return probe.Task;
            }
        }

        private async Task ObserveProbeAsync(TaskCompletionSource<bool> probe, string challenge, CancellationToken ownerToken)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ownerToken);
                // Older servers send their own periodic ping (normally every ten seconds).
                timeoutCts.CancelAfter(
                    challenge == null ? TimeSpan.FromSeconds(Math.Max(20, Math.Min(60, _keepAliveInterval.TotalSeconds + 5))) : TimeSpan.FromSeconds(5)
                );
                if (challenge != null)
                    await SendStateAsync(new JObject { ["type"] = "ping", ["challenge"] = challenge }, ownerToken, timeoutCts.Token).ConfigureAwait(false);
                await ConnectionCommandWork.WaitAsync(probe.Task, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                McpLog.Warn($"[WebSocket] Verify ping failed: {HttpEndpointUtility.RedactUrls(ex.Message)}");
            }
            finally
            {
                lock (_ownershipLock)
                {
                    probe.TrySetResult(false);
                    if (ReferenceEquals(_probe, probe))
                    {
                        _probe = null;
                        _probeChallenge = null;
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_ownershipLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                // Retire admission in the same critical section as terminal disposal.
                // Cleanup can require the Editor thread, so retain its actual completion.
                ForceStop();
                Task settlement = Task.WhenAll(_forcedCommandSettlement, _stopSettlement, _sendCompletion?.Task ?? Task.CompletedTask);
                _disposeSettlement = DisposeSendResourcesAsync(settlement);
            }
        }

        private async Task DisposeSendResourcesAsync(Task settlement)
        {
            try
            {
                await settlement.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[WebSocket] Dispose failed to stop cleanly: {ex.Message}");
            }
            // WhenAll observes all admitted send waits and releases, even on failure.
            _sendLock.Dispose();
        }

        private async Task<CancellationToken?> EstablishConnectionAsync(CancellationToken token)
        {
            ConnectionLoops loops;
            Task forcedSettlement;
            CancellationTokenSource lifecycleCts;
            Uri originalEndpoint;
            string apiKey;
            bool useLocalAuth;
            lock (_ownershipLock)
            {
                lifecycleCts = _lifecycleCts;
                if (lifecycleCts == null || token.IsCancellationRequested || ReferenceEquals(_stoppingLifecycle, lifecycleCts))
                    return null;
                try
                {
                    if (lifecycleCts.Token != token)
                        return null;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
                loops = CaptureConnectionLoops();
                forcedSettlement = _forcedCommandSettlement;
                originalEndpoint = _endpointUri;
                apiKey = _apiKey;
                useLocalAuth = _useLocalAuth;
            }
            // A manual restart may have no current loops after ForceStop, but its old handlers still own mutations.
            var settlement = Task.WhenAll(StopCapturedConnectionLoopsAsync(loops), forcedSettlement);
            if (!await ObserveControlAsync(settlement, lifecycleCts, token).ConfigureAwait(false))
                return null;
            token.ThrowIfCancellationRequested();
            var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var admission = new CommandAdmission();
            var registrationAck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken connectionToken = connectionCts.Token;
            bool ownsLifecycle;
            lock (_ownershipLock)
            {
                ownsLifecycle =
                    ReferenceEquals(_lifecycleCts, lifecycleCts) && !ReferenceEquals(_stoppingLifecycle, lifecycleCts) && !token.IsCancellationRequested;
                if (ownsLifecycle)
                {
                    _connectionCts = connectionCts;
                    _commandAdmission = admission;
                    // A registered reply can arrive before the Start/reconnect continuation.
                    _sessionId = null;
                    _registrationAck = registrationAck;
                    _heartbeatNegotiated = false;
                    _probe = null;
                    _probeChallenge = null;
                    _commandWork = new ConnectionCommandWork(connectionToken);
                    _largeResultNegotiated = false;
                    _commandCancellationNegotiated = false;
                    _compressionNegotiated = false;
                    _arbitrationOffered = false;
                    _arbitrationNegotiated = false;
                    _resumeNegotiated = false;
                    _resumeOffered = false;
                    _resumeOriginOffered = false;
                    _resumeOriginNegotiated = false;
                    _phaseTimingOffered = false;
                    _phaseTimingNegotiated = false;
                    _commandProgressOffered = false;
                    _commandProgressNegotiated = false;
                }
            }
            if (!ownsLifecycle)
            {
                admission.Dispose();
                connectionCts.Dispose();
                return null;
            }

            Uri connectedEndpoint = null;
            Exception lastConnectError = null;

            // Remote credentials are bound to an exact origin; localhost aliases are different origins.
            foreach (Uri candidate in useLocalAuth ? BuildConnectionCandidateUris(originalEndpoint) : new List<Uri> { originalEndpoint })
            {
                connectionToken.ThrowIfCancellationRequested();

                var socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = _socketKeepAliveInterval;
                if (_ownedConnection != null)
                {
                    socket.Options.Proxy = null;
                }

                // Add API key header if configured (for remote-hosted mode)
                if (!string.IsNullOrEmpty(apiKey))
                {
                    socket.Options.SetRequestHeader(AuthConstants.ApiKeyHeader, apiKey);
                }

                ClientWebSocket previousSocket;
                bool attemptAdmitted = false;
                lock (_ownershipLock)
                {
                    ownsLifecycle =
                        ReferenceEquals(_connectionCts, connectionCts)
                        && !ReferenceEquals(_stoppingLifecycle, lifecycleCts)
                        && !connectionToken.IsCancellationRequested;
                    previousSocket = null;
                    if (ownsLifecycle && _pendingConnectionAttempts.Count < MaxPendingConnectionAttempts && !_pendingConnectionAttempts.ContainsKey(candidate))
                    {
                        previousSocket = _socket;
                        _socket = socket;
                        _pendingConnectionAttempts.Add(candidate, socket);
                        attemptAdmitted = true;
                    }
                }
                if (!ownsLifecycle)
                {
                    socket.Dispose();
                    return null;
                }
                if (!attemptAdmitted)
                {
                    socket.Dispose();
                    lastConnectError = new InvalidOperationException(
                        "connection_establishment_unsettled: an earlier physical connection attempt is still settling. Retry after it finishes."
                    );
                    // Other address candidates can still use the remaining bounded slots.
                    continue;
                }
                previousSocket?.Dispose();

                bool connected = false;
                Task connecting = null;
                try
                {
                    if (useLocalAuth)
                    {
                        string launchToken = _ownedConnection?.LaunchToken ?? HttpEndpointUtility.ReadLocalAuthToken(candidate);
                        if (string.IsNullOrEmpty(launchToken))
                        {
                            throw new InvalidOperationException("Local authentication token not found. Start the local HTTP server first.");
                        }
                        socket.Options.SetRequestHeader(AuthConstants.LocalTokenHeader, launchToken);
                    }
                    // Establishment has its own budget: registration cannot time out an
                    // accepted TCP connection whose peer never completes the upgrade.
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(connectionToken))
                    {
                        deadline.CancelAfter(ControlObservationTimeout);
                        using var abort = deadline.Token.Register(socket.Abort);
                        connecting = socket.ConnectAsync(candidate, deadline.Token);
                        _ = connecting.ContinueWith(
                            completed =>
                            {
                                _ = completed.Exception;
                                lock (_ownershipLock)
                                    if (_pendingConnectionAttempts.TryGetValue(candidate, out ClientWebSocket owner) && ReferenceEquals(owner, socket))
                                        _pendingConnectionAttempts.Remove(candidate);
                            },
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default
                        );
                        // Some Mono runtimes do not settle a silent upgrade read on
                        // cancellation/Abort. Bound our observation independently.
                        await ConnectionCommandWork.WaitAsync(connecting, deadline.Token).ConfigureAwait(false);
                        deadline.Token.ThrowIfCancellationRequested();
                    }
                    lock (_ownershipLock)
                    {
                        if (!IsCurrentConnectionToken(connectionToken) || !ReferenceEquals(_socket, socket))
                            return null;
                        connectedEndpoint = candidate;
                        connected = true;
                    }
                    break;
                }
                catch (OperationCanceledException) when (connectionToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastConnectError = ex;
                    McpLog.Debug(
                        $"[WebSocket] Connect failed for {HttpEndpointUtility.GetDisplayUrl(candidate.AbsoluteUri)}: {HttpEndpointUtility.RedactUrls(ex.Message)}"
                    );
                }
                finally
                {
                    if (!connected)
                    {
                        socket.Dispose();
                        if (connecting == null)
                            lock (_ownershipLock)
                                if (_pendingConnectionAttempts.TryGetValue(candidate, out ClientWebSocket owner) && ReferenceEquals(owner, socket))
                                    _pendingConnectionAttempts.Remove(candidate);
                        if (connecting != null)
                            _ = connecting.ContinueWith(
                                completed =>
                                {
                                    _ = completed.Exception;
                                    // A late runtime completion cannot revive the retired candidate.
                                    socket.Dispose();
                                },
                                CancellationToken.None,
                                TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default
                            );
                        lock (_ownershipLock)
                            if (ReferenceEquals(_socket, socket))
                                _socket = null;
                    }
                }
            }

            if (connectedEndpoint == null)
            {
                string errorMsg = "Connection failed. Check that the server URL is correct, the server is running, and your API key (if required) is valid.";
                lock (_ownershipLock)
                    if (IsCurrentConnectionToken(connectionToken) && !ReferenceEquals(_stoppingLifecycle, lifecycleCts))
                    {
                        _state = TransportState.Disconnected(TransportDisplayName, errorMsg);
                        McpLog.Error($"[WebSocket] {errorMsg} (Detail: {HttpEndpointUtility.RedactUrls(lastConnectError?.Message) ?? "Unknown error"})");
                    }
                return null;
            }

            if (!string.Equals(connectedEndpoint.Host, originalEndpoint.Host, StringComparison.OrdinalIgnoreCase))
            {
                McpLog.Warn($"[WebSocket] Connected via fallback host '{connectedEndpoint.Host}' after '{originalEndpoint.Host}' failed.");
                if (!TryPublishConnectedEndpoint(connectionToken, connectedEndpoint))
                    return null;
            }

            StartBackgroundLoops(connectionToken);

            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
                deadline.CancelAfter(ControlObservationTimeout);
                await SendRegisterAsync(connectionToken, deadline.Token).ConfigureAwait(false);
                await ConnectionCommandWork.WaitAsync(registrationAck.Task, deadline.Token).ConfigureAwait(false);
                if (!registrationAck.Task.Result)
                    return null;
            }
            catch (Exception ex)
            {
                string regMsg = $"Registration with server failed: {HttpEndpointUtility.RedactUrls(ex.Message)}";
                lock (_ownershipLock)
                    if (IsCurrentConnectionToken(connectionToken) && !ReferenceEquals(_stoppingLifecycle, lifecycleCts))
                    {
                        registrationAck.TrySetResult(false);
                        admission.Retire();
                        _state = TransportState.Disconnected(TransportDisplayName, regMsg);
                        McpLog.Error($"[WebSocket] {regMsg}");
                    }
                return null;
            }

            return connectionToken;
        }

        // These tokens are observed by admission only: never register callbacks or pass
        // them to a handler. Retirement must finish before user cancellation can run.
        private sealed class CommandAdmission : IDisposable
        {
            private readonly object gate = new object();
            private CancellationTokenSource source = new CancellationTokenSource();
            internal CancellationToken Token { get; }

            internal CommandAdmission() => Token = source.Token;

            internal void Retire()
            {
                lock (gate)
                    source?.Cancel();
            }

            public void Dispose()
            {
                lock (gate)
                {
                    source?.Cancel();
                    source?.Dispose();
                    source = null;
                }
            }
        }

        private sealed class ConnectionLoops
        {
            public ClientWebSocket Socket;
            public CancellationTokenSource Cts;
            public CommandAdmission Admission;
            public Task Receive;
            public Task KeepAlive;
            public Task Registration;
            public ToolSettingsRegistration ToolSettings;
            public ConnectionCommandWork Commands;
            public EditorStatePublisher Publisher;
            public Task PublisherCompletion = Task.CompletedTask;
        }

        // Caller holds _ownershipLock; cancellation callbacks run only after capture.
        private ConnectionLoops CaptureConnectionLoops() =>
            new ConnectionLoops
            {
                Socket = _socket,
                Cts = _connectionCts,
                Admission = _commandAdmission,
                Receive = _receiveTask,
                KeepAlive = _keepAliveTask,
                Registration = _registrationTask,
                ToolSettings = _toolSettingsRegistration,
                Commands = _commandWork,
                Publisher = _statePublisher,
                PublisherCompletion = _statePublisherCompletion,
            };

        // Callers hold _ownershipLock when checking and publishing connection state.
        private bool IsCurrentConnectionToken(CancellationToken token)
        {
            if (_disposed || token.IsCancellationRequested || _connectionCts == null || _commandAdmission?.Token.IsCancellationRequested == true)
                return false;
            try
            {
                return _connectionCts.Token == token;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        // Caller holds _ownershipLock. Registration can finish after this generation closed.
        private bool TryPublishConnected(CancellationToken token, bool releaseReconnectWorker = false)
        {
            if (!IsCurrentConnectionToken(token) || !RegistrationConfirmed)
                return false;
            _state = TransportState.Connected(
                TransportDisplayName,
                sessionId: _sessionId,
                details: HttpEndpointUtility.GetDisplayUrl(_endpointUri.AbsoluteUri)
            );
            _isConnected = true;
            // A close observed after publication must be able to claim its own worker.
            if (releaseReconnectWorker)
                _isReconnectingFlag = 0;
            return true;
        }

        private bool TryPublishConnectedEndpoint(CancellationToken token, Uri endpoint)
        {
            lock (_ownershipLock)
            {
                if (!IsCurrentConnectionToken(token))
                    return false;
                _endpointUri = endpoint;
                return true;
            }
        }

        /// <summary>Stops only the connection loops captured by the owning operation.</summary>
        private Task StopCapturedConnectionLoopsAsync(ConnectionLoops loops)
        {
            loops.Admission?.Retire();
            return Task.Run(() => DrainCapturedConnectionLoopsAsync(loops));
        }

        private async Task DrainCapturedConnectionLoopsAsync(ConnectionLoops loops)
        {
            // Keep the captured owners across awaits; a replacement may change fields.
            await CancelOwnedAsync(loops.Cts).ConfigureAwait(false);
            lock (_ownershipLock)
            {
                // Registration may have replaced a coordinator or publisher after capture.
                // Cancellation is now settled, so no later adoption can start a send.
                if (loops.Cts != null && ReferenceEquals(_connectionCts, loops.Cts))
                {
                    loops.Publisher ??= _statePublisher;
                    loops.PublisherCompletion = _statePublisherCompletion;
                    loops.Registration = _registrationTask;
                    loops.ToolSettings = _toolSettingsRegistration;
                }
            }
            loops.Publisher?.Dispose();
            loops.ToolSettings?.Dispose();
            if (!loops.PublisherCompletion.IsCompleted)
            {
                // A socket send may need Abort to settle despite token cancellation.
                // Close/Dispose normally follows this drain, so release the captured I/O
                // now without touching a newer connection's socket.
                try
                {
                    loops.Socket?.Abort();
                }
                catch { }
            }
            await loops.PublisherCompletion.ConfigureAwait(false);
            _ = Interlocked.CompareExchange(ref _statePublisherCompletion, Task.CompletedTask, loops.PublisherCompletion);
            if (loops.ToolSettings != null)
            {
                await loops.ToolSettings.Completion.ConfigureAwait(false);
                Interlocked.CompareExchange(ref _toolSettingsRegistration, null, loops.ToolSettings);
            }
            if (loops.Publisher != null)
                Interlocked.CompareExchange(ref _statePublisher, null, loops.Publisher);
            if (loops.Commands != null)
            {
                await loops.Commands.DrainAsync().ConfigureAwait(false);
                Interlocked.CompareExchange(ref _commandWork, null, loops.Commands);
            }
            if (loops.Registration != null)
            {
                try
                {
                    await loops.Registration.ConfigureAwait(false);
                }
                catch { }
                _ = Interlocked.CompareExchange(ref _registrationTask, null, loops.Registration);
            }
            if (loops.Receive != null)
            {
                try
                {
                    await loops.Receive.ConfigureAwait(false);
                }
                catch { }
                _ = Interlocked.CompareExchange(ref _receiveTask, null, loops.Receive);
            }
            if (loops.KeepAlive != null)
            {
                try
                {
                    await loops.KeepAlive.ConfigureAwait(false);
                }
                catch { }
                _ = Interlocked.CompareExchange(ref _keepAliveTask, null, loops.KeepAlive);
            }
            if (loops.Admission != null)
            {
                loops.Admission.Dispose();
                Interlocked.CompareExchange(ref _commandAdmission, null, loops.Admission);
            }
            if (loops.Cts != null)
            {
                DisposeOwned(loops.Cts);
                Interlocked.CompareExchange(ref _connectionCts, null, loops.Cts);
            }
        }

        private void StartBackgroundLoops(CancellationToken token)
        {
            lock (_ownershipLock)
            {
                if (token.IsCancellationRequested || _connectionCts == null)
                    return;
                try
                {
                    if (_connectionCts.Token != token)
                        return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                if ((_receiveTask != null && !_receiveTask.IsCompleted) || (_keepAliveTask != null && !_keepAliveTask.IsCompleted))
                {
                    return;
                }

                _receiveTask = Task.Run(() => ReceiveLoopAsync(token), CancellationToken.None);
                _keepAliveTask = Task.Run(() => KeepAliveLoopAsync(token), CancellationToken.None);
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken token)
        {
            ClientWebSocket socket;
            lock (_ownershipLock)
            {
                if (!IsCurrentConnectionToken(token))
                    return;
                socket = _socket;
            }
            if (socket == null)
                return;
            using var reader = new WebSocketMessageReader();
            while (!token.IsCancellationRequested)
            {
                try
                {
                    string message = await reader.ReadAsync(socket, token).ConfigureAwait(false);
                    if (message == null)
                    {
                        await HandleSocketClosureAsync(reader.CloseReason, token).ConfigureAwait(false);
                        break;
                    }
                    if (message.Length == 0)
                        continue;
                    await HandleMessageAsync(message, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // A canceled write can abort the socket and cancel ReceiveAsync
                    // without canceling this connection's lifetime.
                    if (!token.IsCancellationRequested)
                        await HandleSocketClosureAsync("WebSocket receive canceled", token).ConfigureAwait(false);
                    break;
                }
                catch (WebSocketException wse)
                {
                    McpLog.Warn($"[WebSocket] Receive loop error: {wse.Message}");
                    await HandleSocketClosureAsync(wse.Message, token).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[WebSocket] Unexpected receive error: {HttpEndpointUtility.RedactUrls(ex.Message)}");
                    await HandleSocketClosureAsync(ex.Message, token).ConfigureAwait(false);
                    break;
                }
            }
        }

        private async Task HandleMessageAsync(string message, CancellationToken token)
        {
            JObject payload;
            try
            {
                payload = TransportJson.ParseWebSocketMessage(message);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[WebSocket] Invalid JSON payload: {HttpEndpointUtility.RedactUrls(ex.Message)}");
                return;
            }

            string messageType = payload.Value<string>("type") ?? string.Empty;

            switch (messageType)
            {
                case "welcome":
                    ApplyWelcome(payload, token);
                    break;
                case "registered":
                    await HandleRegisteredAsync(payload, token).ConfigureAwait(false);
                    break;
                case "tool_settings_result":
                    lock (_ownershipLock)
                    {
                        if (!IsCurrentConnectionToken(token) || !_toolSettingsNegotiated)
                            break;
                        if (_toolSettingsRegistration != null)
                            _toolSettingsRegistration.HandleReceipt(payload);
                        else
                            _toolSettingsState.AcceptReceipt(_connectionCts, payload);
                    }
                    break;
                case "execute":
                    await HandleExecuteAsync(payload, token).ConfigureAwait(false);
                    break;
                case "cancel":
                    ConnectionCommandWork work;
                    bool journalCancel;
                    lock (_ownershipLock)
                    {
                        if (!IsCurrentConnectionToken(token) || !_commandCancellationNegotiated)
                            break;
                        work = _commandWork;
                        journalCancel =
                            _resumeNegotiated
                            && payload["resume"] is JObject envelope
                            && (envelope.Property("origin_generation") == null || _resumeOriginNegotiated);
                    }
                    work?.TryCancel(payload.Value<string>("id"));
                    if (work != null && journalCancel && payload["resume"] is JObject cancelResume && (string)cancelResume["action"] == "cancel")
                    {
                        if (!work.TryStartControl(() => RecordCancelAsync(payload, cancelResume, token)))
                            throw new IOException("Command cancellation queue is full or closed");
                    }
                    break;
                case "ping":
                    await AnswerPingAsync(payload, token).ConfigureAwait(false);
                    break;
                case "pong":
                    lock (_ownershipLock)
                        if (
                            IsCurrentConnectionToken(token)
                            && _heartbeatNegotiated
                            && _probeChallenge != null
                            && payload["challenge"]?.Type == JTokenType.String
                            && (string)payload["challenge"] == _probeChallenge
                        )
                            _probe?.TrySetResult(true);
                    break;
                default:
                    // No-op for unrecognised types (keep-alives, telemetry, etc.)
                    break;
            }
        }

        private async Task RecordCancelAsync(JObject payload, JObject resume, CancellationToken token)
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                ScheduleCommandDeadline(
                    deadline,
                    (int)DefaultCommandTimeout.TotalSeconds,
                    0,
                    resume.Value<long?>("deadline_unix_ms"),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                );
                await TransportCommandDispatcher
                    .AdmitResumeAsync(
                        new Command
                        {
                            type = payload.Value<string>("name"),
                            @params = payload["params"] as JObject,
                            resume = resume,
                        },
                        deadline.Token
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                await HandleSocketClosureAsync(ex.Message, token).ConfigureAwait(false);
            }
        }

        private void ApplyWelcome(JObject payload, CancellationToken token)
        {
            int? keepAliveSeconds = payload.Value<int?>("keepAliveInterval");
            int? serverTimeoutSeconds = payload.Value<int?>("serverTimeout");
            lock (_ownershipLock)
            {
                if (!IsCurrentConnectionToken(token))
                    return;
                _arbitrationOffered = HasCapability(payload, NativeCommandArbitrator.Capability);
                _resumeOffered = HasCapability(payload, CommandResumeJournal.Capability);
                _resumeOriginOffered = _resumeOffered && HasCapability(payload, CommandResumeJournal.OriginCapability);
                if (!_resumeOriginOffered)
                    _resumeOriginNegotiated = false;
                if (!_resumeOffered)
                    _resumeNegotiated = false;
                if (!_arbitrationOffered)
                    _arbitrationNegotiated = false;
                _phaseTimingOffered = HasCapability(payload, CommandPhaseTiming.Capability);
                if (!_phaseTimingOffered)
                    _phaseTimingNegotiated = false;
                _commandProgressOffered = HasCommandProgressCapability(payload);
                if (!_commandProgressOffered)
                    _commandProgressNegotiated = false;
                if (keepAliveSeconds.HasValue && keepAliveSeconds.Value > 0)
                {
                    _keepAliveInterval = TimeSpan.FromSeconds(keepAliveSeconds.Value);
                    _socketKeepAliveInterval = _keepAliveInterval;
                }

                if (serverTimeoutSeconds.HasValue)
                {
                    int sourceSeconds = keepAliveSeconds ?? serverTimeoutSeconds.Value;
                    int safeSeconds = Math.Max(5, Math.Min(serverTimeoutSeconds.Value, sourceSeconds));
                    _socketKeepAliveInterval = TimeSpan.FromSeconds(safeSeconds);
                }
            }
        }

        private Task HandleRegisteredAsync(JObject payload, CancellationToken token)
        {
            string newSessionId = payload.Value<string>("session_id");
            if (!string.IsNullOrEmpty(newSessionId))
            {
                lock (_ownershipLock)
                {
                    if (!IsCurrentConnectionToken(token))
                        return Task.CompletedTask;
                    _sessionId = newSessionId;
                    _heartbeatNegotiated = HasCapability(payload, HeartbeatCapability);
                    _toolSettingsNegotiated = HasCapability(payload, ToolSettingsState.Capability);
                    ToolSettingsRegistration predecessor = _toolSettingsRegistration;
                    predecessor?.Dispose();
                    Task predecessorCompletion = predecessor?.Completion ?? Task.CompletedTask;
                    long generation = ++_registrationGeneration;
                    // State ownership is per registration, while callbacks retain connection
                    // identity separately from the coordinator's linked work cancellation.
                    _toolSettingsRegistration = new ToolSettingsRegistration(
                        _toolSettingsState,
                        new object(),
                        newSessionId,
                        _toolSettingsNegotiated,
                        workToken => CaptureToolSettingsForOwnerOnMainThreadAsync(token, workToken),
                        (frame, workToken) => SendStateAsync(frame, token, workToken),
                        token,
                        TimeSpan.FromSeconds(5)
                    );
                    _largeResultNegotiated = HasCapability(payload, LargeResultWriter.Capability);
                    _compressionNegotiated = _largeResultNegotiated && HasCapability(payload, LargeResultWriter.CompressionCapability);
                    _commandCancellationNegotiated = HasCapability(payload, ConnectionCommandWork.CancellationCapability);
                    _arbitrationNegotiated = _arbitrationOffered && HasCapability(payload, NativeCommandArbitrator.Capability);
                    _resumeNegotiated = _resumeOffered && HasCapability(payload, CommandResumeJournal.Capability);
                    _resumeOriginNegotiated = _resumeNegotiated && _resumeOriginOffered && HasCapability(payload, CommandResumeJournal.OriginCapability);
                    _phaseTimingNegotiated = _phaseTimingOffered && HasCapability(payload, CommandPhaseTiming.Capability);
                    _commandProgressNegotiated = _commandProgressOffered && HasCommandProgressCapability(payload);
                    _statePublisher?.Dispose();
                    _statePublisher = null;
                    _state = TransportState.Connected(
                        TransportDisplayName,
                        sessionId: newSessionId,
                        details: HttpEndpointUtility.GetDisplayUrl(_endpointUri.AbsoluteUri)
                    );
                    _registrationAck?.TrySetResult(true);
                    // Every registered frame owns a request. Retain both the previous
                    // registration and any later refresh until their actual work settles.
                    Task previousRegistration = _registrationTask?.IsCompletedSuccessfully == false ? _registrationTask : Task.CompletedTask;
                    _registrationTask = Task.WhenAll(
                        previousRegistration,
                        predecessorCompletion,
                        CompleteRegistrationAsync(payload, token, generation, _toolSettingsRegistration)
                    );
                }
                // Validate again when the deferred main-thread write actually executes.
                if (_ownedConnection == null)
                    EditorApplication.delayCall += () => PersistSessionIdIfCurrent(newSessionId, token);
                McpLog.Info($"[WebSocket] Registered with session ID: {newSessionId}", false);
            }
            return Task.CompletedTask;
        }

        private bool IsCurrentRegistration(CancellationToken token, long generation) =>
            IsCurrentConnectionToken(token) && generation == _registrationGeneration;

        private async Task CompleteRegistrationAsync(JObject payload, CancellationToken token, long generation, ToolSettingsRegistration registration)
        {
            try
            {
                if (_toolDiscoveryService != null)
                    await registration.RequestAsync().ConfigureAwait(false);
                if (HasCapability(payload, EditorStatePublisher.Capability))
                {
                    await TransportCommandDispatcher
                        .RunOnMainThreadAsync(
                            () =>
                            {
                                lock (_ownershipLock)
                                {
                                    if (!IsCurrentRegistration(token, generation))
                                        return null;
                                    return EditorStatePublisher.Start(
                                        (state, sendToken) => SendStateAsync(state, token, sendToken),
                                        token,
                                        publisher =>
                                        {
                                            EditorStatePublisher previous;
                                            lock (_ownershipLock)
                                            {
                                                if (IsCurrentRegistration(token, generation))
                                                {
                                                    previous = _statePublisher;
                                                    _statePublisher = publisher;
                                                    // Repeated registration may replace a sender before its
                                                    // canceled send settles. Retain every connection-owned send.
                                                    _statePublisherCompletion = _statePublisherCompletion.IsCompletedSuccessfully
                                                        ? publisher.Completion
                                                        : Task.WhenAll(_statePublisherCompletion, publisher.Completion);
                                                }
                                                else
                                                    previous = publisher;
                                            }
                                            previous?.Dispose();
                                        }
                                    );
                                }
                            },
                            token
                        )
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Task closure;
                lock (_ownershipLock)
                    closure = IsCurrentRegistration(token, generation) ? HandleSocketClosureAsync(ex.Message, token) : Task.CompletedTask;
                await closure.ConfigureAwait(false);
            }
        }

        private void PersistSessionIdIfCurrent(string sessionId, CancellationToken token)
        {
            if (_ownedConnection != null)
                return;
            try
            {
                lock (_ownershipLock)
                {
                    if (!IsCurrentConnectionToken(token) || _sessionId != sessionId)
                        return;
                    ProjectIdentityUtility.PersistSessionIdOnMainThread(sessionId);
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to persist session ID: {ex.Message}");
            }
        }

        private async Task SendRegisterToolsAsync(CancellationToken token)
        {
            if (_toolDiscoveryService == null)
                return;
            ToolSettingsRegistration registration;
            lock (_ownershipLock)
            {
                if (!IsCurrentConnectionToken(token))
                    throw new OperationCanceledException(token);
                registration = _toolSettingsRegistration;
            }
            if (registration != null)
                await registration.RequestAsync().ConfigureAwait(false);
        }

        private Task<ToolSettingsSnapshot> CaptureToolSettingsOnMainThreadAsync(CancellationToken token) =>
            CaptureToolSettingsForOwnerOnMainThreadAsync(token, token);

        private Task<ToolSettingsSnapshot> CaptureToolSettingsForOwnerOnMainThreadAsync(CancellationToken ownerToken, CancellationToken workToken) =>
            TransportCommandDispatcher.RunOnMainThreadAsync(
                () =>
                {
                    workToken.ThrowIfCancellationRequested();
                    lock (_ownershipLock)
                        if (!IsCurrentConnectionToken(ownerToken))
                            throw new OperationCanceledException(ownerToken);
                    try
                    {
                        var enabled = new List<ToolMetadata>();
                        var enablement = new JObject();
                        foreach (var tool in _toolDiscoveryService.DiscoverAllTools())
                        {
                            if (tool.InvalidDeclaration)
                                continue;
                            bool active = _toolDiscoveryService.IsToolEnabled(tool.Name);
                            enablement[tool.Name] = active;
                            if (active)
                                enabled.Add(tool);
                        }
                        var complete = BuildToolsRegistration(enabled);
                        lock (_ownershipLock)
                        {
                            workToken.ThrowIfCancellationRequested();
                            if (!IsCurrentConnectionToken(ownerToken))
                                throw new OperationCanceledException(ownerToken);
                            return _toolSettingsState.Capture((JArray)complete["tools"], enablement);
                        }
                    }
                    catch (Exception error) when (!(error is OperationCanceledException))
                    {
                        lock (_ownershipLock)
                            if (!workToken.IsCancellationRequested && IsCurrentConnectionToken(ownerToken))
                                _toolSettingsState.PreparationFailed(ToolSettingsState.CaptureFailureMessage(error.GetBaseException().GetType().Name));
                        throw;
                    }
                },
                workToken
            );

        private static JObject BuildToolsRegistration(IReadOnlyList<ToolMetadata> tools)
        {
            var toolsArray = new JArray();

            foreach (var tool in tools)
            {
                if (tool.InvalidDeclaration)
                    continue;
                var toolObj = new JObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["structured_output"] = tool.StructuredOutput,
                    ["requires_polling"] = tool.RequiresPolling,
                    ["poll_action"] = tool.PollAction ?? "status",
                    ["max_poll_seconds"] = tool.MaxPollSeconds,
                    ["group"] = string.IsNullOrWhiteSpace(tool.Group) ? "core" : tool.Group,
                };

                var paramsArray = new JArray();
                if (tool.Parameters != null)
                {
                    foreach (var p in tool.Parameters)
                    {
                        paramsArray.Add(
                            new JObject
                            {
                                ["name"] = p.Name,
                                ["description"] = p.Description,
                                ["type"] = p.Type,
                                ["required"] = p.Required,
                                ["default_value"] = p.DefaultValue,
                            }
                        );
                    }
                }
                toolObj["parameters"] = paramsArray;
                ToolSchemaBuilder.AppendSchema(toolObj, tool);
                toolsArray.Add(toolObj);
            }

            return new JObject { ["type"] = "register_tools", ["tools"] = toolsArray };
        }

        public async Task ReregisterToolsAsync()
        {
            if (!IsConnected || _lifecycleCts == null)
            {
                McpLog.Warn("[WebSocket] Cannot reregister tools: not connected");
                return;
            }

            try
            {
                CancellationToken token;
                lock (_ownershipLock)
                {
                    if (_connectionCts == null)
                        return;
                    token = _connectionCts.Token;
                }
                await SendRegisterToolsAsync(token).ConfigureAwait(false);
                McpLog.Info("[WebSocket] Tool registration attempt settled; consult its acknowledgement status.", false);
            }
            catch (System.OperationCanceledException)
            {
                McpLog.Warn("[WebSocket] Tool reregistration cancelled");
            }
            catch (System.Exception ex)
            {
                McpLog.Error($"[WebSocket] Tool reregistration failed: {ex.Message}");
            }
        }

        internal static double CommandDeadlineRemainingMilliseconds(int timeoutSeconds, double elapsedMilliseconds, long? resumeDeadline, long now)
        {
            double nativeMilliseconds = (double)Math.Max(1, Math.Min(int.MaxValue / 1000, timeoutSeconds)) * 1000 - elapsedMilliseconds;
            // Convert before subtraction to avoid overflowing when a wire deadline is extreme.
            double remaining = resumeDeadline.HasValue ? Math.Min(nativeMilliseconds, (double)resumeDeadline.Value - now) : nativeMilliseconds;
            return Math.Max(0, Math.Min(int.MaxValue, remaining));
        }

        internal static void ScheduleCommandDeadline(
            CancellationTokenSource deadline,
            int timeoutSeconds,
            double elapsedMilliseconds,
            long? resumeDeadline,
            long now
        )
        {
            double remaining = CommandDeadlineRemainingMilliseconds(timeoutSeconds, elapsedMilliseconds, resumeDeadline, now);
            if (remaining <= 0)
                deadline.Cancel();
            else
                deadline.CancelAfter(TimeSpan.FromMilliseconds(remaining));
        }

        private async Task HandleExecuteAsync(JObject payload, CancellationToken token)
        {
            var timeoutClock = System.Diagnostics.Stopwatch.StartNew();
            if (payload["resume"] != null && !(payload["resume"] is JObject))
                throw new InvalidOperationException("Invalid command continuation envelope");
            string commandId = payload.Value<string>("id");
            string commandName = payload.Value<string>("name");
            JObject parameters = payload.Value<JObject>("params") ?? new JObject();
            int timeoutSeconds = payload.Value<int?>("timeout") ?? (int)DefaultCommandTimeout.TotalSeconds;

            if (string.IsNullOrEmpty(commandId) || string.IsNullOrEmpty(commandName))
            {
                McpLog.Warn("[WebSocket] Invalid execute payload (missing id or name)");
                return;
            }

            ConnectionCommandWork work;
            CommandAdmission admission;
            string sessionId;
            bool progressNegotiated;
            bool phaseTimingNegotiated;
            bool arbitrationNegotiated;
            bool resumeNegotiated;
            bool originNegotiated;
            lock (_ownershipLock)
            {
                if (!IsCurrentConnectionToken(token))
                    return;
                work = _commandWork;
                admission = _commandAdmission;
                sessionId = _sessionId;
                progressNegotiated = _commandProgressNegotiated;
                phaseTimingNegotiated = _phaseTimingNegotiated;
                arbitrationNegotiated = _arbitrationNegotiated;
                resumeNegotiated = _resumeNegotiated;
                originNegotiated = _resumeOriginNegotiated;
            }
            if (work == null)
                return;
            var deadline = new CancellationTokenSource();
            var command = new Command
            {
                type = commandName,
                @params = parameters,
                arbitration = arbitrationNegotiated ? payload["arbitration"] as JObject : null,
                server_info = payload["server_info"],
                resume = payload["resume"] as JObject,
                EditorClockRequest =
                    commandName == "get_editor_state"
                    && (!parameters.HasValues || parameters.Count == 1 && parameters["expected_editor_generation"]?.Type == JTokenType.String)
                    && payload["editor_clock_request"]?.Type == JTokenType.String
                    && (string)payload["editor_clock_request"] == commandId
                        ? commandId
                        : null,
            };
            if (command.resume != null)
            {
                if (!resumeNegotiated || command.resume.Property("origin_generation") != null && !originNegotiated)
                {
                    deadline.Dispose();
                    await SendCommandResultAsync(commandId, new { status = "error", error = "Command continuation was not negotiated" }, token)
                        .ConfigureAwait(false);
                    return;
                }
            }
            long? resumeDeadline = command.resume?.Value<long>("deadline_unix_ms");
            var request = new QueuedCommand
            {
                Id = commandId,
                Command = command,
                TimeoutClock = timeoutClock,
                Deadline = deadline,
                Timing = CommandPhaseTiming.CreateForCommand(McpLogRecord.IsEnabled, phaseTimingNegotiated, payload),
                Owner = work,
                Admission = admission,
                SessionId = sessionId,
                Progress = progressNegotiated && RequestsCommandProgress(payload, commandId) ? new CommandProgressBuffer() : null,
            };
            // Only negotiated peers can relax the legacy FIFO predecessor. Native admission
            // still rechecks the actual handler identity and all current owner barriers.
            bool bypass = AllowsArbitrationBypass(arbitrationNegotiated, command);
            string rejection = work.TryStartWithAsyncCancellation(
                commandId,
                previous =>
                {
                    // Publish queue ownership before even an already-expired deadline
                    // can schedule user cancellation callbacks.
                    request.BindConnectionCancellation(token);
                    request.ScheduleDeadline(timeoutSeconds, resumeDeadline);
                    return ExecuteQueuedCommandAsync(previous, request, token);
                },
                request.CancelAsync,
                bypass,
                request.Dispose
            );
            if (rejection != null)
            {
                request.Progress?.Dispose();
                request.Dispose();
                request.Timing?.ExecutionDone();
                try
                {
                    var response =
                        rejection == "Command queue is full" && (command.resume != null || command.arbitration != null)
                            ? TransportCommandResponse.QueueCapacity(command.arbitration, command.resume)
                            : TransportCommandResponse.FromObject(new { status = "error", error = rejection });
                    await SendTimedCommandResultAsync(commandId, response, token, request.Timing).ConfigureAwait(false);
                    request.Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Sent);
                }
                catch (OperationCanceledException)
                {
                    request.Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Canceled);
                    throw;
                }
                catch
                {
                    request.Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Failed);
                    throw;
                }
            }
        }

        internal static bool AllowsArbitrationBypass(bool negotiated, Command command)
        {
            if (!negotiated || command == null || !TransportCommandResponse.IsBoundRequest(command.arbitration))
                return false;
            // ping is implemented by the transport dispatcher itself, even if a custom
            // registry handler publishes that name. Its identity is therefore audited here.
            bool ping = string.Equals(command.type, "ping", StringComparison.OrdinalIgnoreCase);
            return ToolOperationPolicy
                    .Resolve(ping ? "ping" : command.type, command.@params ?? new JObject(), ping || CommandRegistry.IsTrustedBuiltInHandler(command.type))
                    .Mode != ToolOperationMode.Exclusive;
        }

        private sealed class QueuedCommand : IDisposable
        {
            public string Id;
            public Command Command;
            public System.Diagnostics.Stopwatch TimeoutClock;
            public CancellationTokenSource Deadline;
            public CommandPhaseTiming Timing;
            public ConnectionCommandWork Owner;
            public CommandAdmission Admission;
            public string SessionId;
            public CommandProgressBuffer Progress;
            public Task Response;
            private readonly CommandAdmission cancellation = new CommandAdmission();
            private Timer deadlineTimer;
            private double deadlineAtMilliseconds = double.PositiveInfinity;

            public bool DeadlineElapsed() => TimeoutClock != null && TimeoutClock.Elapsed.TotalMilliseconds >= deadlineAtMilliseconds;

            public bool DeliveryStopped() =>
                RequestCancellation.IsCancellationRequested || Admission?.Token.IsCancellationRequested == true || DeadlineElapsed();

            private CancellationTokenSource delivery;
            private bool deadlineExpired;
            private readonly object cancellationGate = new object();
            private CancellationTokenRegistration connectionCancellation;
            private Task cancellationTask;
            private bool cancellationFinished;
            public CancellationToken RequestCancellation => cancellation.Token;
            public bool CancelRequested => RequestCancellation.IsCancellationRequested && !deadlineExpired;

            public void BindConnectionCancellation(CancellationToken token) => connectionCancellation = token.Register(() => _ = CancelAsync());

            public void ScheduleDeadline(int timeoutSeconds, long? resumeDeadline)
            {
                double elapsed = TimeoutClock.Elapsed.TotalMilliseconds;
                double remainingMilliseconds = CommandDeadlineRemainingMilliseconds(
                    timeoutSeconds,
                    elapsed,
                    resumeDeadline,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                );
                deadlineAtMilliseconds = elapsed + remainingMilliseconds;
                if (remainingMilliseconds <= 0)
                    Expire();
                else
                {
                    deadlineTimer = new Timer(_ => Expire(), null, Timeout.Infinite, Timeout.Infinite);
                    deadlineTimer.Change(TimeSpan.FromMilliseconds(remainingMilliseconds), Timeout.InfiniteTimeSpan);
                }
            }

            private void Expire() => Owner.TryCancel(Id, CancelAsync, CancelDeadlineAsync);

            private Task CancelDeadlineAsync()
            {
                deadlineExpired = true;
                return CancelAsync();
            }

            public Task CancelAsync()
            {
                lock (cancellationGate)
                {
                    if (!RequestCancellation.IsCancellationRequested)
                    {
                        cancellation.Retire();
                        // Cancel an in-flight send off the receive loop, even after the
                        // handler settled. Never restart a partially transmitted result.
                        delivery?.CancelAfter(TimeSpan.Zero);
                    }
                    if (cancellationFinished)
                        return Task.CompletedTask;
                    if (cancellationTask == null)
                    {
                        Progress?.Close();
                        cancellationTask = Task.Run(() => Deadline.Cancel());
                    }
                    return cancellationTask;
                }
            }

            public CancellationToken BeginDelivery(CancellationToken ownerToken, out bool interrupted)
            {
                lock (cancellationGate)
                {
                    // The timer itself may be queued behind other callbacks. No
                    // healthy result may begin transmission past its deadline.
                    if (!RequestCancellation.IsCancellationRequested && DeadlineElapsed())
                    {
                        deadlineExpired = true;
                        cancellation.Retire();
                    }
                    delivery = CancellationTokenSource.CreateLinkedTokenSource(ownerToken);
                    // Healthy delivery shares the timer armed at admission. Only an
                    // already interrupted request needs a fresh chance to send its reply.
                    interrupted = RequestCancellation.IsCancellationRequested;
                    if (interrupted)
                        delivery.CancelAfter(FinalResultDeliveryTimeout);
                    return delivery.Token;
                }
            }

            public async Task CompleteCancellationAsync()
            {
                Task pending;
                lock (cancellationGate)
                {
                    // Closing cancellation admission and capturing its worker are one
                    // decision: a racing timer/connection/cancel cannot start after release.
                    cancellationFinished = true;
                    pending = cancellationTask;
                }
                connectionCancellation.Dispose();
                try
                {
                    if (pending != null)
                        await pending.ConfigureAwait(false);
                }
                catch (Exception) { /* Callback failure still settles the retained owner. */ }
            }

            public void Dispose()
            {
                deadlineTimer?.Dispose();
                delivery?.Dispose();
                connectionCancellation.Dispose();
                cancellation.Dispose();
                Deadline.Dispose();
            }
        }

        private async Task ExecuteQueuedCommandAsync(Task previous, QueuedCommand request, CancellationToken token)
        {
            TransportCommandOperation operation = null;
            CancellationTokenSource progressStop = null;
            Task progressTask = Task.CompletedTask;
            request.Timing?.Start(CommandPhaseTiming.Phase.Queue);
            try
            {
                object response;
                CommandPhaseTiming deliveryTiming;
                bool normalDelivery = false;
                try
                {
                    response = await RunCommandAsync().ConfigureAwait(false);
                    normalDelivery = true;
                    deliveryTiming = request.Timing;
                }
                catch (OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    // The diagnostic can still reach the peer after the original
                    // result was canceled. Keep it outside the result send timings.
                    request.Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Canceled);
                    deliveryTiming = null;
                    response = Interrupted();
                }
                catch (Exception ex)
                {
                    request.Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Failed);
                    deliveryTiming = null;
                    response = TransportCommandResponse.Interrupted(request.Command, ex.Message, operation != null);
                }
                finally
                {
                    // Close/join before any final-result serialization. A retained actual
                    // child keeps its existing completion owner and only a closed buffer.
                    request.Progress?.Close();
                    progressStop?.Cancel();
                    await progressTask.ConfigureAwait(false);
                    progressStop?.Dispose();
                }
                // Take the cancellation snapshot under the same lock that arms the
                // writer. A delayed cancellation callback must never give a late
                // successful result the diagnostic's extra delivery budget.
                var delivery = request.BeginDelivery(token, out bool interrupted);
                if (interrupted && normalDelivery)
                {
                    request.Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Canceled);
                    deliveryTiming = null;
                    response = Interrupted();
                }
                // Recheck after serialization and each writer wait. The admission
                // timer may itself still be waiting for a worker thread.
                Func<bool> expired = interrupted ? null : request.DeliveryStopped;
                await SendOwnedCommandResultCoreAsync(request.Id, response, token, delivery, deliveryTiming, (buffer, type, sendToken) =>
                        SendOwnedFrameAsync(buffer, type, token, sendToken, expired)
                    )
                    .ConfigureAwait(false);
                deliveryTiming?.DeliveryDone(CommandPhaseTiming.Delivery.Sent);

                TransportCommandResponse Interrupted() =>
                    TransportCommandResponse.Interrupted(
                        request.Command,
                        request.CancelRequested
                            ? $"Command '{request.Command.type}' canceled"
                            : $"Command '{request.Command.type}' timed out after {request.TimeoutClock.ElapsedMilliseconds} ms",
                        operation != null
                    );

                async Task<object> RunCommandAsync()
                {
                    request.RequestCancellation.ThrowIfCancellationRequested();
                    var command = request.Command;
                    if (command.resume != null)
                    {
                        var admitted = await TransportCommandDispatcher.AdmitResumeAsync(command, request.Deadline.Token).ConfigureAwait(false);
                        command.ResumeTicket = admitted.Ticket;
                        request.Deadline.Token.ThrowIfCancellationRequested();
                        request.RequestCancellation.ThrowIfCancellationRequested();
                        if (admitted.Ticket == null)
                            return admitted.Response(command.arbitration);
                        admitted.Ticket.Owner.BindCancellation(admitted.Ticket, () => request.Owner.TryCancel(request.Id));
                    }
                    await ConnectionCommandWork.WaitAsync(previous, request.Deadline.Token).ConfigureAwait(false);
                    request.Deadline.Token.ThrowIfCancellationRequested();
                    request.RequestCancellation.ThrowIfCancellationRequested();
                    if (request.Progress != null)
                    {
                        progressStop = CancellationTokenSource.CreateLinkedTokenSource(request.Deadline.Token);
                        progressTask = PumpCommandProgressAsync(request, token, progressStop.Token);
                    }
                    operation = TransportCommandDispatcher.ExecuteTimedCommandAsync(
                        request.Command,
                        request.Deadline.Token,
                        null,
                        request.Timing,
                        request.Progress,
                        request.Admission?.Token ?? CancellationToken.None,
                        request.RequestCancellation,
                        request.CompleteCancellationAsync,
                        request.DeadlineElapsed
                    );
                    request.Response = operation.Response;
                    return await operation.Response.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                request.Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Canceled);
            }
            catch (Exception ex)
            {
                request.Timing?.DeliveryDone(CommandPhaseTiming.Delivery.Failed);
                await HandleSocketClosureAsync(ex.Message, token).ConfigureAwait(false);
            }
            finally
            {
                request.Progress?.Dispose();
                try
                {
                    // Response delivery may be canceled; mutation settlement must remain truthful.
                    await previous.ConfigureAwait(false);
                    if (operation != null)
                        await operation.Completion.ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                await request.CompleteCancellationAsync().ConfigureAwait(false);
                request.Timing?.ExecutionDone();
                request.Command.ResumeTicket?.Owner.Release(request.Command.ResumeTicket);
            }
        }

        private static bool HasCommandProgressCapability(JObject payload)
        {
            if (payload["capabilities"] is not JArray capabilities || capabilities.Count > 16)
                return false;
            bool supported = false;
            foreach (var value in capabilities)
            {
                if (value.Type != JTokenType.String)
                    return false;
                string name = value.Value<string>();
                if (name == null || name.Length > 64 || Encoding.UTF8.GetByteCount(name) > 64)
                    return false;
                supported |= name == CommandProgressBuffer.Capability;
            }
            return supported;
        }

        private static bool RequestsCommandProgress(JObject payload, string id)
        {
            if (
                !Guid.TryParseExact(id, "D", out var parsed)
                || parsed.ToString("D") != id
                || payload["progress"] is not JObject progress
                || progress.Count != 1
                || progress["version"] is not JValue version
                || version.Type != JTokenType.Integer
            )
                return false;
            // Do not coerce booleans, floats, strings or overflowing BigIntegers.
            return version.Value is long number && number == 1 || version.Value is int small && small == 1;
        }

        // Caller holds _ownershipLock. The response waiter, not actual mutation
        // completion, owns optional reporting.
        private bool IsCurrentProgressOwner(QueuedCommand request, CancellationToken ownerToken) =>
            IsCurrentConnectionToken(ownerToken)
            && _commandProgressNegotiated
            && ReferenceEquals(_commandWork, request.Owner)
            && string.Equals(_sessionId, request.SessionId, StringComparison.Ordinal)
            && !request.Deadline.IsCancellationRequested
            && !request.DeliveryStopped()
            && !request.Progress.IsClosed
            && (request.Response == null || !request.Response.IsCompleted);

        private async Task PumpCommandProgressAsync(QueuedCommand request, CancellationToken ownerToken, CancellationToken stopToken)
        {
            long nextSend = 0;
            try
            {
                while (!stopToken.IsCancellationRequested)
                {
                    await request.Progress.WaitAsync(stopToken).ConfigureAwait(false);
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (now < nextSend)
                        await Task.Delay(TimeSpan.FromSeconds((nextSend - now) / (double)System.Diagnostics.Stopwatch.Frequency), stopToken)
                            .ConfigureAwait(false);
                    stopToken.ThrowIfCancellationRequested();
                    if (!request.Progress.TryTake(out var update))
                        break;
                    await TrySendCommandProgressAsync(request, update, ownerToken, stopToken).ConfigureAwait(false);
                    nextSend = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 10;
                }
            }
            catch (OperationCanceledException) { /* The foreground/deadline owns this optional sender. */ }
            catch (Exception) { /* Optional reporting never retries or changes a handler result. */ }
            finally
            {
                request.Progress.Close();
            }
        }

        private async Task<bool> TrySendCommandProgressAsync(
            QueuedCommand request,
            CommandProgressUpdate update,
            CancellationToken ownerToken,
            CancellationToken stopToken
        )
        {
            stopToken.ThrowIfCancellationRequested();
            ClientWebSocket socket;
            lock (_ownershipLock)
            {
                if (!IsCurrentProgressOwner(request, ownerToken))
                    return false;
                socket = _socket;
            }
            if (socket == null)
                return false;
            var payload = new JObject
            {
                ["type"] = "command_progress",
                ["id"] = request.Id,
                ["completed"] = update.Completed,
                ["total"] = update.Total,
                ["stage"] = "batch_items",
            };
            byte[] bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
            if (bytes.Length > CommandProgressBuffer.MaxFrameBytes)
                return false;
            // Busy optional capacity is dropped, never queued behind another writer.
            if (!await _sendLock.WaitAsync(0, stopToken).ConfigureAwait(false))
                return false;
            try
            {
                lock (_ownershipLock)
                    if (!IsCurrentProgressOwner(request, ownerToken) || !ReferenceEquals(_socket, socket))
                        return false;
                stopToken.ThrowIfCancellationRequested();
                if (socket.State != WebSocketState.Open)
                    return false;
                // Once SendAsync starts, normal foreground closure joins it instead of
                // interrupting a frame. The original admitted deadline still bounds it.
                using var write = CancellationTokenSource.CreateLinkedTokenSource(request.Deadline.Token);
                write.CancelAfter(TimeSpan.FromMilliseconds(200));
                write.Token.ThrowIfCancellationRequested();
                if (request.DeliveryStopped())
                    return false;
                try
                {
                    await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, write.Token).ConfigureAwait(false);
                }
                catch
                {
                    // A started optional write may have emitted frame bytes. Close only
                    // that captured socket; never append a final result to partial framing.
                    socket.Abort();
                    throw;
                }
                return true;
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private Task SendCommandResultAsync(string id, object result, CancellationToken token) => SendTimedCommandResultAsync(id, result, token, null);

        private Task SendTimedCommandResultAsync(string id, object result, CancellationToken token, CommandPhaseTiming timing) =>
            SendOwnedCommandResultAsync(id, result, token, token, timing);

        private Task SendOwnedCommandResultAsync(
            string id,
            object result,
            CancellationToken ownerToken,
            CancellationToken deliveryToken,
            CommandPhaseTiming timing
        ) =>
            SendOwnedCommandResultCoreAsync(id, result, ownerToken, deliveryToken, timing, (buffer, type, sendToken) =>
                SendOwnedFrameAsync(buffer, type, ownerToken, sendToken)
            );

        private Task SendOwnedCommandResultCoreAsync(
            string id,
            object result,
            CancellationToken ownerToken,
            CancellationToken token,
            CommandPhaseTiming timing,
            Func<ArraySegment<byte>, WebSocketMessageType, CancellationToken, Task> sendFrame
        )
        {
            token.ThrowIfCancellationRequested();
            timing?.Start(CommandPhaseTiming.Phase.Serialization);
            var responseJson = new LargeResultWriter.PreparedJson(TransportCommandResponse.ToWebSocketJson(id, result));
            bool negotiated;
            bool compressionNegotiated;
            lock (_ownershipLock)
            {
                token.ThrowIfCancellationRequested();
                if (!IsCurrentConnectionToken(ownerToken))
                    throw new OperationCanceledException(ownerToken);
                negotiated = _largeResultNegotiated;
                compressionNegotiated = _compressionNegotiated;
            }
            // Legacy integrations can use opaque IDs; they retain text responses.
            if (!Guid.TryParseExact(id, "D", out var parsedId) || parsedId.ToString("D") != id)
                negotiated = false;
            bool allowCompression = _ownedConnection?.AllowCompression
                ?? string.Equals(Environment.GetEnvironmentVariable("UNITY_MCP_RESULT_COMPRESSION"), "gzip", StringComparison.OrdinalIgnoreCase);
            timing?.Stop(CommandPhaseTiming.Phase.Serialization);
            timing?.Start(CommandPhaseTiming.Phase.Send);
            var send = LargeResultWriter.SendPreparedJsonAsync(id, responseJson, negotiated, sendFrame, token, compressionNegotiated, allowCompression);
            return timing == null ? send : CompleteTimedSendAsync(send, timing);
        }

        private static async Task CompleteTimedSendAsync(Task send, CommandPhaseTiming timing)
        {
            await send.ConfigureAwait(false);
            timing.Stop(CommandPhaseTiming.Phase.Send);
        }

        private async Task KeepAliveLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_keepAliveInterval, token).ConfigureAwait(false);
                    if (_socket == null || _socket.State != WebSocketState.Open)
                    {
                        await HandleSocketClosureAsync("WebSocket is no longer open", token).ConfigureAwait(false);
                        break;
                    }
                    lock (_ownershipLock)
                        if (!IsCurrentConnectionToken(token) || !RegistrationConfirmed)
                            continue;
                    if (!await VerifyConnectionAsync(token).ConfigureAwait(false))
                    {
                        await HandleSocketClosureAsync("Heartbeat verification timed out", token).ConfigureAwait(false);
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[WebSocket] Keep-alive failed: {HttpEndpointUtility.RedactUrls(ex.Message)}");
                    await HandleSocketClosureAsync(ex.Message, token).ConfigureAwait(false);
                    break;
                }
            }
        }

        private async Task SendRegisterAsync(CancellationToken token, CancellationToken sendToken)
        {
            var registerPayload = new JObject
            {
                ["type"] = "register",
                // session_id is now server-authoritative; omitted here or sent as null
                ["project_name"] = _projectName,
                ["arbitration_generation"] = NativeCommandArbitrator.Shared.Generation,
                ["resume_generation"] = CommandResumeState.SessionId,
                ["resume_clock_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["project_hash"] = _projectHash,
                ["unity_version"] = _unityVersion,
                ["project_path"] = _projectPath,
                ["capabilities"] = new JArray(
                    EditorStatePublisher.Capability,
                    LargeResultWriter.Capability,
                    ConnectionCommandWork.CancellationCapability,
                    ToolSettingsState.Capability,
                    LargeResultWriter.CompressionCapability,
                    CommandProgressBuffer.Capability,
                    CommandPhaseTiming.Capability,
                    NativeCommandArbitrator.Capability,
                    CommandResumeJournal.Capability,
                    CommandResumeJournal.OriginCapability,
                    CommandResumeJournal.ClockCapability,
                    HeartbeatCapability
                ),
            };

            await SendStateAsync(registerPayload, token, sendToken).ConfigureAwait(false);
        }

        private async Task AnswerPingAsync(JObject ping, CancellationToken token)
        {
            TaskCompletionSource<bool> legacyProbe;
            JObject pong;
            lock (_ownershipLock)
            {
                if (!IsCurrentConnectionToken(token))
                    return;
                pong = new JObject { ["type"] = "pong", ["session_id"] = _sessionId };
                legacyProbe = _heartbeatNegotiated ? null : _probe;
                if (_heartbeatNegotiated)
                {
                    string challenge = ping["challenge"]?.Type == JTokenType.String ? (string)ping["challenge"] : null;
                    if (!CommandResumeJournal.IsIdentity(challenge))
                        return;
                    pong["challenge"] = challenge;
                }
            }
            await SendJsonAsync(pong, token).ConfigureAwait(false);
            lock (_ownershipLock)
                if (IsCurrentConnectionToken(token))
                    legacyProbe?.TrySetResult(true);
        }

        private async Task SendJsonAsync(JObject payload, CancellationToken token)
        {
            string json = payload.ToString(Formatting.None);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            await SendFrameAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, token).ConfigureAwait(false);
        }

        private static bool HasCapability(JObject payload, string capability)
        {
            if (payload["capabilities"] is not JArray capabilities)
                return false;
            foreach (var value in capabilities)
                if (value.Type == JTokenType.String && value.Value<string>() == capability)
                    return true;
            return false;
        }

        private Task SendStateAsync(EditorStateFrame payload, CancellationToken ownerToken, CancellationToken sendToken) =>
            SendOwnedFrameAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(payload.ToJson())), WebSocketMessageType.Text, ownerToken, sendToken);

        private Task SendStateAsync(JObject payload, CancellationToken ownerToken, CancellationToken sendToken) =>
            SendOwnedFrameAsync(
                new ArraySegment<byte>(Encoding.UTF8.GetBytes(payload.ToString(Formatting.None))),
                WebSocketMessageType.Text,
                ownerToken,
                sendToken
            );

        private Task SendFrameAsync(ArraySegment<byte> buffer, WebSocketMessageType type, CancellationToken token) =>
            SendOwnedFrameAsync(buffer, type, token, token);

        private async Task SendOwnedFrameAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType type,
            CancellationToken ownerToken,
            CancellationToken token,
            Func<bool> expired = null
        )
        {
            ClientWebSocket socket;
            lock (_ownershipLock)
            {
                if (!IsCurrentConnectionToken(ownerToken))
                    throw new OperationCanceledException(ownerToken);
                socket = _socket ?? throw new InvalidOperationException("WebSocket is not initialised");
                if (_activeSends++ == 0)
                    _sendCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            try
            {
                await _sendLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    lock (_ownershipLock)
                        if (!IsCurrentConnectionToken(ownerToken) || !ReferenceEquals(_socket, socket))
                            throw new OperationCanceledException(ownerToken);
                    if (socket.State != WebSocketState.Open)
                    {
                        throw new InvalidOperationException("WebSocket is not open");
                    }

                    token.ThrowIfCancellationRequested();
                    if (expired?.Invoke() == true)
                        throw new OperationCanceledException(token);
                    try
                    {
                        await socket.SendAsync(buffer, type, true, token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // A failed write can leave an incomplete WebSocket message.
                        // Retire the captured socket before releasing the writer.
                        socket.Abort();
                        await HandleSocketClosureAsync("WebSocket frame write failed", ownerToken).ConfigureAwait(false);
                        throw;
                    }
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            finally
            {
                lock (_ownershipLock)
                    if (--_activeSends == 0)
                        _sendCompletion.TrySetResult(true);
            }
        }

        private Task HandleSocketClosureAsync(string reason, CancellationToken connectionToken)
        {
            reason = HttpEndpointUtility.RedactUrls(reason);
            CancellationTokenSource lifecycleCts;
            CancellationToken lifecycleToken;
            lock (_ownershipLock)
            {
                lifecycleCts = _lifecycleCts;
                if (lifecycleCts == null || lifecycleCts.IsCancellationRequested || !IsCurrentConnectionToken(connectionToken))
                    return Task.CompletedTask;
                try
                {
                    lifecycleToken = lifecycleCts.Token;
                }
                catch (ObjectDisposedException)
                {
                    return Task.CompletedTask;
                }
                _commandAdmission?.Retire();
                _registrationAck?.TrySetResult(false);
                _probe?.TrySetResult(false);
                _isConnected = false;
                _state = TransportState.Disconnected(TransportDisplayName, reason ?? "Connection closed");
                if (_isReconnectingFlag != 0)
                    return Task.CompletedTask;
                _isReconnectingFlag = 1;
            }
            // Capture stack trace for debugging disconnection triggers
            var stackTrace = new System.Diagnostics.StackTrace(true);
            McpLog.Debug($"[WebSocket] HandleSocketClosureAsync called. Reason: {reason}\nStack trace:\n{stackTrace}");

            McpLog.Warn($"[WebSocket] Connection closed: {reason}");

            if (lifecycleToken.IsCancellationRequested || !ReferenceEquals(_lifecycleCts, lifecycleCts))
            {
                lock (_ownershipLock)
                    if (ReferenceEquals(_lifecycleCts, lifecycleCts))
                        Interlocked.Exchange(ref _isReconnectingFlag, 0);
                return Task.CompletedTask;
            }

            // Never await the receive loop from its own closure callback. The reconnect
            // worker observes an independently retained cancellation/drain operation.
            _ = Task.Run(() => AttemptReconnectAsync(lifecycleToken, lifecycleCts), CancellationToken.None);
            return Task.CompletedTask;
        }

        private async Task AttemptReconnectAsync(CancellationToken token, CancellationTokenSource lifecycleCts)
        {
            bool reconnected = false;
            try
            {
                if (token.IsCancellationRequested)
                    return;
                ConnectionLoops loops;
                lock (_ownershipLock)
                {
                    if (!ReferenceEquals(_lifecycleCts, lifecycleCts) || token.IsCancellationRequested)
                        return;
                    loops = CaptureConnectionLoops();
                }
                Task drain = StopCapturedConnectionLoopsAsync(loops);
                if (!await ObserveControlAsync(drain, lifecycleCts, token).ConfigureAwait(false))
                    // Keep one background waiter; status and manual control remain responsive.
                    // Reconnect can resume only after the actual old execution has finished.
                    await ConnectionCommandWork.WaitAsync(drain, token).ConfigureAwait(false);

                // Match the local startup window. Count connection work and time spent
                // asleep as well as scheduled delays. An admitted attempt keeps its own timeout.
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                for (int attempt = 0; !token.IsCancellationRequested; attempt++)
                {
                    TimeSpan delay = attempt < ReconnectSchedule.Length ? ReconnectSchedule[attempt] : ReconnectTailInterval;
                    if (elapsed.Elapsed + delay > ReconnectWindow)
                        break;
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, token).ConfigureAwait(false);
                    if (elapsed.Elapsed >= ReconnectWindow)
                        break;

                    var registeredConnection = await EstablishConnectionAsync(token).ConfigureAwait(false);
                    lock (_ownershipLock)
                    {
                        if (!ReferenceEquals(_lifecycleCts, lifecycleCts) || token.IsCancellationRequested)
                            return;
                        reconnected = registeredConnection.HasValue && TryPublishConnected(registeredConnection.Value, releaseReconnectWorker: true);
                    }
                    if (reconnected)
                    {
                        McpLog.Info("[WebSocket] Reconnected to MCP server", false);
                        return;
                    }
                }
                if (token.IsCancellationRequested)
                    return;
                var failure = TransportState.ReconnectFailed(TransportDisplayName, "Reconnect window exhausted. Check the server and reconnect manually.");
                await StopOwnedAsync(lifecycleCts, preservedFailure: failure).ConfigureAwait(false);
                if (ReferenceEquals(_state, failure))
                    McpLog.Warn($"[WebSocket] {failure.Error}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                lock (_ownershipLock)
                    if (!reconnected && ReferenceEquals(_lifecycleCts, lifecycleCts))
                        _isReconnectingFlag = 0;
            }
        }

        private static Uri BuildWebSocketUri(string baseUrl)
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var httpUri))
            {
                throw new InvalidOperationException("Invalid MCP base URL. Check the configured address.");
            }

            // Replace bind-only addresses for client connections
            // 0.0.0.0 and :: are only valid for server binding, not client connections
            string host = httpUri.Host;
            if (host == "0.0.0.0")
            {
                McpLog.Warn($"[WebSocket] Base URL host '{host}' is bind-only; using '127.0.0.1' for client connection.");
                host = "127.0.0.1";
            }
            else if (host == "::")
            {
                McpLog.Warn($"[WebSocket] Base URL host '{host}' is bind-only; using '::1' for client connection.");
                host = "::1";
            }

            var builder = new UriBuilder(httpUri)
            {
                Scheme = httpUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
                Host = host,
                Path = httpUri.AbsolutePath.TrimEnd('/') + "/hub/plugin",
            };

            return builder.Uri;
        }

        private static List<Uri> BuildConnectionCandidateUris(Uri endpointUri)
        {
            var candidates = new List<Uri>();
            if (endpointUri == null)
            {
                return candidates;
            }

            candidates.Add(endpointUri);

            if (!string.Equals(endpointUri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return candidates;
            }

            // Retry localhost using explicit loopback hosts to avoid DNS family ambiguity on some machines.
            TryAddCandidate(candidates, endpointUri, "127.0.0.1");
            TryAddCandidate(candidates, endpointUri, "::1");
            return candidates;
        }

        private static void TryAddCandidate(List<Uri> candidates, Uri template, string host)
        {
            try
            {
                var builder = new UriBuilder(template) { Host = host };
                Uri candidate = builder.Uri;
                foreach (Uri existing in candidates)
                {
                    if (Uri.Compare(existing, candidate, UriComponents.AbsoluteUri, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        return;
                    }
                }
                candidates.Add(candidate);
            }
            catch
            {
                // Ignore malformed fallback candidate and continue with remaining options.
            }
        }
    }
}
