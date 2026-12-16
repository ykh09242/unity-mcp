using System.Reflection;
using MCPForUnity.Editor.Services;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace MCPForUnityTests.Editor.Services
{
    public class TestRunnerNoThrottleReloadLifetimeTests
    {
        [Test]
        public void MaintenanceReleasesPartialOwnershipAfterBothAcquireAndReleaseFail()
        {
            const string active = "TestRunnerNoThrottle_TestRunActive";
            const string captured = "TestRunnerNoThrottle_SettingsCaptured";
            const string pending = "TestRunnerNoThrottle_ReleasePending";
            var previous = new[] { SessionState.GetBool(active, false), SessionState.GetBool(captured, false), SessionState.GetBool(pending, false) };
            var read = TestRunnerNoThrottle.ReadPreference;
            var write = TestRunnerNoThrottle.WritePreference;
            var apply = TestRunnerNoThrottle.ApplyInteractionPreferences;
            var root = TestRunnerNoThrottle.LeaseRootForTests;
            var fixture = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lease-" + System.Guid.NewGuid().ToString("N"));
            var idle = 7;
            var mode = 0;
            var fail = true;
            var flags = BindingFlags.NonPublic | BindingFlags.Static;
            try
            {
                SessionState.SetBool(captured, false);
                TestRunnerNoThrottle.LeaseRootForTests = fixture;
                TestRunnerNoThrottle.ReadPreference = (key, _) => key == "ApplicationIdleTime" ? idle : mode;
                TestRunnerNoThrottle.WritePreference = (key, value) =>
                {
                    if (key == "ApplicationIdleTime")
                        idle = value;
                    else
                        mode = value;
                };
                TestRunnerNoThrottle.ApplyInteractionPreferences = () =>
                {
                    if (fail)
                        throw new System.IO.IOException();
                };
                TestRunnerNoThrottle.ApplyNoThrottlingPreemptive();
                Assert.IsFalse(SessionState.GetBool(captured, false));
                Assert.AreEqual(0, idle);
                TestRunnerNoThrottle.RestoreThrottling();
                Assert.IsTrue(SessionState.GetBool(pending, false));
                fail = false;
                typeof(TestRunnerNoThrottle).GetField("nextMaintenance", flags).SetValue(null, 0d);
                typeof(TestRunnerNoThrottle).GetMethod("Maintain", flags).Invoke(null, null);
                Assert.IsFalse(SessionState.GetBool(pending, false));
                Assert.AreEqual(7, idle);
                Assert.AreEqual(0, mode);
            }
            finally
            {
                TestRunnerNoThrottle.LeaseRootForTests = root;
                TestRunnerNoThrottle.ReadPreference = read;
                TestRunnerNoThrottle.WritePreference = write;
                TestRunnerNoThrottle.ApplyInteractionPreferences = apply;
                SessionState.SetBool(active, previous[0]);
                SessionState.SetBool(captured, previous[1]);
                SessionState.SetBool(pending, previous[2]);
                if (System.IO.Directory.Exists(fixture))
                    System.IO.Directory.Delete(fixture, true);
                if (previous[0])
                    typeof(TestRunnerNoThrottle).GetMethod("ScheduleMaintenance", flags).Invoke(null, null);
            }
        }

        [Test]
        public void ReleaseApi_IsIdempotentAndPreservesActiveRunState()
        {
            var flags = BindingFlags.NonPublic | BindingFlags.Static;
            var apiField = typeof(TestRunnerNoThrottle).GetField("_api", flags);
            var callbacksField = typeof(TestRunnerNoThrottle).GetField("_callbacks", flags);
            var release = typeof(TestRunnerNoThrottle).GetMethod("ReleaseApi", flags);
            var originalApi = apiField.GetValue(null);
            var originalCallbacks = callbacksField.GetValue(null);
            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            var callbacks = new NoOpCallbacks();
            bool activeBefore = SessionState.GetBool("TestRunnerNoThrottle_TestRunActive", false);
            bool capturedBefore = SessionState.GetBool("TestRunnerNoThrottle_SettingsCaptured", false);
            try
            {
                api.RegisterCallbacks(callbacks);
                // Only the temporary API is destroyed; the real test-run owner's callback remains registered.
                apiField.SetValue(null, api);
                callbacksField.SetValue(null, callbacks);
                Assert.DoesNotThrow(() => release.Invoke(null, null));
                Assert.DoesNotThrow(() => release.Invoke(null, null));
                Assert.That(api == null, Is.True);
                Assert.That(apiField.GetValue(null), Is.Null);
                Assert.That(callbacksField.GetValue(null), Is.Null);
                Assert.That(SessionState.GetBool("TestRunnerNoThrottle_TestRunActive", false), Is.EqualTo(activeBefore));
                Assert.That(SessionState.GetBool("TestRunnerNoThrottle_SettingsCaptured", false), Is.EqualTo(capturedBefore));
            }
            finally
            {
                apiField.SetValue(null, originalApi);
                callbacksField.SetValue(null, originalCallbacks);
                if (api != null)
                {
                    api.UnregisterCallbacks(callbacks);
                    ScriptableObject.DestroyImmediate(api);
                }
            }
        }

        private sealed class NoOpCallbacks : IErrorCallbacks
        {
            public void RunStarted(ITestAdaptor testsToRun) { }

            public void RunFinished(ITestResultAdaptor result) { }

            public void TestStarted(ITestAdaptor test) { }

            public void TestFinished(ITestResultAdaptor result) { }

            public void OnError(string message) { }
        }
    }
}
