using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Editor.Services.AssetGen.Import;
using MCPForUnity.Editor.Services.AssetGen.Providers;
using MCPForUnity.Runtime.Helpers;

namespace MCPForUnity.Editor.Services.AssetGen
{
    /// <summary>Owned, validated staging output. Workers never access Unity or publish into Assets.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class PreparedArtifact : IDisposable
    {
        private static readonly ArtifactPreparationQueue Workers = new();
        internal const int BackgroundThreshold = 256 * 1024;
        internal static Action<string> DeleteStageOverrideForTests = null;
        private readonly string root;
        private string path;
        private FileStream stream;
        private AssetDiskBudget.Lease lease;
        internal string Extension { get; private set; }
        internal string Hash { get; private set; }
        internal long Length { get; private set; }

        private PreparedArtifact(string root) => this.root = root;

        internal static async Task<PreparedArtifact> CreateAsync(
            HttpResult input,
            string root,
            string kind,
            string provider,
            string extension,
            string declaredExtension,
            CancellationToken token
        )
        {
            using (input)
            {
                long bytes = input.DownloadedFile?.Length ?? input.Body?.LongLength ?? long.MaxValue;
                if (bytes <= 0 || bytes > AssetDownloadTransport.MaxDownloadBytes)
                    throw new IOException("Provider artifact exceeds the 8 GiB limit or has changed length.");
                using (await Workers.AcquireAsync(bytes, token).ConfigureAwait(false))
                {
                    AssetDiskBudget.Lease reservation = await AssetDiskBudget.ReserveDownloadAsync(root, bytes, token).ConfigureAwait(false);
                    // Do not pass cancellation to Task.Run: the delegate owns cleanup even if canceled before dispatch.
                    return await Task.Run(() => CreateReserved(input, root, kind, provider, extension, declaredExtension, reservation, token))
                        .ConfigureAwait(false);
                }
            }
        }

        private static PreparedArtifact Create(
            HttpResult input,
            string root,
            string kind,
            string provider,
            string extension,
            string declaredExtension,
            CancellationToken token
        )
        {
            long bytes = input.DownloadedFile?.Length ?? input.Body?.LongLength ?? long.MaxValue;
            if (bytes <= 0 || bytes > AssetDownloadTransport.MaxDownloadBytes)
                throw new IOException("Provider artifact exceeds the 8 GiB limit or has changed length.");
            AssetDiskBudget.Lease reservation = AssetDiskBudget.ReserveDownloadAsync(root, bytes, token).GetAwaiter().GetResult();
            return CreateReserved(input, root, kind, provider, extension, declaredExtension, reservation, token);
        }

        private static PreparedArtifact CreateReserved(
            HttpResult input,
            string root,
            string kind,
            string provider,
            string extension,
            string declaredExtension,
            AssetDiskBudget.Lease reservation,
            CancellationToken token
        )
        {
            var result = new PreparedArtifact(root) { lease = reservation };
            try
            {
                token.ThrowIfCancellationRequested();
                using var memory = input.DownloadedFile == null ? new MemoryStream(input.Body, false) : null;
                Stream source = input.DownloadedFile?.Rewind() ?? memory;
                result.Length = source.Length;
                if (result.Length <= 0 || result.Length > AssetDownloadTransport.MaxDownloadBytes)
                    throw new IOException("Provider artifact exceeds the 8 GiB limit or has changed length.");
                // Mutable byte-array inputs cannot lend admission to a later copy.
                bool inspectCopy = kind == "model" && memory != null;
                if (!inspectCopy)
                    result.Extension = DetectExtension(source, kind, provider, extension, declaredExtension, token);
                string directory = SafePathUtility.ResolveWithinRoot(root, "Temp/McpAssetPublication");
                Directory.CreateDirectory(directory);
                string stage = SafePathUtility.ResolveWithinRoot(root, Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part"));
                AssetDiskBudget.Ownership.RequireDirectory(directory);
                result.stream = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024);
                result.path = stage;
                reservation.BindStage(stage);
                SafePathUtility.ResolveWithinRoot(root, result.path);
                var buffer = new byte[64 * 1024];
                // The download owns an exclusive handle and exposes only read access.
                // Carry its digest through the byte-for-byte copy; mutable Body inputs still hash here.
                string ownedHash = input.DownloadedFile?.Sha256;
                using var sha = ownedHash == null ? new ArtifactDigest() : null;
                long copied = 0;
                int read;
                source.Position = 0;
                while ((read = source.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (read > result.Length - copied)
                        throw new IOException("Provider artifact changed length during preparation.");
                    result.stream.Write(buffer, 0, read);
                    reservation.RecordWritten(read);
                    sha?.Append(buffer, read);
                    copied += read;
                }
                if (copied != result.Length)
                    throw new IOException("Provider artifact ended during preparation.");
                result.Hash = ownedHash ?? sha.FinishHex();
                result.stream.Flush();
                if (inspectCopy)
                    result.Extension = DetectExtension(result.stream, kind, provider, extension, declaredExtension, token);
                token.ThrowIfCancellationRequested();
                reservation.CompleteTransfer();
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        internal static string DetectExtension(
            Stream input,
            string kind,
            string provider,
            string extension,
            string declaredExtension,
            CancellationToken token = default
        )
        {
            input.Position = 0;
            var header = new byte[(int)Math.Min(16, input.Length)];
            int count = 0;
            while (count < header.Length)
            {
                int read = input.Read(header, count, header.Length - count);
                if (read == 0)
                    throw new EndOfStreamException();
                count += read;
            }
            string chosen = string.IsNullOrEmpty(declaredExtension) ? extension : declaredExtension;
            string ext = string.IsNullOrEmpty(chosen) ? "bin" : chosen.TrimStart('.').ToLowerInvariant();
            if (!AssetGenJobManager.IsAllowedResultExtension(kind, ext))
                throw new IOException($"provider returned a disallowed file type '.{ext}'");
            if (kind == "image")
            {
                string actual = ImageResultFormat.FromBytes(header);
                if (actual == "webp")
                    throw new IOException("Provider returned WebP, which this Unity image importer does not support. Choose a PNG/JPEG model.");
                if (actual == null)
                    throw new IOException("Provider image does not contain a supported PNG/JPEG signature.");
                ext = actual;
                new ImageAdmission().Inspect(input, input.Length, ext, token: token);
            }
            if (kind == "model" && string.Equals(provider, "tripo", StringComparison.OrdinalIgnoreCase))
                ext = TripoAdapter.ValidateModelStream(input, declaredExtension);
            if (kind == "model" && (ext == "glb" || ext == "gltf"))
            {
                input.Position = 0;
                ModelMetadataAdmission.Inspect(input, input.Length, "." + ext, new ImageAdmission(), cancellationToken: token);
            }
            input.Position = 0;
            return ext;
        }

        internal void Publish(string destination)
        {
            SafePathUtility.ResolveWithinRoot(root, path);
            SafePathUtility.ResolveWithinRoot(Path.Combine(root, "Assets"), destination);
            stream?.Dispose();
            stream = null;
            // The staging directory is on the project volume. Move never replaces a competing output.
            if (!lease.OwnsStage(path))
                throw new IOException("The prepared artifact was replaced before publication.");
            File.Move(path, destination);
            path = null; // Published output belongs to the checkpoint, including on later failure.
            lease?.Dispose();
            lease = null;
        }

        public void Dispose()
        {
            try
            {
                stream?.Dispose();
            }
            finally
            {
                stream = null;
                if (path != null && lease?.OwnsStage(path) == true)
                {
                    try
                    {
                        string stage = SafePathUtility.ResolveWithinRoot(root, path);
                        if (DeleteStageOverrideForTests == null)
                            File.Delete(stage);
                        else
                            DeleteStageOverrideForTests(stage);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (InvalidOperationException) { }
                }
                if (path == null || lease?.StageRemoved(path) == true)
                {
                    lease?.Dispose();
                    lease = null;
                    path = null;
                }
                else
                    lease?.RetainUntilFileRemoved(path);
            }
        }
    }
}
