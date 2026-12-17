using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Runtime.Helpers;

namespace MCPForUnity.Editor.Services.AssetGen.Import
{
    /// <summary>
    /// Extracts a .zip into a destination directory while rejecting Zip-Slip path traversal:
    /// every entry's resolved target must stay inside <c>destDir</c>. Directory entries are
    /// created; file entries are written by copying the entry stream (no reliance on the
    /// ZipFileExtensions helper). Used to unpack marketplace model archives (e.g. Sketchfab).
    ///
    /// When <paramref name="allowedExtensions"/> is supplied, file entries whose extension is not
    /// on the allowlist are SKIPPED (not written). Callers that extract UNTRUSTED archives into the
    /// Assets tree MUST pass an allowlist of inert asset types so executable content (.cs/.dll/
    /// .asmdef) can never land under Assets/ and be compiled/loaded by the Editor.
    /// </summary>
    public static class SafeZipExtractor
    {
        internal const int MaxEntries = 16384;
        internal const long MaxEntryBytes = 8L * 1024 * 1024 * 1024;
        internal const long MaxTotalBytes = 8L * 1024 * 1024 * 1024;
        internal const int MaxCompressionRatio = 200;

        public static void ExtractTo(
            string zipPath,
            string destDir,
            ISet<string> allowedExtensions = null,
            CancellationToken cancellationToken = default,
            Action<string> ensureDirectory = null
        ) => ExtractTo(zipPath, destDir, allowedExtensions, cancellationToken, MaxEntries, MaxEntryBytes, MaxTotalBytes, MaxCompressionRatio, ensureDirectory);

        // Production callers supply the trusted Unity project root. A nested folder named
        // Assets must never redirect expansion reservations to a different ledger key.
        internal static void ExtractToWithInspection(
            string zipPath,
            string destDir,
            ISet<string> allowedExtensions,
            Action<ZipArchive> inspectArchive,
            Action<string> ensureDirectory,
            string projectRoot,
            CancellationToken cancellationToken = default,
            Func<long, LocalAssetCopy> privateOutputs = null
        ) =>
            ExtractTo(
                zipPath,
                destDir,
                allowedExtensions,
                cancellationToken,
                MaxEntries,
                MaxEntryBytes,
                MaxTotalBytes,
                MaxCompressionRatio,
                ensureDirectory,
                inspectArchive,
                projectRoot,
                privateOutputs
            );

        internal static void ExtractTo(
            string zipPath,
            string destDir,
            ISet<string> allowedExtensions,
            CancellationToken cancellationToken,
            int maxEntries,
            long maxEntryBytes,
            long maxTotalBytes,
            int maxRatio,
            Action<string> ensureDirectory = null,
            Action<ZipArchive> inspectArchive = null,
            string projectRoot = null,
            Func<long, LocalAssetCopy> privateOutputs = null
        )
        {
            if (string.IsNullOrEmpty(zipPath))
                throw new ArgumentException("zipPath required", nameof(zipPath));
            if (string.IsNullOrEmpty(destDir))
                throw new ArgumentException("destDir required", nameof(destDir));

            cancellationToken.ThrowIfCancellationRequested();
            string destFull = Path.GetFullPath(destDir);
            string budgetRoot = destFull;
            if (projectRoot != null)
            {
                if (!Path.IsPathRooted(projectRoot))
                    throw new ArgumentException("An absolute project root is required for project extraction.", nameof(projectRoot));
                budgetRoot = Path.GetFullPath(projectRoot);
                SafePathUtility.ResolveWithinRoot(Path.Combine(budgetRoot, privateOutputs == null ? "Assets" : "Temp"), destFull);
            }
            string prefix = destFull.EndsWith(Path.DirectorySeparatorChar.ToString()) ? destFull : destFull + Path.DirectorySeparatorChar;

            using (FileStream fs = File.OpenRead(zipPath))
            using (var archive = OpenBoundedArchive(fs, maxEntries, cancellationToken))
            {
                if (archive.Entries.Count > maxEntries)
                    throw new IOException("Archive exceeds the entry count limit.");
                long declaredTotal = 0;
                long declaredWritable = 0;
                // Validate all advertised sizes before creating any output files.
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry.Length > maxEntryBytes || entry.Length > maxTotalBytes - declaredTotal)
                        throw new IOException("Archive exceeds the uncompressed size limit.");
                    if (entry.Length > Math.Max(1L, entry.CompressedLength) * maxRatio)
                        throw new IOException("Archive exceeds the compression ratio limit.");
                    declaredTotal += entry.Length;
                    if (
                        allowedExtensions == null
                        || allowedExtensions.Count == 0
                        || allowedExtensions.Contains(Path.GetExtension(entry.Name).ToLowerInvariant())
                    )
                        declaredWritable += entry.Length;
                }
                inspectArchive?.Invoke(archive); // Same bounded archive; selection can reject before any extracted file is written.
                cancellationToken.ThrowIfCancellationRequested();
                using var direct = privateOutputs == null ? new LocalAssetCopy(budgetRoot, declaredWritable, cancellationToken) : null;
                var outputs = direct ?? privateOutputs(declaredWritable);
                if (direct == null && archive.Entries.Count > LocalAssetCopy.MaxPinnedOutputs)
                    outputs.PrioritizePins(
                        archive
                            .Entries.Where(e =>
                                !string.IsNullOrEmpty(e.Name)
                                && (
                                    allowedExtensions == null
                                    || allowedExtensions.Count == 0
                                    || allowedExtensions.Contains(Path.GetExtension(e.Name).ToLowerInvariant())
                                )
                            )
                            .Select(e => e.Length)
                    );
                long totalWritten = 0;
                byte[] buffer = null;
                // Asset imports share their outer folder scope, including explicit directory entries.
                Action<string> prepareDirectory = ensureDirectory ?? (path => Directory.CreateDirectory(path));
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string name = entry.FullName.Replace('\\', '/');
                    if (string.IsNullOrEmpty(name))
                        continue;

