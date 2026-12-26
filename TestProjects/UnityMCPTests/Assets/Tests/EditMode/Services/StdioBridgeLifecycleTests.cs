using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Services.Transport.Transports;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Services
{
    [TestFixture]
    [Parallelizable(ParallelScope.None)]
    public class StdioBridgeLifecycleTests
    {
        private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;

        private static readonly string ReloadDomain = Guid.NewGuid().ToString("N");
        private const string StopSessionKey = "MCPForUnity.StdioExplicitlyStopped";
        private bool savedStop;
        private bool hadStop;

        [SetUp]
        public void SaveStopIntent()
        {
            savedStop = SessionState.GetBool(StopSessionKey, false);
            hadStop = savedStop == SessionState.GetBool(StopSessionKey, true);
        }

        [TearDown]
        public void RestoreStopIntent()
        {
            typeof(StdioBridgeHost).GetField("explicitlyStopped", Static).SetValue(null, savedStop);
            if (hadStop)
                SessionState.SetBool(StopSessionKey, savedStop);
            else
                SessionState.EraseBool(StopSessionKey);
        }

        [Test]
        public void AmbiguousLiveStartOnUnixCannotRetireAClaim()
        {
            using var process = Process.GetCurrentProcess();
            long ticks = process.StartTime.ToUniversalTime().Ticks;
            Assert.IsFalse(StdioLaunchCredential.HasExited(process.Id, ticks));
            long skewed = ticks - TimeSpan.TicksPerMillisecond;
            bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            Assert.AreEqual(windows, StdioLaunchCredential.HasExited(process.Id, skewed));
            Assert.AreEqual(!windows, TestRunnerNoThrottle.OwnerIsAlive(process.Id, skewed));
        }

        [Test]
        public void CredentialCleanupRequiresConfirmedEditorExitAndSuccessfulRemoval()
        {
            string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "stdio-owners-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                string Marker(int pid) => Path.Combine(root, Guid.NewGuid().ToString("N") + "." + pid + ".100.owner");
                string gone = Marker(1),
                    active = Marker(2),
                    unknown = Marker(3),
                    changed = Marker(4);
                foreach (string file in new[] { gone, active, unknown, changed })
                    File.WriteAllText(file, file == changed ? "preserve" : "");
                bool Exited(int pid, long started) => pid == 3 ? throw new InvalidOperationException() : pid != 2;
                StdioLaunchCredential.RetireExitedOwners(root, _ => throw new IOException(), Exited);
                Assert.IsTrue(File.Exists(gone));
                var ids = new List<string>();
                StdioLaunchCredential.RetireExitedOwners(root, ids.Add, Exited);
                CollectionAssert.AreEqual(new[] { Path.GetFileName(gone).Split('.')[0] }, ids);
                CollectionAssert.AreEquivalent(new[] { active, unknown, changed }, Directory.GetFiles(root));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        private static void WithHeartbeatFile(Action<string> check)
        {
            AssertIdle();
            var endpointMode = typeof(StdioBridgeHost).GetField("ownedEndpoint", Static);
            object previousMode = endpointMode.GetValue(null);
            const string variable = "UNITY_MCP_STATUS_DIR";
            string previous = Environment.GetEnvironmentVariable(variable);
            string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "unity-mcp-heartbeat-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                Environment.SetEnvironmentVariable(variable, directory);
                // A stopped owned listener retains its mode until the next normal start.
                endpointMode.SetValue(null, false);
                StdioBridgeHost.WriteHeartbeat(false, "first");
                string path = Directory.GetFiles(directory, "unity-mcp-status-*.json").Single();
                Assert.AreEqual($"unity-mcp-status-{ProjectIdentityUtility.GetProjectHash()}.json", Path.GetFileName(path));
                check(path);
                CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(directory));
            }
            finally
            {
                endpointMode.SetValue(null, previousMode);
                Environment.SetEnvironmentVariable(variable, previous);
                Directory.Delete(directory, true);
            }
        }

        [Test]
        public void HeartbeatOverrideDoesNotMoveThePersistedPortRegistry()
        {
            WithHeartbeatFile(path =>
            {
                string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".unity-mcp");
                string portFile = (string)typeof(PortManager).GetMethod("GetRegistryFilePath", Static).Invoke(null, null);
                Assert.AreEqual(home, Path.GetDirectoryName(portFile));
                Assert.AreNotEqual(home, Path.GetDirectoryName(path));
            });
        }

        [Test]
        public void ProjectScopedToolsHeartbeatRechecksTheSharedPreferenceWithoutThrottle()
        {
            const string key = MCPForUnity.Editor.Constants.EditorPrefKeys.ProjectScopedToolsLocalHttp;
            bool present = EditorPrefs.HasKey(key),
                previous = EditorPrefs.GetBool(key);
            try
            {
                EditorPrefs.DeleteKey(key);
                WithHeartbeatFile(path =>
                {
                    foreach (bool? enabled in new bool?[] { null, true, false })
                    {
                        if (enabled.HasValue)
                            EditorPrefs.SetBool(key, enabled.Value);
                        StdioBridgeHost.WriteHeartbeat(false);
                        var status = JObject.Parse(File.ReadAllText(path));
                        Assert.AreEqual(enabled ?? false, (bool)status["project_scoped_tools"]);
                    }
                });
            }
            finally
            {
                if (present)
                    EditorPrefs.SetBool(key, previous);
                else
                    EditorPrefs.DeleteKey(key);
            }
        }

        [Test]
        public void RoutineHeartbeatReusesReadyFileButChangesAndExpiryPublishImmediately()
        {
            WithHeartbeatFile(path =>
            {
                StdioBridgeHost.WriteHeartbeat(false);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
                var original = File.GetLastWriteTimeUtc(path);
                StdioBridgeHost.WriteHeartbeat(false);
                Assert.AreEqual(original, File.GetLastWriteTimeUtc(path));
                typeof(StdioBridgeHost).GetField("lastReadyPublication", Static).SetValue(null, EditorApplication.timeSinceStartup - 6);
                StdioBridgeHost.WriteHeartbeat(false);
                Assert.AreNotEqual(original, File.GetLastWriteTimeUtc(path));
                StdioBridgeHost.WriteHeartbeat(true);
                StringAssert.Contains("reloading", File.ReadAllText(path));
                StdioBridgeHost.WriteHeartbeat(false);
                StringAssert.Contains("ready", File.ReadAllText(path));
                File.Delete(path);
                StdioBridgeHost.WriteHeartbeat(false);
                Assert.IsTrue(File.Exists(path));
            });
        }

        [Test]
        public void HeartbeatPublication_OpenReaderKeepsThePreviousSnapshot()
        {
            WithHeartbeatFile(path =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                StdioBridgeHost.WriteHeartbeat(true, "second");
                JObject first = JObject.Parse(reader.ReadToEnd());
                JObject second = JObject.Parse(File.ReadAllText(path));
                Assert.AreEqual("first", (string)first["reason"]);
                Assert.IsFalse((bool)first["reloading"]);
                Assert.AreEqual("second", (string)second["reason"]);
                Assert.IsTrue((bool)second["reloading"]);
                Assert.AreEqual((string)first["project_path"], (string)second["project_path"]);
            });
        }

        [Test]
        [Platform("Win")]
        public void HeartbeatPublication_BlockedReplacementPreservesTheLastCompleteFile()
        {
            WithHeartbeatFile(path =>
            {
                byte[] first = File.ReadAllBytes(path);
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    StdioBridgeHost.WriteHeartbeat(true, "blocked");
                    CollectionAssert.AreEqual(first, File.ReadAllBytes(path));
                }
                StdioBridgeHost.WriteHeartbeat(false, "recovered");
                Assert.AreEqual("recovered", (string)JObject.Parse(File.ReadAllText(path))["reason"]);
            });
        }

