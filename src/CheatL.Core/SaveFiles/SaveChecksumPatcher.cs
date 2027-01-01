// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace CheatL.Core.SaveFiles;

public sealed record VerifiedSaveChecksum(
    string Algorithm,
    string Position,
    bool BigEndian,
    int ChecksumOffset,
    int RangeStart,
    int RangeLength,
    string Summary,
    int ChecksumLength = 4,
    bool IsAsciiHex = false,
    bool UpperCaseHex = false);

/// <summary>
/// Strictly verified, unambiguous save-file checksum detector and patcher supporting:
/// - 4-byte IEEE CRC32, Castagnoli CRC32C, and Adler32 (LE/BE) at head (+0x0), tail, or post-magic header (+0x4/+0x8/+0xC);
/// - 16-byte raw binary MD5 and 32-byte raw binary SHA256 at head or tail;
/// - ASCII hex CRC32 / CRC32C / Adler32 (8 hex), MD5 (32 hex), and SHA256 (64 hex) on head-line or tail-line
///   (including trailing INI-style <c>key=hex</c> / <c>key:hex</c> lines), preserving exact hex casing.
/// Only recalculates a checksum when:
/// 1. Exactly one standard checksum variant matches the original bytes before editing;
/// 2. For binary checksums, the modified payload preserves the exact file length (for ASCII hex checksums,
///    variable-length text edits are allowed only when the checksum slot itself is untouched and intact); and
/// 3. None of the user's edited byte spans overlap the checksum slot itself.
/// </summary>
public static class SaveChecksumPatcher
{
    public const int MinimumSaveLength = 16;

    static readonly uint[] Crc32Table = BuildCrc32Table();
    static readonly uint[] Crc32CTable = BuildCrcTable(0x82F63B78u);

