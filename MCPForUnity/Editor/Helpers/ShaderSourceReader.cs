using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>Strict bounded Unicode reads; offsets count source bytes after the initial BOM.</summary>
    internal static class ShaderSourceReader
    {
        internal const int DefaultLimit = 65536;
        internal const int MaximumLimit = 1048576;

        internal sealed class Page
        {
            internal string Text;
            internal string BytesSha256;
            internal string EncodingName;
            internal long Size;
            internal long Next;
        }

        internal static Page Read(Stream stream, long offset, int limit)
        {
            if (offset < 0 || limit < 4 || limit > MaximumLimit)
                throw new ArgumentOutOfRangeException(nameof(limit), "Use a nonnegative offset and a byte limit from 4 to 1048576.");
            long length = stream.Length;
            byte[] block = new byte[(int)Math.Min(length, DefaultLimit)];
            int blockSize = Fill(stream, block, block.Length);
            Encoding encoding = new UTF8Encoding(false, true);
            int preamble = 0;
            int alignment = 1;
            if (blockSize >= 4 && block[0] == 0xff && block[1] == 0xfe && block[2] == 0 && block[3] == 0)
            {
                encoding = new UTF32Encoding(false, false, true);
                preamble = alignment = 4;
            }
            else if (blockSize >= 4 && block[0] == 0 && block[1] == 0 && block[2] == 0xfe && block[3] == 0xff)
            {
                encoding = new UTF32Encoding(true, false, true);
                preamble = alignment = 4;
            }
            else if (blockSize >= 3 && block[0] == 0xef && block[1] == 0xbb && block[2] == 0xbf)
                preamble = 3;
            else if (blockSize >= 2 && block[0] == 0xff && block[1] == 0xfe)
            {
                encoding = new UnicodeEncoding(false, false, true);
                preamble = alignment = 2;
            }
            else if (blockSize >= 2 && block[0] == 0xfe && block[1] == 0xff)
            {
                encoding = new UnicodeEncoding(true, false, true);
                preamble = alignment = 2;
            }
            long size = length - preamble;
            if (offset > size || offset % alignment != 0)
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset must be a source character boundary at or before EOF.");
            // Hash the exact blocks that supply the page, including BOM and unreturned bytes.
            long start = preamble + offset;
            int requested = (int)Math.Min(limit, size - offset);
            byte[] bytes = new byte[requested];
            int count = 0;
            long consumed = 0;
            using var sha = SHA256.Create();
            while (blockSize > 0)
            {
                sha.TransformBlock(block, 0, blockSize, block, 0);
                int skip = (int)Math.Min(blockSize, Math.Max(0L, start - consumed));
                int take = Math.Min(blockSize - skip, requested - count);
                if (take > 0)
                {
                    Buffer.BlockCopy(block, skip, bytes, count, take);
                    count += take;
                }
                consumed += blockSize;
                blockSize = stream.Read(block, 0, (int)Math.Min(block.Length, length - consumed));
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (consumed != length || count != requested || stream.Length != length)
                throw new IOException("Shader changed while reading; restart the read.");
            char[] chars = new char[encoding.GetMaxCharCount(count)];
            encoding.GetDecoder().Convert(bytes, 0, count, chars, 0, chars.Length, offset + count == size, out _, out int usedChars, out _);
            // A partial trailing code point stays in the decoder. Re-read those bytes
            // next time instead of returning a split surrogate or dropping source bytes.
            long next = offset + encoding.GetByteCount(chars, 0, usedChars);
            if (next == offset && offset != size)
                throw new IOException("Read made no progress; choose a character boundary and a limit of at least four bytes.");
            return new Page
            {
                Text = new string(chars, 0, usedChars),
                BytesSha256 = AtomicAssetFile.Hex(sha.Hash),
                EncodingName = encoding.WebName,
                Size = size,
                Next = next,
            };
        }

        private static int Fill(Stream stream, byte[] bytes, int count)
        {
            int used = 0;
            while (used < count)
            {
                int read = stream.Read(bytes, used, count - used);
                if (read == 0)
                    break;
                used += read;
            }
            return used;
        }
    }
}
