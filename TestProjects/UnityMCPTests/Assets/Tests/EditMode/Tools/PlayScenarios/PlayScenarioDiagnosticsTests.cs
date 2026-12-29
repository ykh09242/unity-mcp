using System;
using System.IO;
using System.Reflection;
using MCPForUnity.Editor.Services.PlayScenarios;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MCPForUnityTests.EditMode.Tools.PlayScenarios
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class PlayScenarioDiagnosticsTests
    {
        private static readonly Assembly Product = typeof(PlayScenarioService).Assembly;

        [Test]
        public void FailureDiagnosticsResolveTargetIdsAsWellAsPaths()
        {
            string id = "probe-" + Guid.NewGuid().ToString("N");
            var go = new GameObject(id);
            try
            {
                go.AddComponent<MCPForUnity.Runtime.PlayScenarios.PlayScenarioTarget>().TargetId = id;
                var run = new PlayScenarioRun { Error = "failure", Cursor = -1 };
                var byId = UnityPlayScenarioDiagnostics.DescribeFailure(run, new PlayScenarioStep { TargetId = id }, 1);
                Assert.AreEqual(id, byId.Target);
                StringAssert.Contains("Exact ID matches: 1", byId.TargetDetail);
                var byPath = UnityPlayScenarioDiagnostics.DescribeFailure(run, new PlayScenarioStep { Target = id }, 2);
                StringAssert.Contains("Exact path matches: 1", byPath.TargetDetail);
                StringAssert.Contains("no object target", UnityPlayScenarioDiagnostics.DescribeFailure(run, null, 3).TargetDetail);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void NativeMetricSampleUsesScalarValuesAndObservesOwnedSceneObjects()
        {
            var method = Product
                .GetType("MCPForUnity.Editor.Services.PlayScenarios.UnityPlayScenarioDiagnostics")
                .GetMethod("CaptureMetrics", BindingFlags.Static | BindingFlags.NonPublic);
            var before = (PlayScenarioMetricsSnapshot)method.Invoke(null, new object[] { 1, 100L, 0 });
            var owned = new GameObject("ScenarioMetricsOwnedObject");
            try
            {
                var sample = (PlayScenarioMetricsSnapshot)method.Invoke(null, new object[] { 2, 200L, 1 });
                Assert.That(sample.Error, Is.Null);
                Assert.That(sample.Iteration, Is.EqualTo(2));
                Assert.That(sample.TimestampUnixMs, Is.EqualTo(200));
                Assert.That(sample.ManagedBytes, Is.GreaterThan(0));
                Assert.That(sample.AllocatedBytes, Is.GreaterThan(0));
                Assert.That(sample.RunnerHandleCount, Is.EqualTo(1));
                Assert.That(sample.ObjectCount, Is.GreaterThanOrEqualTo(before.ObjectCount + 1));
                foreach (FieldInfo field in typeof(PlayScenarioMetricsSnapshot).GetFields())
                    Assert.That(typeof(UnityEngine.Object).IsAssignableFrom(field.FieldType), Is.False);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owned);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnavailableOrDisabledCaptureLeavesNoFramePumpAndDisposeIsIdempotent(bool enabled)
        {
            if (EditorApplication.isPlaying)
                Assert.Ignore("This capability check requires Edit Mode.");
            Type type = Product.GetType("MCPForUnity.Editor.Services.PlayScenarios.PlayScenarioFailureCapture");
            var state = new PlayScenarioRun
            {
                JobId = Guid.NewGuid().ToString("N"),
                Scenario = new PlayScenarioDefinition(),
                FailureDiagnostics = new PlayScenarioFailureDiagnostics(),
            };
            state.Scenario.Diagnostics.ScreenshotOnFailure = enabled;
            var store = new PlayScenarioStore(Path.GetFullPath(Path.Combine(Application.dataPath, "..")));
            var capture = (IDisposable)
                Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { state, store, 0L, false }, null);
            try
            {
                Assert.That(type.GetProperty("Pending", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(capture), Is.False);
                Assert.That(type.GetField("_pump", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(capture), Is.Null);
                Assert.That(state.FailureDiagnostics.ScreenshotPath, Is.Null);
                if (enabled)
                    StringAssert.Contains("interactive", state.FailureDiagnostics.ScreenshotError);
                else
                    Assert.That(state.FailureDiagnostics.ScreenshotError, Is.Null);
            }
            finally
            {
                capture.Dispose();
                capture.Dispose();
            }
        }
    }
}