                    // Reject traversal / absolute paths up front.
                    if (name.Contains("..") || name.Contains(":") || Path.IsPathRooted(name))
                        throw new IOException($"Unsafe zip entry rejected: {name}");

                    string target = Path.GetFullPath(Path.Combine(destDir, name));
                    if (!target.StartsWith(prefix, StringComparison.Ordinal))
                        throw new IOException($"Unsafe zip entry escapes destination: {name}");
                    target = SafePathUtility.ResolveWithinRoot(destFull, target);

                    // A directory entry has an empty Name (FullName ends with a separator).
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        prepareDirectory(target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        continue;
                    }

                    // Allowlist gate: skip anything that isn't an inert asset type the caller permits.
                    if (
                        allowedExtensions != null
                        && allowedExtensions.Count > 0
                        && !allowedExtensions.Contains(Path.GetExtension(entry.Name).ToLowerInvariant())
                    )
                    {
                        continue;
                    }

                    string parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent))
                        prepareDirectory(parent);

                    bool retain = direct == null && outputs.TryReserveWriter(entry.Length);
                    using var digest = direct == null && !retain ? new ArtifactDigest() : null;
                    using (Stream src = entry.Open())
                    {
                        var dst = outputs.CreateOutput(target, retain);
                        using var release = retain ? null : dst;
                        buffer ??= new byte[81920];
                        long entryWritten = 0;
                        int count;
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            count = src.Read(buffer, 0, buffer.Length);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (count == 0)
                                break;
                            if (count > maxEntryBytes - entryWritten || count > maxTotalBytes - totalWritten || count > entry.Length - entryWritten)
                                throw new IOException("Archive exceeds the actual uncompressed size limit.");
                            dst.Write(buffer, 0, count);
                            digest?.Append(buffer, count);
                            outputs.RecordWritten(count);
                            entryWritten += count;
                            totalWritten += count;
                        }
                        if (entryWritten != entry.Length)
                            throw new IOException("Archive entry size does not match its metadata.");
                    }
                    if (direct == null)
                        outputs.SealOutput(target, entry.Length, digest?.Finish());
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (direct != null)
                    direct.Complete();
                else
                    outputs.CompleteTransfer(); // Keep byte credit while awaiting Editor publication.
            }
        }

        private static ZipArchive OpenBoundedArchive(Stream stream, int maxEntries, CancellationToken cancellationToken)
        {
            ZipMetadataPreflight.Validate(stream, maxEntries, cancellationToken);
            return new ZipArchive(stream, ZipArchiveMode.Read);
        }
    }
}
