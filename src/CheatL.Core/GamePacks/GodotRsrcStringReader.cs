// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;

namespace CheatL.Core.GamePacks;

public sealed record GodotRsrcHeaderInfo(
    int VersionMajor,
    int VersionMinor,
    int FormatVersion,
    string ResourceType,
    IReadOnlyList<string> StringTable);

/// <summary>
/// Clean-room, strictly read-only, bounded Godot 3 / 4 binary resource ("RSRC": .res / .scn) header &amp; string-table reader.
/// Extracts node, script property, and signal names from uncompressed RSRC binary resources with strict size bounds.
/// </summary>
public static class GodotRsrcStringReader
{
    public const int MaxReadBytes = 2 * 1024 * 1024;
    public const int MaxStringTableEntries = 65_536;
    public const int MaxSingleStringBytes = 512;

    public static GodotRsrcHeaderInfo? TryInspectFile(string path, int maxStrings = 4096, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 80) return null;
            int toRead = (int)Math.Min(fs.Length, MaxReadBytes);
            byte[] buf = new byte[toRead];
            int total = 0;
            while (total < toRead)
            {
                ct.ThrowIfCancellationRequested();
                int n = fs.Read(buf, total, toRead - total);
                if (n <= 0) break;
                total += n;
            }
            return TryParse(buf.AsSpan(0, total), maxStrings, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    public static GodotRsrcHeaderInfo? TryParse(ReadOnlySpan<byte> data, int maxStrings = 4096, CancellationToken ct = default)
    {
        maxStrings = Math.Clamp(maxStrings, 1, MaxStringTableEntries);
        if (data.Length < 80) return null;
        // Standard uncompressed Godot binary resource magic ("RSRC"); compressed ("RSCC") fails closed cleanly.
        if (!data[..4].SequenceEqual("RSRC"u8)) return null;

        int pos = 4;
        if (!TryReadUInt32(data, ref pos, out uint bigEndian) || bigEndian != 0) return null;
        if (!TryReadUInt32(data, ref pos, out uint useReal64) || useReal64 > 1) return null;
        if (!TryReadUInt32(data, ref pos, out uint verMajor) || verMajor is < 2 or > 6) return null;
        if (!TryReadUInt32(data, ref pos, out uint verMinor) || verMinor > 99) return null;
        if (!TryReadUInt32(data, ref pos, out uint verFormat) || verFormat is < 1 or > 10) return null;

        if (!TryReadGodotUnicodeString(data, ref pos, out string resType)) return null;

        // Godot 4 (format >= 4): importmd_ofs(8) + flags(4) + uid(8) + optional script_class + reserved[11](44)
        // Godot 3 (format <= 3): importmd_ofs(8) + reserved[14](56) (no flags, no uid)
        if (pos + 8 > data.Length) return null;
        pos += 8; // importmd_ofs
        if (verFormat >= 4)
        {
            if (pos + 12 > data.Length) return null;
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            pos += 8; // ResourceUID::ID
            // Optional script_class (when FORMAT_FLAG_HAS_SCRIPT_CLASS = 8 in Godot 4 format >= 5)
            if (verFormat >= 5 && (flags & 8u) != 0)
            {
                if (!TryReadGodotUnicodeString(data, ref pos, out _)) return null;
            }
        }
        int reservedBytes = verFormat >= 4 ? 11 * 4 : 14 * 4;
        if (pos + reservedBytes + 4 > data.Length) return null;
        pos += reservedBytes;

        if (!TryReadUInt32(data, ref pos, out uint stringCount) || stringCount > MaxStringTableEntries)
            return null;

        int limit = (int)Math.Min(stringCount, (uint)maxStrings);
        var strings = new List<string>(Math.Min(limit, 256));
        for (int i = 0; i < limit; i++)
        {
            if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
            if (!TryReadGodotUnicodeString(data, ref pos, out string s))
                break;
            if (s.Length > 0)
                strings.Add(s);
        }

        return new GodotRsrcHeaderInfo((int)verMajor, (int)verMinor, (int)verFormat, resType, strings);
    }

    static bool TryReadUInt32(ReadOnlySpan<byte> data, ref int pos, out uint value)
    {
        if (pos < 0 || pos + 4 > data.Length) { value = 0; return false; }
        value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        return true;
    }

    static bool TryReadGodotUnicodeString(ReadOnlySpan<byte> data, ref int pos, out string value)
    {
        value = "";
        if (!TryReadUInt32(data, ref pos, out uint len)) return false;
        if (len == 0) return true;
        if (len > MaxSingleStringBytes || (long)pos + len > data.Length) return false;
        var slice = data.Slice(pos, (int)len);
        pos += (int)len;
        int actual = slice.Length > 0 && slice[^1] == 0 ? slice.Length - 1 : slice.Length;
        value = Encoding.UTF8.GetString(slice[..actual]);
        return true;
    }
}
