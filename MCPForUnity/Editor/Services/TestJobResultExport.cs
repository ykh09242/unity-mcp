using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class TestJobResultExport
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private const int ChunkBytes = 65536;
        private const int BlockBytes = 16384;

        // Only the whole digest is persisted. A new store authenticates the complete file before
        // caching its block hashes. Warm reads always authenticate the bytes they will decode.
        internal sealed class BlockIndex
        {
            internal readonly string Identity;
            internal readonly string Sha256;
            internal readonly byte[][] Blocks;
            internal readonly long TotalBytes;
            internal int? InconclusiveCount;

            internal BlockIndex(string identity, string sha256, byte[][] blocks, long totalBytes)
            {
                Identity = identity;
                Sha256 = sha256;
                Blocks = blocks;
                TotalBytes = totalBytes;
            }
        }

        public static JObject Read(TestJobResultStore store, string jobId, JObject descriptor, TestRunSummary finalSummary, string format, string cursor)
        {
            if (format != "json" && format != "junit")
                throw new ArgumentException("format must be json or junit.");
            lock (store.Gate)
            {
                JObject manifest = store.Manifest(jobId, descriptor);
                var summary = manifest["summary"].ToObject<TestRunSummary>(JsonSerializer.Create());
                // Check the authenticated generation before accepting even a previously cached chunk.
                // Older job histories may omit inconclusive when its value is zero.
                if (
                    summary.ResultState == "Partial"
                    || (int)manifest["count"] != finalSummary.Total
                    || summary.Total != finalSummary.Total
                    || summary.Passed != finalSummary.Passed
                    || summary.Failed != finalSummary.Failed
                    || summary.Skipped != finalSummary.Skipped
                    || summary.Inconclusive != finalSummary.Inconclusive
                    || summary.ResultState != finalSummary.ResultState
                    || !summary.DurationSeconds.Equals(finalSummary.DurationSeconds)
                )
                    throw new InvalidDataException("Test result details do not match the completed run.");
                var states = (JObject)manifest["state_counts"];
                int capturedFailures = (int)states["failed"] + (int)states["error"];
                bool suiteOnlyFailure = capturedFailures == 0 && summary.Failed == 0 && TestJobManager.ClassifySummary(summary) == TestJobStatus.Failed;
                int revision = suiteOnlyFailure || (int?)descriptor["export_revision"] == 2 ? 2 : 1;
                JObject evidence = descriptor["exports"]?[format] as JObject;
                int evidenceRevision = (int?)evidence?["revision"] ?? 1;
                bool inconclusiveExport = format == "junit" && (string)descriptor["status"] == "inconclusive";
                BlockIndex cached = null;
                if (evidence != null)
                    store.ExportIndexes.TryGetValue(evidence, out cached);
                int? observedInconclusive = cached?.InconclusiveCount;
                if (format == "junit" && (int)states["error"] > 0)
                {
                    if (evidenceRevision == 4 && (string)descriptor["status"] == "inconclusive")
                        revision = 4;
                    else if (evidenceRevision == 3 && ((string)descriptor["status"] != "inconclusive" || observedInconclusive.HasValue))
                        revision = 3;
                    else if (evidenceRevision == 3 || cached == null)
                    {
                        // Older counts group NUnit labels/sites with genuine errors. Reclassify authenticated rows on a cold bind.
                        // Only exports whose projection changes need a new byte stream and cursor.
                        var projected = CountJUnitStates(store.Rows(jobId, descriptor), out int inconclusive);
                        observedInconclusive = inconclusive;
                        if ((int)projected["error"] < (int)states["error"])
                        {
                            revision = 3;
                            states = projected;
                            capturedFailures = (int)states["failed"] + (int)states["error"];
                            suiteOnlyFailure = capturedFailures == 0 && summary.Failed == 0 && TestJobManager.ClassifySummary(summary) == TestJobStatus.Failed;
                        }
                    }
                }
                // NUnit skipped and inconclusive leaves share a JUnit category.
                // A real skip cannot stand in for missing inconclusive evidence.
                if (inconclusiveExport && revision != 4 && capturedFailures == 0 && (int)states["skipped"] > 0 && !observedInconclusive.HasValue)
                    observedInconclusive = store.Rows(jobId, descriptor).Count(row => TestRunTestResult.HasStatus((string)row["state"], "Inconclusive"));
                bool unresolvedEvidence =
                    inconclusiveExport
                    && capturedFailures == 0
                    && (
                        TestJobManager.ClassifySummary(summary) == TestJobStatus.Succeeded
                        || observedInconclusive.GetValueOrDefault() < Math.Max(1, summary.Inconclusive)
                    );
                if (unresolvedEvidence)
                    revision = 4;
                if (revision == 4)
                    unresolvedEvidence = true;
                string identity = jobId + ":" + (string)descriptor["generation"] + ":" + format + ":";
                if (revision > 1)
                    identity += "v" + revision + ":";
                long offset = 0;
                if (
                    cursor != null
                    && (!cursor.StartsWith(identity, StringComparison.Ordinal) || !long.TryParse(cursor.Substring(identity.Length), out offset) || offset < 0)
                )
                    throw new ArgumentException("Invalid or stale export cursor.");
                string path = store.ExportPath(jobId, descriptor, VersionedFormat(format, revision));
                // Only retire an authenticated legacy file. Its receipt cannot authenticate
                // the corrected projection, and its old byte offsets cannot continue it.
                if (evidence != null && evidenceRevision != revision)
                {
                    if (evidenceRevision > revision)
                        throw new InvalidDataException("Cached export integrity mismatch.");
                    string legacy = store.ExportPath(jobId, descriptor, VersionedFormat(format, evidenceRevision));
                    if (File.Exists(legacy))
                    {
                        using (var old = new FileStream(legacy, FileMode.Open, FileAccess.Read, FileShare.Read))
                            if (old.Length != (long)evidence["total_bytes"] || BuildIndex(store, old, identity).Sha256 != (string)evidence["sha256"])
                                throw new InvalidDataException("Cached export integrity mismatch.");
                        File.Delete(store.CheckPath(legacy));
                        string receipt = store.CheckPath(legacy + ".sha");
                        if (File.Exists(receipt) && Encoding.UTF8.GetString(store.ReadBytes(receipt, 64)) == (string)evidence["sha256"])
                            File.Delete(receipt);
                    }
                    evidence = null;
                }
                string indexIdentity = identity + (string)descriptor["sha256"];
                BlockIndex index;
                if (evidence == null)
                {
                    if (File.Exists(store.CheckPath(path)))
                        throw new InvalidDataException("Untrusted cached export.");
                    index = Generate(
                        store,
                        jobId,
                        descriptor,
                        manifest,
                        format,
                        path,
                        indexIdentity,
                        states,
                        suiteOnlyFailure || summary.Failed > capturedFailures || unresolvedEvidence,
                        unresolvedEvidence
                    );
                    evidence = new JObject
                    {
                        ["sha256"] = index.Sha256,
                        ["total_bytes"] = index.TotalBytes,
                        ["source_sha256"] = descriptor["sha256"],
                    };
                    if (revision > 1)
                        evidence["revision"] = revision;
                    if (descriptor["exports"] == null)
                        descriptor["exports"] = new JObject();
                    descriptor["exports"][format] = evidence;
                    store.ExportIndexes.Add(evidence, index);
                }
                using var file = new FileStream(store.CheckPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
                long length = file.Length;
                if ((long)evidence["total_bytes"] != length || offset > length)
                    throw new InvalidDataException("Invalid export size or cursor.");
                if (!store.ExportIndexes.TryGetValue(evidence, out index))
                {
                    index = BuildIndex(store, file, indexIdentity);
                    if (index.Sha256 != (string)evidence["sha256"])
                        throw new InvalidDataException("Cached export integrity mismatch.");
                    store.ExportIndexes.Add(evidence, index);
                }
                if (index.Identity != indexIdentity || index.Sha256 != (string)evidence["sha256"] || index.TotalBytes != length)
                    throw new InvalidDataException("Cached export integrity mismatch.");
                if (observedInconclusive.HasValue)
                    index.InconclusiveCount = observedInconclusive;
                int count = (int)Math.Min(ChunkBytes, length - offset);
                int withinBlock = (int)(offset % BlockBytes);
                // Authenticate every overlapping block, including any UTF-8 suffix trimmed below.
                // A change elsewhere in a warm file is detected when that block is requested.
                long first = offset - withinBlock;
                int alignedBytes = (int)Math.Min(length - first, ((withinBlock + count + BlockBytes - 1) / BlockBytes) * BlockBytes);
                byte[] buffer = new byte[alignedBytes];
                file.Position = first;
                ReadExactly(file, buffer, alignedBytes);
                using (var sha = SHA256.Create())
                {
                    for (int start = 0; start < alignedBytes; start += BlockBytes)
                    {
                        int size = Math.Min(BlockBytes, alignedBytes - start);
                        byte[] actual = sha.ComputeHash(buffer, start, size);
                        store.ExportHashBytes += size;
                        if (!actual.SequenceEqual(index.Blocks[(first + start) / BlockBytes]))
                            throw new InvalidDataException("Cached export integrity mismatch.");
                    }
                }
                string text = null;
                for (int trim = 0; trim <= 3 && count - trim >= 0; trim++)
                {
                    try
                    {
                        text = Utf8.GetString(buffer, withinBlock, count - trim);
                        count -= trim;
                        break;
                    }
                    catch (DecoderFallbackException) { }
                }
                if (text == null || count == 0 && offset < length)
                    throw new InvalidDataException("corrupt");
                bool more = offset + count < length;
                return new JObject
                {
                    ["content"] = text,
                    ["generation"] = descriptor["generation"],
                    ["sha256"] = index.Sha256,
                    ["total_bytes"] = length,
                    ["mime_type"] = format == "json" ? "application/json" : "application/xml",
                    ["has_more"] = more,
                    ["next_cursor"] = more ? identity + (offset + count) : null,
                };
            }
        }

        private static string VersionedFormat(string format, int revision) => revision == 1 ? format : "v" + revision + "." + format;

        private static JObject CountJUnitStates(IEnumerable<JObject> rows, out int inconclusive)
        {
            inconclusive = 0;
            var states = new JObject
            {
                ["passed"] = 0,
                ["failed"] = 0,
                ["skipped"] = 0,
                ["error"] = 0,
            };
            foreach (var row in rows)
            {
                if (TestRunTestResult.HasStatus((string)row["state"], "Inconclusive"))
                    inconclusive++;
                string category = JUnitState((string)row["state"]);
                states[category] = (int)states[category] + 1;
            }
            return states;
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int count)
        {
            for (int offset = 0; offset < count; )
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read == 0)
                    throw new EndOfStreamException();
                offset += read;
            }
        }

        private static BlockIndex BuildIndex(TestJobResultStore store, FileStream file, string identity)
        {
            long length = file.Length;
            if (length > TestJobResultStore.JobLimit)
                throw new InvalidDataException("Invalid export size.");
            file.Position = 0;
            var blocks = new byte[(length + BlockBytes - 1) / BlockBytes][];
            byte[] buffer = new byte[BlockBytes];
            using var whole = SHA256.Create();
            using var block = SHA256.Create();
            for (int i = 0; i < blocks.Length; i++)
            {
                int count = (int)Math.Min(BlockBytes, length - (long)i * BlockBytes);
                ReadExactly(file, buffer, count);
                whole.TransformBlock(buffer, 0, count, null, 0);
                blocks[i] = block.ComputeHash(buffer, 0, count);
                store.ExportHashBytes += 2L * count;
            }
            whole.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return new BlockIndex(identity, string.Concat(whole.Hash.Select(value => value.ToString("x2"))), blocks, length);
        }

        private static BlockIndex Generate(
            TestJobResultStore store,
            string jobId,
            JObject descriptor,
            JObject manifest,
            string format,
            string path,
            string indexIdentity,
            JObject states,
            bool missingFailure,
            bool unresolvedEvidence
        )
        {
            // Admit the complete owned generation before creating a new temporary export.
            long remaining = store.RemainingExportBudget(jobId, descriptor);
            string temporary = Path.Combine(Path.GetDirectoryName(path), "." + Guid.NewGuid().ToString("N") + ".tmp");
            store.CheckPath(temporary);
            try
            {
                BlockIndex index;
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var bounded = new BoundedWrite(file, remaining, store.ObserveExportTemporaryBytes))
                using (var text = new StreamWriter(bounded, Utf8, 8192))
                {
                    if (format == "json")
                    {
                        using var writer = new JsonTextWriter(text) { CloseOutput = false };
                        writer.WriteStartObject();
                        foreach (string key in new[] { "version", "job_id", "mode", "completed_unix_ms", "summary" })
                        {
                            writer.WritePropertyName(key);
                            manifest[key].WriteTo(writer);
                        }
                        foreach (string key in new[] { "status", "started_unix_ms", "finished_unix_ms", "generation", "truncated_result_count" })
                        {
                            writer.WritePropertyName(key);
                            (descriptor[key] ?? JValue.CreateNull()).WriteTo(writer);
                        }
                        writer.WritePropertyName("completion_kind");
                        writer.WriteValue("completed");
                        writer.WritePropertyName("result_availability");
                        writer.WriteValue("available");
                        writer.WritePropertyName("results");
                        writer.WriteStartArray();
                        foreach (JObject row in store.Rows(jobId, descriptor))
                            row.WriteTo(writer);
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }
                    else
                    {
                        using var writer = XmlWriter.Create(text, new XmlWriterSettings { CloseOutput = false, Indent = false });
                        writer.WriteStartDocument();
                        writer.WriteStartElement("testsuite");
                        writer.WriteAttributeString("name", "Unity " + (string)manifest["mode"]);
                        writer.WriteAttributeString(
                            "tests",
                            ((int)manifest["count"] + (missingFailure ? 1 : 0)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        );
                        writer.WriteAttributeString("failures", ((int)states["failed"]).ToString(System.Globalization.CultureInfo.InvariantCulture));
                        writer.WriteAttributeString(
                            "errors",
                            ((int)states["error"] + (missingFailure ? 1 : 0)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        );
                        writer.WriteAttributeString("skipped", ((int)states["skipped"]).ToString(System.Globalization.CultureInfo.InvariantCulture));
                        writer.WriteAttributeString("time", Duration((double)manifest["summary"]["durationSeconds"]));
                        writer.WriteStartElement("properties");
                        double duration = (double)manifest["summary"]["durationSeconds"];
                        writer.WriteStartElement("property");
                        writer.WriteAttributeString("name", "xml_duration_sanitized");
                        writer.WriteAttributeString("value", double.IsNaN(duration) || double.IsInfinity(duration) || duration < 0 ? "true" : "false");
                        writer.WriteEndElement();
                        foreach (var property in ((JObject)manifest["summary"]).Properties())
                        {
                            writer.WriteStartElement("property");
                            writer.WriteAttributeString("name", "unity_summary_" + property.Name);
                            writer.WriteAttributeString("value", XmlText(Runtime.Serialization.JsonScalarConversion.InvariantText(property.Value)));
                            writer.WriteEndElement();
                        }
                        writer.WriteEndElement();
                        foreach (JObject row in store.Rows(jobId, descriptor))
                            WriteCase(writer, row);
                        if (missingFailure)
                        {
                            writer.WriteStartElement("testcase");
                            writer.WriteAttributeString("name", "unity_run_evidence");
                            writer.WriteStartElement("error");
                            writer.WriteString(
                                unresolvedEvidence
                                    ? "Unity run is inconclusive without corresponding captured leaf evidence."
                                    : "Authoritative Unity summary reports failures without corresponding captured leaf failure evidence."
                            );
                            writer.WriteEndElement();
                            writer.WriteEndElement();
                        }
                        writer.WriteEndElement();
                        writer.WriteEndDocument();
                    }
                    text.Flush();
                    index = BuildIndex(store, file, indexIdentity);
                }
                store.ValidateExportBudget(jobId, descriptor, new FileInfo(store.CheckPath(temporary)).Length);
                store.PublishWithReceipt(store.CheckPath(path), store.CheckPath(path + ".sha"), index.Sha256, () =>
                    File.Move(store.CheckPath(temporary), store.CheckPath(path))
                );
                return index;
            }
            finally
            {
                if (File.Exists(store.CheckPath(temporary)))
                    File.Delete(store.CheckPath(temporary));
            }
        }

        private static string Duration(double value) =>
            double.IsNaN(value) || double.IsInfinity(value) || value < 0 ? "0" : value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

        private static string XmlText(string value)
        {
            var text = new StringBuilder();
            value ??= "";
            for (int index = 0; index < value.Length; index++)
            {
                char character = value[index];
                if (char.IsHighSurrogate(character) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                {
                    text.Append(character);
                    text.Append(value[++index]);
                }
                else if (XmlConvert.IsXmlChar(character))
                    text.Append(character);
            }
            return text.ToString();
        }

        private static string JUnitState(string state) =>
            TestRunTestResult.HasStatus(state, "Passed") ? "passed"
            : string.Equals(state, "Failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "Failed(SetUp)", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "Failed(TearDown)", StringComparison.OrdinalIgnoreCase)
                ? "failed"
            : TestRunTestResult.HasStatus(state, "Skipped")
            || TestRunTestResult.HasStatus(state, "Inconclusive")
            || string.Equals(state, "Ignored", StringComparison.OrdinalIgnoreCase)
                ? "skipped"
            : "error";

        private static void WriteCase(XmlWriter writer, JObject row)
        {
            writer.WriteStartElement("testcase");
            writer.WriteAttributeString("name", XmlText((string)row["fullName"]));
            writer.WriteAttributeString("time", ((double)row["durationSeconds"]).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            string state = (string)row["state"];
            string element = JUnitState(state) switch
            {
                "passed" => null,
                "failed" => "failure",
                var category => category,
            };
            writer.WriteStartElement("properties");
            writer.WriteStartElement("property");
            writer.WriteAttributeString("name", "original_state");
            writer.WriteAttributeString("value", XmlText(state));
            writer.WriteEndElement();
            int removed = new[] { "message", "stackTrace", "output", "fullName" }.Sum(key =>
                ((string)row[key] ?? "").Length - XmlText((string)row[key]).Length
            );
            writer.WriteStartElement("property");
            writer.WriteAttributeString("name", "xml_sanitized_characters");
            writer.WriteAttributeString("value", removed.ToString(System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteEndElement();
            writer.WriteEndElement();
            if (element != null)
            {
                writer.WriteStartElement(element);
                writer.WriteAttributeString("message", XmlText((string)row["message"]));
                writer.WriteString(XmlText((string)row["message"]) + "\n" + XmlText((string)row["stackTrace"]));
                writer.WriteEndElement();
            }
            writer.WriteElementString("system-out", XmlText((string)row["output"]));
            writer.WriteEndElement();
        }

        private sealed class BoundedWrite : Stream
        {
            private readonly Stream output;
            private long length;
            private readonly long limit;
            private readonly Action<long> observe;

            public BoundedWrite(Stream output, long limit, Action<long> observe)
            {
                this.output = output;
                this.limit = limit;
                this.observe = observe;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (length + count > limit)
                    throw new InvalidDataException("quota_exceeded");
                output.Write(buffer, offset, count);
                length += count;
                observe(output.Length);
            }

            public override void Flush() => output.Flush();

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => length;
            public override long Position
            {
                get => length;
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
