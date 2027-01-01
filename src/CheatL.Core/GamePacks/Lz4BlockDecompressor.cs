// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Clean-room, strictly bounds-checked LZ4 raw block decompressor (zero external dependencies).
/// Used for Bethesda BSA v105 / BA2 (Starfield) and Larian LSPK (DOS2 / BG3) read-only pack inspection.
/// </summary>
public static class Lz4BlockDecompressor
{
    public const int MaxAllowedOutputBytes = 32 * 1024 * 1024;

    public static byte[] Decompress(ReadOnlySpan<byte> compressed, int uncompressedSize)
    {
        if (uncompressedSize < 0 || uncompressedSize > MaxAllowedOutputBytes)
            throw new InvalidDataException($"LZ4 uncompressed size out of bounds: {uncompressedSize}");
        if (uncompressedSize == 0)
            return [];

        byte[] output = new byte[uncompressedSize];
        int written = Decompress(compressed, output);
        if (written != uncompressedSize)
            throw new InvalidDataException($"LZ4 decoded length mismatch: expected {uncompressedSize}, got {written}");
        return output;
    }

    public static int Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int ip = 0;
        int op = 0;
        int srcLen = src.Length;
        int dstLen = dst.Length;

        while (ip < srcLen)
        {
            byte token = src[ip++];

            // 1. Literal length
            int literalLen = token >> 4;
            if (literalLen == 15)
            {
                byte s;
                do
                {
                    if (ip >= srcLen)
                        throw new InvalidDataException("LZ4 truncated literal length.");
                    s = src[ip++];
                    literalLen += s;
                    if (literalLen > dstLen - op)
                        throw new InvalidDataException("LZ4 literal length exceeds output buffer.");
                }
                while (s == 255);
            }

            if (literalLen > srcLen - ip || literalLen > dstLen - op)
                throw new InvalidDataException("LZ4 literal copy out of bounds.");

            if (literalLen > 0)
            {
                src.Slice(ip, literalLen).CopyTo(dst.Slice(op, literalLen));
                ip += literalLen;
                op += literalLen;
            }

            // End of block occurs right after literals
            if (ip >= srcLen)
                break;

            // 2. Match offset (16-bit little-endian, must be > 0 and <= op)
            if (ip + 2 > srcLen)
                throw new InvalidDataException("LZ4 truncated match offset.");
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(ip, 2));
            ip += 2;
            if (offset == 0 || offset > op)
                throw new InvalidDataException($"LZ4 invalid match offset {offset} at output position {op}.");

            // 3. Match length (minmatch = 4)
            int matchLen = (token & 0x0F) + 4;
            if ((token & 0x0F) == 15)
            {
                byte s;
                do
                {
                    if (ip >= srcLen)
                        throw new InvalidDataException("LZ4 truncated match length.");
                    s = src[ip++];
                    matchLen += s;
                    if (matchLen > dstLen - op)
                        throw new InvalidDataException("LZ4 match length exceeds output buffer.");
                }
                while (s == 255);
            }

            if (matchLen > dstLen - op)
                throw new InvalidDataException("LZ4 match copy exceeds output buffer.");

            // Byte-by-byte copy handles overlapping RLE matches (offset < matchLen) safely
            int matchPos = op - offset;
            for (int i = 0; i < matchLen; i++)
                dst[op++] = dst[matchPos + i];
        }

        return op;
    }

    /// <summary>
    /// Minimal clean-room LZ4 raw block compressor for deterministic synthetic unit test fixtures.
    /// Encodes as valid LZ4 literals (or simple single-block match) without any external dependency.
    /// </summary>
    public static byte[] CompressLiteralsOnly(ReadOnlySpan<byte> input)
    {
        if (input.Length == 0)
            return [];

        using var ms = new MemoryStream(input.Length + 16);
        int len = input.Length;
        if (len < 15)
        {
            ms.WriteByte((byte)(len << 4));
        }
        else
        {
            ms.WriteByte(0xF0);
            int rem = len - 15;
            while (rem >= 255)
            {
                ms.WriteByte(255);
                rem -= 255;
            }
            ms.WriteByte((byte)rem);
        }
        ms.Write(input);
        return ms.ToArray();
    }
}
