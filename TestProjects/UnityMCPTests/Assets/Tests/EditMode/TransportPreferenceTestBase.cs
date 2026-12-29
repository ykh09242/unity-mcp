using System;
using System.Reflection;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Services.Transport.Transports;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor
{
    /// <summary>Borrow the locator slot without retiring the Editor's active connection.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public abstract class TemporaryTransportTestBase
    {
        private static readonly FieldInfo Slot = typeof(MCPServiceLocator).GetField("_transportManager", BindingFlags.Static | BindingFlags.NonPublic);
        private TransportManager previous;
        private bool installed;

        private sealed class IdleClient : IMcpTransportClient
        {
            public TransportState State { get; } = TransportState.Disconnected("fixture");
            public string TransportName => "fixture";
            public bool IsConnected => false;

            public Task<bool> StartAsync() => Task.FromResult(false);

            public Task StopAsync() => Task.CompletedTask;

            public Task<bool> VerifyAsync() => Task.FromResult(false);

            public Task ReregisterToolsAsync() => Task.CompletedTask;
        }

        [SetUp]
        public void ProtectPendingRecovery() => RequireIdleRecovery();

        internal static bool StdioStartPending =>
            (bool)typeof(StdioBridgeHost).GetField("initScheduled", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null)
            || (bool)typeof(StdioBridgeHost).GetField("ensureUpdateHooked", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

        private static bool BridgeTransitionPending()
        {
            var changed = (Delegate)
                typeof(EditorConfigurationCache)
                    .GetField(nameof(EditorConfigurationCache.OnConfigurationChanged), BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(EditorConfigurationCache.Instance);
            return Array.Exists(changed?.GetInvocationList() ?? Array.Empty<Delegate>(), callback =>
                callback.Target is BridgeControlService || callback.Method.DeclaringType?.DeclaringType == typeof(BridgeControlService)
            );
        }

        internal static void RequireIdleRecovery()
        {
            // Reinstating a flag cannot restore a cancelled retry or its owner.
            if (
                HttpBridgeReloadHandler.IsResumePending
                || StdioBridgeReloadHandler.IsResumePending
                || StdioStartPending
                || BridgeTransitionPending()
                || SessionState.GetBool(HttpAutoStartHandler.ConnectPendingKey, false)
                || Array.Exists(EditorApplication.update?.GetInvocationList() ?? Array.Empty<Delegate>(), callback =>
                    callback.Method.DeclaringType == typeof(HttpAutoStartHandler) || callback.Method.DeclaringType == typeof(HttpBridgeReloadHandler)
                )
            )
                Assert.Ignore("An existing bridge recovery or automatic start needs its current owner.");
        }

        protected static TransportManager WithFixtureStdio(TransportManager manager = null)
        {
            if (manager == null)
            {
                manager = new TransportManager();
                manager.Configure(() => new IdleClient(), () => new IdleClient());
            }
            // An empty stdio slot delegates Stop to the Editor-wide listener, even
            // when this manager never started it. Bind the fixture client up front.
            manager.GetState(TransportMode.Stdio);
            return manager;
        }

        protected void UseTemporaryTransport(TransportManager manager = null)
        {
            if (installed)
            {
                // Derived lifecycle fixtures may replace the idle client after the
                // preference setup has isolated the real owner.
                Assert.AreNotSame(previous, MCPServiceLocator.ExistingTransportManager);
                if (manager != null)
                    MCPServiceLocator.Register(WithFixtureStdio(manager));
                return;
            }
            manager = WithFixtureStdio(manager);
            previous = MCPServiceLocator.ExistingTransportManager;
            Assert.AreNotSame(previous, manager);
            // Register is a permanent handoff and disposes the previous owner.
            Slot.SetValue(null, manager);
            installed = true;
        }

        [TearDown]
        public void RestoreTransportOwner()
        {
            if (!installed)
                return;
            try
            {
                // A test may have exercised real Register replacements or reset the slot.
                var current = MCPServiceLocator.ExistingTransportManager;
                if (!ReferenceEquals(current, previous))
                    current?.Dispose();
            }
            finally
            {
                Slot.SetValue(null, previous);
                previous = null;
                installed = false;
            }
        }
    }

    internal sealed class TemporaryTransportScope : TemporaryTransportTestBase, IDisposable
    {
        internal TemporaryTransportScope()
        {
            RequireIdleRecovery();
            UseTemporaryTransport();
        }

        public void Dispose() => RestoreTransportOwner();
    }

    /// <summary>
    /// Synchronous configuration tests exercise user preferences independently of a resident
    /// harness's stdio pin. Restore the pin before returning to the Editor update loop.
    /// </summary>
    public abstract class TransportPreferenceTestBase : TemporaryTransportTestBase
    {
        private bool _hadSessionPin;
        private bool _sessionPin;
        private bool _hadHttpPreference;
        private bool _httpPreference;
        private bool _hadLatch,
            _latch;

        [SetUp]
        public void SuspendSessionTransportOverride()
        {
            // Preference setters notify the current manager even in tests that
            // never explicitly ask the locator for a connection.
            UseTemporaryTransport();
            _latch = SessionState.GetBool(HttpAutoStartHandler.SessionInitKey, false);
            _hadLatch = _latch == SessionState.GetBool(HttpAutoStartHandler.SessionInitKey, true);
            string key = EditorConfigurationCache.SessionKeyForceStdio;
            _sessionPin = SessionState.GetBool(key, false);
            _hadSessionPin = _sessionPin == SessionState.GetBool(key, true);
            _hadHttpPreference = EditorPrefs.HasKey(EditorPrefKeys.UseHttpTransport);
            _httpPreference = EditorPrefs.GetBool(EditorPrefKeys.UseHttpTransport, true);

            // Do not call UnpinStdioForSession: fixture setup must not emit a transport change.
            SessionState.EraseBool(key);
            EditorConfigurationCache.Instance.Refresh();
        }

        [TearDown]
        public void RestoreSessionTransportOverride()
        {
            if (_hadLatch)
                SessionState.SetBool(HttpAutoStartHandler.SessionInitKey, _latch);
            else
                SessionState.EraseBool(HttpAutoStartHandler.SessionInitKey);
            if (_hadHttpPreference)
                EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, _httpPreference);
            else
                EditorPrefs.DeleteKey(EditorPrefKeys.UseHttpTransport);

            string key = EditorConfigurationCache.SessionKeyForceStdio;
            if (_hadSessionPin)
                SessionState.SetBool(key, _sessionPin);
            else
                SessionState.EraseBool(key);
            EditorConfigurationCache.Instance.Refresh();
        }
    }
}
