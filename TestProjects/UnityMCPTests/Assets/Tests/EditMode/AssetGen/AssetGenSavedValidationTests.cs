using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Editor.Services.AssetGen.Import;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnityTests.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.TestTools;

namespace MCPForUnity.Tests.EditMode.AssetGen
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class AssetGenSavedValidationTests
    {
        private const int LargeBytes = 4 * 1024 * 1024;
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Type RunnerType = typeof(AssetGenJobManager).GetNestedType("Runner", BindingFlags.NonPublic);
        private readonly ManualResetEventSlim entered = new();
        private readonly ManualResetEventSlim release = new();
        private string folder;
        private string folderGuid;
        private object runner;
        private Task validationTask;
        private double now;
        private int imports;
        private int workerThread;
        private bool holdIgnoresCancellation;
        private NativeCommandArbitrator importAdmission;

        [SetUp]
        public void SetUp()
        {
            AssetGenJobManager.ResetForTests();
            AssetGenJobManager.ImportAdmissionForTests = importAdmission = new NativeCommandArbitrator((_, __) => null);
            AssetGenJobManager.TransportOverrideForTests = new FakeHttpTransport
            {
                Handler = _ => throw new AssertionException("Saved validation must not contact a provider."),
            };
            now = 100;
            AssetGenJobManager.ClockForTests = () => Volatile.Read(ref now);
            AssetGenJobManager.TimeoutSeconds = 600;
            folder = "Assets/__McpSavedValidation_" + Guid.NewGuid().ToString("N");
            folderGuid = AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            Assert.IsNotEmpty(folderGuid);
            entered.Reset();
            release.Reset();
            runner = null;
            validationTask = null;
            imports = 0;
            workerThread = 0;
            holdIgnoresCancellation = false;
            AssetGenJobManager.ImportOverrideForTests = Import;
        }

        [TearDown]
        public void TearDown()
        {
            release.Set();
            AssetGenJobManager.ResetForTests();
            typeof(ImportFingerprintCache).GetField("FingerprintReadForTests", Static)?.SetValue(null, null);
            if (validationTask != null)
                Assert.IsTrue(SpinWait.SpinUntil(() => validationTask.IsCompleted, 5000), "Owned validation did not stop.");
            Assert.AreEqual(folderGuid, AssetDatabase.AssetPathToGUID(folder), "Cleanup must retain foreign folders.");
            AssetDatabase.DeleteAsset(folder);
        }

        private static void Set(object owner, string field, object value) => RunnerType.GetField(field, Instance).SetValue(owner, value);

        private static object Get(object owner, string field) => RunnerType.GetField(field, Instance)?.GetValue(owner);

        private static object FindRunner(string id) => ((IDictionary)typeof(AssetGenJobManager).GetField("Runners", Static).GetValue(null))[id];

        private static void Phase(object owner, string value)
        {
            FieldInfo field = RunnerType.GetField("Phase", Instance);
            field.SetValue(owner, Enum.Parse(field.FieldType, value));
        }

        private void InstallBarrier()
        {
            // Reflection lets the baseline control compile and fail at the actual synchronous
            // manager handoff rather than failing compilation because the new seam is absent.
            typeof(AssetGenJobManager).GetField("ValidationChunkForTests", Static)?.SetValue(null, (Action<long, CancellationToken>)PauseChunk);
        }

        private void ClearBarrier() => typeof(AssetGenJobManager).GetField("ValidationChunkForTests", Static)?.SetValue(null, null);

        private void PauseChunk(long read, CancellationToken token)
        {
            if (entered.IsSet)
                return;
            workerThread = Thread.CurrentThread.ManagedThreadId;
            entered.Set();
            if (holdIgnoresCancellation)
            {
                if (!release.Wait(5000))
                    throw new TimeoutException("Fixture did not release validation.");
            }
            else if (!release.Wait(5000, token))
                throw new TimeoutException("Fixture did not release validation.");
        }

        private AssetGenJob Import(AssetGenJob job, string path)
        {
            imports++;
            Assert.AreEqual(false, Get(runner, "AutoRefreshSuppressed") ?? false, "Refresh ownership must be released at importer admission.");
            job.AssetPath = path;
            return job;
        }

        private static byte[] Wave(int size)
        {
            var bytes = new byte[size];
            using var stream = new MemoryStream(bytes);
            using var writer = new BinaryWriter(stream);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(size - 8);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            writer.Write(size - 44);
            return bytes;
        }

        private static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private AssetGenJob StartDownload(int bytes = LargeBytes, byte[] model = null)
        {
            var job = new AssetGenJob
            {
                JobId = Guid.NewGuid().ToString("N"),
                Kind = model == null ? "audio" : "model",
                Format = model == null ? null : "gltf",
                Provider = "fal",
                State = AssetGenJobState.Running,
            };
            runner = Activator.CreateInstance(RunnerType, true);
            Set(runner, "Job", job);
            Set(runner, "Ext", model == null ? "wav" : "gltf");
            Set(runner, "Subfolder", model == null ? "Audio" : "Models");
            Set(runner, "Name", job.JobId);
            Set(runner, "OutputFolder", folder);
            Func<AssetGenJob, string, AssetGenJob> importer = Import;
            if (model != null)
                importer = ModelImportPipeline.ImportInto;
            Set(runner, "ImportFn", importer);
            Phase(runner, "AwaitDownload");
            typeof(AssetGenJobManager).GetMethod("Register", Static).Invoke(null, new[] { job, runner });
            Set(
                runner,
                "DownloadTask",
                Task.FromResult(
                    new HttpResult
                    {
                        Status = 200,
                        IsSuccess = true,
                        Body = model ?? Wave(bytes),
                    }
                )
            );
            return job;
        }

        private AssetGenJobCheckpoint SavedCheckpoint(bool registered = false)
        {
            byte[] bytes = Wave(LargeBytes);
            var cp = new AssetGenJobCheckpoint
            {
                JobId = Guid.NewGuid().ToString("N"),
                Kind = "audio",
                Provider = "fal",
                Phase = "saved",
                StartedAt = 100,
                Deadline = 700,
                OutputFolder = folder,
                Name = "owned",
                Extension = "wav",
                Subfolder = "Audio",
                SavedPath = folder + "/owned.wav",
                SavedLength = bytes.Length,
                SavedHash = Hash(bytes),
            };
            File.WriteAllBytes(AssetGenPaths.ToAbsolute(cp.SavedPath), bytes);
            if (registered)
                AssetDatabase.ImportAsset(cp.SavedPath, ImportAssetOptions.ForceSynchronousImport);
            string meta = AssetGenPaths.ToAbsolute(cp.SavedPath + ".meta");
            cp.MetadataPresent = File.Exists(meta);
            cp.MetadataLength = cp.MetadataPresent ? new FileInfo(meta).Length : 0;
            cp.MetadataHash = cp.MetadataPresent ? Hash(File.ReadAllBytes(meta)) : null;
            cp.RegisteredGuid = AssetDatabase.AssetPathToGUID(cp.SavedPath);
            if (string.IsNullOrEmpty(cp.RegisteredGuid))
                cp.RegisteredGuid = null;
            return cp;
        }

        private AssetGenJob Restore(AssetGenJobCheckpoint cp)
        {
            var saved = new AssetGenJob
            {
                JobId = cp.JobId,
                Kind = cp.Kind,
                Provider = cp.Provider,
                State = AssetGenJobState.Importing,
                Format = cp.Extension,
            };
            SessionState.SetString("MCPForUnity.AssetGen.Job." + cp.JobId, AssetGenJobCheckpoint.Project(saved, cp).ToString(Formatting.None));
            SessionState.SetString("MCPForUnity.AssetGen.JobIndex", cp.JobId);
            AssetGenJobManager.RestoreJobs();
            runner = FindRunner(cp.JobId);
            return AssetGenJobManager.GetJob(cp.JobId);
        }

        private static bool Terminal(AssetGenJob job) =>
            job.State == AssetGenJobState.Done || job.State == AssetGenJobState.Failed || job.State == AssetGenJobState.Canceled;

        private IEnumerator Until(Func<bool> condition, string failure)
        {
            double end = EditorApplication.timeSinceStartup + 10;
            while (!condition())
            {
                Assert.Less(EditorApplication.timeSinceStartup, end, failure);
                yield return null;
            }
        }

        private void StartRecoveredValidation(AssetGenJob job)
        {
            AssetGenJobManager.TryAdvanceForTests(job.JobId); // Reconnect, without hashing.
            AssetGenJobManager.TryAdvanceForTests(job.JobId); // Dispatch owned validation.
            validationTask = Get(runner, "ValidationTask") as Task;
            Assert.IsNotNull(validationTask, "The actual saved-file manager handoff must yield before hashing a large artifact.");
            Assert.AreEqual(0, imports);
        }

        [Test]
        public void ForeignReaderDefersPublicationUntilReleaseAndImportsOnce()
        {
            AssetGenJob job = StartDownload(64);
            Assert.IsTrue(importAdmission.TryAcquire(ToolOperationMode.SharedRead, "read_console", null, null, out var sibling, out _));
            using (sibling)
            {
                AssetGenJobManager.TryAdvanceForTests(job.JobId);
                AssetGenJobManager.TryAdvanceForTests(job.JobId);
                Assert.IsNull(job.AssetPath);
                Assert.IsEmpty(Directory.GetFiles(AssetGenPaths.ToAbsolute(folder)));
                Assert.AreEqual(0, imports);
            }
            Assert.IsTrue(AssetGenJobManager.TryAdvanceForTests(job.JobId));
            Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
            Assert.AreEqual(1, imports);
            Assert.IsTrue(importAdmission.TryAcquire(ToolOperationMode.Exclusive, null, null, null, out var next, out _));
            next.Dispose();
        }

        [Test]
        public async Task DispatcherAllowsMatchingStatusAndCancelWhilePublicationBlocksForeignCommands()
        {
            using var availability = new ScopedRegistryAvailabilityTestState(new[] { "generate_audio", "generate_model", "import_model", "read_console" });
            AssetGenJobManager.ImportAdmissionForTests = NativeCommandArbitrator.Shared;

            async Task<JObject> Dispatch(string type, string action, string id)
            {
                var request = new JObject
                {
                    ["type"] = type,
                    ["params"] = new JObject { ["action"] = action, ["job_id"] = id },
                };
                return JObject.Parse(await TransportCommandDispatcher.ExecuteCommandJsonAsync(request.ToString(), CancellationToken.None));
            }

            var done = StartDownload(64);
            Assert.IsTrue(AssetGenJobManager.TryAdvanceForTests(done.JobId));
            Assert.AreEqual(AssetGenJobState.Done, done.State, done.Error);
            InstallBarrier();
            var active = StartDownload();
            Assert.IsTrue(
                SpinWait.SpinUntil(
                    () =>
                    {
                        AssetGenJobManager.TryAdvanceForTests(active.JobId);
                        return entered.IsSet || Terminal(active);
                    },
                    5000
                ),
                "Owned validation did not start."
            );
            validationTask = (Task)Get(runner, "ValidationTask");
            Assert.IsTrue(entered.IsSet);
            Assert.AreEqual(true, Get(runner, "AutoRefreshSuppressed"));
            var busy = await Dispatch("read_console", "get", active.JobId);
            Assert.AreEqual("operation_busy", (string)busy["code"], busy.ToString());
            var pending = await Dispatch("generate_audio", "status", active.JobId);
            Assert.AreEqual(active.JobId, (string)pending.SelectToken("result.data.job_id"), pending.ToString());
            var terminal = await Dispatch("generate_audio", "status", done.JobId);
            Assert.AreEqual("done", (string)terminal.SelectToken("result.data.state"), terminal.ToString());
            Assert.AreEqual("operation_busy", (string)terminal.SelectToken("result.data.verification.admission_reason"), terminal.ToString());
            foreach (string foreign in new[] { "generate_model", "import_model" })
            {
                var wrongKind = await Dispatch(foreign, "cancel", active.JobId);
                Assert.That(wrongKind.ToString(), Does.Contain("No cancelable job"), wrongKind.ToString());
                Assert.AreNotEqual(AssetGenJobState.Canceled, active.State);
            }
            var cancel = await Dispatch("generate_audio", "cancel", active.JobId);
            Assert.AreEqual(true, (bool?)cancel.SelectToken("result.success"), cancel.ToString());
            Assert.AreEqual(AssetGenJobState.Canceled, active.State);
            Assert.AreEqual(false, Get(runner, "AutoRefreshSuppressed"));
            Assert.AreEqual(1, imports, "Only the completed control job should have imported.");
            var after = await Dispatch("generate_audio", "status", done.JobId);
            Assert.IsNull(after.SelectToken("result.data.verification.admission_reason"), after.ToString());
            Assert.AreEqual("done", (string)after.SelectToken("result.data.state"), after.ToString());
        }

        [UnityTest]
        public IEnumerator LargeManagerHandoff_HeartbeatsContinueAndCancelStopsValidation()
        {
            InstallBarrier();
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            int heartbeats = 0;
            void Beat() => heartbeats++;
            EditorApplication.update += Beat;
            try
            {
                AssetGenJob job = StartDownload();
                yield return Until(() => entered.IsSet || Terminal(job), "Manager did not reach validation.");
                Assert.IsTrue(entered.IsSet, "Large publication imported without the asynchronous validation handoff.");
                Assert.AreNotEqual(mainThread, workerThread);
                validationTask = Get(runner, "ValidationTask") as Task;
                Assert.IsNotNull(validationTask);
                Assert.IsFalse(validationTask.IsCompleted);
                Assert.AreEqual(true, Get(runner, "AutoRefreshSuppressed"));
                Assert.IsFalse(importAdmission.TryAcquire(ToolOperationMode.SharedRead, "read_console", null, null, out _, out var blocked));
                Assert.AreEqual("operation_busy", blocked.Reason);
                int before = heartbeats;
                yield return Until(() => heartbeats >= before + 2, "Editor updates stalled during validation.");
                Assert.AreEqual(0, imports);
                Assert.IsTrue(AssetGenJobManager.Cancel(job.JobId));
                Assert.AreEqual(false, Get(runner, "AutoRefreshSuppressed"));
                Assert.IsTrue(importAdmission.TryAcquire(ToolOperationMode.Exclusive, null, null, null, out var next, out _));
                next.Dispose();
                yield return Until(() => validationTask.IsCompleted, "Canceled validation retained a file handle.");
                Assert.AreEqual(AssetGenJobState.Canceled, job.State);
                Assert.AreEqual(0, imports);
                using var writable = new FileStream(AssetGenPaths.ToAbsolute(job.AssetPath), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Console.WriteLine(
                    $"SAVED_VALIDATION heartbeat_delta={heartbeats - before} worker_thread={workerThread} main_thread={mainThread} imports={imports}"
                );
            }
            finally
            {
                EditorApplication.update -= Beat;
            }
        }

        [Test]
        public void WorkerDeadline_StopsBetweenChunksWithoutAnEditorTick()
        {
            InstallBarrier();
            AssetGenJob job = Restore(SavedCheckpoint());
            StartRecoveredValidation(job);
            Assert.IsTrue(entered.Wait(5000), "Worker did not reach its first chunk.");
            Volatile.Write(ref now, 701);
            release.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => validationTask.IsCompleted, 5000));
            Assert.IsTrue(validationTask.IsFaulted, "The worker itself must enforce the original deadline.");
            Assert.AreEqual(
                "job_timeout",
                validationTask.Exception.GetBaseException().GetType().GetField("Code", Instance).GetValue(validationTask.Exception.GetBaseException())
            );
            AssetGenJobManager.TryAdvanceForTests(job.JobId);
            Assert.AreEqual("job_timeout", job.RecoveryCode);
            Assert.AreEqual(AssetGenJobState.Failed, job.State);
            Assert.AreEqual(0, imports);
        }

        [Test]
        public void MainThreadDeadline_ReleasesRefreshAndDefersTokenDisposalUntilWorkerStops()
        {
            InstallBarrier();
            holdIgnoresCancellation = true;
            AssetGenJob job = StartDownload();
            Assert.IsTrue(
                SpinWait.SpinUntil(
                    () =>
                    {
                        AssetGenJobManager.TryAdvanceForTests(job.JobId);
                        return entered.IsSet || Terminal(job);
                    },
                    5000
                )
            );
            Assert.IsTrue(entered.IsSet, "Manager never dispatched saved validation.");
            validationTask = Get(runner, "ValidationTask") as Task;
            var source = (CancellationTokenSource)Get(runner, "Cts");
            Volatile.Write(ref now, 701);
            AssetGenJobManager.TryAdvanceForTests(job.JobId);
            Assert.AreEqual(AssetGenJobState.Failed, job.State);
            Assert.AreEqual("job_timeout", job.RecoveryCode);
            Assert.AreEqual(false, Get(runner, "AutoRefreshSuppressed"));
            Assert.IsFalse(validationTask.IsCompleted, "Fixture must still own the held worker.");
            Assert.IsTrue(source.Token.IsCancellationRequested, "Cancellation source was disposed before its worker released the token.");
            release.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => validationTask.IsCompleted, 5000));
            Assert.AreEqual(0, imports);
        }

        [Test]
        public void Reload_RejectsLateWorkerAndReleasesRefreshOwnership()
        {
            InstallBarrier();
            holdIgnoresCancellation = true;
            AssetGenJob job = StartDownload();
            Assert.IsTrue(
                SpinWait.SpinUntil(
                    () =>
                    {
                        AssetGenJobManager.TryAdvanceForTests(job.JobId);
                        return entered.IsSet || Terminal(job);
                    },
                    5000
                )
            );
            Assert.IsTrue(entered.IsSet, "Manager never dispatched saved validation.");
            validationTask = Get(runner, "ValidationTask") as Task;
            object previous = runner;
            AssetGenJobManager.ResetTransientForTests();
            Assert.AreEqual(false, Get(previous, "AutoRefreshSuppressed"));
            ClearBarrier();
            AssetGenJobManager.RestoreJobs();
            runner = FindRunner(job.JobId);
            Assert.AreNotSame(previous, runner);
            release.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => validationTask.IsCompleted, 5000));
            Assert.AreEqual(0, imports, "A stale worker must never publish into its replacement runner.");
            Assert.IsTrue(SpinWait.SpinUntil(() => AssetGenJobManager.TryAdvanceForTests(job.JobId), 5000));
            Assert.AreEqual(AssetGenJobState.Done, AssetGenJobManager.GetJob(job.JobId).State);
            Assert.AreEqual(1, imports);
        }

        [Test]
        public void CompletedValidation_ReloadDisposesUnconsumedHandlesAndCannotImport()
        {
            AssetGenJob job = Restore(SavedCheckpoint());
            StartRecoveredValidation(job);
            Assert.IsTrue(SpinWait.SpinUntil(() => validationTask.IsCompleted, 5000));
            Assert.AreEqual(TaskStatus.RanToCompletion, validationTask.Status);
            object result = validationTask.GetType().GetProperty("Result").GetValue(validationTask);
            Assert.IsNotNull(result.GetType().GetField("content", Instance).GetValue(result));
            AssetGenJobManager.ResetTransientForTests();
            Assert.IsNull(result.GetType().GetField("content", Instance).GetValue(result));
            Assert.AreEqual(0, imports);
            using var writable = new FileStream(AssetGenPaths.ToAbsolute(job.AssetPath), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        [Test]
        public void Recovery_RejectsChangedContentWithUnchangedLength()
        {
            AssetGenJobCheckpoint cp = SavedCheckpoint();
            string path = AssetGenPaths.ToAbsolute(cp.SavedPath);
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                file.Position = file.Length - 1;
                file.WriteByte(73);
            }
            AssetGenJob job = Restore(cp);
            StartRecoveredValidation(job);
            Assert.IsTrue(SpinWait.SpinUntil(() => AssetGenJobManager.TryAdvanceForTests(job.JobId), 5000));
            Assert.AreEqual(AssetGenJobState.Failed, job.State);
            Assert.AreEqual("saved_asset_identity_changed", job.RecoveryCode);
            Assert.AreEqual(0, imports);
            Assert.AreEqual(cp.SavedLength, new FileInfo(path).Length);
            Assert.AreEqual(73, File.ReadAllBytes(path)[LargeBytes - 1], "Rejected content must be retained.");
        }

        [Test]
        public void NewMetadataAfterValidation_RefusesImporterAdmission()
        {
            AssetGenJob job = Restore(SavedCheckpoint());
            StartRecoveredValidation(job);
            Assert.IsTrue(SpinWait.SpinUntil(() => validationTask.IsCompleted, 5000));
            Assert.AreEqual(TaskStatus.RanToCompletion, validationTask.Status);
            File.WriteAllText(AssetGenPaths.ToAbsolute(job.AssetPath + ".meta"), "fileFormatVersion: 2\nguid: " + Guid.NewGuid().ToString("N") + "\n");
            AssetGenJobManager.TryAdvanceForTests(job.JobId);
            Assert.AreEqual("saved_asset_identity_changed", job.RecoveryCode);
            Assert.AreEqual(AssetGenJobState.Failed, job.State);
            Assert.AreEqual(0, imports);
        }

        [Test]
        public void RegisteredRecovery_PinsContentAndMetadataUntilImporterAdmission()
        {
            AssetGenJob job = Restore(SavedCheckpoint(registered: true));
            StartRecoveredValidation(job);
            Assert.IsTrue(SpinWait.SpinUntil(() => validationTask.IsCompleted, 5000));
            Assert.AreEqual(TaskStatus.RanToCompletion, validationTask.Status);
            string path = AssetGenPaths.ToAbsolute(job.AssetPath);
            Assert.Throws<IOException>(() =>
            {
                using var write = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            });
            Assert.Throws<IOException>(() =>
            {
                using var write = new FileStream(path + ".meta", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            });
            AssetGenJobManager.TryAdvanceForTests(job.JobId);
            Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
            Assert.AreEqual(1, imports);
            using var writableMeta = new FileStream(path + ".meta", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ArtifactDigestMatchesStandardSha256AtPartialBlockBoundaries(bool portable)
        {
            var data = new byte[262157];
            new Random(184).NextBytes(data);
            foreach (int size in new[] { 0, 1, 63, 64, 65, 81920, data.Length })
            {
                using var sha = SHA256.Create();
                using var hash = new ArtifactDigest(portable);
                byte[] chunk = new byte[81920];
                for (int offset = 0; offset < size; offset += chunk.Length)
                {
                    int count = Math.Min(chunk.Length, size - offset);
                    Buffer.BlockCopy(data, offset, chunk, 0, count);
                    hash.Append(chunk, count);
                }
                CollectionAssert.AreEqual(sha.ComputeHash(data, 0, size), hash.Finish());
                Assert.Throws<ObjectDisposedException>(() => hash.Append(data, 1));
                Assert.Throws<ObjectDisposedException>(() => hash.Finish());
            }
            using var interrupted = new ArtifactDigest(portable);
            Assert.Throws<ArgumentOutOfRangeException>(() => interrupted.Append(data, data.Length + 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => interrupted.Append(data, -1));
            interrupted.Append(data, 17);
            interrupted.Dispose();
            Assert.Throws<ObjectDisposedException>(() => interrupted.Finish());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CancelAsZipValidationFinishesTracksRollbackUntilReload(bool reloadBeforeResult)
        {
            var zip = MCPForUnityTests.Editor.AssetGen.ModelArchiveSelectionTests.ArchiveBytes(
                ("mesh.obj", System.Text.Encoding.UTF8.GetBytes("o m\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n"))
            );
            using var deleting = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            var original = LocalAssetCopy.DeleteForTests;
            var clock = AssetGenJobManager.ClockForTests;
            int editor = Thread.CurrentThread.ManagedThreadId;
            int deleted = 0;
            int deletingThread = 0;
            int worker = 0;
            ModelImportPipeline.PreparedArchive.OnWorkerForTests = _ => worker = Thread.CurrentThread.ManagedThreadId;
            // Hold the worker after its last token check, immediately before it returns success.
            AssetGenJobManager.ClockForTests = () =>
            {
                if (Thread.CurrentThread.ManagedThreadId == worker)
                {
                    entered.Set();
                    if (!release.Wait(15000))
                        throw new TimeoutException();
                }
                return Volatile.Read(ref now);
            };
            LocalAssetCopy.DeleteForTests = path =>
            {
                deletingThread = Thread.CurrentThread.ManagedThreadId;
                deleting.Set();
                if (!finish.Wait(15000))
                    throw new TimeoutException();
                File.Delete(path);
                Interlocked.Increment(ref deleted);
            };
            try
            {
                var job = StartDownload(model: zip);
                job.Format = "zip";
                Set(runner, "Ext", "zip");
                Assert.IsTrue(
                    SpinWait.SpinUntil(
                        () =>
                        {
                            AssetGenJobManager.TryAdvanceForTests(job.JobId);
                            return entered.IsSet || Terminal(job);
                        },
                        10000
                    )
                );
                Assert.IsTrue(entered.IsSet, job.Error);
                validationTask = (Task)Get(runner, "ValidationTask");
                Assert.IsTrue(AssetGenJobManager.Cancel(job.JobId));
                if (reloadBeforeResult)
                {
                    var resume = Task.Run(() =>
                    {
                        Thread.Sleep(150);
                        release.Set();
                        finish.Set();
                    });
                    AssetGenJobManager.ResetTransientForTests();
                    int beforeReturn = Volatile.Read(ref deleted);
                    resume.GetAwaiter().GetResult();
                    Assert.AreEqual(1, beforeReturn, "Reload must drain the abandoned validation and its rollback.");
                }
                else
                {
                    release.Set();
                    Assert.IsTrue(deleting.Wait(10000));
                    var pending = (System.Collections.Generic.HashSet<Task>)typeof(AssetGenJobManager).GetField("ArchiveRetirements", Static).GetValue(null);
                    lock (pending)
                        Assert.IsNotEmpty(pending);
                    finish.Set();
                    AssetGenJobManager.ResetTransientForTests();
                }
                Assert.AreNotEqual(editor, deletingThread);
                Assert.AreEqual(1, Volatile.Read(ref deleted));
                Assert.AreEqual(0, imports);
                Assert.AreEqual(TaskStatus.RanToCompletion, validationTask.Status);
            }
            finally
            {
                release.Set();
                finish.Set();
                AssetGenJobManager.ClockForTests = clock;
                ModelImportPipeline.PreparedArchive.OnWorkerForTests = null;
                LocalAssetCopy.DeleteForTests = original;
            }
        }

        [Test]
        public void CancelAfterZipValidationReleasesHandlesAndRetiresPrivateFilesOffThread()
        {
            const int entries = 192;
            var files = new (string path, byte[] bytes)[entries + 1];
            files[0] = ("mesh.obj", System.Text.Encoding.UTF8.GetBytes("o m\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n"));
            for (int i = 1; i < files.Length; i++)
                files[i] = ("extra/" + i + ".bin", new byte[] { 1, 2, 3 });
            var job = StartDownload(model: MCPForUnityTests.Editor.AssetGen.ModelArchiveSelectionTests.ArchiveBytes(files));
            job.Format = "zip";
            Set(runner, "Ext", "zip");
            Assert.IsTrue(
                SpinWait.SpinUntil(
                    () =>
                    {
                        AssetGenJobManager.TryAdvanceForTests(job.JobId);
                        validationTask = Get(runner, "ValidationTask") as Task;
                        return validationTask != null || Terminal(job);
                    },
                    10000
                )
            );
            Assert.IsNotNull(validationTask, job.Error);
            Assert.IsTrue(SpinWait.SpinUntil(() => validationTask.IsCompleted, 15000));
            Assert.AreEqual(TaskStatus.RanToCompletion, validationTask.Status);
            var project = Path.GetDirectoryName(UnityEngine.Application.dataPath);
            string path = AssetGenPaths.ToAbsolute(job.AssetPath);
            int editor = Thread.CurrentThread.ManagedThreadId;
            int deleted = 0;
            int onEditor = 0;
            var old = LocalAssetCopy.DeleteForTests;
            try
            {
                LocalAssetCopy.DeleteForTests = file =>
                {
                    if (Thread.CurrentThread.ManagedThreadId == editor)
                        Interlocked.Increment(ref onEditor);
                    File.Delete(file);
                    Interlocked.Increment(ref deleted);
                };
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Assert.IsTrue(AssetGenJobManager.Cancel(job.JobId));
                double cancelMs = clock.Elapsed.TotalMilliseconds;
                Assert.AreEqual(false, Get(runner, "AutoRefreshSuppressed"));
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                Assert.IsTrue(
                    SpinWait.SpinUntil(() => Volatile.Read(ref deleted) == files.Length && AssetDiskBudget.ReservedBytesForTests(project) == 0, 15000),
                    job.Error
                );
                UnityEngine.Debug.Log($"d17Bench cancelZip files={deleted} main={onEditor} ms={cancelMs:F3} drain={clock.Elapsed.TotalMilliseconds:F3}");
                Assert.Zero(onEditor);
                Assert.AreEqual(0, imports);
            }
            finally
            {
                LocalAssetCopy.DeleteForTests = old;
            }
        }

        [UnityTest]
        public IEnumerator SmallProviderZipAlsoUsesWorkerAndReleasesRefresh()
        {
            var zip = MCPForUnityTests.Editor.AssetGen.ModelArchiveSelectionTests.ArchiveBytes(
                ("mesh.obj", System.Text.Encoding.UTF8.GetBytes("o m\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n"))
            );
            int worker = 0;
            var job = StartDownload(model: zip);
            job.Format = "zip";
            Set(runner, "Ext", "zip");
            ModelImportPipeline.PreparedArchive.OnWorkerForTests = _ => worker = Thread.CurrentThread.ManagedThreadId;
            try
            {
                yield return Until(() => Terminal(job), "Provider ZIP did not settle.");
                Assert.AreNotEqual(0, worker, job.Error);
                Assert.AreNotEqual(Thread.CurrentThread.ManagedThreadId, worker);
                Assert.AreEqual("complete", (string)job.ArchiveSelection?["extraction"], job.Error);
                Assert.AreEqual(false, Get(runner, "AutoRefreshSuppressed"));
                Assert.IsTrue(File.Exists(AssetGenPaths.ToAbsolute(job.AssetPath)));
            }
            finally
            {
                ModelImportPipeline.PreparedArchive.OnWorkerForTests = null;
            }
        }

        [UnityTest]
        public IEnumerator LargeProviderModelReusesWorkerInspectionOnlyDuringVerifiedPublication()
        {
            var body = System.Text.Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"2.0\"}}".PadRight(PreparedArtifact.BackgroundThreshold + 1));
            var job = StartDownload(model: body);
            int inspections = 0;
            int firstThread = 0;
            var prior = ModelMetadataAdmission.InspectionForTests;
            ModelMetadataAdmission.InspectionForTests = () =>
            {
                if (Interlocked.Increment(ref inspections) == 1)
                    firstThread = Thread.CurrentThread.ManagedThreadId;
            };
            try
            {
                yield return Until(() => Terminal(job), "Manager did not import the staged glTF.");
                Assert.IsFalse(string.IsNullOrEmpty(job.AssetPath), job.State + " " + job.Error + " " + job.RecoveryCode);
                Assert.AreEqual(Hash(body), Get(runner, "InspectedModelHash"));
                Assert.AreNotEqual(firstThread, Thread.CurrentThread.ManagedThreadId);
                string path = AssetGenPaths.ToAbsolute(job.AssetPath);
                CollectionAssert.AreEqual(body, File.ReadAllBytes(path));
                // A project with no glTF importer may finish at registered.
                Assert.IsFalse(string.IsNullOrEmpty(job.AssetGuid), job.State + " " + job.Error + " " + job.RecoveryCode);
                bool supported = Path.DirectorySeparatorChar == '\\' || UnixFileIdentity.Read(path) != null;
                Assert.AreEqual(supported ? 1 : 2, inspections, "Only a live validated copy can reuse its inspection.");
                ModelImportPipeline.ImportInto(new AssetGenJob { Kind = "model" }, job.AssetPath, false);
                Assert.AreEqual(supported ? 2 : 3, inspections, "An unrelated import must inspect the file again.");
            }
            finally
            {
                ModelMetadataAdmission.InspectionForTests = prior;
            }
        }

        [UnityTest]
        public IEnumerator LargePublication_ImportsWithNativeAudioPipelineAfterValidation()
        {
            InstallBarrier();
            int fingerprintReads = 0;
            typeof(ImportFingerprintCache).GetField("FingerprintReadForTests", Static)?.SetValue(null, (Action)(() => fingerprintReads++));
            AssetGenJob job = StartDownload();
            Set(
                runner,
                "ImportFn",
                (Func<AssetGenJob, string, AssetGenJob>)(
                    (current, path) =>
                    {
                        Import(current, path);
                        return AudioImportPipeline.ImportInto(current, path);
                    }
                )
            );
            yield return Until(() => entered.IsSet || Terminal(job), "Manager did not reach validation.");
            Assert.IsTrue(entered.IsSet);
            validationTask = Get(runner, "ValidationTask") as Task;
            Assert.IsFalse(File.Exists(AssetGenPaths.ToAbsolute(job.AssetPath + ".meta")), "Auto-refresh must not race the newly published checkpoint.");
            release.Set();
            yield return Until(() => Terminal(job), "Validated publication did not import.");
            Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
            Assert.AreEqual(1, imports);
            Assert.IsNotEmpty(job.AssetGuid);
            Assert.AreEqual(false, Get(runner, "AutoRefreshSuppressed"));
            Assert.AreEqual(0, fingerprintReads, "The real pipeline must reuse the digest while the manager pins validated content.");
            Assert.IsTrue(ImportFingerprintCache.IsUnchanged(job.AssetPath, out _));
            Assert.AreEqual(1, fingerprintReads, "After importer admission ends, independent cache checks must hash content again.");
            using (var changed = new FileStream(AssetGenPaths.ToAbsolute(job.AssetPath), FileMode.Open, FileAccess.Write))
            {
                changed.Position = changed.Length - 1;
                changed.WriteByte(73);
            }
            Assert.IsFalse(ImportFingerprintCache.IsUnchanged(job.AssetPath, out _), "Independent retry must reject a changed source.");
            Assert.AreEqual(2, fingerprintReads);
        }

        [UnityTest]
        public IEnumerator ImporterHandoff_PathReplacementIsBlockedOrRejectedBeforeFingerprintReuse()
        {
            bool replacementBlocked = false;
            bool fingerprintAccepted = false;
            AssetGenJob job = StartDownload();
            Set(
                runner,
                "ImportFn",
                (Func<AssetGenJob, string, AssetGenJob>)(
                    (current, path) =>
                    {
                        string absolute = AssetGenPaths.ToAbsolute(path);
                        try
                        {
                            File.Move(absolute, absolute + ".retained");
                        }
                        catch (IOException)
                        {
                            replacementBlocked = true;
                        }
                        if (!replacementBlocked)
                        {
                            byte[] replacement = Wave(LargeBytes);
                            replacement[replacement.Length - 1] = 73;
                            File.WriteAllBytes(absolute, replacement);
                            File.SetLastWriteTimeUtc(absolute, DateTime.UtcNow.AddHours(-1));
                        }
                        ImportFingerprintCache.IsUnchanged(path, out _);
                        fingerprintAccepted = true;
                        return Import(current, path);
                    }
                )
            );
            yield return Until(() => Terminal(job), "Replacement control did not settle.");
            if (replacementBlocked)
            {
                Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
                Assert.IsTrue(fingerprintAccepted);
            }
            else
            {
                Assert.AreEqual(AssetGenJobState.Failed, job.State);
                Assert.AreEqual("saved_asset_identity_changed", job.RecoveryCode);
                Assert.IsFalse(fingerprintAccepted, "A path replaced after admission must not borrow the old digest.");
            }
        }

        [UnityTest]
        public IEnumerator SavedCheckpointFailure_ReleasesAutoRefreshBeforeFinalizing()
        {
            AssetGenJobManager.BeforeCheckpointWriteForTests = phase =>
            {
                if (phase == "saved")
                    throw new IOException("Owned fixture checkpoint fault.");
            };
            AssetGenJob job = StartDownload();
            yield return Until(() => Terminal(job), "Failed publication did not settle.");
            Assert.AreEqual(AssetGenJobState.Failed, job.State);
            Assert.AreEqual(false, Get(runner, "AutoRefreshSuppressed"));
            Assert.AreEqual(0, imports);
        }

        [Test]
        public void ReentrantJobDefersUntilOwnerExitsAndFailedImportReleasesItsFingerprint()
        {
            int fingerprintReads = 0;
            typeof(ImportFingerprintCache).GetField("FingerprintReadForTests", Static)?.SetValue(null, (Action)(() => fingerprintReads++));
            AssetGenJob outer = StartDownload(64);
            AssetGenJob inner = null;
            bool innerSettledDuringOuter = false;
            bool innerPublishedDuringOuter = false;
            int innerInvocations = 0;
            Set(
                runner,
                "ImportFn",
                (Func<AssetGenJob, string, AssetGenJob>)(
                    (current, path) =>
                    {
                        ImportFingerprintCache.IsUnchanged(path, out _);
                        inner = StartDownload(64);
                        Set(
                            runner,
                            "ImportFn",
                            (Func<AssetGenJob, string, AssetGenJob>)(
                                (innerJob, innerPath) =>
                                {
                                    innerInvocations++;
                                    ImportFingerprintCache.IsUnchanged(innerPath, out _);
                                    throw new IOException("Owned deferred importer fault.");
                                }
                            )
                        );
                        innerSettledDuringOuter = AssetGenJobManager.TryAdvanceForTests(inner.JobId);
                        innerPublishedDuringOuter = inner.AssetPath != null || File.Exists(AssetGenPaths.ToAbsolute(folder + "/" + inner.JobId + ".wav"));
                        ImportFingerprintCache.IsUnchanged(path, out _);
                        return current;
                    }
                )
            );
            Assert.IsTrue(AssetGenJobManager.TryAdvanceForTests(outer.JobId));
            Assert.AreEqual(AssetGenJobState.Done, outer.State, outer.Error);
            Assert.IsNotNull(inner);
            Assert.IsFalse(innerSettledDuringOuter);
            Assert.IsFalse(innerPublishedDuringOuter);
            Assert.AreEqual(0, innerInvocations);
            Assert.AreEqual(0, fingerprintReads, "The deferred job must leave the outer validated source in scope.");
            ImportFingerprintCache.IsUnchanged(outer.AssetPath, out _);
            Assert.AreEqual(1, fingerprintReads, "Exiting the outer importer must remove the borrowed digest.");
            Assert.IsTrue(AssetGenJobManager.TryAdvanceForTests(inner.JobId));
            Assert.AreEqual(AssetGenJobState.Failed, inner.State);
            Assert.That(inner.Error, Does.Contain("Owned deferred importer fault."));
            Assert.AreEqual(1, innerInvocations);
            Assert.AreEqual(1, fingerprintReads, "The deferred importer uses its own validated source.");
            ImportFingerprintCache.IsUnchanged(inner.AssetPath, out _);
            Assert.AreEqual(2, fingerprintReads, "The failed importer must also release its borrowed digest.");
        }

        [Test]
        public void SmallPublication_RetainsSameUpdateImport()
        {
            AssetGenJob job = StartDownload(64);
            Assert.IsTrue(AssetGenJobManager.TryAdvanceForTests(job.JobId));
            Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
            Assert.AreEqual(1, imports);
            Assert.IsNull(Get(runner, "ValidationTask"));
            Assert.AreEqual(false, Get(runner, "AutoRefreshSuppressed") ?? false);
        }
    }
}
