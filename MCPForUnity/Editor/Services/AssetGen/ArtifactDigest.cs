using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace MCPForUnity.Editor.Services.AssetGen
{
    /// <summary>One SHA-256 operation over a sequence of bounded artifact buffers.</summary>
    internal sealed class ArtifactDigest : IDisposable
    {
        private readonly SHA256 managed;
        private readonly HashHandle native;
        private bool closed;

        internal ArtifactDigest(bool portable = false)
        {
            if (!portable && Path.DirectorySeparatorChar == '\\')
            {
                try
                {
                    // Windows 10+ CNG SHA-256 pseudo-handle. Only the per-hash
                    // object is owned. CNG allocates its own state until DestroyHash.
                    if (BCryptCreateHash(new IntPtr(0x41), out var handle, IntPtr.Zero, 0, IntPtr.Zero, 0, 0) >= 0 && handle != null && !handle.IsInvalid)
                    {
                        native = handle;
                        return;
                    }
                    handle?.Dispose();
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            }
            managed = SHA256.Create();
        }

        // Hash raw bytes below the decoder, including a BOM. The caller owns
        // the digest and the source stream, and finishes after reading to EOF.
        internal Stream TrackReads(Stream source) => new TrackedReader(source, this);

        private sealed class TrackedReader : Stream
        {
            private readonly Stream source;
            private readonly ArtifactDigest digest;
            private byte[] scratch;

            internal TrackedReader(Stream source, ArtifactDigest digest)
            {
                this.source = source;
                this.digest = digest;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = source.Read(buffer, offset, count);
                if (read == 0)
                    return 0;
                if (offset == 0)
                    digest.Append(buffer, read);
                else
                {
                    // Some decoders retain an incomplete prefix in the input buffer.
                    // CNG takes bytes at index zero. Never include those retained bytes twice.
                    if (scratch == null || scratch.Length < read)
                        scratch = new byte[read];
                    Buffer.BlockCopy(buffer, offset, scratch, 0, read);
                    digest.Append(scratch, read);
                }
                return read;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        internal bool UsesNative => native != null;

        internal void Append(byte[] bytes, int count)
        {
            if (closed)
                throw new ObjectDisposedException(nameof(ArtifactDigest));
            if (bytes == null)
                throw new ArgumentNullException(nameof(bytes));
            if ((uint)count > (uint)bytes.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (count == 0)
                return;
            if (native == null)
                managed.TransformBlock(bytes, 0, count, null, 0);
            else
                Check(BCryptHashData(native, bytes, (uint)count, 0));
        }

        internal byte[] Finish()
        {
            if (closed)
                throw new ObjectDisposedException(nameof(ArtifactDigest));
            closed = true;
            if (native == null)
            {
                managed.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return managed.Hash;
            }
            byte[] digest = new byte[32];
            Check(BCryptFinishHash(native, digest, (uint)digest.Length, 0));
            return digest;
        }

        internal string FinishHex() => BitConverter.ToString(Finish()).Replace("-", "").ToLowerInvariant();

        public void Dispose()
        {
            closed = true;
            native?.Dispose();
            managed?.Dispose();
        }

        private static void Check(int status)
        {
            if (status < 0)
                throw new IOException($"Artifact SHA-256 failed (0x{status:X8}).");
        }

        private sealed class HashHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public HashHandle()
                : base(true) { }

            protected override bool ReleaseHandle() => BCryptDestroyHash(handle) >= 0;
        }

        [DllImport("bcrypt.dll", ExactSpelling = true)]
        private static extern int BCryptCreateHash(
            IntPtr algorithm,
            out HashHandle hash,
            IntPtr state,
            uint stateLength,
            IntPtr secret,
            uint secretLength,
            uint flags
        );

        [DllImport("bcrypt.dll", ExactSpelling = true)]
        private static extern int BCryptHashData(HashHandle hash, [In] byte[] bytes, uint count, uint flags);

        [DllImport("bcrypt.dll", ExactSpelling = true)]
        private static extern int BCryptFinishHash(HashHandle hash, [Out] byte[] result, uint length, uint flags);

        [DllImport("bcrypt.dll", ExactSpelling = true)]
        private static extern int BCryptDestroyHash(IntPtr hash);
    }
}
