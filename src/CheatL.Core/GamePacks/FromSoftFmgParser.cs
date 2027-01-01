// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;

namespace CheatL.Core.GamePacks;

public sealed record FromSoftFmgEntry(int Id, string Text);

/// <summary>
/// Clean-room, strictly read-only binary parser for FromSoftware .fmg localization string tables
/// (version 1: 32-bit offsets used in DeS/DS1/DS2; version 2: 64-bit offsets used in DS3/Sekiro/Elden Ring/AC6).
/// Enforces strict size and entry bounds and fails closed on malformed or truncated inputs.
/// </summary>
public static class FromSoftFmgParser
{
    public const int MaxFileBytes = 8 * 1024 * 1024;
    const int MaxGroups = 65536;
    const int MaxStringOffsets = 262144;
    const int MaxCharsPerString = 512;

    public static IReadOnlyList<FromSoftFmgEntry> ParseFile(
        string filePath,
        int maxEntries = 2000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return [];
        try
        {
            if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0) return [];
            var fi = new FileInfo(filePath);
            if (fi.Length < 28 || fi.Length > MaxFileBytes) return [];
            return Parse(File.ReadAllBytes(filePath), maxEntries, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    public static IReadOnlyList<FromSoftFmgEntry> Parse(
        ReadOnlySpan<byte> data,
        int maxEntries = 2000,
        CancellationToken ct = default)
    {
        if (maxEntries <= 0 || data.Length < 28 || data.Length > MaxFileBytes) return [];

        byte unk00 = data[0];
        byte bigEndianByte = data[1];
        byte version = data[2];
        byte unk03 = data[3];

        // Standard FMG header invariants: unk00 == 0, bigEndian in {0,1}, version in {1,2}, unk03 == 0
        if (unk00 != 0 || (bigEndianByte != 0 && bigEndianByte != 1) || (version != 1 && version != 2) || unk03 != 0)
            return [];

        bool bigEndian = bigEndianByte == 1;
        int fileSize = ReadInt32(data.Slice(0x04, 4), bigEndian);
        if (fileSize < 28 || fileSize > data.Length) return [];

        int groupCount = ReadInt32(data.Slice(0x0C, 4), bigEndian);
        int stringCount = ReadInt32(data.Slice(0x10, 4), bigEndian);
        if (groupCount <= 0 || groupCount > MaxGroups || stringCount <= 0 || stringCount > MaxStringOffsets)
            return [];

        long stringOffsetsOffset;
        int groupTableOffset;
        int groupEntrySize;
        int stringOffsetSize;

        if (version == 2)
        {
            if (data.Length < 40) return [];
            stringOffsetsOffset = ReadInt64(data.Slice(0x18, 8), bigEndian);
            groupTableOffset = 0x28;
            groupEntrySize = 16;
            stringOffsetSize = 8;
        }
        else
        {
            stringOffsetsOffset = ReadInt32(data.Slice(0x14, 4), bigEndian);
            groupTableOffset = 0x1C;
            groupEntrySize = 12;
            stringOffsetSize = 4;
        }

        long groupTableEnd = (long)groupTableOffset + (long)groupCount * groupEntrySize;
        if (groupTableEnd > fileSize) return [];

        long stringOffsetsBytes = (long)stringCount * stringOffsetSize;
        if (stringOffsetsOffset < groupTableOffset || stringOffsetsOffset > fileSize
            || stringOffsetsBytes > fileSize - stringOffsetsOffset)
            return [];

        var results = new List<FromSoftFmgEntry>(Math.Min(maxEntries, 256));
        var encoding = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;

        for (int g = 0; g < groupCount && results.Count < maxEntries; g++)
        {
            ct.ThrowIfCancellationRequested();
            int gOff = groupTableOffset + g * groupEntrySize;
            int offsetIndex = ReadInt32(data.Slice(gOff, 4), bigEndian);
            int firstId = ReadInt32(data.Slice(gOff + 4, 4), bigEndian);
            int lastId = ReadInt32(data.Slice(gOff + 8, 4), bigEndian);

            if (offsetIndex < 0 || lastId < firstId) continue;
            long rangeCount = (long)lastId - firstId + 1;
            if (rangeCount <= 0 || rangeCount > MaxStringOffsets) continue;
            if ((long)offsetIndex + rangeCount > stringCount) continue;

            for (long i = 0; i < rangeCount && results.Count < maxEntries; i++)
            {
                if ((i & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                long ptrPos = stringOffsetsOffset + (offsetIndex + i) * stringOffsetSize;
                long strOff = stringOffsetSize == 8
                    ? ReadInt64(data.Slice((int)ptrPos, 8), bigEndian)
                    : ReadInt32(data.Slice((int)ptrPos, 4), bigEndian);

                if (strOff <= 0 || strOff >= fileSize) continue;
                string? text = ReadNullTerminatedUtf16(data, (int)strOff, fileSize, encoding);
                if (string.IsNullOrWhiteSpace(text)) continue;

                results.Add(new FromSoftFmgEntry((int)(firstId + i), text));
            }
        }

        return results;
    }

    static string? ReadNullTerminatedUtf16(ReadOnlySpan<byte> data, int offset, int limit, Encoding encoding)
    {
        int maxBytes = Math.Min(limit - offset, MaxCharsPerString * 2);
        int end = offset;
        while (end + 1 < offset + maxBytes)
        {
            if (data[end] == 0 && data[end + 1] == 0)
                break;
            end += 2;
        }
        int byteLen = end - offset;
        if (byteLen <= 0) return null;
        string s = encoding.GetString(data.Slice(offset, byteLen)).Trim();
        return s.Length == 0 ? null : s.Replace("\r\n", " ").Replace('\n', ' ');
    }

    static int ReadInt32(ReadOnlySpan<byte> span, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadInt32BigEndian(span) : BinaryPrimitives.ReadInt32LittleEndian(span);

    static long ReadInt64(ReadOnlySpan<byte> span, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadInt64BigEndian(span) : BinaryPrimitives.ReadInt64LittleEndian(span);
}
