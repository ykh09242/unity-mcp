using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Services.AssetGen.Import
{
    /// <summary>
    /// Owns a private, same-project filesystem snapshot until main-thread publication.
    /// Prepare uses no Unity APIs. Its caller must await the worker before disposing this owner.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class LocalModelPreparation : IDisposable
    {
        private static readonly ArtifactPreparationQueue Workers = new(1);
        private readonly BundlePlan plan;
        private readonly CancellationToken token;
        private readonly string temporaryRoot;
        private (ulong, ulong, long, long)? inspectedRevision;
        private FileStream publicationPin;
        internal Action<string> AfterMoveForTests;
        private string published;
        private LocalAssetCopy copying;
        private AssetFolderScope folders;
        private bool committed;
        private bool disposed;

        private LocalModelPreparation(BundlePlan plan, string projectRoot, CancellationToken token)
        {
            this.plan = plan;
            this.token = token;
            temporaryRoot = SafePathUtility.ResolveWithinRoot(projectRoot, "Temp/MCPForUnity/LocalModels/" + Guid.NewGuid().ToString("N"));
        }

        internal static async Task<LocalModelPreparation> PrepareAsync(string source, string assetsRoot, CancellationToken token)
        {
            // Bundle size is unknown until inspection; bound metadata scans as well as copies.
            using (await Workers.AcquireAsync(long.MaxValue, token).ConfigureAwait(false))
                return await Task.Run(() => Prepare(source, assetsRoot, token), token).ConfigureAwait(false);
        }

        internal static LocalModelPreparation Prepare(string source, string assetsRoot, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string extension = Path.GetExtension(source).ToLowerInvariant();
            BundlePlan plan;
            if (extension == ".obj" || extension == ".gltf" || extension == ".glb")
                plan = ModelDependencyBundle.Plan(source, cancellationToken: token, assetsRoot: assetsRoot);
            else
            {
                long length = new FileInfo(source).Length;
                if (length <= 0 || length > AssetDownloadTransport.MaxDownloadBytes)
                    throw new IOException("Local model exceeds the 8 GiB artifact limit or is empty.");
                plan = new BundlePlan
                {
                    AssetsRoot = assetsRoot,
                    SourceRoot = Path.GetDirectoryName(source),
                    Bytes = length,
                    Limits = new BundleLimits(),
                };
                plan.Entries.Add(
                    new BundleEntry
                    {
                        RelativePath = Path.GetFileName(source),
                        AbsolutePath = source,
                        Length = length,
                    }
                );
                plan.Evidence["inspection"] = extension == ".zip" ? "archive_managed" : "not_scanned";
                plan.Evidence.Remove("inspection_scope");
                plan.Evidence["planned_file_count"] = 1;
            }

            return PreparePlan(plan, assetsRoot, token);
        }

        internal static LocalModelPreparation PreparePlan(BundlePlan plan, string assetsRoot, CancellationToken token, Action<int, string> beforeCopy = null)
        {
            string extension = Path.GetExtension(plan.Entries[0].RelativePath).ToLowerInvariant();
            var owner = new LocalModelPreparation(plan, Path.GetDirectoryName(assetsRoot), token);
            try
            {
                owner.copying = new LocalAssetCopy(Path.GetDirectoryName(assetsRoot), plan.Bytes, token);
                if (plan.Entries.Count > LocalAssetCopy.MaxPinnedOutputs)
                    owner.copying.PrioritizePins(plan.Entries.Select(e => e.Length));
                owner.copying.EnsurePrivateDirectory(owner.temporaryRoot, owner.temporaryRoot);
                for (int ordinal = 0; ordinal < plan.Entries.Count; ordinal++)
                {
                    token.ThrowIfCancellationRequested();
                    BundleEntry entry = plan.Entries[(ordinal + 1) % plan.Entries.Count]; // main last
                    string input = ModelDependencyBundle.ResolveSource(plan, entry.RelativePath);
                    string destination = SafePathUtility.ResolveWithinRoot(owner.temporaryRoot, entry.RelativePath);
                    owner.copying.EnsurePrivateDirectory(owner.temporaryRoot, Path.GetDirectoryName(destination));
                    beforeCopy?.Invoke(ordinal, destination);
                    if (File.Exists(destination + ".meta") || Directory.Exists(destination + ".meta"))
                        throw new IOException("Unowned asset metadata appeared during preparation.");
                    bool inspectable = plan.Entries.Count == 1 && entry.MetadataHash != null && extension is ".glb" or ".gltf";
                    bool pin = inspectable && Path.DirectorySeparatorChar == '\\';
                    owner.copying.Copy(input, destination, entry.Length, pin ? null : entry.MetadataHash);
                    if (inspectable)
                    {
                        if (pin)
                            owner.publicationPin = owner.copying.OpenForInspection(destination);
                        owner.inspectedRevision = FileRevision.Read(destination);
                        if (pin)
                        {
                            // Change time can remain unchanged across two writes in one
                            // clock tick. Hash the final copy under a read lease that permits
                            // the same-volume rename but prevents in-place changes.
                            byte[] actual = ModelDependencyBundle.HashBounded(plan, owner.publicationPin, entry);
                            if (!System.Linq.Enumerable.SequenceEqual(actual, entry.MetadataHash))
                                throw new IOException("Local model metadata changed after dependency inspection.");
                            owner.VerifyRevision(destination);
                        }
                    }
                }
                token.ThrowIfCancellationRequested();
                // Publication retains byte credit and a bounded set of leases, but
                // must not hold the copy slot while awaiting an Editor-thread continuation.
                owner.copying.CompleteTransfer();
                return owner;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                owner.Dispose();
                throw;
            }
            catch (Exception e)
            {
                owner.Dispose();
                string code =
                    e is BundleImportException known ? (string)known.Evidence["error_code"]
                    : e is IOException
                    && (e.Message.StartsWith("Local asset", StringComparison.Ordinal) || e.Message.StartsWith("Local model", StringComparison.Ordinal))
                        ? "dependency_source_changed"
                    : "dependency_stage_failed";
                throw new BundleImportException(
                    code,
                    "Dependency preparation failed: " + e.Message,
                    plan.Evidence,
                    e is BundleImportException failure ? (string)failure.Evidence["reference"] : null
                );
            }
        }

        // Must run on the Editor thread. No byte copying or metadata parsing occurs here.
        internal BundleStageResult Publish(string outputFolder, string requestedName)
        {
            token.ThrowIfCancellationRequested();
            string root = AssetGenPaths.ResolveOutputFolder(outputFolder, "Imported").TrimEnd('/');
            string name = string.IsNullOrWhiteSpace(requestedName) ? Path.GetFileNameWithoutExtension(plan.Entries[0].RelativePath) : requestedName;
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            name = name.Trim();
            ModelDependencyBundle.ValidatePath(plan, name);
            bool bundle = plan.Entries.Count > 1;
            string selected = null;
            for (int i = 0; i < plan.Limits.MaxNameAttempts; i++)
            {
                token.ThrowIfCancellationRequested();
                string candidate = root + "/" + name + (i == 0 ? "" : "_" + i) + (bundle ? "" : Path.GetExtension(plan.Entries[0].RelativePath));
                if (Available(candidate))
                {
                    selected = candidate;
                    break;
                }
            }
            if (selected == null)
                throw new BundleImportException(
                    "dependency_limit_exceeded",
                    "Could not allocate a fresh destination within the collision limit.",
                    plan.Evidence
                );
            foreach (BundleEntry entry in plan.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (!Available(bundle ? selected + "/" + entry.RelativePath : selected))
                    throw new BundleImportException(
                        "dependency_stage_failed",
                        "Destination identity appeared before publication; existing assets are preserved.",
                        plan.Evidence
                    );
            }

            folders = new AssetFolderScope();
            folders.EnsureFolder(root);
            token.ThrowIfCancellationRequested();
            if (!Available(selected))
                throw new BundleImportException(
                    "dependency_stage_failed",
                    "Destination identity appeared before publication; existing assets are preserved.",
                    plan.Evidence
                );
            string absolute = AssetGenPaths.ToAbsolute(selected);
            if (bundle)
            {
                copying.MoveDirectory(temporaryRoot, absolute);
            }
            else
            {
                string privatePath = SafePathUtility.ResolveWithinRoot(temporaryRoot, plan.Entries[0].RelativePath);
                VerifyRevision(privatePath);
                copying.MoveFile(privatePath, absolute);
                // A same-volume rename can change ctime, but never the volume and
                // object ID. Do not let an unrelated file inherit the worker proof.
                if (inspectedRevision.HasValue)
                {
                    try
                    {
                        AfterMoveForTests?.Invoke(absolute);
                        var moved = FileRevision.Read(absolute);
                        if (moved.HasValue && !FileRevision.SameObject(inspectedRevision.Value, moved.Value))
                            throw new IOException("The published model was replaced during the move.");
                        inspectedRevision = moved;
                    }
                    catch
                    {
                        // The path may now belong to another writer. Never remove it on rollback.
                        copying.Complete();
                        folders.Complete();
                        throw;
                    }
                }
            }
            token.ThrowIfCancellationRequested();

            string main = bundle ? selected + "/" + plan.Entries[0].RelativePath : selected;
            published = main;
            var evidence = (JObject)plan.Evidence.DeepClone();
            evidence["stage"] = "staged";
            evidence["main_asset_path"] = main;
            evidence["staged_file_count"] = plan.Entries.Count;
            evidence["staged_bytes"] = plan.Bytes;
            if (bundle)
                evidence["root_path"] = selected;
            return new BundleStageResult
            {
                MainAssetPath = main,
                BundleRoot = bundle ? selected : null,
                Evidence = evidence,
            };
        }

        private static bool Available(string path)
        {
            string absolute = AssetGenPaths.ToAbsolute(path);
            string metadata = AssetGenPaths.ToAbsolute(path + ".meta");
            return !File.Exists(absolute)
                && !Directory.Exists(absolute)
                && !File.Exists(metadata)
                && !Directory.Exists(metadata)
                && string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
        }

        internal void Commit()
        {
            token.ThrowIfCancellationRequested();
            copying.Complete();
            folders.Complete();
            committed = true;
        }

        private void VerifyRevision(string path)
        {
            if (inspectedRevision.HasValue && (FileRevision.Read(path) != inspectedRevision || new FileInfo(path).Length != plan.Entries[0].Length))
                throw new IOException("The local model changed after inspection.");
        }

        internal bool Covers(string assetPath)
        {
            // A rename itself can change ctime. Without a read lease an
            // in-place write in that interval is indistinguishable from the rename.
            if (publicationPin == null || !inspectedRevision.HasValue)
                return false;
            if (!committed || disposed || assetPath != published)
                throw new IOException("The inspected model no longer owns this publication.");
            VerifyRevision(AssetGenPaths.ToAbsolute(assetPath));
            return true;
        }

        internal Task DiscardUnpublishedAsync()
        {
            // Only private staging is transferable. Even if publication failed,
            // an already moved file or directory still needs synchronous rollback.
            if (copying == null || committed || copying.OwnsOutputDirectory || copying.MovedFile)
                return Task.CompletedTask;
            Interlocked.Exchange(ref publicationPin, null)?.Dispose();
            var owned = copying;
            copying = null;
            return Task.Run(owned.Dispose);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            publicationPin?.Dispose();
            copying?.Dispose();
            folders?.Dispose();
        }
    }
}
