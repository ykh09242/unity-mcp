using System.Collections.Generic;
using System.Reflection;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class PackageJobManagerLifecycleTests
    {
        private Dictionary<string, PackageJob> _originalJobs;
        private string _originalSession;
        private System.Func<UnityEditor.PackageManager.PackageInfo[]> _originalRegistrationReader;
        private static readonly FieldInfo ReceiptField = typeof(PackageJobManager).GetField("MutationReceipts", BindingFlags.Static | BindingFlags.NonPublic);
        private object _originalReceipts;
        private static Dictionary<string, PackageJob> Jobs =>
            (Dictionary<string, PackageJob>)typeof(PackageJobManager).GetField("Jobs", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

        [SetUp]
        public void SetUp()
        {
            _originalJobs = new Dictionary<string, PackageJob>(Jobs);
            _originalSession = SessionState.GetString("MCPForUnity.PackageJobsV1", string.Empty);
            _originalReceipts = ReceiptField.GetValue(null);
            ReceiptField.SetValue(null, System.Activator.CreateInstance(ReceiptField.FieldType));
            Jobs.Clear();
            _originalRegistrationReader = PackageJobManager.RegisteredPackagesReader;
        }

        [TearDown]
        public void TearDown()
        {
            Jobs.Clear();
            foreach (var pair in _originalJobs)
                Jobs.Add(pair.Key, pair.Value);
            SessionState.SetString("MCPForUnity.PackageJobsV1", _originalSession);
            ReceiptField.SetValue(null, _originalReceipts);
            PackageJobManager.RegisteredPackagesReader = _originalRegistrationReader;
        }

        [TestCase("add_package")]
        [TestCase("remove_package")]
        [TestCase("embed_package")]
        public void MutationRequiresVerifiedIntentAndKeepsAnUnobservedInvocationOwned(string action)
        {
            const string key = "MCPForUnity.Packages.NativeMutationV1";
            Assert.IsFalse(
                ManagePackages.HasNativeMutation
                    || ManagePackages.MutationRecoveryRequired
                    || ManagePackages.HasNativeQuery
                    || ManagePackages.QueryRecoveryRequired
            );
            var lost = typeof(ManagePackages).GetField("LostMutationOwner", BindingFlags.Static | BindingFlags.NonPublic);
            var oldInvoker = ManagePackages.MutationInvoker;
            var writer = PackageJobManager.SessionWriter;
            var parameters = new JObject
            {
                ["action"] = action,
                ["package"] = "com.fixture.tool",
                ["force"] = true,
                ["mutation_id"] = "package-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            };
            int invocations = 0;
            bool fenced = false;
            try
            {
                ManagePackages.MutationInvoker = (_, _) =>
                {
                    invocations++;
                    fenced = ManagePackages.HasNativeMutation && SessionState.GetBool(key, false);
                    throw new System.InvalidOperationException("controlled missing native handle");
                };
                var malformed = (JObject)parameters.DeepClone();
                malformed["package"] = new JObject();
                Assert.AreEqual("'package' must be a string.", (string)JObject.FromObject(ManagePackages.HandleCommand(malformed))["error"]);
                Assert.Zero(invocations);
                PackageJobManager.SessionWriter = _ => { };
                JObject rejected = JObject.FromObject(ManagePackages.HandleCommand(parameters));
                Assert.AreEqual("persistence_failed", (string)rejected["data"]["reason"]);
                Assert.Zero(invocations);
                Assert.IsEmpty(Jobs);
                Assert.IsFalse(ManagePackages.HasNativeMutation || ManagePackages.MutationRecoveryRequired);

                PackageJobManager.SessionWriter = writer;
                JObject response = JObject.FromObject(ManagePackages.HandleCommand(parameters));
                Assert.IsTrue(fenced);
                Assert.AreEqual("unknown", (string)response["data"]["status"]);
                Assert.AreEqual((string)parameters["mutation_id"], (string)response["data"]["job_id"]);
                Assert.AreEqual("native_request_unobserved", (string)response["data"]["recovery"]["reason"]);
                var status = JObject.FromObject(ManagePackages.HandleCommand(new JObject { ["action"] = "status", ["job_id"] = response["data"]["job_id"] }));
                Assert.AreEqual("unknown", (string)status["data"]["status"]);
                Assert.IsTrue(ManagePackages.MutationRecoveryRequired);
                parameters["package"] = "COM.fixture.tool";
                var replay = JObject.FromObject(ManagePackages.HandleCommand(parameters));
                Assert.AreEqual((string)parameters["mutation_id"], (string)replay["data"]["job_id"]);
                if (action == "remove_package")
                {
                    parameters["force"] = false;
                    var conflict = JObject.FromObject(ManagePackages.HandleCommand(parameters));
                    Assert.AreEqual("job_id_conflict", (string)conflict["data"]["reason"]);
                }
                parameters["package"] = "com.fixture.other";
                var mismatch = JObject.FromObject(ManagePackages.HandleCommand(parameters));
                Assert.AreEqual("job_id_conflict", (string)mismatch["data"]["reason"]);
                parameters["mutation_id"] = "package-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
                JObject blocked = JObject.FromObject(ManagePackages.HandleCommand(parameters));
                Assert.AreEqual("recovery_required", (string)blocked["data"]["reason"]);
                Assert.AreEqual(1, invocations);
            }
            finally
            {
                lost.SetValue(null, false);
                SessionState.EraseBool(key);
                ManagePackages.MutationInvoker = oldInvoker;
                PackageJobManager.SessionWriter = writer;
            }
        }

        [Test]
        public void CompletedHistory_IsBoundedAndRetainsNewestJobs()
        {
            for (int i = 0; i < 25; i++)
                Jobs.Add(
                    "done-" + i,
                    new PackageJob
                    {
                        JobId = "done-" + i,
                        Status = PackageJobStatus.Succeeded,
                        LastUpdateUnixMs = i + 1,
                    }
                );
            PackageJobManager.PersistToSessionState();
            Assert.AreEqual(10, Jobs.Count);
            Assert.IsFalse(Jobs.ContainsKey("done-14"));
            Assert.IsTrue(Jobs.ContainsKey("done-15"));
            Assert.IsTrue(Jobs.ContainsKey("done-24"));
        }

        [Test]
        public void HistoryPruning_NeverDropsInFlightRequestsEvenAboveHistoryLimit()
        {
            for (int i = 0; i < 12; i++)
                Jobs.Add(
                    "active-" + i,
                    new PackageJob
                    {
                        JobId = "active-" + i,
                        Status = PackageJobStatus.Running,
                        LastUpdateUnixMs = i + 1,
                    }
                );
            for (int i = 0; i < 20; i++)
                Jobs.Add(
                    "done-" + i,
                    new PackageJob
                    {
                        JobId = "done-" + i,
                        Status = PackageJobStatus.Failed,
                        LastUpdateUnixMs = i + 100,
                    }
                );
            PackageJobManager.PersistToSessionState();
            Assert.AreEqual(22, Jobs.Count);
            Assert.IsFalse(Jobs.ContainsKey("done-9"));
            Assert.IsTrue(Jobs.ContainsKey("done-10"));
            Assert.IsTrue(Jobs.ContainsKey("done-19"));
            var persisted = JObject.Parse(SessionState.GetString("MCPForUnity.PackageJobsV1", string.Empty));
            Assert.AreEqual(22, ((JArray)persisted["jobs"]).Count);
            for (int i = 0; i < 12; i++)
                Assert.IsNotNull(PackageJobManager.GetJob("active-" + i));

            // Terminal history has its own limit; completing a request retains its result.
            PackageJobManager.CompleteJob("active-0", true);
            Assert.AreEqual(21, Jobs.Count);
            Assert.IsNotNull(PackageJobManager.GetJob("active-0"));
            Assert.IsFalse(Jobs.ContainsKey("done-10"));
            Assert.IsNotNull(PackageJobManager.GetJob("active-11"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CompletingOneOfManyRunningJobsRetainsItsResult(bool success)
        {
            var ids = new List<string>();
            for (int i = 0; i < 12; i++)
                ids.Add(PackageJobManager.StartJob("add", "com.fixture.p" + i));
            Assert.AreEqual(12, Jobs.Count);
            PackageJobManager.CompleteJob(ids[0], success, error: success ? null : "owned-error", version: "1.2.3", name: "com.fixture.p0");
            Assert.AreEqual(12, Jobs.Count);
            var result = PackageJobManager.GetJob(ids[0]);
            Assert.IsNotNull(result);
            Assert.AreEqual(success ? PackageJobStatus.Succeeded : PackageJobStatus.Failed, result.Status);
            Assert.AreEqual("1.2.3", result.ResultVersion);
            foreach (string id in ids.GetRange(1, 11))
                Assert.AreEqual(PackageJobStatus.Running, PackageJobManager.GetJob(id).Status);
            var persisted = JObject.Parse(SessionState.GetString("MCPForUnity.PackageJobsV1", string.Empty));
            Assert.AreEqual(12, ((JArray)persisted["jobs"]).Count);
        }

        [Test]
        public void RetainedTerminalHistoryRestoresItsResult()
        {
            string id = PackageJobManager.StartJob("add", "com.fixture.restore");
            PackageJobManager.CompleteJob(id, false, error: "owned-error");
            Jobs.Clear();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            var restored = PackageJobManager.GetJob(id);
            Assert.IsNotNull(restored);
            Assert.AreEqual(PackageJobStatus.Failed, restored.Status);
            Assert.AreEqual("owned-error", restored.Error);
        }

        [TestCase("add")]
        [TestCase("embed")]
        [TestCase("remove")]
        public void LostRequestRemainsUnknownBeyondFormerTimeoutDespiteDesiredState(string operation)
        {
            const long now = 10_000_000;
            var job = new PackageJob
            {
                JobId = "recovery-fixture",
                Status = PackageJobStatus.Running,
                Operation = operation,
                Package = "com.fixture.tool@1.0.0",
                StartedUnixMs = now - 7_200_000,
            };
            var info = PackageInfoFixture();
            var observed = operation == "remove" ? new[] { info } : System.Array.Empty<UnityEditor.PackageManager.PackageInfo>();
            RecoverWithSnapshot(job, now, observed);
            Assert.AreEqual(PackageJobStatus.Unknown, job.Status);
            Assert.IsNull(job.FinishedUnixMs, "Losing observation is not native completion.");
            Assert.IsNull(job.Error, "An observer cannot invent a native error.");
            var unknown = JObject.FromObject(PackageJobManager.ToSerializable(job));
            Assert.AreEqual("request_lost_after_reload", (string)unknown["recovery"]?["reason"]);
            Assert.AreEqual(false, (bool?)unknown["recovery"]?["retry_safe"]);
            RecoverWithSnapshot(job, now + 1, operation == "remove" ? System.Array.Empty<UnityEditor.PackageManager.PackageInfo>() : new[] { info });
            Assert.AreEqual(PackageJobStatus.Unknown, job.Status);
            Assert.IsNull(job.FinishedUnixMs);
            Assert.IsNull(job.ResultVersion, "Observed registration must not masquerade as the Request result.");
            var recovered = JObject.FromObject(PackageJobManager.ToSerializable(job));
            Assert.AreEqual("request_lost_after_reload", (string)recovered["recovery"]?["reason"]);
            Assert.AreEqual(true, (bool?)recovered["package_observation"]?["desired_state_observed"]);
            Assert.AreEqual("none", (string)recovered["package_observation"]?["completion_effect"]);
        }

        [Test]
        public void GenuineNativeFailureCannotBeReconciledIntoSuccess()
        {
            var job = new PackageJob
            {
                JobId = "native-failure",
                Status = PackageJobStatus.Failed,
                Operation = "add",
                Package = "com.fixture.tool@1.0.0",
                Error = "owned-error",
            };
            RecoverWithSnapshot(job, 10_000_000, new[] { PackageInfoFixture() });
            Assert.AreEqual(PackageJobStatus.Failed, job.Status);
            Assert.AreEqual("owned-error", job.Error);
        }

        [TestCase("add")]
        [TestCase("embed")]
        [TestCase("remove")]
        public void UnknownMutationStatusStaysUnknownThroughPublicStatusAndSessionRestore(string operation)
        {
            PackageJobManager.RegisteredPackagesReader = () =>
                operation == "remove" ? System.Array.Empty<UnityEditor.PackageManager.PackageInfo>() : new[] { PackageInfoFixture() };
            string id = PackageJobManager.StartJob(operation, "com.fixture.tool@1.0.0");
            PackageJobManager.PersistToSessionState();
            Jobs.Clear();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            Assert.AreEqual(PackageJobStatus.Unknown, PackageJobManager.GetJob(id).Status);
            var status = JObject.FromObject(MCPForUnity.Editor.Tools.ManagePackages.HandleCommand(new JObject { ["action"] = "status", ["job_id"] = id }));
            Assert.AreEqual("unknown", (string)status["data"]?["status"]);
            Assert.AreEqual(true, (bool?)status["data"]?["package_observation"]?["desired_state_observed"]);
            PackageJobManager.PersistToSessionState();
            Jobs.Clear();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            Assert.AreEqual(PackageJobStatus.Unknown, PackageJobManager.GetJob(id).Status);
        }

        [TestCase("add")]
        [TestCase("embed")]
        [TestCase("remove")]
        public void AlreadyDesiredStateDoesNotConfirmLostRequest(string operation)
        {
            var job = new PackageJob
            {
                JobId = "preexisting",
                Operation = operation,
                Package = "com.fixture.tool@1.0.0",
                Status = PackageJobStatus.Running,
                StartedUnixMs = 123,
            };
            RecoverWithSnapshot(
                job,
                456,
                operation == "remove" ? System.Array.Empty<UnityEditor.PackageManager.PackageInfo>() : new[] { PackageInfoFixture() }
            );
            Assert.AreEqual(PackageJobStatus.Unknown, job.Status);
            Assert.AreEqual(123, job.StartedUnixMs);
            Assert.IsNull(job.FinishedUnixMs);
            Assert.IsTrue((bool)job.PackageObservation["desired_state_observed"]);
        }

        [Test]
        public void ConfirmedNativeSuccessRemainsSuccessfulAcrossRestore()
        {
            string id = PackageJobManager.StartJob("add", "com.fixture.tool@1.0.0");
            PackageJobManager.CompleteJob(id, true, version: "1.0.0", name: "com.fixture.tool");
            Jobs.Clear();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            Assert.AreEqual(PackageJobStatus.Succeeded, PackageJobManager.GetJob(id).Status);
            Assert.AreEqual("1.0.0", PackageJobManager.GetJob(id).ResultVersion);
        }

        [TestCase("GITLAB.tool.runtime@1.0.0", "gitlab.tool.runtime", "1.0.0", UnityEditor.PackageManager.PackageSource.Registry)]
        [TestCase("http.tools.git", "http.tools.git", "1.0.0", UnityEditor.PackageManager.PackageSource.Registry)]
        [TestCase(
            "git+https://fixture.test/repo.git#main",
            "com.fixture.tool",
            "https://fixture.test/repo.git#main",
            UnityEditor.PackageManager.PackageSource.Git
        )]
        [TestCase("build@fixture.test:repo#main", "com.fixture.tool", "build@fixture.test:repo#main", UnityEditor.PackageManager.PackageSource.Git)]
        public void AdmittedIdentifiersRecoverAddAndRemovalAgainstTheSameRegistration(
            string request,
            string name,
            string installedId,
            UnityEditor.PackageManager.PackageSource source
        )
        {
            var admission = ManagePackages.ValidatePackageIdentifier(request);
            Assert.IsTrue(admission.isValid, admission.warning);
            var info = PackageInfoFixture(name, installedId, source);
            foreach (var operation in new[] { "add", "remove" })
            {
                var job = new PackageJob
                {
                    Operation = operation,
                    Package = admission.normalized,
                    Status = PackageJobStatus.Running,
                };
                RecoverWithSnapshot(job, 123, new[] { info });
                Assert.AreEqual(operation == "add", (bool)job.PackageObservation["desired_state_observed"]);
                RecoverWithSnapshot(job, 456, System.Array.Empty<UnityEditor.PackageManager.PackageInfo>());
                Assert.AreEqual(operation == "remove", (bool)job.PackageObservation["desired_state_observed"]);
                Assert.AreEqual(PackageJobStatus.Unknown, job.Status);
            }
        }

        private static UnityEditor.PackageManager.PackageInfo PackageInfoFixture(
            string name = "com.fixture.tool",
            string installedId = "1.0.0",
            UnityEditor.PackageManager.PackageSource source = UnityEditor.PackageManager.PackageSource.Embedded
        )
        {
            var type = typeof(UnityEditor.PackageManager.PackageInfo);
            var value = (UnityEditor.PackageManager.PackageInfo)
                type.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, System.Type.EmptyTypes, null).Invoke(null);
            foreach (
                var pair in new Dictionary<string, object>
                {
                    ["m_Name"] = name,
                    ["m_Version"] = "1.0.0",
                    ["m_Source"] = source,
                    ["m_PackageId"] = name + "@" + installedId,
                }
            )
                type.GetField(pair.Key, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(value, pair.Value);
            return value;
        }

        private static void RecoverWithSnapshot(PackageJob job, long now, UnityEditor.PackageManager.PackageInfo[] snapshot)
        {
            typeof(PackageJobManager)
                .GetMethod("TryRecoverJobWithSnapshot", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { job, now, snapshot });
        }

        [Test]
        public void UnknownTerminalStatusIsExplicitAndNotReinterpretedAsRunning()
        {
            var parse = typeof(PackageJobManager).GetMethod("ParseStatus", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.AreEqual("Unknown", parse.Invoke(null, new object[] { "unknown" }).ToString());
        }
    }
}