    static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1u) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            table[i] = c;
        }
        return table;
    }

    static uint[] BuildCrcTable(uint polynomial)
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1u) != 0 ? (c >> 1) ^ polynomial : c >> 1;
            table[i] = c;
        }
        return table;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data) => ComputeCrc(data, Crc32Table);

    public static uint ComputeCrc32C(ReadOnlySpan<byte> data) => ComputeCrc(data, Crc32CTable);

    static uint ComputeCrc(ReadOnlySpan<byte> data, uint[] table)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
            crc = (crc >> 8) ^ table[(crc ^ data[i]) & 0xFFu];
        return ~crc;
    }

    public static uint ComputeAdler32(ReadOnlySpan<byte> data)
    {
        uint a = 1u;
        uint b = 0u;
        const uint Mod = 65521u;
        int i = 0;
        while (i < data.Length)
        {
            int chunkEnd = Math.Min(data.Length, i + 5552);
            while (i < chunkEnd)
            {
                a += data[i++];
                b += a;
            }
            a %= Mod;
            b %= Mod;
        }
        return (b << 16) | a;
    }

    public static byte[] ComputeMd5(ReadOnlySpan<byte> data) => MD5.HashData(data);

    public static byte[] ComputeSha256(ReadOnlySpan<byte> data) => SHA256.HashData(data);

    public static bool TryDetectUnambiguous(SaveDocument document, out VerifiedSaveChecksum? checksum)
    {
        return TryDetectUnambiguous(document, out checksum, out _);
    }

    public static bool TryDetectUnambiguous(SaveDocument document, out VerifiedSaveChecksum? checksum, out bool isInnerPayload)
    {
        checksum = null;
        isInnerPayload = false;
        if (document == null) return false;
        if (TryDetectUnambiguous(document.Snapshot.Bytes, out checksum))
            return true;
        if (!ReferenceEquals(document.Layout.Payload, document.Snapshot.Bytes)
            && TryDetectUnambiguous(document.Layout.Payload, out checksum))
        {
            isInnerPayload = true;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Detects a verified checksum at standard head, tail, or post-magic header slots.
    /// Fails closed (returns false) if zero or more than one candidate matches.
    /// </summary>
    public static bool TryDetectUnambiguous(ReadOnlySpan<byte> data, out VerifiedSaveChecksum? checksum)
    {
        checksum = null;
        if (data.Length < MinimumSaveLength) return false;

        var matches = new List<VerifiedSaveChecksum>(2);

        // 1. 4-byte checksums at tail [N-4..N] covering [0..N-4]
        int tail4 = data.Length - 4;
        Probe4ByteSlot(data, "tail", tail4, 0, tail4, matches);

        // 2. 4-byte checksums at head [0..4] covering [4..N]
        Probe4ByteSlot(data, "head", 0, 4, data.Length - 4, matches);

        // 3. 4-byte checksums right after 4/8/12-byte file magic/version headers
        if (data.Length >= 20)
            Probe4ByteSlot(data, "header+4", 4, 8, data.Length - 8, matches);
        if (data.Length >= 24)
            Probe4ByteSlot(data, "header+8", 8, 12, data.Length - 12, matches);
        if (data.Length >= 28)
            Probe4ByteSlot(data, "header+12", 12, 16, data.Length - 16, matches);

        // 4. 16-byte raw MD5 at head [0..16] or tail [N-16..N]
        if (data.Length >= 32)
        {
            Span<byte> hash = stackalloc byte[16];
            int tail16 = data.Length - 16;
            if (MD5.TryHashData(data.Slice(0, tail16), hash, out _) && hash.SequenceEqual(data.Slice(tail16, 16)))
                matches.Add(CreateDigest("MD5", "tail", tail16, 0, tail16, 16));
            if (MD5.TryHashData(data.Slice(16), hash, out _) && hash.SequenceEqual(data.Slice(0, 16)))
                matches.Add(CreateDigest("MD5", "head", 0, 16, data.Length - 16, 16));
        }

        // 5. 32-byte raw SHA256 at head [0..32] or tail [N-32..N]
        if (data.Length >= 64)
        {
            Span<byte> hash = stackalloc byte[32];
            int tail32 = data.Length - 32;
            if (SHA256.TryHashData(data.Slice(0, tail32), hash, out _) && hash.SequenceEqual(data.Slice(tail32, 32)))
                matches.Add(CreateDigest("SHA256", "tail", tail32, 0, tail32, 32));
            if (SHA256.TryHashData(data.Slice(32), hash, out _) && hash.SequenceEqual(data.Slice(0, 32)))
                matches.Add(CreateDigest("SHA256", "head", 0, 32, data.Length - 32, 32));
        }

        // 6. ASCII hex checksums (8-hex CRC32/CRC32C/Adler32, 32-hex MD5, 64-hex SHA256) at head-line or tail-line
        ProbeAsciiHexHead(data, matches);
        ProbeAsciiHexTail(data, matches);

        if (matches.Count != 1)
            return false;

        checksum = matches[0];
        return true;
    }

    static bool TryParseAsciiHex(ReadOnlySpan<byte> slice, out bool upperCase)
    {
        upperCase = false;
        bool sawUpper = false;
        bool sawLower = false;
        for (int i = 0; i < slice.Length; i++)
        {
            byte b = slice[i];
            if (b is >= (byte)'0' and <= (byte)'9') continue;
            if (b is >= (byte)'A' and <= (byte)'F') { sawUpper = true; continue; }
            if (b is >= (byte)'a' and <= (byte)'f') { sawLower = true; continue; }
            return false;
        }
        if (sawUpper && sawLower) return false;
        upperCase = sawUpper;
        return true;
    }

    static bool TryParseHexBytes(ReadOnlySpan<byte> hexSlice, Span<byte> dest)
    {
        if (hexSlice.Length != dest.Length * 2) return false;
        for (int i = 0; i < dest.Length; i++)
        {
            int hi = HexVal(hexSlice[i * 2]);
            int lo = HexVal(hexSlice[i * 2 + 1]);
            if (hi < 0 || lo < 0) return false;
            dest[i] = (byte)((hi << 4) | lo);
        }
        return true;

        static int HexVal(byte b) => b switch
        {
            >= (byte)'0' and <= (byte)'9' => b - '0',
            >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
            >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
            _ => -1
        };
    }

    static void ProbeAsciiHexCandidate(
        ReadOnlySpan<byte> data,
        string pos,
        int hexStart,
        int hexLen,
        bool upperCase,
        int rangeStart,
        int rangeLength,
        List<VerifiedSaveChecksum> matches)
    {
        if (rangeLength < 4 || rangeStart < 0 || rangeStart + rangeLength > data.Length)
            return;
        ReadOnlySpan<byte> hexSlice = data.Slice(hexStart, hexLen);
        ReadOnlySpan<byte> body = data.Slice(rangeStart, rangeLength);

        if (hexLen == 8)
        {
            Span<byte> parsed = stackalloc byte[4];
            if (!TryParseHexBytes(hexSlice, parsed)) return;
            uint expected = BinaryPrimitives.ReadUInt32BigEndian(parsed);
            if (ComputeCrc32(body) == expected)
                matches.Add(CreateAsciiHex("CRC32", pos, hexStart, hexLen, upperCase, rangeStart, rangeLength));
            if (ComputeCrc32C(body) == expected)
                matches.Add(CreateAsciiHex("CRC32C", pos, hexStart, hexLen, upperCase, rangeStart, rangeLength));
            if (ComputeAdler32(body) == expected)
                matches.Add(CreateAsciiHex("Adler32", pos, hexStart, hexLen, upperCase, rangeStart, rangeLength));
        }
        else if (hexLen == 32)
        {
            Span<byte> parsed = stackalloc byte[16];
            Span<byte> actual = stackalloc byte[16];
            if (TryParseHexBytes(hexSlice, parsed) && MD5.TryHashData(body, actual, out _) && actual.SequenceEqual(parsed))
                matches.Add(CreateAsciiHex("MD5", pos, hexStart, hexLen, upperCase, rangeStart, rangeLength));
        }
        else if (hexLen == 64)
        {
            Span<byte> parsed = stackalloc byte[32];
            Span<byte> actual = stackalloc byte[32];
            if (TryParseHexBytes(hexSlice, parsed) && SHA256.TryHashData(body, actual, out _) && actual.SequenceEqual(parsed))
                matches.Add(CreateAsciiHex("SHA256", pos, hexStart, hexLen, upperCase, rangeStart, rangeLength));
        }
    }

    static void ProbeAsciiHexHead(ReadOnlySpan<byte> data, List<VerifiedSaveChecksum> matches)
    {
        int nl = data.IndexOf((byte)'\n');
        if (nl < 8 || nl > 110) return;
        int lineEnd = (nl > 0 && data[nl - 1] == (byte)'\r') ? nl - 1 : nl;
        int bodyStart = nl + 1;
        if (bodyStart >= data.Length - 3) return;

        // Case A: bare hex on first line (<hex>\n<body>)
        if (lineEnd is 8 or 32 or 64 && TryParseAsciiHex(data.Slice(0, lineEnd), out bool upperA))
        {
            ProbeAsciiHexCandidate(data, "head-hex", 0, lineEnd, upperA, bodyStart, data.Length - bodyStart, matches);
            return;
        }

        // Case B: key=hex or key:hex on first line (e.g. checksum=DEADBEEF\n<body>)
        TryProbeKeyedAsciiHexLine(data, "head-hex", 0, lineEnd, bodyStart, data.Length - bodyStart, matches);
    }

    static void ProbeAsciiHexTail(ReadOnlySpan<byte> data, List<VerifiedSaveChecksum> matches)
    {
        int end = data.Length;
        if (end > 0 && data[end - 1] == (byte)'\n') end--;
        if (end > 0 && data[end - 1] == (byte)'\r') end--;
        if (end < 12) return;

        // Check bare trailing hex preceded by separator (\n, \r\n, :, |, =, ,, space)
        ReadOnlySpan<int> hexLens = [64, 32, 8];
        foreach (int hl in hexLens)
        {
            if (end <= hl + 4) continue;
            int hexStart = end - hl;
            byte prev = data[hexStart - 1];
            bool isSep = prev is (byte)'\n' or (byte)':' or (byte)'|' or (byte)'=' or (byte)',' or (byte)' ';
            if (!isSep || !TryParseAsciiHex(data.Slice(hexStart, hl), out bool upper)) continue;

            if (prev == (byte)'\n')
            {
                int beforeNl = hexStart - 1;
                int beforeEol = (beforeNl > 0 && data[beforeNl - 1] == (byte)'\r') ? beforeNl - 1 : beforeNl;
                // Body without line break
                ProbeAsciiHexCandidate(data, "tail-hex", hexStart, hl, upper, 0, beforeEol, matches);
                // Body including line break
                ProbeAsciiHexCandidate(data, "tail-hex", hexStart, hl, upper, 0, hexStart, matches);
            }
            else
            {
                // Body before delimiter (e.g. "payload|a1b2c3d4")
                ProbeAsciiHexCandidate(data, "tail-hex", hexStart, hl, upper, 0, hexStart - 1, matches);
            }
        }

        // Also check keyed last line: "<body_lines>\nkey=hex[\r\n]" (body is everything before last line)
        int lastNl = data.Slice(0, end).LastIndexOf((byte)'\n');
        if (lastNl >= 4 && end - (lastNl + 1) is >= 10 and <= 110)
        {
            int lineStart = lastNl + 1;
            int beforeEol = (lastNl > 0 && data[lastNl - 1] == (byte)'\r') ? lastNl - 1 : lastNl;
            // Body excluding trailing newline before checksum line
            TryProbeKeyedAsciiHexLine(data, "tail-hex", lineStart, end, 0, beforeEol, matches);
            // Body including trailing newline before checksum line
            TryProbeKeyedAsciiHexLine(data, "tail-hex", lineStart, end, 0, lineStart, matches);
        }
    }

    static void TryProbeKeyedAsciiHexLine(
        ReadOnlySpan<byte> data,
        string pos,
        int lineStart,
        int lineEnd,
        int rangeStart,
        int rangeLength,
        List<VerifiedSaveChecksum> matches)
    {
        ReadOnlySpan<byte> line = data.Slice(lineStart, lineEnd - lineStart);
        int eq = line.IndexOfAny((byte)'=', (byte)':');
        if (eq <= 0 || eq > 32) return;
        // Validate key token [A-Za-z0-9_.-] with optional trailing spaces before '=' or ':'
        int keyEnd = eq;
        while (keyEnd > 0 && line[keyEnd - 1] == (byte)' ') keyEnd--;
        if (keyEnd <= 0) return;
        for (int i = 0; i < keyEnd; i++)
        {
            byte b = line[i];
            bool ok = (b is >= (byte)'A' and <= (byte)'Z')
                || (b is >= (byte)'a' and <= (byte)'z')
                || (b is >= (byte)'0' and <= (byte)'9')
                || b is (byte)'_' or (byte)'-' or (byte)'.';
            if (!ok) return;
        }
        int valStart = eq + 1;
        while (valStart < line.Length && line[valStart] == (byte)' ') valStart++;
        int valLen = line.Length - valStart;
        if (valLen is not (8 or 32 or 64)) return;
        if (!TryParseAsciiHex(line.Slice(valStart, valLen), out bool upper)) return;

        ProbeAsciiHexCandidate(data, pos, lineStart + valStart, valLen, upper, rangeStart, rangeLength, matches);
    }

    static void Probe4ByteSlot(
        ReadOnlySpan<byte> data,
        string pos,
        int slotOffset,
        int rangeStart,
        int rangeLength,
        List<VerifiedSaveChecksum> matches)
    {
        uint slotLe = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(slotOffset, 4));
        uint slotBe = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(slotOffset, 4));
        ReadOnlySpan<byte> body = data.Slice(rangeStart, rangeLength);

        uint crc32 = ComputeCrc32(body);
        if (crc32 == slotLe) matches.Add(Create4Byte("CRC32", pos, bigEndian: false, slotOffset, rangeStart, rangeLength));
        if (crc32 == slotBe) matches.Add(Create4Byte("CRC32", pos, bigEndian: true, slotOffset, rangeStart, rangeLength));

        uint crc32c = ComputeCrc32C(body);
        if (crc32c == slotLe) matches.Add(Create4Byte("CRC32C", pos, bigEndian: false, slotOffset, rangeStart, rangeLength));
        if (crc32c == slotBe) matches.Add(Create4Byte("CRC32C", pos, bigEndian: true, slotOffset, rangeStart, rangeLength));

        uint adler = ComputeAdler32(body);
        // Reject trivial/low-entropy Adler32 collisions (e.g. all-zero payload produces (k<<16)|1, which matches ordinary version/count headers).
        if ((adler == slotLe || adler == slotBe) && HasEnoughNonZeroBytes(body, minNonZero: 4) && (adler & 0xFFFFu) != 1u)
        {
            if (adler == slotLe) matches.Add(Create4Byte("Adler32", pos, bigEndian: false, slotOffset, rangeStart, rangeLength));
            if (adler == slotBe) matches.Add(Create4Byte("Adler32", pos, bigEndian: true, slotOffset, rangeStart, rangeLength));
        }
    }

    static bool HasEnoughNonZeroBytes(ReadOnlySpan<byte> span, int minNonZero)
    {
        int count = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != 0 && ++count >= minNonZero) return true;
        }
        return false;
    }

    /// <summary>
    /// If <paramref name="original"/> carries an unambiguous verified checksum,
    /// <paramref name="modified"/> has identical length, and none of <paramref name="editedSpans"/> overlap
    /// the checksum bytes, recalculates and writes the updated checksum into <paramref name="modified"/>.
    /// </summary>
    public static bool TryRecalculateIfSafe(
        ReadOnlySpan<byte> original,
        byte[] modified,
        IReadOnlyList<(int Offset, int Length)> editedSpans,
        out VerifiedSaveChecksum? recalculated) =>
        TryRecalculateIfSafe(original, modified, editedSpans, false, out recalculated);

    // Only the tagged GVAS reader can attest to both the structural boundaries
    // and a verified terminal checksum before the rewrite.
    internal static bool TryRecalculateIfSafe(ReadOnlySpan<byte> original, byte[] modified,
        IReadOnlyList<(int Offset, int Length)> editedSpans, bool verifiedGvasTail,
        out VerifiedSaveChecksum? recalculated)
    {
        recalculated = null;
        if (modified == null || original.Length < MinimumSaveLength)
            return false;

        if (!TryDetectUnambiguous(original, out var found) || found == null)
            return false;

        int delta = modified.Length - original.Length;
        if (delta != 0 && !found.IsAsciiHex && !verifiedGvasTail)
            return false;

        int origCsStart = found.ChecksumOffset;
        int csLen = found.ChecksumLength;
        if (csLen <= 0 || origCsStart < 0 || origCsStart + csLen > original.Length)
            return false;

        int origCsEnd = origCsStart + csLen;
        if (editedSpans != null)
        {
            for (int i = 0; i < editedSpans.Count; i++)
            {
                var (off, len) = editedSpans[i];
                if (off < 0 || len < 0)
                    return false;
                if (len > 0 && off < origCsEnd && (long)off + len > origCsStart)
                    return false;
                if (len == 0 && off > origCsStart && off < origCsEnd)
                    return false;
            }
        }

        int csStart = origCsStart;
        int rangeStart = found.RangeStart;
        int rangeLength = found.RangeLength;

        if (found.IsAsciiHex)
        {
            if (found.Position == "head-hex")
            {
                rangeLength += delta;
                if (editedSpans != null)
                {
                    for (int i = 0; i < editedSpans.Count; i++)
                        if (editedSpans[i].Offset < rangeStart) return false;
                }
            }
            else if (found.Position == "tail-hex")
            {
                csStart = origCsStart + delta;
                rangeLength += delta;
                if (editedSpans != null)
                {
                    for (int i = 0; i < editedSpans.Count; i++)
                    {
                        var (off, len) = editedSpans[i];
                        if ((long)off + len > found.RangeStart + found.RangeLength)
                            return false;
                    }
                }
            }
            else if (delta != 0)
            {
                return false;
            }

            if (csStart < 0 || csStart + csLen > modified.Length || rangeStart < 0 || rangeLength < 4 || rangeStart + rangeLength > modified.Length)
                return false;
            // Ensure the checksum bytes in modified are still the untouched original hex bytes.
            if (!modified.AsSpan(csStart, csLen).SequenceEqual(original.Slice(origCsStart, csLen)))
                return false;

            ReadOnlySpan<byte> hexBody = modified.AsSpan(rangeStart, rangeLength);
            string hexStr = found.Algorithm switch
            {
                "MD5" => Convert.ToHexString(ComputeMd5(hexBody)),
                "SHA256" => Convert.ToHexString(ComputeSha256(hexBody)),
                "CRC32" => ComputeCrc32(hexBody).ToString("X8"),
                "CRC32C" => ComputeCrc32C(hexBody).ToString("X8"),
                _ => ComputeAdler32(hexBody).ToString("X8")
            };
            if (!found.UpperCaseHex) hexStr = hexStr.ToLowerInvariant();
            if (hexStr.Length != csLen) return false;
            Encoding.ASCII.GetBytes(hexStr, modified.AsSpan(csStart, csLen));
            string hexPreview = hexStr.Length > 8 ? hexStr[..8] + "…" : hexStr;
            string hexPosZh = PositionLabelZh(found.Position);
            recalculated = found with
            {
                ChecksumOffset = csStart,
                RangeStart = rangeStart,
                RangeLength = rangeLength,
                Summary = $"已自动重算{hexPosZh} {found.Algorithm} ASCII 十六进制校验和（+0x{csStart:X} → {hexPreview}）"
            };
            return true;
        }

        if (delta != 0)
        {
            if (!verifiedGvasTail || origCsEnd != original.Length || rangeStart != 0 || rangeLength != origCsStart)
                return false;
            csStart += delta;
            rangeLength += delta;
            if (csStart < 4 || rangeLength != csStart) return false;
            found = found with { ChecksumOffset = csStart, RangeLength = rangeLength };
        }
        if (csStart + csLen > modified.Length)
            return false;
        // Ensure binary checksum slot bytes in modified were not directly mutated by the edit.
        if (!modified.AsSpan(csStart, csLen).SequenceEqual(original.Slice(origCsStart, csLen)))
            return false;

        ReadOnlySpan<byte> body = modified.AsSpan(rangeStart, rangeLength);
        string posZh = PositionLabelZh(found.Position);

        if (found.Algorithm is "MD5" or "SHA256")
        {
            byte[] updatedDigest = found.Algorithm == "MD5" ? ComputeMd5(body) : ComputeSha256(body);
            updatedDigest.CopyTo(modified.AsSpan(csStart, csLen));
            byte[] verifyDigest = found.Algorithm == "MD5" ? ComputeMd5(modified.AsSpan(rangeStart, rangeLength)) : ComputeSha256(modified.AsSpan(rangeStart, rangeLength));
            if (!modified.AsSpan(csStart, csLen).SequenceEqual(verifyDigest))
            {
                original.Slice(origCsStart, csLen).CopyTo(modified.AsSpan(csStart, csLen));
                return false;
            }
            string hexPreview = Convert.ToHexString(updatedDigest.AsSpan(0, 4));
            recalculated = found with
            {
                Summary = $"已自动重算{posZh} {found.Algorithm} 校验和（+0x{csStart:X} → {hexPreview}…）"
            };
            return true;
        }

        uint updated = found.Algorithm switch
        {
            "CRC32" => ComputeCrc32(body),
            "CRC32C" => ComputeCrc32C(body),
            _ => ComputeAdler32(body)
        };

        if (found.BigEndian)
            BinaryPrimitives.WriteUInt32BigEndian(modified.AsSpan(csStart, 4), updated);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(modified.AsSpan(csStart, 4), updated);

        uint verifyVal = found.BigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(modified.AsSpan(csStart, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(modified.AsSpan(csStart, 4));
        if (verifyVal != updated)
        {
            original.Slice(origCsStart, csLen).CopyTo(modified.AsSpan(csStart, csLen));
            return false;
        }

        string endianZh = found.BigEndian ? "大端" : "小端";
        recalculated = found with
        {
            Summary = $"已自动重算{posZh} {found.Algorithm} 校验和（{endianZh}，+0x{csStart:X} → 0x{updated:X8}）"
        };
        return true;
    }

    static string PositionLabelZh(string pos) => pos switch
    {
        "head" => "头部",
        "tail" => "尾部",
        "head-hex" => "首行",
        "tail-hex" => "末行",
        "header+4" => "头后+4",
        "header+8" => "头后+8",
        "header+12" => "头后+12",
        _ => pos
    };

    static VerifiedSaveChecksum Create4Byte(string algo, string pos, bool bigEndian, int offset, int rangeStart, int rangeLength)
    {
        string posZh = PositionLabelZh(pos);
        string endianZh = bigEndian ? "大端" : "小端";
        return new VerifiedSaveChecksum(
            algo, pos, bigEndian, offset, rangeStart, rangeLength,
            $"{posZh} +0x{offset:X} 标准 {algo}（{endianZh}）",
            ChecksumLength: 4);
    }

    static VerifiedSaveChecksum CreateDigest(string algo, string pos, int offset, int rangeStart, int rangeLength, int length)
    {
        string posZh = PositionLabelZh(pos);
        return new VerifiedSaveChecksum(
            algo, pos, BigEndian: false, offset, rangeStart, rangeLength,
            $"{posZh} +0x{offset:X} 标准 {algo}（{length}B）",
            ChecksumLength: length);
    }

    static VerifiedSaveChecksum CreateAsciiHex(string algo, string pos, int offset, int length, bool upperCase, int rangeStart, int rangeLength)
    {
        string posZh = PositionLabelZh(pos);
        return new VerifiedSaveChecksum(
            algo, pos, BigEndian: false, offset, rangeStart, rangeLength,
            $"{posZh} +0x{offset:X} 标准 {algo}（ASCII {length}位十六进制）",
            ChecksumLength: length,
            IsAsciiHex: true,
            UpperCaseHex: upperCase);
    }
}