#if UNITY_EDITOR_WIN
        [Test]
        public void HeartbeatPublication_ReadOnlyWindowsFileRetainsPreviousSnapshot()
        {
            WithHeartbeatFile(path =>
            {
                byte[] original = File.ReadAllBytes(path);
                var attributes = File.GetAttributes(path);
                File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
                try
                {
                    StdioBridgeHost.WriteHeartbeat(true, "read-only");
                    CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
                }
                finally
                {
                    File.SetAttributes(path, attributes);
                }
            });
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint GetNamedSecurityInfoW(
            string path,
            uint objectType,
            uint sections,
            IntPtr owner,
            IntPtr group,
            out IntPtr dacl,
            IntPtr sacl,
            out IntPtr descriptor
        );

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
            IntPtr descriptor,
            uint revision,
            uint sections,
            out IntPtr sddl,
            IntPtr length
        );

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, IntPtr length);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool SetFileSecurityW(string path, uint sections, IntPtr descriptor);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetSecurityDescriptorControl(IntPtr descriptor, out ushort control, out uint revision);

        [StructLayout(LayoutKind.Sequential)]
        private struct AclSizeInformation
        {
            public uint EntryCount;
            public uint BytesUsed;
            public uint BytesFree;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetAclInformation(IntPtr acl, out AclSizeInformation info, uint size, uint informationClass);

        private sealed class HeartbeatFilePolicy
        {
            public string Owner;
            public string Group;
            public string Dacl;
            public int AccessFlags;
            public byte AclRevision;
            public uint EntryCount;
            public byte[] Entries;
        }

        private static HeartbeatFilePolicy ReadHeartbeatPolicy(string path)
        {
            uint error = GetNamedSecurityInfoW(path, 1, 7, IntPtr.Zero, IntPtr.Zero, out var acl, IntPtr.Zero, out var descriptor);
            if (error != 0)
                throw new System.ComponentModel.Win32Exception((int)error);
            try
            {
                Assert.AreNotEqual(IntPtr.Zero, acl, "Expected a DACL on the fixture file.");
                if (
                    !GetSecurityDescriptorControl(descriptor, out ushort control, out _)
                    || !GetAclInformation(acl, out var info, (uint)Marshal.SizeOf<AclSizeInformation>(), 2)
                ) // AclSizeInformation
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                const int headerSize = 8; // WinNT.h ACL, followed by all used ACEs in evaluation order.
                var entries = new byte[checked((int)info.BytesUsed - headerSize)];
                Marshal.Copy(IntPtr.Add(acl, headerSize), entries, 0, entries.Length);
                return new HeartbeatFilePolicy
                {
                    Owner = SecuritySddl(descriptor, 1),
                    Group = SecuritySddl(descriptor, 2),
                    Dacl = SecuritySddl(descriptor, 4),
                    // PRESENT, DEFAULTED, AUTO_INHERIT_REQ and PROTECTED affect policy. AUTO_INHERITED records past processing.
                    AccessFlags = control & 0x110c,
                    AclRevision = Marshal.ReadByte(acl),
                    EntryCount = info.EntryCount,
                    Entries = entries,
                };
            }
            finally
            {
                LocalFree(descriptor);
            }
        }

        private static string SecuritySddl(IntPtr descriptor, uint sections)
        {
            if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(descriptor, 1, sections, out var sddl, IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                return Marshal.PtrToStringUni(sddl);
            }
            finally
            {
                LocalFree(sddl);
            }
        }

        private static HeartbeatFilePolicy ProtectHeartbeatFile(string path)
        {
            string owner = ReadHeartbeatPolicy(path).Owner; // O:<owner SID or SDDL alias>
            Assert.That(owner, Does.StartWith("O:"));
            string policy = $"D:P(D;;FW;;;AN)(A;;FA;;;{owner.Substring(2)})";
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(policy, 1, out var descriptor, IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!SetFileSecurityW(path, 0x80000004, descriptor)) // PROTECTED_DACL_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                LocalFree(descriptor);
            }
            var actual = ReadHeartbeatPolicy(path);
            Assert.That(actual.Dacl, Does.StartWith("D:P"));
            Assert.That(actual.EntryCount, Is.EqualTo(2));
            Assert.AreEqual(policy.Substring(policy.IndexOf('(')), actual.Dacl.Substring(actual.Dacl.IndexOf('(')));
            return actual;
        }

        private static void AssertHeartbeatPolicy(HeartbeatFilePolicy expected, string path)
        {
            var actual = ReadHeartbeatPolicy(path);
            Assert.AreEqual(expected.Owner, actual.Owner, "Owner SID");
            Assert.AreEqual(expected.Group, actual.Group, "Group SID");
            Assert.AreEqual(expected.AccessFlags, actual.AccessFlags, "DACL policy flags");
            Assert.AreEqual(expected.AclRevision, actual.AclRevision, "ACL revision");
            Assert.AreEqual(expected.EntryCount, actual.EntryCount, "ACE count");
            CollectionAssert.AreEqual(expected.Entries, actual.Entries, "Ordered binary ACEs");
        }

        [Test]
        public void HeartbeatPublication_ProtectedDaclAppliesToEmptyStageAndPublishedFile()
        {
            WithHeartbeatFile(path =>
            {
                var expected = ProtectHeartbeatFile(path);
                string stage = path + ".tmp";
                using (File.Create(stage))
                {
                    var ordinary = ReadHeartbeatPolicy(stage);
                    Assert.IsTrue(
                        ordinary.AccessFlags != expected.AccessFlags || !ordinary.Entries.SequenceEqual(expected.Entries),
                        "Expected a distinct directory default."
                    );
                }
                File.Delete(stage);
                using (var handle = HeartbeatFilePublication.CreateProtectedStage(path, stage))
                using (var stream = new FileStream(handle, FileAccess.Write))
                {
                    Assert.AreEqual(0, stream.Length);
                    AssertHeartbeatPolicy(expected, stage);
                }
                File.Delete(stage);
                StdioBridgeHost.WriteHeartbeat(true, "protected");
                AssertHeartbeatPolicy(expected, path);
                Assert.AreEqual("protected", (string)JObject.Parse(File.ReadAllText(path))["reason"]);
            });
        }

        [Test]
        public void HeartbeatPublication_ResumesAfterSuccessfulReplacementBackupIsUnlocked()
        {
            WithHeartbeatFile(path =>
            {
                var expected = ProtectHeartbeatFile(path);
                byte[] original = File.ReadAllBytes(path);
                string stage = path + ".fixture.pending";
                using (var handle = HeartbeatFilePublication.CreateProtectedStage(path, stage))
                using (var stream = new FileStream(handle, FileAccess.Write))
                using (var writer = new StreamWriter(stream))
                    writer.Write("installed");
                string backup = null;
                FileStream reader = null;
                try
                {
                    HeartbeatFilePublication.ReplaceWindowsSnapshot(path, stage, (replacement, destination, previous) =>
                    {
                        File.Replace(replacement, destination, previous);
                        backup = previous;
                        reader = File.Open(previous, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    });
                    Assert.AreEqual("installed", File.ReadAllText(path));
                    AssertHeartbeatPolicy(expected, backup);
                    CollectionAssert.AreEqual(original, File.ReadAllBytes(backup));
                    Assert.Catch<IOException>(() => HeartbeatFilePublication.Publish(path, "still locked"));
                    CollectionAssert.AreEquivalent(new[] { path, backup }, Directory.GetFiles(Path.GetDirectoryName(path)));
                }
                finally
                {
                    reader?.Dispose();
                }
                HeartbeatFilePublication.Publish(path, "recovered");
                Assert.AreEqual("recovered", File.ReadAllText(path));
                AssertHeartbeatPolicy(expected, path);
                Assert.IsFalse(File.Exists(backup));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HeartbeatPublication_InterruptedWindowsReplacementPreservesOriginalAndAnyNewerFile(bool newerPublication)
        {
            WithHeartbeatFile(path =>
            {
                byte[] original = File.ReadAllBytes(path);
                string stage = path + ".fixture.pending";
                string backup = null;
                File.WriteAllText(stage, "staged");
                Assert.Catch<IOException>(() => HeartbeatFilePublication.ReplaceWindowsSnapshot(path, stage, (replacement, destination, previous) =>
                    {
                        backup = previous;
                        File.Move(destination, previous);
                        if (newerPublication)
                            File.WriteAllText(destination, "newer");
                        // State documented by ReplaceFileW for ERROR_UNABLE_TO_MOVE_REPLACEMENT_2.
                        throw new IOException("Fixture replacement interrupted.", unchecked((int)0x80070499));
                    }));
                if (newerPublication)
                {
                    Assert.AreEqual("newer", File.ReadAllText(path));
                    var newerPolicy = ProtectHeartbeatFile(path);
                    HeartbeatFilePublication.Publish(path, "next heartbeat");
                    Assert.AreEqual("next heartbeat", File.ReadAllText(path));
                    AssertHeartbeatPolicy(newerPolicy, path);
                    CollectionAssert.AreEqual(original, File.ReadAllBytes(backup));
                    Assert.AreEqual("staged", File.ReadAllText(stage));
                    File.Delete(path);
                    Assert.Throws<IOException>(() => HeartbeatFilePublication.Publish(path, "unexpected"));
                    Assert.IsFalse(File.Exists(path));
                    File.Delete(stage);
                    File.Move(backup, path);
                }
                CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
                Assert.IsFalse(File.Exists(stage));
                Assert.IsFalse(File.Exists(backup));
            });
        }
#elif UNITY_EDITOR_LINUX || UNITY_EDITOR_OSX
        [DllImport("libc", SetLastError = true)]
        private static extern int chmod(string path, uint mode);

        [DllImport("libc")]
        private static extern uint geteuid();

        // Unity Mono's portable stat structure, defined in support/map.h.
        [StructLayout(LayoutKind.Explicit, Size = 160)]
        private struct TestFileStat
        {
            [FieldOffset(16)]
            public uint Mode;
        }

        [DllImport("MonoPosixHelper", EntryPoint = "Mono_Posix_Syscall_stat", SetLastError = true)]
        private static extern int Stat(string path, out TestFileStat metadata);

        [TestCase(384u)] // 0600
        [TestCase(416u)] // 0640
        public void HeartbeatPublication_PreservesPosixMode(uint mode)
        {
            WithHeartbeatFile(path =>
            {
                Assert.AreEqual(0, chmod(path, mode));
                StdioBridgeHost.WriteHeartbeat(true, "protected");
                Assert.AreEqual(0, Stat(path, out var result));
                Assert.AreEqual(mode, result.Mode & 0x1ff);
                Assert.AreEqual("protected", (string)JObject.Parse(File.ReadAllText(path))["reason"]);
            });
        }

        [Test]
        public void HeartbeatPublication_ReadOnlyPosixFileRetainsPreviousSnapshot()
        {
            if (geteuid() == 0)
                Assert.Ignore("Root can write a mode-0400 file.");
            WithHeartbeatFile(path =>
            {
                byte[] previous = File.ReadAllBytes(path);
                Assert.AreEqual(0, chmod(path, 256)); // 0400
                StdioBridgeHost.WriteHeartbeat(true, "read-only");
                CollectionAssert.AreEqual(previous, File.ReadAllBytes(path));
            });
        }
#endif

        [UnityTest, Explicit("Requires an isolated batch Editor; this test replaces the scripting domain.")]
        public IEnumerator ExplicitStop_SurvivesActualDomainReloadUntilExplicitStart()
        {
            Assert.IsTrue(UnityEngine.Application.isBatchMode, "Actual reload requires an isolated batch Editor.");
            AssertIdle();
            const string domainKey = "MCPForUnity.Tests.StdioStoppedDomain";
            SessionState.SetString(domainKey, ReloadDomain);
            try
            {
                StdioBridgeHost.StartOwned(0, new string('b', 64));
                StdioBridgeHost.Stop();
                EditorUtility.RequestScriptReload();
                yield return new WaitForDomainReload();
                Assert.AreNotEqual(SessionState.GetString(domainKey, ""), ReloadDomain, "This must witness an actual replacement domain.");
                // Batch startup is intentionally disabled. Exercise the same scheduling gate
                // used by the interactive domain initializer without publishing an endpoint.
                typeof(StdioBridgeHost).GetMethod("ScheduleInitRetry", Static, null, Type.EmptyTypes, null).Invoke(null, null);
                Assert.IsFalse((bool)typeof(StdioBridgeHost).GetField("initScheduled", Static).GetValue(null), "End Session must survive domain replacement.");
                Assert.IsFalse(StdioBridgeHost.IsRunning);
                StdioBridgeHost.StartOwned(0, new string('b', 64));
                Assert.IsTrue(StdioBridgeHost.IsRunning, "An explicit Start must resume the stopped session.");
            }
            finally
            {
                StdioBridgeHost.Stop();
                SessionState.EraseString(domainKey);
            }
        }

        [Test]
        public void ReloadTeardown_DoesNotRecordAUserStop()
        {
            AssertIdle();
            var manager = new TransportManager();
            var client = new StdioTransportClient();
            manager.Configure(() => client, () => client);
            // Materialize the real client without starting the preference-backed endpoint.
            typeof(TransportManager).GetField("_stdioClient", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(manager, client);
            try
            {
                StdioBridgeHost.StartOwned(0, new string('c', 64));
                manager.StopStdioForReloadAsync().GetAwaiter().GetResult();
                Assert.IsFalse(StdioBridgeHost.IsRunning);
                typeof(StdioBridgeHost).GetMethod("ScheduleInitRetry", Static, null, Type.EmptyTypes, null).Invoke(null, null);
                Assert.IsTrue(
                    (bool)typeof(StdioBridgeHost).GetField("initScheduled", Static).GetValue(null),
                    "Reload teardown must preserve automatic startup eligibility."
                );
            }
            finally
            {
                StdioBridgeHost.Stop();
            }
        }

        [Test]
        public async Task TerminalListenerFailureCompletesStartupAndTransportImmediately()
        {
            AssertIdle();
            var factory = typeof(StdioBridgeHost).GetField("listenerFactory", Static);
            object previous = factory.GetValue(null);
            try
            {
                factory.SetValue(null, new Func<int, TcpListener>(_ => throw new InvalidOperationException("injected terminal failure")));
                LogAssert.Expect(
                    UnityEngine.LogType.Error,
                    new System.Text.RegularExpressions.Regex("Failed to start TCP listener \\(InvalidOperationException\\)")
                );
                StdioBridgeHost.StartOwned(0, new string('a', 64));
                var startup = StdioBridgeHost.StartupCompletion;
                Assert.IsTrue(startup.IsCompleted, "Terminal failure must complete this attempt without consuming the 300-second readiness budget.");
                var client = new StdioTransportClient(token => StdioTransportClient.WaitForStartupAsync(startup, 300, token), () => { });
                var start = client.StartAsync();
                Assert.IsTrue(start.IsCompleted, "Transport must consume an already-terminal host outcome immediately.");
                Assert.IsFalse(await start);
                Assert.That(client.State.Error, Does.Contain("InvalidOperationException"));
                Assert.IsFalse((bool)typeof(StdioBridgeHost).GetField("startRequested", Static).GetValue(null));
                Assert.IsFalse((bool)typeof(StdioBridgeHost).GetField("ensureUpdateHooked", Static).GetValue(null));
            }
            finally
            {
                factory.SetValue(null, previous);
                StdioBridgeHost.Stop();
            }
        }

        [Test]
        public async Task CompilationDeferralKeepsStartupPendingUntilReady()
        {
            AssertIdle();
            var check = typeof(StdioBridgeHost).GetField("compilationCheck", Static);
            object previous = check.GetValue(null);
            string token = new string('d', 64);
            try
            {
                check.SetValue(null, new Func<bool>(() => true));
                StdioBridgeHost.StartOwned(0, token);
                var startup = StdioBridgeHost.StartupCompletion;
                Assert.IsFalse(startup.IsCompleted, "Compilation is recoverable, not terminal.");
                check.SetValue(null, new Func<bool>(() => false));
                ResumeOwnedStartup(token);
                Assert.IsTrue((await startup).Ready);
                Assert.IsTrue(StdioBridgeHost.IsRunning);
            }
            finally
            {
                check.SetValue(null, previous);
                StdioBridgeHost.Stop();
            }
        }

        [Test]
        public async Task RecoverablePortConflictRetryKeepsSameStartupPendingAndRecovers()
        {
            AssertIdle();
            var check = typeof(StdioBridgeHost).GetField("compilationCheck", Static);
            object previous = check.GetValue(null);
            string token = new string('e', 64);
            try
            {
                check.SetValue(null, new Func<bool>(() => true));
                StdioBridgeHost.StartOwned(0, token);
                var startup = StdioBridgeHost.StartupCompletion;
                long intent = (long)typeof(StdioBridgeHost).GetField("startIntentEpoch", Static).GetValue(null);
                // Enter the same recovery branch as an ordinary listener's transient
                // AddressAlreadyInUse, using an owned endpoint to avoid discovery writes.
                typeof(StdioBridgeHost).GetMethod("DeferBusyPortStartup", Static).Invoke(null, new object[] { intent, EditorApplication.timeSinceStartup });
                Assert.IsFalse(startup.IsCompleted, "A temporary port conflict must leave the same attempt pending.");
                Assert.IsTrue((bool)typeof(StdioBridgeHost).GetField("ensureUpdateHooked", Static).GetValue(null));
                check.SetValue(null, new Func<bool>(() => false));
                ResumeOwnedStartup(token);
                Assert.IsTrue((await startup).Ready);
            }
            finally
            {
                check.SetValue(null, previous);
                StdioBridgeHost.Stop();
            }
        }

        [Test]
        public async Task OwnedPortConflictFailsWithoutRetryOrRetargeting()
        {
            AssertIdle();
            var occupant = new TcpListener(System.Net.IPAddress.Loopback, 0);
            occupant.Start();
            int port = ((System.Net.IPEndPoint)occupant.LocalEndpoint).Port;
            try
            {
                LogAssert.Expect(UnityEngine.LogType.Error, new System.Text.RegularExpressions.Regex("Failed to start TCP listener \\(SocketException\\)"));
                StdioBridgeHost.StartOwned(port, new string('e', 64));
                var result = await StdioBridgeHost.StartupCompletion;
                Assert.IsFalse(result.Ready);
                Assert.That(result.Error, Does.Contain("SocketException"));
                Assert.AreEqual(port, StdioBridgeHost.GetCurrentPort());
                Assert.IsFalse((bool)typeof(StdioBridgeHost).GetField("ensureUpdateHooked", Static).GetValue(null));
            }
            finally
            {
                occupant.Stop();
                StdioBridgeHost.Stop();
            }
        }

        [Test]
        public async Task RetiredStartupFailureCannotFinishItsReplacement()
        {
            AssertIdle();
            var check = typeof(StdioBridgeHost).GetField("compilationCheck", Static);
            object previous = check.GetValue(null);
            string token = new string('f', 64);
            try
            {
                check.SetValue(null, new Func<bool>(() => true));
                StdioBridgeHost.StartOwned(0, token);
                var retired = StdioBridgeHost.StartupCompletion;
                long oldIntent = (long)typeof(StdioBridgeHost).GetField("startIntentEpoch", Static).GetValue(null);
                StdioBridgeHost.StartOwned(0, token);
                var replacement = StdioBridgeHost.StartupCompletion;
                Assert.IsFalse((await retired).Ready);
                typeof(StdioBridgeHost).GetMethod("CompleteStartup", Static).Invoke(null, new object[] { oldIntent, false, "late terminal failure" });
                typeof(StdioBridgeHost).GetMethod("StartBridge", Static).Invoke(null, new object[] { (int?)0, token, oldIntent });
                Assert.IsFalse(replacement.IsCompleted, "A late old result or callback must not finish the replacement.");
                check.SetValue(null, new Func<bool>(() => false));
                ResumeOwnedStartup(token);
                Assert.IsTrue((await replacement).Ready);
                Assert.IsTrue(StdioBridgeHost.IsRunning);
            }
            finally
            {
                check.SetValue(null, previous);
                StdioBridgeHost.Stop();
            }
        }

        private static void ResumeOwnedStartup(string token, int port = 0)
        {
            long intent = (long)typeof(StdioBridgeHost).GetField("startIntentEpoch", Static).GetValue(null);
            typeof(StdioBridgeHost).GetMethod("StartBridge", Static).Invoke(null, new object[] { (int?)port, token, intent });
        }

        [Test]
        public void Dispatcher_RejectsCanceledOwnerWhileExecutionTokenIsStillLive()
        {
            CommandRegistry.Initialize();
            var handlers = (IDictionary)typeof(CommandRegistry).GetField("_handlers", Static).GetValue(null);
            var processing = typeof(TransportCommandDispatcher).GetField("_processingFlag", Static);
            string name = "stdio_owner_retirement_" + Guid.NewGuid().ToString("N");
            using var execution = new CancellationTokenSource();
            using var owner = new CancellationTokenSource();
            int invocations = 0;
            handlers[name] = new HandlerInfo(name, _ => new { calls = ++invocations }, null);
            try
            {
                processing.SetValue(null, 1);
                var operation = TransportCommandDispatcher.ExecuteTimedCommandAsync(
                    new Command { type = name },
                    execution.Token,
                    TransportMode.Stdio,
                    null,
                    null,
                    CancellationToken.None,
                    owner.Token
                );
                processing.SetValue(null, 0);
                Assert.IsFalse(operation.Response.IsCompleted);
                owner.Cancel();
                Assert.IsFalse(execution.IsCancellationRequested, "Execution callback propagation is deliberately still pending.");
                typeof(TransportCommandDispatcher).GetMethod("ProcessQueue", Static).Invoke(null, null);
                Assert.AreEqual(0, invocations, "A canceled request must not start merely because its execution token has not caught up.");
                Assert.IsTrue(operation.Response.IsCanceled);
                Assert.IsTrue(operation.Completion.IsCompleted);
                Assert.IsFalse(execution.IsCancellationRequested, "The observation token must not be linked into user callbacks.");
            }
            finally
            {
                processing.SetValue(null, 0);
                execution.Cancel();
                handlers.Remove(name);
            }
        }

        [Test]
        public async Task CompletedSlotReuse_PreservesLegacyAdmissionOrder()
        {
            AssertIdle();
            CommandRegistry.Initialize();
            var handlers = (IDictionary)typeof(CommandRegistry).GetField("_handlers", Static).GetValue(null);
            var processing = typeof(StdioBridgeHost).GetField("processingCommands", Static);
            string name = "stdio_fifo_" + Guid.NewGuid().ToString("N");
            string token = new string('f', 64);
            var first = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = new List<string>();
            var peers = new List<TcpClient>();
            handlers[name] = new HandlerInfo(name, null, parameters =>
            {
                string label = parameters.Value<string>("label");
                calls.Add(label);
                return label == "A" ? first.Task : Task.FromResult<object>(new { label });
            });
            void Enqueue(string label, int count)
            {
                var peer = Connect(StdioBridgeHost.GetCurrentPort(), token);
                peers.Add(peer);
                Send(
                    peer.GetStream(),
                    new JObject
                    {
                        ["type"] = name,
                        ["params"] = new JObject { ["label"] = label },
                    }.ToString(Formatting.None)
                );
                Assert.IsTrue(
                    SpinWait.SpinUntil(() => StdioBridgeHost.QueuedCommandCount == count, 5000),
                    "Each peer must be admitted before the next peer sends."
                );
            }
            try
            {
                StdioBridgeHost.StartOwned(0, token);
                processing.SetValue(null, 1);
                Enqueue("A", 1);
                processing.SetValue(null, 0);
                Pump();
                processing.SetValue(null, 1);
                CollectionAssert.AreEqual(new[] { "A" }, calls);
                Enqueue("B", 2);
                Enqueue("C", 3);
                first.TrySetResult(new { done = true });
                await PumpUntilAsync(() => StdioBridgeHost.QueuedCommandCount == 2);
                Enqueue("D", 3);
                processing.SetValue(null, 0);
                await PumpUntilAsync(() => StdioBridgeHost.QueuedCommandCount == 0);
                CollectionAssert.AreEqual(new[] { "A", "B", "C", "D" }, calls, "New work must not inherit a completed dictionary slot's priority.");
            }
            finally
            {
                first.TrySetResult(new { cleanup = true });
                processing.SetValue(null, 0);
                foreach (var peer in peers)
                    peer.Dispose();
                StdioBridgeHost.Stop();
                await PumpUntilAsync(() => StdioBridgeHost.QueuedCommandCount == 0 && StdioBridgeHost.ReservedInputBytes == 0);
                handlers.Remove(name);
            }
        }

        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Stop_RejectsQueuedWorkBeforeCancellationPropagation(bool dispatcherQueued, bool restart)
        {
            AssertIdle();
            CommandRegistry.Initialize();
            var handlers = (IDictionary)typeof(CommandRegistry).GetField("_handlers", Static).GetValue(null);
            var queue = (IDictionary)typeof(StdioBridgeHost).GetField("commandQueue", Static).GetValue(null);
            object queueLock = typeof(StdioBridgeHost).GetField("lockObj", Static).GetValue(null);
            var processing = typeof(TransportCommandDispatcher).GetField("_processingFlag", Static);
            string name = "stdio_retirement_" + Guid.NewGuid().ToString("N");
            string token = new string('e', 64);
            using var delayedCancellation = new CancellationTokenSource();
            TcpClient peer = null;
            int invocations = 0;
            handlers[name] = new HandlerInfo(name, _ => new { calls = ++invocations }, null);
            try
            {
                StdioBridgeHost.StartOwned(0, token);
                peer = Connect(StdioBridgeHost.GetCurrentPort(), token);
                Send(peer.GetStream(), new JObject { ["type"] = name }.ToString(Formatting.None));
                Assert.IsTrue(SpinWait.SpinUntil(() => StdioBridgeHost.QueuedCommandCount == 1, 5000));
                // Keep connection cleanup out of this deterministic admission interval.
                // The independent token models cancellation propagation still queued on a worker.
                lock (queueLock)
                {
                    var queued = queue.Values.Cast<QueuedCommand>().Single();
                    queued.OwnerCancellation = delayedCancellation.Token;
                    Task response = queued.Tcs.Task;
                    if (dispatcherQueued)
                    {
                        processing.SetValue(null, 1);
                        try
                        {
                            typeof(StdioBridgeHost).GetMethod("ProcessCommands", Static).Invoke(null, null);
                        }
                        finally
                        {
                            processing.SetValue(null, 0);
                        }
                        var pending = (IDictionary)typeof(TransportCommandDispatcher).GetField("Pending", Static).GetValue(null);
                        Assert.AreEqual(1, pending.Count);
                        object entry = pending.Values.Cast<object>().Single();
                        response = ((TaskCompletionSource<TransportCommandResponse>)entry.GetType().GetProperty("ResponseSource").GetValue(entry)).Task;
                    }
                    Assert.AreEqual(0, invocations);
                    StdioBridgeHost.Stop();
                    Assert.IsFalse(delayedCancellation.IsCancellationRequested);
                    if (restart)
                        StdioBridgeHost.StartOwned(0, token);
                    Pump();
                    Assert.AreEqual(0, invocations, "Retired launch work must be rejected before asynchronous cancellation reaches its normal token.");
                    Assert.IsTrue(response.IsCanceled, "Retired unstarted work must complete its response as canceled.");
                }
            }
            finally
            {
                processing.SetValue(null, 0);
                delayedCancellation.Cancel();
                peer?.Dispose();
                StdioBridgeHost.Stop();
                PumpUntil(() => StdioBridgeHost.QueuedCommandCount == 0 && StdioBridgeHost.ReservedInputBytes == 0);
                handlers.Remove(name);
            }
        }

        [TestCase("host")]
        [TestCase("manager")]
        [TestCase("all")]
        [TestCase("force")]
        public void Stop_RetiresDeferredInitializationEvenWithoutListener(string route)
        {
            AssertIdle();
            // Reconstruct initial domain-load intent without touching Editor preferences.
            typeof(StdioBridgeHost).GetField("explicitlyStopped", Static)?.SetValue(null, false);
            typeof(StdioBridgeHost).GetMethod("ScheduleInitRetry", Static, null, Type.EmptyTypes, null).Invoke(null, null);
            var delayed = EditorApplication.delayCall?.GetInvocationList().Where(item => item.Method.DeclaringType == typeof(StdioBridgeHost)).ToArray();
            // Lambdas capture the generation in a compiler-generated nested type.
            if (delayed == null || delayed.Length == 0)
                delayed = EditorApplication
                    .delayCall?.GetInvocationList()
                    .Where(item => item.Method.DeclaringType?.DeclaringType == typeof(StdioBridgeHost))
                    .ToArray();
            var updates = EditorApplication
                .update?.GetInvocationList()
                .Where(item =>
                    item.Method.DeclaringType == typeof(StdioBridgeHost) && item.Method.Name == "EnsureStartedOnEditorIdle"
                    || item.Method.DeclaringType?.DeclaringType == typeof(StdioBridgeHost)
                )
                .ToArray();
            Assert.IsNotEmpty(delayed, "The actual host delay subscription must be armed.");
            Assert.IsNotEmpty(updates, "The actual host idle retry subscription must be armed.");
            Assert.IsTrue((bool)typeof(StdioBridgeHost).GetField("initScheduled", Static).GetValue(null));
            int heartbeat = (int)typeof(StdioBridgeHost).GetField("heartbeatSeq", Static).GetValue(null);
            try
            {
                var field = typeof(MCPServiceLocator).GetField("_transportManager", Static);
                var previous = field.GetValue(null);
                using (var manager = new TransportManager())
                {
                    try
                    {
                        field.SetValue(null, manager);
                        Assert.IsNull(manager.GetClient(TransportMode.Stdio));
                        if (route == "manager")
                            manager.StopAsync(TransportMode.Stdio).GetAwaiter().GetResult();
                        else if (route == "force")
                            manager.ForceStop(TransportMode.Stdio);
                        else if (route == "all")
                            manager.StopAsync().GetAwaiter().GetResult();
                        else
                            StdioBridgeHost.Stop();
                    }
                    finally
                    {
                        field.SetValue(null, previous);
                    }
                }
                Assert.IsTrue(StdioBridgeHost.IsExplicitlyStopped);
                Assert.IsFalse(
                    (bool)typeof(StdioBridgeHost).GetField("initScheduled", Static).GetValue(null),
                    "Stop must retire startup while no listener exists."
                );
                Assert.IsFalse((bool)typeof(StdioBridgeHost).GetField("ensureUpdateHooked", Static).GetValue(null));
                foreach (Delegate callback in delayed.Concat(updates))
                    callback.DynamicInvoke();
                Assert.IsFalse(StdioBridgeHost.IsRunning);
                Assert.IsNull(typeof(StdioBridgeHost).GetField("authentication", Static).GetValue(null));
                Assert.AreEqual(heartbeat, (int)typeof(StdioBridgeHost).GetField("heartbeatSeq", Static).GetValue(null));

                StdioBridgeHost.StartOwned(0, new string('b', 64));
                Assert.IsTrue(StdioBridgeHost.IsRunning, "Internal startup cleanup must preserve a newer explicit start.");
                object launch = typeof(StdioBridgeHost).GetField("authentication", Static).GetValue(null);
                foreach (Delegate callback in delayed.Concat(updates))
                    callback.DynamicInvoke();
                Assert.AreSame(launch, typeof(StdioBridgeHost).GetField("authentication", Static).GetValue(null));
            }
            finally
            {
                StdioBridgeHost.Stop();
                foreach (Delegate callback in delayed)
                    EditorApplication.delayCall -= (EditorApplication.CallbackFunction)callback;
                foreach (Delegate callback in updates)
                    EditorApplication.update -= (EditorApplication.CallbackFunction)callback;
            }
        }

        [TestCase(false, false, "stop")]
        [TestCase(true, false, "stop")]
        [TestCase(false, true, "stop")]
        [TestCase(true, true, "stop")]
        [TestCase(false, false, "reload")]
        [TestCase(false, true, "reload")]
        [TestCase(false, false, "restart")]
        [TestCase(false, true, "restart")]
        public async Task Stop_ReturnsWhileCancellationCallbackAndHandlerRemainOwned(bool throws, bool callbackFirst, string transition)
        {
            AssertIdle();
            CommandRegistry.Initialize();
            var handlers = (IDictionary)typeof(CommandRegistry).GetField("_handlers", Static).GetValue(null);
            string name = "stdio_stop_" + Guid.NewGuid().ToString("N");
            string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            using var entered = new ManualResetEventSlim();
            using var callbackEntered = new ManualResetEventSlim();
            using var releaseCallback = new ManualResetEventSlim();
            var handler = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration registration = default;
            using var transport = new TransportManager();
            var client = new StdioTransportClient();
            transport.Configure(() => null, () => client);
            Task stopping = null;
            TcpClient peer = null;
            int callbacks = 0;
            handlers[name] = HandlerInfo.Cooperative(name, (_, cancellation) =>
            {
                registration = cancellation.Register(() =>
                {
                    Interlocked.Increment(ref callbacks);
                    callbackEntered.Set();
                    if (!releaseCallback.Wait(TimeSpan.FromSeconds(15)))
                        throw new TimeoutException("Owned callback was not released.");
                    if (throws)
                        throw new InvalidOperationException("Owned callback failure.");
                });
                entered.Set();
                return handler.Task;
            });
            try
            {
                StdioBridgeHost.StartOwned(0, token);
                Assert.IsTrue(StdioBridgeHost.IsRunning);
                peer = Connect(StdioBridgeHost.GetCurrentPort(), token);
                Send(peer.GetStream(), new JObject { ["type"] = name, ["params"] = new JObject() }.ToString(Formatting.None));
                await PumpUntilAsync(() => entered.IsSet);
                Assert.AreEqual(1, StdioBridgeHost.QueuedCommandCount);
                Assert.Greater(StdioBridgeHost.ReservedInputBytes, 0);
                stopping = Task.Run(() => transition == "reload" ? client.StopForReloadAsync() : client.StopAsync());
                Assert.IsTrue(callbackEntered.Wait(TimeSpan.FromSeconds(5)), "Cancellation must reach the actual dispatched handler.");
                Assert.IsTrue(stopping.Wait(TimeSpan.FromSeconds(1)), "Stop must return while a cancellation callback is held.");
                Assert.IsFalse(StdioBridgeHost.IsRunning);
                Assert.IsFalse(client.State.IsConnected);
                StringAssert.StartsWith("execution_unsettled:", client.State.Error);
                StringAssert.StartsWith("execution_unsettled:", transport.GetState(TransportMode.Stdio).Error);
                if (callbackFirst)
                    releaseCallback.Set();
                else
                    handler.TrySetResult(new { done = true });
                await Task.Delay(100);
                Assert.AreEqual(
                    1,
                    StdioBridgeHost.QueuedCommandCount,
                    "Both the handler and cancellation callback must settle before retiring the old command."
                );
                Assert.Greater(StdioBridgeHost.ReservedInputBytes, 0, "The old command must retain input ownership through complete settlement.");
                StringAssert.StartsWith("execution_unsettled:", transport.GetState(TransportMode.Stdio).Error);
                await AssertIndependentAdmissionAsync(true, TransportMode.Http);
                object replacement = null;
                if (transition == "restart")
                {
                    StdioBridgeHost.StartOwned(0, token);
                    Assert.IsTrue(StdioBridgeHost.IsRunning, "A replacement must be able to start while the old command drains.");
                    replacement = typeof(StdioBridgeHost).GetField("authentication", Static).GetValue(null);
                    await AssertIndependentAdmissionAsync(true, TransportMode.Http);
                }
                releaseCallback.Set();
                handler.TrySetResult(new { done = true });
                await PumpUntilAsync(() => StdioBridgeHost.QueuedCommandCount == 0 && StdioBridgeHost.ReservedInputBytes == 0);
                Assert.AreEqual(1, callbacks);
                Assert.IsNull(client.State.Error);
                Assert.IsNull(transport.GetState(TransportMode.Stdio).Error);
                await AssertIndependentAdmissionAsync(false, TransportMode.Http);
                if (transition == "restart")
                {
                    Assert.IsTrue(StdioBridgeHost.IsRunning, "The old drain must not poison a valid replacement launch.");
                    Assert.AreSame(replacement, typeof(StdioBridgeHost).GetField("authentication", Static).GetValue(null));
                }
                else
                    Assert.IsFalse(client.State.IsConnected);
            }
            finally
            {
                releaseCallback.Set();
                handler.TrySetResult(new { cleanup = true });
                if (stopping != null)
                    Assert.IsTrue(stopping.Wait(TimeSpan.FromSeconds(5)));
                peer?.Dispose();
                StdioBridgeHost.Stop();
                await PumpUntilAsync(() => StdioBridgeHost.QueuedCommandCount == 0 && StdioBridgeHost.ReservedInputBytes == 0);
                registration.Dispose();
                handlers.Remove(name);
            }
        }

        internal static async Task AssertIndependentAdmissionAsync(bool blocked, TransportMode origin)
        {
            using var settings = NativeProgressProbe.EnableTools("batch_execute", "get_selection");
            foreach (string tool in new[] { "batch_execute", "get_selection", "ping" })
            {
                var command = new Command
                {
                    type = tool,
                    @params = tool == "batch_execute" ? new JObject { ["commands"] = new JArray() } : new JObject(),
                    arbitration = new JObject
                    {
                        ["version"] = 1,
                        ["request_nonce"] = Guid.NewGuid().ToString("N"),
                        ["instance_generation"] = NativeCommandArbitrator.Shared.Generation,
                    },
                };
                var operation = TransportCommandDispatcher.ExecuteCommandAsync(command, CancellationToken.None, origin);
                await PumpUntilAsync(() => operation.Response.IsCompleted && operation.Completion.IsCompleted);
                var response = JObject.Parse((await operation.Response).ToJson());
                var proof = response["native_arbitration"];
                Assert.AreEqual(blocked && tool != "ping" ? "not_started" : "started", (string)proof?["disposition"], tool);
                if (blocked && tool != "ping")
                    Assert.AreEqual("operation_busy", (string)proof?["reason"], tool);
            }
        }

        private static async Task PumpUntilAsync(Func<bool> done)
        {
            var watch = Stopwatch.StartNew();
            while (!done())
            {
                Pump();
                Assert.Less(watch.ElapsedMilliseconds, 5000, "Owned work did not settle.");
                // Settlement includes handlers whose continuations belong to Unity's context.
                // A synchronous spin here prevents the real owner from ever completing.
                await Task.Yield();
            }
        }

        private static void Pump()
        {
            typeof(StdioBridgeHost).GetMethod("ProcessCommands", Static).Invoke(null, null);
            typeof(TransportCommandDispatcher).GetMethod("ProcessQueue", Static).Invoke(null, null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TemporaryWindowTransport_LeavesExistingListenerAndConnectionAlive(bool readState)
        {
            AssertIdle();
            string token = new string('b', 64);
            try
            {
                StdioBridgeHost.StartOwned(0, token);
                int port = StdioBridgeHost.GetCurrentPort();
                using var peer = Connect(port, token);
                var replacement = new BridgeConnectionIntentTests();
                replacement.SuspendSessionTransportOverride();
                replacement.SetUp();
                try
                {
                    replacement.CachedDefaultBridge_UsesReplacementOwnerAndRejectsRetiredRestoration();
                }
                finally
                {
                    replacement.TearDown();
                    replacement.RestoreSessionTransportOverride();
                    replacement.RestoreTransportOwner();
                }
                var window = new Windows.McpToolsSettingsStateTests();
                window.SetUp();
                try
                {
                    var temporary = MCPServiceLocator.TransportManager;
                    if (readState)
                        temporary.GetState(TransportMode.Stdio);
                    else
                        Assert.IsTrue(temporary.StopAsync(TransportMode.Stdio).IsCompleted);
                }
                finally
                {
                    window.TearDown();
                    window.RestoreTransportOwner();
                }
                Assert.IsTrue(StdioBridgeHost.IsRunning);
                Assert.AreEqual(port, StdioBridgeHost.GetCurrentPort());
                Send(peer.GetStream(), "ping");
                Assert.AreEqual("pong", (string)ReadReply(peer.GetStream())["result"]?["message"]);
            }
            finally
            {
                StdioBridgeHost.Stop();
            }
        }

        private static void AssertIdle()
        {
            Assert.IsFalse(StdioBridgeHost.IsRunning, "Use an idle owned fixture; never replace an existing host.");
            Assert.IsFalse((bool)typeof(StdioBridgeHost).GetField("initScheduled", Static).GetValue(null), "Do not replace an existing pending startup.");
            Assert.IsFalse((bool)typeof(StdioBridgeHost).GetField("ensureUpdateHooked", Static).GetValue(null), "Do not replace an existing pending retry.");
        }

        private static void PumpUntil(Func<bool> done)
        {
            var watch = Stopwatch.StartNew();
            while (!done())
            {
                Pump();
                Assert.Less(watch.ElapsedMilliseconds, 5000, "Owned work did not settle.");
                Thread.Sleep(1);
            }
        }

        private static void PumpFor(int milliseconds)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < milliseconds)
            {
                Pump();
                Thread.Sleep(1);
            }
        }

        [TestCase("ready")]
        [TestCase("reload")]
        [TestCase("wrong-project")]
        public void StaleHeartbeatRecovery_ObservesReadyProjectWithoutCommandAdmission(string observation)
        {
            AssertIdle();
            string token = new string('e', 64);
            try
            {
                StdioBridgeHost.StartOwned(0, token);
                using var active = Connect(StdioBridgeHost.GetCurrentPort(), token);
                using var observer = new TcpClient();
                Assert.IsTrue(observer.ConnectAsync("127.0.0.1", StdioBridgeHost.GetCurrentPort()).Wait(5000));
                observer.ReceiveTimeout = 5000;
                var stream = observer.GetStream();
                ReadGreeting(stream, out string generation, out string challenge);
                string nonce = new string('f', 64);
                string project = observation == "wrong-project" ? new string('f', 16) : ProjectIdentityUtility.GetProjectHash();
                StdioBridgeHost.WriteHeartbeat(observation == "reload");
                Send(
                    stream,
                    new JObject
                    {
                        ["type"] = "observe_readiness",
                        ["version"] = 2,
                        ["client_nonce"] = nonce,
                        ["project_hash"] = project,
                        ["proof"] = StdioBridgeAuthentication.Proof(token, "observe", generation, challenge, nonce, project),
                    }.ToString(Formatting.None)
                );
                if (observation == "ready")
                    Assert.AreEqual(
                        StdioBridgeAuthentication.Proof(token, "ready", generation, challenge, nonce, project),
                        (string)ReadReply(stream)["ready_proof"]
                    );
                Assert.AreEqual(-1, stream.ReadByte(), "Observation must close without entering command admission.");
                Send(active.GetStream(), "ping");
                Assert.AreEqual("pong", (string)ReadReply(active.GetStream())["result"]?["message"]);
            }
            finally
            {
                StdioBridgeHost.Stop();
            }
        }

        private static void ReadGreeting(NetworkStream stream, out string generation, out string challenge)
        {
            var line = new StringBuilder();
            int value;
            while ((value = stream.ReadByte()) != '\n')
            {
                Assert.GreaterOrEqual(value, 0);
                line.Append((char)value);
            }
            string[] fields = line.ToString().Split(' ');
            generation = fields.Single(field => field.StartsWith("SERVER=", StringComparison.Ordinal)).Substring(7);
            challenge = fields.Single(field => field.StartsWith("CHALLENGE=", StringComparison.Ordinal)).Substring(10);
        }

        private static JObject ReadReply(NetworkStream stream)
        {
            ulong length = 0;
            for (int i = 0; i < 8; i++)
                length = (length << 8) | (uint)stream.ReadByte();
            Assert.Less(length, 1024);
            var bytes = new byte[(int)length];
            int read = 0;
            while (read < bytes.Length)
            {
                int count = stream.Read(bytes, read, bytes.Length - read);
                Assert.Greater(count, 0);
                read += count;
            }
            return JObject.Parse(Encoding.UTF8.GetString(bytes));
        }

        internal static TcpClient Connect(int port, string token)
        {
            var client = new TcpClient();
            try
            {
                Assert.IsTrue(client.ConnectAsync("127.0.0.1", port).Wait(5000));
                client.ReceiveTimeout = 5000;
                var stream = client.GetStream();
                ReadGreeting(stream, out string generation, out string challenge);
                string nonce = new string('a', 64);
                Send(
                    stream,
                    new JObject
                    {
                        ["type"] = "authenticate",
                        ["version"] = 2,
                        ["client_nonce"] = nonce,
                        ["proof"] = StdioBridgeAuthentication.Proof(token, "client", generation, challenge, nonce),
                    }.ToString(Formatting.None)
                );
                Assert.AreEqual("authenticated", (string)ReadReply(stream)["type"]);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        internal static void Send(NetworkStream stream, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            byte[] header = new byte[8];
            ulong length = (ulong)bytes.Length;
            for (int i = 7; i >= 0; i--)
            {
                header[i] = (byte)length;
                length >>= 8;
            }
            stream.Write(header, 0, header.Length);
            stream.Write(bytes, 0, bytes.Length);
        }
    }
}
