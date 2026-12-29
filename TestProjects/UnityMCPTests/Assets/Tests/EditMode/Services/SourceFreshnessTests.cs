using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.SourceFreshness;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.Services
{
    public class SourceFreshnessTests
    {
        [Test]
        public void EditorProjectAndCompilerDetailsIdentifyTheSamePackage()
        {
            var project = CompilationPipelineCompat.GetProjects().Single(p => p.name == "MCPForUnity.Editor");
            var assembly = CompilationPipelineCompat.EditorAssembliesWithCompilerDetails().Single(a => a.name == project.name);
            Assert.AreEqual(Path.GetFullPath(assembly.outputPath), Path.GetFullPath(project.outputPath));
            Assert.IsTrue(CompilationPipelineCompat.Sources(project).Any(path => Path.GetFileName(path) == "SourceFreshnessService.cs"));
            CollectionAssert.Contains(CompilationPipelineCompat.ReferenceNames(project).ToArray(), "MCPForUnity.Runtime");
            CollectionAssert.Contains(project.defines, "UNITY_EDITOR");
        }

        [Test]
        public void TwoPassDigestMatchesCanonicalManifestAcrossBufferBoundaries()
        {
            var scope = new SourceScope("synthetic-source-root", "session", "context");
            scope.Roots.Clear();
            int reads = 0;
            scope.FileSystem = new SourceFileSystem
            {
                FileExists = _ => false,
                Attributes = _ => FileAttributes.Normal,
                Open = path =>
                {
                    reads++;
                    return new MemoryStream(Encoding.UTF8.GetBytes(Path.GetFileName(path)));
                },
            };
            SourceSnapshot Capture() => SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
            Assert.AreEqual(SourceSnapshot.Hash(""), Capture().SourceDigest);

            string[] names = { "A", "a", new string('b', 68000), "스크립트/📦.cs", "한글" };
            for (int i = names.Length - 1; i >= 0; i--)
                scope.Inputs[names[i]] = Path.Combine(scope.ProjectRoot, i % 2 == 0 ? "Shared.cs" : "Other.cs");
            Array.Sort(names, StringComparer.Ordinal);
            string[] rows = Array.ConvertAll(names, name => name + "\0" + SourceSnapshot.Hash(Path.GetFileName(scope.Inputs[name])));
            var sample = Capture();
            Assert.IsTrue(sample.Complete);
            Assert.AreEqual(4, reads, "Each distinct file must be reopened on the second pass.");
            Assert.AreEqual(names.Length, sample.FileCount);
            Assert.AreEqual(SourceSnapshot.Hash(string.Join("\n", rows)), sample.SourceDigest);
        }

        [TestCase("Temp")]
        [TestCase("Library")]
        [TestCase("obj")]
        [TestCase("Scripts")]
        [TestCase("bin")]
        [TestCase("logs")]
        [TestCase("node_modules")]
        [TestCase("temp")]
        [TestCase("Resources/GameData")]
        public void ExistingNestedDirectoryParticipatesInSnapshot(string name)
        {
            var root = Path.Combine(Path.GetTempPath(), "mcp-test8-" + Guid.NewGuid().ToString("N"));
            var dir = Path.Combine(root, "Assets", name);
            Directory.CreateDirectory(dir);
            try
            {
                var scope = new SourceScope(root, "session", "context");
                var first = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                File.WriteAllText(Path.Combine(dir, "New.cs"), "class A {}");
                var second = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                Assert.IsTrue(first.Complete && second.Complete);
                Assert.AreNotEqual(first.Token, second.Token);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [Test]
        public void NativeEnumerationReusesEntryTypesButChecksLinksAndContentsOnBothPasses()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            string nested = Path.Combine(root, "Assets", "Nested");
            Directory.CreateDirectory(nested);
            try
            {
                string path = Path.Combine(nested, "Selected.cs");
                File.WriteAllText(path, "first");
                File.WriteAllText(Path.Combine(nested, "Unrelated.txt"), "ignored");
                var scope = new SourceScope(root, "session", "context");
                int reads = 0,
                    checks = 0;
                scope.FileSystem.DirectoryExists = directory =>
                {
                    Assert.AreEqual(root, Path.GetDirectoryName(directory), "Only top-level roots require a separate lookup.");
                    return Directory.Exists(directory);
                };
                scope.FileSystem.Attributes = item =>
                {
                    if (item == path)
                        checks++;
                    return File.GetAttributes(item);
                };
                scope.FileSystem.Open = item =>
                {
                    Assert.AreEqual(path, item);
                    return new MemoryStream(new byte[] { (byte)++reads });
                };
                var observed = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                Assert.AreEqual(2, checks);
                Assert.AreEqual(2, reads);
                Assert.AreEqual(1, observed.FileCount);
                CollectionAssert.Contains(observed.Reasons, "inputs_changed_during_scan");
                Assert.IsFalse(observed.Complete);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [TestCase("discovery")]
        [TestCase("root")]
        [TestCase("input")]
        [TestCase("environment")]
        [TestCase("project")]
        public void ExcludedInputsAreRejectedBeforeAnyFileSystemAccess(string route)
        {
            // A purely synthetic filesystem: never create or inspect excluded paths on disk.
            string root = Path.GetFullPath("synthetic-source-root");
            string resources = Path.Combine(root, "Assets", "Resources");
            string excluded = Path.Combine(resources, ".env.d");
            string allowed = Path.Combine(resources, "Allowed.cs");
            void Access(string path)
            {
                if (
                    path.StartsWith(excluded, StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(path).StartsWith(".env", StringComparison.OrdinalIgnoreCase)
                )
                    Assert.Fail("Excluded input received a filesystem operation.");
            }
            var scope = new SourceScope(route == "project" ? excluded : root, "session", "context");
            scope.Roots.Clear();
            scope.FileSystem = new SourceFileSystem
            {
                DirectoryExists = path =>
                {
                    Access(path);
                    return path == resources;
                },
                FileExists = path =>
                {
                    Access(path);
                    return false;
                },
                Attributes = path =>
                {
                    Access(path);
                    return FileAttributes.Normal;
                },
                Entries = path =>
                {
                    Access(path);
                    return new[] { excluded, allowed };
                },
                Open = path =>
                {
                    Access(path);
                    return new MemoryStream(new byte[] { 1 });
                },
            };
            if (route == "discovery")
                scope.Roots["Assets/Resources"] = resources;
            else if (route == "root")
                scope.Roots["alias"] = excluded;
            else if (route != "project")
                scope.Inputs["alias"] = route == "input" ? Path.Combine(excluded, "Input.cs") : Path.Combine(root, ".env.local");
            var snapshot = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
            bool explicitInput = route == "input" || route == "environment";
            Assert.AreEqual(!explicitInput, snapshot.Complete);
            CollectionAssert.AreEqual(explicitInput ? new[] { "excluded_compilation_input" } : Array.Empty<string>(), snapshot.Reasons);
            Assert.AreEqual(route == "discovery" ? 1 : 0, snapshot.FileCount);
        }

        [Test]
        public void ChangedOrIncompleteSourceCannotInheritAnEarlierCompilationFailure()
        {
            var ledger = new SourceFreshnessLedger("project", "session");
            ledger.BeginCompilation(Compilation().CompileId, Snapshot(), "domain");
            Assert.AreEqual("compile_failed", ledger.ObserveCompilation(Snapshot(), Compilation("failed")).Status);
            Assert.AreEqual("changed", ledger.ObserveCompilation(Snapshot("fixed"), Compilation("failed")).Status);
            Assert.AreEqual("incomplete", ledger.ObserveCompilation(Snapshot(complete: false), Compilation("failed")).Status);
            ledger.BeginCompilation(Compilation().CompileId, Snapshot("fixed"), "domain");
            Assert.AreEqual("observed_current", ledger.ObserveCompilation(Snapshot("fixed"), Compilation()).Status);
        }

        [Test]
        public void SourceObservationExposesTheCapturedUnityVersion()
        {
            var scope = SourceFreshnessService.CaptureScope();
            scope.Roots.Clear();
            scope.Inputs.Clear();
            scope.FileSystem = new SourceFileSystem { FileExists = _ => false };
            var snapshot = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
            var observation = new FreshnessObservation { Snapshot = snapshot };
            Assert.AreEqual(UnityEngine.Application.unityVersion, (string)observation.ToJson("p", "s")["unity_version"]);
        }

        [TestCase("all", "request")]
        [TestCase("scripts", "none")]
        public void CleanCompilationRefusesAnAmbiguousImportOrNonCompilationRequest(string scope, string compile)
        {
            var response = JObject.FromObject(
                RefreshUnity
                    .HandleCommand(
                        new JObject
                        {
                            ["scope"] = scope,
                            ["compile"] = compile,
                            ["force_recompile"] = true,
                        }
                    )
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.IsFalse((bool)response["success"]);
            StringAssert.Contains("force_recompile", (string)response["error"]);
        }

        [TestCase(25)]
        [TestCase(135)]
        [TestCase(150)]
        public void CompilerStringsBoundDistinctCharactersAndPreserveOccurrences(int assemblies)
        {
            var table = new SourceFreshnessService.CompilerStrings();
            var repeated = new string('x', 50000);
            for (int i = 0; i < assemblies; i++)
                Assert.IsTrue(table.Admit(new[] { repeated, "b", "a", repeated }));
            CollectionAssert.AreEqual(new[] { "a", "b", repeated }, table.EncodeTable().ToObject<string[]>());
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 2 }, table.Encode(new[] { repeated, "a", repeated, "b" }).ToObject<int[]>());
            Assert.IsFalse(table.Admit(new[] { new string('y', 4194304) }));
        }

        [Test]
        public void CompilerStringsLimitRepeatedEntries()
        {
            var strings = new SourceFreshnessService.CompilerStrings();
            Assert.IsTrue(strings.Admit(System.Linq.Enumerable.Repeat("SHARED", 100000)));
            Assert.IsFalse(strings.Admit(new[] { "SHARED" }));
        }

        [Test]
        public void UnityCompilationContextDoesNotInvokeUnsupportedCompilerOptionGetters()
        {
            var scope = SourceFreshnessService.CaptureScope();
            StringAssert.Contains("LanguageVersion", scope.Context);
            StringAssert.DoesNotContain("EmitReferenceAssembly", scope.Context);
            CollectionAssert.DoesNotContain(scope.Reasons, "compiler_options_unavailable");
        }

        [Test]
        public void ContentAndMembershipChangesInvalidateTheSnapshotDespiteUnchangedTimestamps()
        {
            string root = Path.Combine(Path.GetTempPath(), "mcp-freshness-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "Assets"));
            try
            {
                string file = Path.Combine(root, "Assets/A.cs");
                File.WriteAllText(file, "class A { const int Value = 1; }");
                var scope = new SourceScope(root, "session", "context");
                var first = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                var again = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                Assert.IsTrue(first.Complete);
                Assert.AreEqual(first.Token, again.Token);
                var time = File.GetLastWriteTimeUtc(file);
                File.WriteAllText(file, "class A { const int Value = 2; }");
                File.SetLastWriteTimeUtc(file, time);
                var edited = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                Assert.AreNotEqual(first.Token, edited.Token);
                File.Move(file, Path.Combine(root, "Assets/B.cs"));
                var renamed = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                Assert.AreNotEqual(edited.Token, renamed.Token);
                File.Delete(Path.Combine(root, "Assets/B.cs"));
                var deleted = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                Assert.AreNotEqual(renamed.Token, deleted.Token);
                File.WriteAllText(file, "class A { const int Value = 1; }");
                Assert.AreEqual(first.Token, (SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult()).Token);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [TestCase("Assets/A.asmdef")]
        [TestCase("Assets/A.asmref")]
        [TestCase("Assets/csc.rsp")]
        [TestCase("Packages/manifest.json")]
        [TestCase("ProjectSettings/ProjectSettings.asset")]
        [TestCase(".editorconfig")]
        public void CompilerConfigurationAndPackageInputsParticipateInIdentity(string relative)
        {
            string root = Path.Combine(Path.GetTempPath(), "mcp-context-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            try
            {
                File.WriteAllText(path, "one");
                var scope = new SourceScope(root, "session", "defines=A");
                var before = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                File.WriteAllText(path, "two");
                var after = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                Assert.AreNotEqual(before.Token, after.Token);
                var changedDefines = SourceSnapshotCollector
                    .CaptureAsync(new SourceScope(root, "session", "defines=B"), CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                Assert.AreNotEqual(after.Token, changedDefines.Token);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [Test]
        public void IncompleteScanAndCancellationNeverProduceACompleteSnapshot()
        {
            string root = Path.Combine(Path.GetTempPath(), "mcp-bounds-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "Assets"));
            try
            {
                File.WriteAllText(Path.Combine(root, "Assets/A.cs"), new string('a', 100));
                var scope = new SourceScope(root, "session", "context") { MaxBytes = 16 };
                var snapshot = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
                Assert.IsFalse(snapshot.Complete);
                CollectionAssert.Contains(snapshot.Reasons, "input_limit");
                var cancellation = new CancellationToken(true);
                Assert.Throws<TaskCanceledException>(() => SourceSnapshotCollector.CaptureAsync(scope, cancellation).GetAwaiter().GetResult());
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [Test]
        public void MetadataLimitedScopeReportsIncompleteWithoutFileSystemAccess()
        {
            string root = Path.GetFullPath("synthetic-source-root");
            T UnexpectedAccess<T>(string path) => throw new AssertionException($"Unexpected filesystem access: {path}");
            var scope = new SourceScope(root, "session", "metadata_limit")
            {
                FileSystem = new SourceFileSystem
                {
                    DirectoryExists = UnexpectedAccess<bool>,
                    FileExists = UnexpectedAccess<bool>,
                    Entries = UnexpectedAccess<System.Collections.Generic.IEnumerable<string>>,
                    Attributes = UnexpectedAccess<FileAttributes>,
                    Open = UnexpectedAccess<Stream>,
                },
            };
            scope.Reasons.Add("metadata_limit");

            var snapshot = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();

            Assert.IsFalse(snapshot.Complete);
            CollectionAssert.AreEqual(new[] { "metadata_limit" }, snapshot.Reasons);
            Assert.AreEqual(0, snapshot.FileCount);
            Assert.AreEqual(0, snapshot.InputBytes);
            Assert.AreEqual(SourceSnapshot.Hash(""), snapshot.SourceDigest);
            Assert.AreEqual(SourceSnapshot.Hash(root.Replace('\\', '/')), snapshot.ProjectId);
            Assert.AreEqual("session", snapshot.SessionId);
            Assert.AreEqual(SourceSnapshot.Hash("metadata_limit"), snapshot.ContextDigest);
        }

        [Test]
        public void OrdinarySidecarsDoNotConsumeTheInputBudgetButPluginMetadataDoes()
        {
            var root = Path.GetFullPath("synthetic-source-root");
            var assets = Path.Combine(root, "Assets");
            var scope = new SourceScope(root, "session", "context");
            scope.Roots.Clear();
            scope.Roots["Assets"] = assets;
            byte import = 1;
            int opens = 0;
            System.Collections.Generic.IEnumerable<string> Entries(string parent)
            {
                for (int i = 0; i <= 100000; i++)
                    yield return Path.Combine(parent, i + ".png.meta");
                yield return Path.Combine(parent, "Example.dll.meta");
                yield return Path.Combine(parent, "Example.androidlib.meta");
            }
            scope.FileSystem = new SourceFileSystem
            {
                DirectoryExists = path => path == assets,
                FileExists = _ => false,
                Entries = Entries,
                Attributes = _ => FileAttributes.Normal,
                Open = path =>
                {
                    opens++;
                    return new MemoryStream(new[] { import });
                },
            };
            SourceSnapshot Capture() => SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
            var first = Capture();
            import++;
            var second = Capture();
            Assert.IsTrue(first.Complete && second.Complete);
            Assert.AreEqual(8, opens, "Two sidecars, two scans per observation, two observations.");
            Assert.AreNotEqual(first.Token, second.Token);
        }

        [Test]
        public void OnlyDiscoveredNativeBinariesAreExemptAndSameLengthChangesAreDetected()
        {
            var root = Path.GetFullPath("synthetic-source-root");
            var assets = Path.Combine(root, "Assets");
            var library = Path.Combine(assets, "Example.dll");
            var scope = new SourceScope(root, "session", "context") { MaxBytes = 512 };
            scope.Roots.Clear();
            scope.Roots["Assets"] = assets;
            var pe = new byte[4096];
            void Write(int offset, int value) => BitConverter.GetBytes(value).CopyTo(pe, offset);
            Write(0, 0x5a4d);
            Write(60, 128);
            Write(128, 0x4550);
            Write(134, 1);
            Write(148, 240 | (0x2000 << 16));
            Write(152, 0x20b);
            Write(260, 16);
            int opens = 0;
            scope.FileSystem = new SourceFileSystem
            {
                DirectoryExists = path => path == assets,
                FileExists = _ => false,
                Entries = _ => new[] { library },
                Attributes = _ => FileAttributes.Normal,
                Open = path => path == library ? new MemoryStream(pe) : new MemoryStream(new[] { (byte)++opens }),
            };
            SourceSnapshot Capture() => SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();
            Assert.IsTrue(Capture().Complete);
            string script = Path.Combine(assets, "A.cs");
            scope.MaxFiles = 1;
            scope.FileSystem.Open = path => path == library ? new MemoryStream(pe) : new MemoryStream(new byte[] { 1 });
            foreach (var paths in new[] { new[] { script, library }, new[] { library, script } })
            {
                scope.FileSystem.Entries = _ => paths;
                var sample = Capture();
                Assert.IsTrue(sample.Complete);
                Assert.AreEqual(1, sample.FileCount);
            }
            scope.FileSystem.Entries = _ => new[] { library };
            scope.FileSystem.Open = path => path == library ? new MemoryStream(pe) : new MemoryStream(new[] { (byte)++opens });
            scope.MaxFiles = 100000;
            scope.Inputs["compiler-input/native"] = library;
            CollectionAssert.Contains(Capture().Reasons, "input_limit");
            scope.Inputs.Clear();
            Write(376, 1);
            CollectionAssert.Contains(Capture().Reasons, "input_limit");
            Write(376, 0);
            scope.Inputs["compiler-input/script"] = Path.Combine(assets, "A.cs");
            CollectionAssert.Contains(Capture().Reasons, "inputs_changed_during_scan");
        }

        [TestCase(0, 0, 0, true)]
        [TestCase(0, 3, 0, false)]
        [TestCase(2, 1, 4, true)]
        [TestCase(4, 0, 4, true)]
        [TestCase(2, 2, 4, true)]
        [TestCase(4, 3, 4, false)]
        [TestCase(2, 5, 4, false)]
        [TestCase(1, 65541, 65537, false)]
        public void ByteBudgetCountsScannedBytesAndOnlyHashesCompleteFiles(int firstLength, int secondLength, int budget, bool complete)
        {
            string root = Path.GetFullPath("synthetic-source-root");
            string firstPath = Path.Combine(root, "A.cs");
            string firstText = new string('a', firstLength);
            string secondText = new string('b', secondLength);
            byte[] first = Encoding.ASCII.GetBytes(firstText);
            byte[] second = Encoding.ASCII.GetBytes(secondText);
            long scanned = 0;
            var scope = new SourceScope(root, "session", "context")
            {
                MaxBytes = budget,
                FileSystem = new SourceFileSystem
                {
                    FileExists = _ => false,
                    Attributes = _ => FileAttributes.Normal,
                    Open = path => new ScanStream(path == firstPath ? first : second, size => scanned += size),
                },
            };
            scope.Roots.Clear();
            scope.Inputs["A.cs"] = firstPath;
            scope.Inputs["Alias.cs"] = firstPath;
            scope.Inputs["B.cs"] = Path.Combine(root, "B.cs");

            var snapshot = SourceSnapshotCollector.CaptureAsync(scope, CancellationToken.None).GetAwaiter().GetResult();

            long expectedBytes = Math.Min(firstLength + secondLength, budget);
            Assert.AreEqual(expectedBytes, snapshot.InputBytes);
            Assert.AreEqual(2L * (expectedBytes + (complete ? 0 : 1)), scanned, "Each scan may consume one extra byte to detect remaining input.");
            Assert.AreEqual(complete, snapshot.Complete);
            CollectionAssert.AreEqual(complete ? Array.Empty<string>() : new[] { "input_limit" }, snapshot.Reasons);
            Assert.AreEqual(complete ? 3 : 2, snapshot.FileCount);
            string firstHash = SourceSnapshot.Hash(firstText);
            string source = $"A.cs\0{firstHash}\nAlias.cs\0{firstHash}";
            if (complete)
                source += "\nB.cs\0" + SourceSnapshot.Hash(secondText);
            Assert.AreEqual(SourceSnapshot.Hash(source), snapshot.SourceDigest);
        }

        private sealed class ScanStream : MemoryStream
        {
            private readonly Action<long> _recordBytes;

            internal ScanStream(byte[] data, Action<long> recordBytes)
                : base(data)
            {
                _recordBytes = recordBytes;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _recordBytes(Position);
                base.Dispose(disposing);
            }
        }

        [Test]
        public void TruncatedAndUnmanagedOutputsReportUnknownIdentity()
        {
            string path = Path.GetTempFileName();
            try
            {
                string assemblyPath = UnityAssembliesCompat.GetAssemblyPath(typeof(SourceFreshnessTests).Assembly);
                byte[] image = File.ReadAllBytes(assemblyPath);
                int pe = BitConverter.ToInt32(image, 0x3c);
                int directories = pe + 24 + (BitConverter.ToUInt16(image, pe + 24) == 0x10b ? 96 : 112);
                using (var output = File.Create(path))
                    output.Write(image, 0, directories);
                Assert.IsNull(AssemblyIdentity.ReadModuleId(path));
                Array.Clear(image, directories + 14 * 8, 8);
                File.WriteAllBytes(path, image);
                Assert.IsNull(AssemblyIdentity.ReadModuleId(path));
                Assert.IsNotNull(AssemblyIdentity.ReadModuleId(assemblyPath));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void OutputIdentityReaderMatchesLoadedMetadataWithoutLoadingTheOutput()
        {
            var assembly = typeof(SourceFreshnessTests).Assembly;
            int count = UnityAssembliesCompat.GetLoadedAssemblies().Length;
            Assert.AreEqual(
                assembly.ManifestModule.ModuleVersionId.ToString("N"),
                AssemblyIdentity.ReadModuleId(UnityAssembliesCompat.GetAssemblyPath(assembly))
            );
            Assert.AreEqual(count, UnityAssembliesCompat.GetLoadedAssemblies().Length);
            Assert.IsNull(AssemblyIdentity.ReadModuleId("missing-output.dll"));
        }

        internal static SourceSnapshot Snapshot(string source = "source", bool complete = true) =>
            new SourceSnapshot("project", "session", source, "context", complete, complete ? Array.Empty<string>() : new[] { "input_limit" }, 1, 10);

        internal static CompileObservation Compilation(string outcome = "success", bool loaded = true) =>
            new CompileObservation
            {
                CompileId = "11111111111111111111111111111111",
                Generation = 1,
                Outcome = outcome,
                Complete = true,
                Attributed = true,
                Finished = true,
                AssemblyCount = 1,
                ReloadObserved = loaded,
                Assemblies = new[] { new AssemblyIdentity("A", "abc", loaded ? "abc" : "old") },
            };

        [TestCase("abc", "abc")]
        [TestCase("bbb", "bbb")]
        [TestCase("bbb", "abc")]
        public void NoOpRequiresMatchingVerifiedOutputSet(string disk, string loaded)
        {
            var s = Snapshot();
            var ledger = new SourceFreshnessLedger("project", "session");
            var a = Compilation();
            ledger.BeginCompilation(a.CompileId, s, "A");
            ledger.ObserveCompilation(s, a);
            ledger.Invalidate("compilation_started");
            ledger = new SourceFreshnessLedger("project", "session", ledger.Encode());
            var b = Compilation("unknown");
            b.CompileId = new string('2', 32);
            b.Generation = 3;
            b.AssemblyCount = 0;
            b.Reason = "no_assembly_compilation";
            b.ReloadObserved = false;
            b.Assemblies = new[] { new AssemblyIdentity("A", disk, loaded) };
            ledger.BeginCompilation(b.CompileId, s, "B");
            var result = ledger.ObserveCompilation(s, b);
            bool same = disk == "abc" && loaded == "abc";
            Assert.AreEqual(same, ledger.CheckAdmission(s.Token));
            Assert.AreEqual(same ? "observed_current" : "incomplete", result.Status);
            b.Assemblies = new[] { new AssemblyIdentity("A", "abc", "abc"), new AssemblyIdentity("B", "bbb", "bbb") };
            Assert.AreEqual("incomplete", ledger.ObserveCompilation(s, b).Status);
        }

        [Test]
        public void ReplayingTheSameSuccessCannotBlessDifferentOutput()
        {
            var ledger = new SourceFreshnessLedger("project", "session");
            var s = Snapshot();
            var a = Compilation();
            ledger.BeginCompilation(a.CompileId, s, "A");
            Assert.AreEqual("observed_current", ledger.ObserveCompilation(s, a).Status);
            ledger = new SourceFreshnessLedger("project", "session", ledger.Encode());
            a.Assemblies = new[] { new AssemblyIdentity("A", "bbb", "bbb") };
            Assert.AreEqual("incomplete", ledger.ObserveCompilation(s, a).Status);
            Assert.IsFalse(ledger.CheckAdmission(s.Token));
            a.Generation++;
            a.CompileId = new string('3', 32);
            ledger.BeginCompilation(a.CompileId, s, "B");
            Assert.AreEqual("observed_current", ledger.ObserveCompilation(s, a).Status);
        }

        [Test]
        public void FailedSuccessorDoesNotChangeRequestedCompilationOutcome()
        {
            var ledger = new SourceFreshnessLedger("project", "session");
            var f = Compilation("failed");
            var s = Snapshot();
            ledger.BeginCompilation(f.CompileId, s, "A");
            Assert.AreEqual("compile_failed", ledger.ObserveCompilation(s, f).Status);
            f.Complete = false;
            f.Reason = "later_compilation_observed";
            Assert.AreEqual("incomplete", ledger.ObserveCompilation(s, f).Status);
        }

        [Test]
        public void LaterInvalidationWinsOverPendingIdentityCapture()
        {
            var ledger = new SourceFreshnessLedger("project", "session");
            ledger.BeginCompilation(Compilation().CompileId, Snapshot(), "domain");
            var started = ledger.Observation;
            ledger.Invalidate("compilation_started");
            var invalidated = ledger.Observation;
            Assert.AreSame(invalidated, ledger.ObserveIfUnchanged(started, Snapshot(), Compilation()));
            Assert.IsFalse(ledger.CheckAdmission(Snapshot().Token));
            ledger.BeginCompilation(Compilation().CompileId, Snapshot(), "next");
            var next = ledger.Observation;
            Assert.AreSame(next, ledger.ObserveIfUnchanged(started, Snapshot(), Compilation()));
            Assert.AreEqual("observed_current", ledger.ObserveIfUnchanged(next, Snapshot(), Compilation()).Status);
        }

        [Test]
        public void CurrentRequiresStableInputsAttributedCompilationAndMatchingLoadedOutputs()
        {
            var ledger = new SourceFreshnessLedger("project", "session");
            Assert.AreEqual("incomplete", ledger.ObserveSnapshot(Snapshot()).Status);
            ledger.BeginCompilation(Compilation().CompileId, Snapshot(), "domain");
            Assert.AreEqual("pending", ledger.Observation.Status);
            Assert.AreEqual("observed_current", ledger.ObserveCompilation(Snapshot(), Compilation()).Status);
            Assert.IsTrue(ledger.CheckAdmission(Snapshot().Token));
            Assert.IsFalse(ledger.CheckAdmission("foreign"));
            Assert.AreEqual("changed", ledger.ObserveSnapshot(Snapshot("changed")).Status);
            Assert.IsFalse(ledger.CheckAdmission(Snapshot().Token));
        }

        [TestCase("failed", true, true, "compile_failed")]
        [TestCase("success", false, true, "pending")]
        [TestCase("success", true, false, "incomplete")]
        [TestCase("unknown", true, true, "incomplete")]
        public void MissingCompileLoadOrScanEvidenceCannotCertifyCurrent(string outcome, bool loaded, bool complete, string expected)
        {
            var ledger = new SourceFreshnessLedger("project", "session");
            ledger.BeginCompilation(Compilation().CompileId, Snapshot(), "domain");
            Assert.AreEqual(expected, ledger.ObserveCompilation(Snapshot(complete: complete), Compilation(outcome, loaded)).Status);
        }

        [Test]
        public void CanceledBeeAndMismatchedLoadedOutputCannotReuseOldSuccess()
        {
            var ledger = new SourceFreshnessLedger("project", "session");
            ledger.BeginCompilation(Compilation().CompileId, Snapshot(), "domain");
            var canceled = Compilation();
            canceled.Complete = false;
            canceled.Reason = "compilation_canceled";
            Assert.AreEqual("incomplete", ledger.ObserveCompilation(Snapshot(), canceled).Status);
            var mismatched = Compilation();
            mismatched.Assemblies = new[] { new AssemblyIdentity("A", "new", "old") };
            Assert.AreEqual("incomplete", ledger.ObserveCompilation(Snapshot(), mismatched).Status);
        }

        [Test]
        public void NoOpCompilationNeedsPriorCurrentEvidenceAndCannotCreateAColdBaseline()
        {
            var ledger = new SourceFreshnessLedger("project", "session");
            ledger.BeginCompilation(Compilation().CompileId, Snapshot(), "domain");
            var noOp = Compilation("unknown");
            noOp.AssemblyCount = 0;
            noOp.Reason = "no_assembly_compilation";
            Assert.AreEqual("incomplete", ledger.ObserveCompilation(Snapshot(), noOp).Status);
            ledger.ObserveCompilation(Snapshot(), Compilation());
            ledger.BeginCompilation(Compilation().CompileId, Snapshot(), "domain");
            Assert.AreEqual("observed_current", ledger.ObserveCompilation(Snapshot(), noOp).Status);
            ledger.BeginCompilation(Compilation().CompileId, Snapshot("changed"), "domain");
            Assert.AreEqual("incomplete", ledger.ObserveCompilation(Snapshot("changed"), noOp).Status);
        }

        [Test]
        public void CompileInspectionDoesNotConfuseMissingSourceEvidenceWithReadiness()
        {
            var response = JObject.FromObject(
                GetCompileJob.HandleCommand(new JObject { ["compile_id"] = "ffffffffffffffffffffffffffffffff" }).GetAwaiter().GetResult()
            );
            var freshness = response["source_freshness"];
            Assert.IsNotNull(freshness, "Compilation inspection must separately report the source evidence, including its absence.");
            Assert.AreEqual("unity-mcp/source_freshness@1", (string)freshness["schema"]);
            Assert.AreNotEqual("observed_current", (string)freshness["status"]);
            Assert.AreEqual(false, (bool)freshness["source_revision_confirmed"]);
        }
    }
}
