using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Editor.Services.AssetGen.Import;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.AssetGen;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.AssetGen
{
    [Parallelizable(ParallelScope.None)]
    public class LocalModelPreparationTests
    {
        private string project;
        private string assetsRoot;
        private string root;
        private string sourceRoot;
        private string outputRoot;
        private string privateRoot;
        private string[] previousPrivateDirectories;

        [SetUp]
        public void SetUp()
        {
            assetsRoot = Application.dataPath;
            project = Path.GetDirectoryName(assetsRoot);
            root = "Assets/__local_model_preparation_" + Guid.NewGuid().ToString("N");
            sourceRoot = Path.Combine(project, root, "Sources");
            outputRoot = root + "/Output";
            Directory.CreateDirectory(sourceRoot);
            privateRoot = Path.Combine(project, "Temp", "MCPForUnity", "LocalModels");
            previousPrivateDirectories = PrivateDirectories();
            AssetDiskBudget.FreeBytesForTests = _ => 1024 * 1024;
            AssetDiskBudget.HeadroomBytesForTests = 1;
        }

        [TearDown]
        public void TearDown()
        {
            LocalAssetCopy.OpenReadForTests = null;
            LocalAssetCopy.DeleteForTests = null;
            LocalAssetCopy.SupportsOwnershipForTests = null;
            AssetDiskBudget.FreeBytesForTests = null;
            AssetDiskBudget.HeadroomBytesForTests = null;
            Assert.Zero(AssetDiskBudget.ReservedBytesForTests(project), "a completed preparation must not leak disk credit");
            CollectionAssert.AreEquivalent(previousPrivateDirectories, PrivateDirectories(), "only shared temporary ancestors may remain");
            if (AssetDatabase.IsValidFolder(root))
                AssetDatabase.DeleteAsset(root);
            string absolute = Path.GetFullPath(Path.Combine(project, root));
            Assert.IsTrue(absolute.StartsWith(Path.GetFullPath(assetsRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (Directory.Exists(absolute))
                Directory.Delete(absolute, true);
            if (File.Exists(absolute + ".meta"))
                File.Delete(absolute + ".meta");
        }

        private string[] PrivateDirectories() => Directory.Exists(privateRoot) ? Directory.GetDirectories(privateRoot) : Array.Empty<string>();

        private string Write(string name, string content)
        {
            string path = Path.Combine(sourceRoot, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
            return path;
        }

        private JObject Parameters(string source) =>
            new()
            {
                ["sourcePath"] = source,
                ["outputFolder"] = outputRoot,
                ["name"] = "prepared",
            };

        [Test]
        public void FailedWriterCloseDoesNotKeepOtherHandlesOrBlockExtraction()
        {
            string one = Path.Combine(sourceRoot, "first");
            string two = Path.Combine(sourceRoot, "second");
            int closed = 0;
            using var copy = new LocalAssetCopy(project, 2, default);
            copy.CreateOutput(one, true).WriteByte(1);
            copy.CreateOutput(two, true).WriteByte(1);
            LocalAssetCopy.AfterPinDisposeForTests = () =>
            {
                if (++closed == 1)
                    throw new IOException("Injected writer close failure.");
            };
            try
            {
                copy.Dispose();
                Assert.AreEqual(2, closed);
                Assert.IsFalse(File.Exists(one) || File.Exists(two));
                Assert.Zero(AssetDiskBudget.ReservedBytesForTests(project));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var next = new LocalAssetCopy(project, 1, timeout.Token);
            }
            finally
            {
                LocalAssetCopy.AfterPinDisposeForTests = null;
            }
        }

        [Test]
        public void LargeOutputNeverAcceptsAnEditBetweenWriteAndSeal()
        {
            const int length = 256 * 1024;
            string name = "mesh.fbx";
            string path = Path.Combine(sourceRoot, name);
            File.WriteAllBytes(path, new byte[length]);
            bool attempted = false,
                edited = false;
            LocalAssetCopy.BeforeSealForTests = file =>
            {
                attempted = true;
                try
                {
                    using var write = File.Open(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    write.WriteByte(1);
                    edited = true;
                }
                catch (IOException) { /* A continuous write lease may prevent the edit. */ }
            };
            try
            {
                using var prepared = LocalModelPreparation.Prepare(path, assetsRoot, default);
                try
                {
                    var published = prepared.Publish(outputRoot, "sealed");
                    Assert.AreEqual(0, File.ReadAllBytes(Path.Combine(project, published.MainAssetPath))[0]);
                }
                catch (IOException)
                {
                    Assert.IsTrue(edited, "Without a competing write, normal publication should succeed.");
                }
                Assert.IsTrue(attempted);
            }
            finally
            {
                LocalAssetCopy.BeforeSealForTests = null;
            }
        }

        [Test]
        public void PublicationRejectsLateRootMetadataAndPreservesItOnRollback()
        {
            string source = Write("mesh.obj", "mtllib mesh.mtl\n");
            Write("mesh.mtl", "newmtl first\n");
            string directory = Path.Combine(project, outputRoot, "sealed");
            string metadata = directory + ".meta";
            LocalAssetCopy.AfterTreeMoveForTests = _ =>
            {
                if (!File.Exists(metadata))
                    File.WriteAllText(metadata, "foreign");
            };
            try
            {
                using (var prepared = LocalModelPreparation.Prepare(source, assetsRoot, default))
                {
                    Assert.Throws<IOException>(() => prepared.Publish(outputRoot, "sealed"));
                }
                Assert.IsFalse(Directory.Exists(directory));
                Assert.AreEqual("foreign", File.ReadAllText(metadata));
            }
            finally
            {
                LocalAssetCopy.AfterTreeMoveForTests = null;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PublicationChecksEarlierOutputsAndNewSiblingsBeforeCommit(bool add)
        {
            var source = Write("mesh.obj", "mtllib mesh.mtl\n");
            Write("mesh.mtl", "newmtl first\n");
            bool attempted = false,
                edited = false;
            string foreign = null;
            LocalAssetCopy.AfterTreeMoveForTests = file =>
            {
                if (attempted)
                    return;
                attempted = true;
                if (add)
                {
                    foreign = Path.Combine(Path.GetDirectoryName(file), "unplanned");
                    File.WriteAllText(foreign, "foreign");
                }
                else
                {
                    try
                    {
                        File.WriteAllText(file, "newmtl other\n");
                        edited = true;
                    }
                    catch (IOException) { /* An open read lease can block the edit. */ }
                }
            };
            try
            {
                using var prepared = LocalModelPreparation.Prepare(source, assetsRoot, default);
                try
                {
                    prepared.Publish(outputRoot, "sealed");
                    Assert.IsFalse(add);
                    Assert.AreEqual("newmtl first\n", File.ReadAllText(Path.Combine(project, outputRoot, "sealed", "mesh.mtl")));
                }
                catch (IOException)
                {
                    Assert.IsTrue(edited || add, "Without a competing write, normal publication should succeed.");
                    if (add)
                        Assert.AreEqual("foreign", File.ReadAllText(foreign));
                }
                Assert.IsTrue(attempted);
            }
            finally
            {
                LocalAssetCopy.AfterTreeMoveForTests = null;
            }
        }

        [TestCase("obj")]
        [TestCase("fbx")]
        [TestCase("zip")]
        public void SingleFileRejectsInPlaceMutationBeforeMove(string extension)
        {
            string name = "mesh." + extension;
            string input = Write(name, "o original\n");
            using var prepared = LocalModelPreparation.Prepare(input, assetsRoot, default);
            string stage = Path.Combine(PrivateDirectories().Except(previousPrivateDirectories).Single(), name);
            File.WriteAllText(stage, "o modified\n");
            Assert.Throws<IOException>(() => prepared.Publish(outputRoot, "changed"));
            Assert.AreEqual("o original\n", File.ReadAllText(input));
            Assert.IsFalse(File.Exists(Path.Combine(project, outputRoot, "changed." + extension)));
        }

        [Test]
        public void FileAddedDuringBundleHandoffIsPreservedOutsideAssets()
        {
            string source = Write("model.gltf", "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"uri\":\"data/mesh.bin\",\"byteLength\":4}]}");
            Write("data/mesh.bin", "data");
            using var prepared = LocalModelPreparation.Prepare(source, assetsRoot, default);
            string extra = null;
            try
            {
                LocalAssetCopy.BeforeTreeMoveForTests = path =>
                {
                    extra = Path.Combine(path, "data", "unplanned");
                    File.WriteAllText(extra, "someone else");
                };
                Assert.Throws<IOException>(() => prepared.Publish(outputRoot, "late"));
                Assert.AreEqual("someone else", File.ReadAllText(extra));
                Assert.IsFalse(File.Exists(Path.Combine(project, outputRoot, "late", "data", "unplanned")));
            }
            finally
            {
                LocalAssetCopy.BeforeTreeMoveForTests = null;
                if (extra != null)
                    File.Delete(extra);
            }
        }

        [Test]
        public void ReplacedPrivateParentIsRejectedBeforeTheFirstOutput()
        {
            string source = Write("model.gltf", "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"uri\":\"mesh.bin\",\"byteLength\":4}]}");
            Write("mesh.bin", "data");
            var plan = ModelDependencyBundle.Plan(source, assetsRoot: assetsRoot);
            string folder = null;
            try
            {
                Assert.Throws<BundleImportException>(() => LocalModelPreparation.PreparePlan(plan, assetsRoot, default, (index, path) =>
                    {
                        if (index != 0)
                            return;
                        folder = Path.GetDirectoryName(path);
                        Directory.Move(folder, folder + "-moved");
                        Directory.CreateDirectory(folder);
                    }));
                Assert.IsTrue(Directory.Exists(folder));
                Assert.IsFalse(Directory.EnumerateFileSystemEntries(folder).Any());
            }
            finally
            {
                if (folder != null)
                {
                    Directory.Delete(folder);
                    Directory.Delete(folder + "-moved");
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BundleRejectsReplacedOrAdditionalFilesWithoutPublishingThem(bool added)
        {
            string source = Write("model.gltf", "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"uri\":\"mesh.bin\",\"byteLength\":4}]}");
            Write("mesh.bin", "data");
            using var prepared = LocalModelPreparation.Prepare(source, assetsRoot, default);
            string rootPath = PrivateDirectories().Except(previousPrivateDirectories).Single();
            string path = Path.Combine(rootPath, added ? "unplanned" : "mesh.bin");
            string other = Write("foreign", "user");
            if (!added)
                File.Delete(path);
            File.Move(other, path);
            try
            {
                Assert.Throws<IOException>(() => prepared.Publish(outputRoot, "changed"));
                Assert.IsFalse(Directory.Exists(Path.Combine(project, outputRoot, "changed")));
                Assert.AreEqual("user", File.ReadAllText(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void DirectorySwapStopsFurtherWritesAndPreservesReplacementOnCleanup()
        {
            string folder = Directory.CreateDirectory(Path.Combine(sourceRoot, "owner")).FullName;
            string saved = folder + "-saved";
            var copy = new LocalAssetCopy(project, 2, default);
            using (copy.CreateOutput(Path.Combine(folder, "one"))) { }
            Directory.Move(folder, saved);
            Directory.CreateDirectory(folder);
            try
            {
                Assert.Throws<IOException>(() => copy.CreateOutput(Path.Combine(folder, "two")));
                Assert.IsFalse(File.Exists(Path.Combine(folder, "two")));
                copy.Dispose();
                Assert.AreEqual(2, AssetDiskBudget.ReservedBytesForTests(project));
            }
            finally
            {
                Directory.Delete(folder);
                Directory.Move(saved, folder);
                copy.Dispose();
            }
        }

        [UnityTest]
        public IEnumerator CancellationWhileReaderIsBlockedWaitsForWorkerAndNeverPublishes()
        {
            // Given a small source whose filesystem reader pauses on the worker.
            string source = Write("model.fbx", "owned fixture bytes");
            byte[] original = File.ReadAllBytes(source);
            int editorThread = Thread.CurrentThread.ManagedThreadId;
            int readerThread = editorThread;
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var cancellation = new CancellationTokenSource();
            BlockingReader reader = null;
            LocalAssetCopy.OpenReadForTests = _ =>
            {
                readerThread = Thread.CurrentThread.ManagedThreadId;
                reader = new BlockingReader(original, entered, release);
                return reader;
            };
            Task<object> operation = ImportModelFile.HandleCommand(Parameters(source), cancellation.Token);
            var deadline = Stopwatch.StartNew();
            while (!entered.IsSet && !operation.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
                yield return null;

            // When cancellation arrives during a blocking OS read, ownership cannot be released yet.
            bool reachedReader = entered.IsSet;
            cancellation.Cancel();
            yield return null;
            bool pendingUntilReaderStops = !operation.IsCompleted;
            long heldReservation = AssetDiskBudget.ReservedBytesForTests(project);
            bool publishedEarly = Directory.Exists(Path.Combine(project, outputRoot));
            release.Set();
            deadline.Restart();
            while (!operation.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
                yield return null;

            // Then the worker closes the stream, removes only its temporary copy, and cancels.
            Assert.IsTrue(reachedReader, operation.Exception?.ToString());
            Assert.AreNotEqual(editorThread, readerThread, "byte copying must not run on the Editor thread");
            Assert.IsTrue(pendingUntilReaderStops, "cancellation must not detach the active worker");
            Assert.AreEqual(original.Length, heldReservation);
            Assert.IsFalse(publishedEarly);
            Assert.IsTrue(operation.IsCanceled, operation.Exception?.ToString());
            Assert.IsTrue(reader.Closed);
            Assert.AreEqual(1, reader.Reads, "a canceled read must not be followed by another read");
            Assert.Zero(AssetDiskBudget.ReservedBytesForTests(project));
            Assert.IsFalse(Directory.Exists(Path.Combine(project, outputRoot)));
            Assert.IsEmpty(AssetDatabase.AssetPathToGUID(outputRoot + "/prepared.fbx", AssetPathToGUIDOptions.OnlyExistingAssets));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(source));
        }

        [UnityTest]
        public IEnumerator QueuedCancellationDoesNotOpenAnotherSourceOrAcquireItsReservation()
        {
            string source = Write("queued.fbx", "small bytes");
            byte[] bytes = File.ReadAllBytes(source);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var firstCancellation = new CancellationTokenSource();
            using var queuedCancellation = new CancellationTokenSource();
            int opens = 0;
            LocalAssetCopy.OpenReadForTests = _ =>
            {
                Interlocked.Increment(ref opens);
                return new BlockingReader(bytes, entered, release);
            };
            Task<object> first = ImportModelFile.HandleCommand(Parameters(source), firstCancellation.Token);
            var deadline = Stopwatch.StartNew();
            while (!entered.IsSet && !first.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
                yield return null;
            Task<object> queued = ImportModelFile.HandleCommand(Parameters(source), queuedCancellation.Token);
            queuedCancellation.Cancel();
            deadline.Restart();
            while (!queued.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
                yield return null;
            bool queuedCanceled = queued.IsCanceled;
            int openedBeforeRelease = opens;
            long reservedBeforeRelease = AssetDiskBudget.ReservedBytesForTests(project);
            firstCancellation.Cancel();
            release.Set();
            deadline.Restart();
            while (!first.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
                yield return null;
            Assert.IsTrue(queuedCanceled, queued.Exception?.ToString());
            Assert.AreEqual(1, openedBeforeRelease);
            Assert.AreEqual(bytes.Length, reservedBeforeRelease);
            Assert.IsTrue(first.IsCanceled, first.Exception?.ToString());
            Assert.IsFalse(Directory.Exists(Path.Combine(project, outputRoot)));
        }

        [Test]
        public void CanceledPlanPropagatesCancellationWithoutAllocatingOutput()
        {
            string source = Write("model.obj", "o model\nv 0 0 0\n");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(() => ModelDependencyBundle.Plan(source, cancellationToken: cancellation.Token, assetsRoot: assetsRoot));
            Assert.IsFalse(Directory.Exists(Path.Combine(project, outputRoot)));
            CollectionAssert.AreEquivalent(previousPrivateDirectories, PrivateDirectories());
        }

        [Test]
        public void PreparedSnapshotKeepsByteCreditWithoutHoldingTheCopySlot()
        {
            string source = Write("model.fbx", "owned bytes");
            using LocalModelPreparation prepared = LocalModelPreparation.PrepareAsync(source, assetsRoot, CancellationToken.None).GetAwaiter().GetResult();
            long bytes = new FileInfo(source).Length;
            Assert.AreEqual(bytes, AssetDiskBudget.ReservedBytesForTests(project));
            // A synchronous Editor caller must not deadlock behind a completed worker
            // whose publication continuation is waiting for that same Editor thread.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using (AssetDiskBudget.ReserveExtraction(project, 1, deadline.Token))
                Assert.AreEqual(bytes + 1, AssetDiskBudget.ReservedBytesForTests(project));
            Assert.AreEqual(bytes, AssetDiskBudget.ReservedBytesForTests(project));
        }

        [Test]
        public void CancellationAfterPreparationPreventsPublicationAndReleasesOwnedSnapshot()
        {
            string source = Write("model.fbx", "owned bytes");
            using var cancellation = new CancellationTokenSource();
            using (LocalModelPreparation prepared = LocalModelPreparation.PrepareAsync(source, assetsRoot, cancellation.Token).GetAwaiter().GetResult())
            {
                Assert.AreEqual(new FileInfo(source).Length, AssetDiskBudget.ReservedBytesForTests(project));
                cancellation.Cancel();
                Assert.Throws<OperationCanceledException>(() => prepared.Publish(outputRoot, "model"));
            }
            Assert.IsFalse(Directory.Exists(Path.Combine(project, outputRoot)));
            Assert.IsEmpty(AssetDatabase.AssetPathToGUID(outputRoot + "/model.fbx", AssetPathToGUIDOptions.OnlyExistingAssets));
            Assert.AreEqual("owned bytes", File.ReadAllText(source));
        }

        [Test]
        public void UncommittedBundlePublicationRollsBackMovedFilesAndOwnedFolders()
        {
            string source = Write("model.gltf", "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"uri\":\"data/mesh.bin\",\"byteLength\":4}]}");
            string buffer = Write("data/mesh.bin", "data");
            using var cancellation = new CancellationTokenSource();
            string destination;
            using (LocalModelPreparation prepared = LocalModelPreparation.PrepareAsync(source, assetsRoot, cancellation.Token).GetAwaiter().GetResult())
            {
                BundleStageResult published = prepared.Publish(outputRoot, "model");
                destination = published.MainAssetPath;
                Assert.IsTrue(File.Exists(destination));
                Assert.IsEmpty(
                    AssetDatabase.AssetPathToGUID(destination, AssetPathToGUIDOptions.OnlyExistingAssets),
                    "publication must not start native model import"
                );
                cancellation.Cancel();
                Assert.Throws<OperationCanceledException>(() => prepared.Commit());
            }
            Assert.IsFalse(File.Exists(destination));
            Assert.IsFalse(Directory.Exists(Path.Combine(project, outputRoot)));
            Assert.IsTrue(File.Exists(source));
            Assert.AreEqual("data", File.ReadAllText(buffer));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CancellationAfterPublicationPreservesAReplacementButRemovesOwnedSiblings(bool bundle)
        {
            string source = Write(
                "swap.gltf",
                bundle ? "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"uri\":\"mesh.bin\",\"byteLength\":4}]}" : "{\"asset\":{\"version\":\"2.0\"}}"
            );
            if (bundle)
                Write("mesh.bin", "data");
            using var canceled = new CancellationTokenSource();
            string replaced;
            string main;
            string saved = source + ".saved";
            string replacement;
            using (var prepared = LocalModelPreparation.Prepare(source, assetsRoot, canceled.Token))
            {
                main = Path.Combine(project, prepared.Publish(outputRoot, "swap").MainAssetPath);
                replaced = bundle ? Path.Combine(Path.GetDirectoryName(main), "mesh.bin") : main;
                DateTime stamp = File.GetLastWriteTimeUtc(replaced);
                replacement = new string('x', (int)new FileInfo(replaced).Length);
                File.Move(replaced, saved);
                File.WriteAllText(replaced, replacement);
                File.SetLastWriteTimeUtc(replaced, stamp);
                canceled.Cancel();
                Assert.Throws<OperationCanceledException>(() => prepared.Commit());
            }
            Assert.IsTrue(File.Exists(replaced), "A different file took the published name.");
            Assert.AreEqual(replacement, File.ReadAllText(replaced));
            if (bundle && FileRevision.Read(source).HasValue)
                Assert.IsFalse(File.Exists(main));
            Assert.IsTrue(File.Exists(saved));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void PublishedDigestIsBoundToTheExactModelBytesAndPath(bool changed, bool noMetadata)
        {
            string source = Write("model.gltf", "{\"asset\":{\"version\":\"2.0\"}}");
            using var prepared = LocalModelPreparation.Prepare(source, assetsRoot, CancellationToken.None);
            if (noMetadata)
                typeof(LocalModelPreparation).GetField("inspectedRevision", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(prepared, null);
            if (changed && Path.DirectorySeparatorChar != '\\' && FileRevision.Read(source).HasValue)
                prepared.AfterMoveForTests = path => File.WriteAllText(path, File.ReadAllText(path).Replace("2.0", "2.1"));
            var staged = prepared.Publish(outputRoot, "Checked");
            prepared.Commit();
            string path = Path.Combine(project, staged.MainAssetPath);
            if (noMetadata || Path.DirectorySeparatorChar != '\\' || !FileRevision.Read(path).HasValue)
            {
                Assert.IsFalse(prepared.Covers(staged.MainAssetPath));
                int inspections = 0;
                var prior = ModelMetadataAdmission.InspectionForTests;
                try
                {
                    ModelMetadataAdmission.InspectionForTests = () => inspections++;
                    ModelImportPipeline.ImportInto(new AssetGenJob { Kind = "model" }, staged.MainAssetPath, false, default, prepared.Covers);
                    Assert.AreEqual(1, inspections);
                }
                finally
                {
                    ModelMetadataAdmission.InspectionForTests = prior;
                }
                return;
            }
            if (changed)
            {
                byte[] bytes = File.ReadAllBytes(path);
                bytes[3] = (byte)'x';
                Assert.Throws<IOException>(() => File.WriteAllBytes(path, bytes));
                Assert.IsTrue(prepared.Covers(staged.MainAssetPath));
                CollectionAssert.AreEqual(File.ReadAllBytes(source), File.ReadAllBytes(path));
                prepared.Dispose();
                File.WriteAllBytes(path, bytes);
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            }
            else
            {
                Assert.IsTrue(prepared.Covers(staged.MainAssetPath));
                Assert.Throws<IOException>(() => prepared.Covers(staged.MainAssetPath + ".other"));
            }
        }

        [Test]
        public void ReplacedFileDoesNotInheritInspectionOrRollbackOwnershipAtPublication()
        {
            string source = Write("replace.gltf", "{\"asset\":{\"version\":\"2.0\"}}");
            if (!FileRevision.Read(source).HasValue)
            {
                Assert.Ignore("This filesystem falls back to checking the published bytes.");
                return;
            }
            string destination = null;
            string backup = source + ".prior";
            string replacement = new string('x', (int)new FileInfo(source).Length);
            try
            {
                using (var prepared = LocalModelPreparation.Prepare(source, assetsRoot, CancellationToken.None))
                {
                    prepared.AfterMoveForTests = path =>
                    {
                        destination = path;
                        File.Move(path, backup);
                        File.WriteAllText(path, replacement);
                    };
                    var error = Assert.Throws<IOException>(() => prepared.Publish(outputRoot, "Checked"));
                    StringAssert.Contains("replaced", error.Message);
                }
                Assert.AreEqual(replacement, File.ReadAllText(destination));
                CollectionAssert.AreEqual(File.ReadAllBytes(source), File.ReadAllBytes(backup));
            }
            finally
            {
                if (File.Exists(backup))
                    File.Delete(backup);
            }
        }

        [Test]
        public void ChangedMetadataIsRejectedBeforePublicationAndOriginalSourceIsPreserved()
        {
            string source = Write("model.obj", "o model\nv 0 0 0\n");
            byte[] original = File.ReadAllBytes(source);
            byte[] changed = (byte[])original.Clone();
            changed[2] = (byte)'x';
            LocalAssetCopy.OpenReadForTests = _ => new MemoryStream(changed, false);
            BundleImportException failure = Assert.Throws<BundleImportException>(() =>
                LocalModelPreparation.Prepare(source, assetsRoot, CancellationToken.None)
            );
            Assert.AreEqual("dependency_source_changed", (string)failure.Evidence["error_code"]);
            Assert.IsFalse(Directory.Exists(Path.Combine(project, outputRoot)));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(source));
        }

        [Test]
        public void MissingRollbackIdentityStopsBeforeWritingOrRetainingThePrivateCopy()
        {
            string source = Write("unowned.fbx", "data");
            LocalAssetCopy.SupportsOwnershipForTests = _ => false;
            var error = Assert.Throws<BundleImportException>(() => LocalModelPreparation.Prepare(source, assetsRoot, default));
            StringAssert.Contains("file IDs", error.Message);
            Assert.IsFalse(Directory.Exists(outputRoot));
            Assert.AreEqual("data", File.ReadAllText(source));
            Assert.Zero(AssetDiskBudget.ReservedBytesForTests(project));
            CollectionAssert.AreEquivalent(previousPrivateDirectories, PrivateDirectories());
        }

        [Test]
        public void MixedRollbackReleasesCreditEvenWhenAnEmptyDependencyDirectoryWasRemoved()
        {
            string source = Write("model.gltf", "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"uri\":\"data/mesh.bin\",\"byteLength\":4}]}");
            Write("data/mesh.bin", "data");
            string main;
            using (var prepared = LocalModelPreparation.Prepare(source, assetsRoot, default))
            {
                main = Path.Combine(project, prepared.Publish(outputRoot, "retry").MainAssetPath);
                LocalAssetCopy.DeleteForTests = path =>
                {
                    if (path.EndsWith(".gltf", StringComparison.Ordinal))
                        throw new IOException("Injected busy model");
                    File.Delete(path);
                };
            }
            Assert.IsTrue(File.Exists(main));
            Assert.IsFalse(Directory.Exists(Path.Combine(Path.GetDirectoryName(main), "data")));
            Assert.Greater(AssetDiskBudget.ReservedBytesForTests(project), 0);
            File.Delete(main);
            using (AssetDiskBudget.ReserveExtraction(project, 1, default))
                Assert.AreEqual(1, AssetDiskBudget.ReservedBytesForTests(project));
        }

        [UnityTest]
        public IEnumerator SingleFileValidationFailureBeforeRenameRetiresPrivateCopyOffEditor()
        {
            string source = Write("single.fbx", "original");
            int editor = Thread.CurrentThread.ManagedThreadId;
            int deleting = 0;
            bool changed = false;
            LocalAssetCopy.BeforeSealForTests = path =>
            {
                File.WriteAllText(path, "modified");
                changed = true;
            };
            LocalAssetCopy.DeleteForTests = path =>
            {
                deleting = Thread.CurrentThread.ManagedThreadId;
                File.Delete(path);
            };
            try
            {
                var task = ImportModelFile.HandleCommand(new JObject { ["sourcePath"] = source, ["outputFolder"] = outputRoot }, default);
                while (!task.IsCompleted)
                    yield return null;
                var result = JObject.FromObject(task.GetAwaiter().GetResult());
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.IsTrue(changed);
                Assert.AreNotEqual(0, deleting);
                Assert.AreNotEqual(editor, deleting);
                Assert.AreEqual("original", File.ReadAllText(source));
                Assert.IsFalse(File.Exists(outputRoot + "/single.fbx"));
            }
            finally
            {
                LocalAssetCopy.BeforeSealForTests = null;
            }
        }

        [UnityTest]
        public IEnumerator UnpublishedBundleConflictRetiresPrivateFilesOffEditor()
        {
            string source = Write("model.gltf", "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"uri\":\"data/mesh.bin\",\"byteLength\":4}]}");
            Write("data/mesh.bin", "data");
            int editor = Thread.CurrentThread.ManagedThreadId;
            int removed = 0,
                onEditor = 0;
            LocalAssetCopy.DeleteForTests = path =>
            {
                if (Thread.CurrentThread.ManagedThreadId == editor)
                    Interlocked.Increment(ref onEditor);
                File.Delete(path);
                Interlocked.Increment(ref removed);
            };
            LocalAssetCopy.BeforeTreeMoveForTests = _ => Directory.CreateDirectory(outputRoot + "/retained");
            try
            {
                var task = ImportModelFile.HandleCommand(
                    new JObject
                    {
                        ["sourcePath"] = source,
                        ["name"] = "retained",
                        ["outputFolder"] = outputRoot,
                    },
                    default
                );
                while (!task.IsCompleted)
                    yield return null;
                var response = JObject.FromObject(task.GetAwaiter().GetResult());
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.IsTrue(Directory.Exists(outputRoot + "/retained"));
                Assert.AreEqual(2, removed);
                Assert.Zero(onEditor);
            }
            finally
            {
                LocalAssetCopy.BeforeTreeMoveForTests = null;
            }
        }

        [Test]
        public void FailedCancellationCleanupRetainsCreditUntilTheOwnedFileIsRemoved()
        {
            string source = Write("model.fbx", "owned bytes");
            using var cancellation = new CancellationTokenSource();
            string survivor = null;
            LocalAssetCopy.OpenReadForTests = _ => new CancelingReader(File.ReadAllBytes(source), cancellation);
            LocalAssetCopy.DeleteForTests = path =>
            {
                survivor = path;
                throw new IOException("injected owned-file lock");
            };
            Assert.Throws<OperationCanceledException>(() => LocalModelPreparation.Prepare(source, assetsRoot, cancellation.Token));
            Assert.IsNotNull(survivor);
            Assert.IsTrue(File.Exists(survivor));
            Assert.AreEqual(new FileInfo(source).Length, AssetDiskBudget.ReservedBytesForTests(project));
            LocalAssetCopy.DeleteForTests = null;
            File.Delete(survivor);
            using (AssetDiskBudget.ReserveExtraction(project, 1, CancellationToken.None))
                Assert.AreEqual(1, AssetDiskBudget.ReservedBytesForTests(project), "admission reclaims only confirmed removed output");
            string ownedDirectory = Path.GetDirectoryName(survivor);
            Assert.IsTrue(PrivateDirectories().Except(previousPrivateDirectories).Contains(ownedDirectory));
            Directory.Delete(ownedDirectory, false);
            Assert.AreEqual("owned bytes", File.ReadAllText(source));
        }

        [UnityTest]
        public IEnumerator CooperativeHandlerImportsOnEditorThreadAndPreservesAnExistingDestination()
        {
            string source = Write("triangle.obj", "o Triangle\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            Directory.CreateDirectory(Path.Combine(project, outputRoot));
            string existing = Path.Combine(project, outputRoot, "prepared.obj");
            string existingContents = File.ReadAllText(source);
            Task<object> operation = ImportModelFile.HandleCommand(Parameters(source), CancellationToken.None);
            File.WriteAllText(existing, existingContents); // Appears while the worker prepares its snapshot.
            var deadline = Stopwatch.StartNew();
            while (!operation.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
                yield return null;
            Assert.IsTrue(operation.IsCompleted && !operation.IsFaulted, operation.Exception?.ToString());
            JObject response = JObject.FromObject(operation.Result);
            Assert.IsTrue((bool)response["success"], response.ToString());
            string result = (string)response["data"]["asset_path"];
            Assert.AreEqual(outputRoot + "/prepared_1.obj", result);
            Assert.IsNotEmpty(AssetDatabase.AssetPathToGUID(result));
            var model = AssetDatabase.LoadAssetAtPath<GameObject>(result);
            Assert.IsTrue(model != null);
            var filter = model.GetComponentInChildren<MeshFilter>(true);
            Assert.IsTrue(filter != null && filter.sharedMesh != null);
            Assert.AreEqual(existingContents, File.ReadAllText(existing));
            Assert.IsTrue(File.Exists(source));
        }

        [UnityTest]
        public IEnumerator CancellationAfterCommitRetainsPathsThroughTransportJournal() => CanceledPublishedModel(false);

        [UnityTest]
        public IEnumerator CancellationDuringNativeImportRetainsPathsThroughTransportJournal() => CanceledPublishedModel(true);

        [Test]
        public void CanceledArchiveReceiptOmitsCandidateInventoryAndRetainsPublishedPaths()
        {
            // Given retained bytes and a valid, large archive-selection inventory.
            string source = Write("retained/model.obj", "o retained\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            string path = root + "/Sources/retained/model.obj";
            var candidates = new JArray(Enumerable.Range(0, 200).Select(index => new string('x', 64) + index + ".obj"));
            var archive = new JObject
            {
                ["archive_path"] = outputRoot + "/models.zip",
                ["selected_asset_path"] = path,
                ["extraction_root"] = root + "/Sources/retained",
                ["extraction"] = "complete",
                ["candidate_count"] = candidates.Count,
                ["candidates"] = candidates,
                ["candidates_complete"] = true,
            };
            var job = new AssetGenJob
            {
                AssetPath = path,
                ModelImportStage = "registered",
                ArchiveSelection = archive,
            };
            var committed = new BundleStageResult
            {
                MainAssetPath = outputRoot + "/models.zip",
                Evidence = new JObject { ["stage"] = "staged" },
            };
            string stored = null;
            var journal = new CommandResumeJournal(() => stored, value => stored = value, () => 1000);
            var request = new JObject
            {
                ["version"] = 1,
                ["invocation_id"] = Guid.NewGuid().ToString("N"),
                ["editor_session_id"] = journal.SessionId,
                ["deadline_unix_ms"] = 10000,
                ["action"] = "new",
            };
            var admission = journal.Admit(request, "import_model_file", new JObject());
            Assert.IsTrue(journal.TryStart(admission.Ticket));
            request["action"] = "cancel";
            journal.Admit(request, "import_model_file", new JObject());
            // When the real cancellation receipt is checkpointed at the existing bounded journal.
            JObject result = JObject.FromObject(ImportModelFile.CancellationReceipt(job, committed));
            journal.Complete(admission.Ticket, new JObject { ["status"] = "success", ["result"] = result });
            journal.Release(admission.Ticket);
            journal = new CommandResumeJournal(() => stored, value => stored = value, () => 1000);
            request["action"] = "resume";
            var resumed = journal.Admit(request, "import_model_file", new JObject());
            // Then inventory size cannot erase the inspectable saved output and cancellation fence.
            Assert.AreEqual("canceled", resumed.State);
            Assert.IsNotNull(resumed.Payload);
            JToken data = resumed.Payload["result"]["data"];
            Assert.AreEqual(path, data.Value<string>("asset_path"));
            Assert.AreEqual("registered", data.Value<string>("model_import_stage"));
            Assert.IsTrue(data.Value<bool>("source_saved"));
            Assert.AreEqual(archive["extraction_root"], data["archive_selection"]["extraction_root"]);
            Assert.AreEqual(200, data["archive_selection"].Value<int>("candidate_count"));
            Assert.IsNull(data["archive_selection"]["candidates"]);
            Assert.IsTrue(data["archive_selection"].Value<bool>("candidates_omitted"));
            Assert.AreEqual(200, ((JArray)archive["candidates"]).Count, "Receipt compaction must not alter the import job's evidence.");
            Assert.AreEqual("o retained\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n", File.ReadAllText(source));
        }

        private IEnumerator CanceledPublishedModel(bool duringImport)
        {
            // Given real model bytes, a collision, and a resumable transport invocation.
            string source = Write("triangle.obj", "o Triangle\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            byte[] original = File.ReadAllBytes(source);
            Directory.CreateDirectory(Path.Combine(project, outputRoot));
            string collision = Path.Combine(project, outputRoot, "prepared.obj");
            File.WriteAllText(collision, "existing owned output");
            const string commandName = "__local_model_cancel_receipt";
            CommandRegistry.Initialize();
            var handlers = (IDictionary)typeof(CommandRegistry).GetField("_handlers", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            object previous = handlers[commandName];
            handlers[commandName] = HandlerInfo.Cooperative(commandName, ImportModelFile.HandleCommand);
            string stored = null;
            var journal = new CommandResumeJournal(() => stored, value => stored = value, () => 1000);
            var parameters = Parameters(source);
            parameters["targetSize"] = 0;
            var request = new JObject
            {
                ["version"] = 1,
                ["invocation_id"] = Guid.NewGuid().ToString("N"),
                ["editor_session_id"] = journal.SessionId,
                ["deadline_unix_ms"] = 10000,
                ["action"] = "new",
            };
            var admission = journal.Admit(request, commandName, parameters);
            using var cancellation = new CancellationTokenSource();
            journal.BindCancellation(admission.Ticket, cancellation.Cancel);
            var hook = typeof(ImportModelFile).GetField("AfterCommitForTests", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(hook);
            bool reachedBoundary = false;
            long reservationAtCancel = 0;
            void Cancel()
            {
                reachedBoundary = true;
                reservationAtCancel = AssetDiskBudget.ReservedBytesForTests(project);
                request["action"] = "cancel";
                Assert.AreEqual("canceled", journal.Admit(request, commandName, parameters).State);
            }
            if (duringImport)
                ModelCancellationPostprocessor.Observe = imported =>
                {
                    if (!reachedBoundary && imported.Contains(outputRoot + "/prepared_1.obj"))
                        Cancel();
                };
            else
                hook.SetValue(null, (Action)(() => Cancel()));
            TransportCommandOperation operation = null;
            try
            {
                // When cancellation arrives only after bytes are committed (or inside native import).
                operation = TransportCommandDispatcher.ExecuteCommandAsync(
                    new Command
                    {
                        type = commandName,
                        @params = parameters,
                        ResumeTicket = admission.Ticket,
                    },
                    cancellation.Token
                );
                var deadline = Stopwatch.StartNew();
                while (!operation.Completion.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(15))
                    yield return null;
                // Then settlement retains a canceled fence and a reloadable publication receipt.
                Assert.IsTrue(operation.Completion.IsCompleted);
                Assert.IsTrue(reachedBoundary);
                Assert.Greater(reservationAtCancel, 0, "Cancellation must not release the active preparation.");
                Assert.Zero(AssetDiskBudget.ReservedBytesForTests(project));
                journal.Release(admission.Ticket);
                journal = new CommandResumeJournal(() => stored, value => stored = value, () => 1000);
                request["action"] = "resume";
                var resumed = journal.Admit(request, commandName, parameters);
                Assert.AreEqual("canceled", resumed.State);
                Assert.IsNull(resumed.Ticket, "The retained result must not schedule a duplicate import.");
                JObject envelope = JObject.Parse(resumed.Response(null).ToJson());
                JToken result = envelope["payload"]["result"];
                Assert.IsNotNull(result, envelope.ToString());
                Assert.IsFalse(result.Value<bool>("success"));
                JToken data = result["data"];
                Assert.IsTrue(data.Value<bool>("source_saved"));
                Assert.AreEqual("canceled", data.Value<string>("execution_status"));
                Assert.AreEqual(outputRoot + "/prepared_1.obj", data.Value<string>("asset_path"));
                Assert.AreEqual(duringImport ? "usable" : "saved", data.Value<string>("model_import_stage"));
                Assert.AreEqual("inspect_then_reimport_retained", data.Value<string>("recovery_action"));
                Assert.IsFalse(data.Value<bool>("retry_safe"));
                CollectionAssert.AreEqual(original, File.ReadAllBytes(Path.Combine(project, data.Value<string>("asset_path"))));
                CollectionAssert.AreEqual(original, File.ReadAllBytes(source));
                Assert.AreEqual("existing owned output", File.ReadAllText(collision));
                Assert.AreEqual(1, Directory.GetFiles(Path.Combine(project, outputRoot), "prepared_*.obj").Length);
            }
            finally
            {
                hook.SetValue(null, null);
                ModelCancellationPostprocessor.Observe = null;
                if (previous == null)
                    handlers.Remove(commandName);
                else
                    handlers[commandName] = previous;
                if (operation == null || operation.Completion.IsCompleted)
                    journal.Release(admission.Ticket);
            }
        }

        private sealed class BlockingReader : MemoryStream
        {
            private readonly ManualResetEventSlim entered;
            private readonly ManualResetEventSlim release;
            internal bool Closed;
            internal int Reads;

            internal BlockingReader(byte[] bytes, ManualResetEventSlim entered, ManualResetEventSlim release)
                : base(bytes, false)
            {
                this.entered = entered;
                this.release = release;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                Reads++;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new IOException("test reader was not released");
                return base.Read(buffer, offset, count);
            }

            protected override void Dispose(bool disposing)
            {
                Closed = true;
                base.Dispose(disposing);
            }
        }

        private sealed class CancelingReader : MemoryStream
        {
            private readonly CancellationTokenSource cancellation;

            internal CancelingReader(byte[] bytes, CancellationTokenSource cancellation)
                : base(bytes, false) => this.cancellation = cancellation;

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = base.Read(buffer, offset, count);
                cancellation.Cancel();
                return read;
            }
        }
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class ModelCancellationPostprocessor : AssetPostprocessor
    {
        internal static Action<string[]> Observe;

        private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom) => Observe?.Invoke(imported);
    }
}
