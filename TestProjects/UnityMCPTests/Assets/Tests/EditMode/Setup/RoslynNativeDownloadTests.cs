using System;
using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using MCPForUnity.Editor.Setup;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Windows;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace MCPForUnityTests.Editor.Setup
{
    public class RoslynNativeDownloadTests
    {
        [Test]
        public void DependencyRowUsesTheFullInstallCheckAndSeparateOwnership()
        {
            var window = ScriptableObject.CreateInstance<MCPForUnityEditorWindow>();
            try
            {
                var root = new VisualElement();
                var build = typeof(MCPForUnityEditorWindow).GetMethod(
                    "BuildDependenciesSection",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                );
                build.Invoke(window, new object[] { root });
                var row = root.Q("dependency-roslyn");
                Assert.IsNotNull(row);
                Assert.AreEqual(!RoslynInstaller.IsInstalled(), row.Query<Button>().Where(button => button.text == "Install").First() != null);
                Assert.AreEqual(RoslynInstaller.HasLocalInstallation, row.Query<Button>().Where(button => button.text == "Uninstall").First() != null);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

#if UNITY_7000_0_OR_NEWER
        [Test, Explicit("Run in a disposable Unity 7 project after Roslyn installation and Editor restart.")]
        public void InstalledCompilerExecutesAndReportsInvalidSource()
        {
            Assert.IsTrue(RoslynInstaller.IsInstalled());
            static JObject Run(string compiler, string code) =>
                JObject.FromObject(
                    ExecuteCode.HandleCommand(
                        new JObject
                        {
                            ["action"] = "execute",
                            ["compiler"] = compiler,
                            ["code"] = code,
                            ["safety_checks"] = true,
                        }
                    )
                );

            foreach (var compiler in new[] { "roslyn", "auto" })
            {
                var reply = Run(compiler, "return 6 * 7;");
                Assert.IsTrue((bool)reply["success"], reply.ToString());
                Assert.AreEqual("roslyn", (string)reply["data"]["compiler"]);
                Assert.AreEqual(42, (int)reply["data"]["result"]);
            }
            var failure = Run("roslyn", "return new NoSuchRoslynType();");
            Assert.IsFalse((bool)failure["success"]);
            StringAssert.Contains("NoSuchRoslynType", failure["data"]["errors"].ToString());
        }
#endif

        [UnityTest]
        public IEnumerator AbortReleasesNativeOwnershipBeforeFinallyDisposesAgain()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            TcpClient client = null;
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var transfer = new RoslynInstaller.UnityTransfer($"http://127.0.0.1:{port}/held");
            try
            {
                var accepted = listener.AcceptTcpClientAsync();
                transfer.Start();
                var elapsed = Stopwatch.StartNew();
                while (!accepted.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(5))
                    yield return null;
                Assert.That(accepted.IsCompleted, Is.True);
                client = accepted.GetAwaiter().GetResult();
                transfer.Abort();
                Assert.Throws<ObjectDisposedException>(
                    () => _ = transfer.DownloadedBytes,
                    "Abort must finish ownership cleanup before the caller's finally continues."
                );
                Assert.That(transfer.IsDone, Is.True);
                Assert.DoesNotThrow(() => transfer.Dispose());
            }
            finally
            {
                client?.Dispose();
                listener.Stop();
            }
        }

        [Test]
        public void DisposedTransferReportsDoneWithoutNativeAccess()
        {
            var transfer = new RoslynInstaller.UnityTransfer("http://127.0.0.1:1/never-sent");
            transfer.Dispose();
            Assert.DoesNotThrow(() => transfer.Dispose());
            Assert.That(transfer.IsDone, Is.True, "Finally cleanup must not query freed native state.");
        }

        [UnityTest]
        public IEnumerator CancellationAbortsARealStalledUnityWebRequest()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var cancellation = new CancellationTokenSource();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var accepted = listener.AcceptTcpClientAsync();
                var transfer = new RoslynInstaller.UnityTransfer($"http://127.0.0.1:{port}/stalled-fixture");
                var pending = RoslynDownload.FetchAsync(() => transfer, cancellation.Token);
                var elapsed = Stopwatch.StartNew();
                while (!accepted.IsCompleted && !pending.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(5))
                    yield return null;
                cancellation.Cancel();
                while (!pending.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(8))
                    yield return null;
                using var client = accepted.IsCompleted && !accepted.IsFaulted && !accepted.IsCanceled ? accepted.GetAwaiter().GetResult() : null;
                Assert.That(pending.IsCompleted, Is.True, "Cancellation must not wait for the stalled HTTP server.");
                Assert.That(pending.IsCanceled, Is.True, "The real UnityWebRequest must terminate as cancellation.");
                Assert.That(accepted.IsCompleted, Is.True, "The fixture must exercise an established local connection.");
            }
            finally
            {
                cancellation.Cancel();
                listener.Stop();
            }
        }
    }
}
