// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;

namespace CheatL.Core.GamePacks;

public sealed record UnrealUassetHeaderInfo(
    int LegacyFileVersion,
    int FileVersionUE4,
    int FileVersionUE5,
    int TotalHeaderSize,
    string FolderName,
    int NameCount,
    int NameOffset,
    IReadOnlyList<string> Names);

/// <summary>
/// Clean-room, strictly read-only, bounded UE4 / UE5 .uasset / .umap FPackageFileSummary + NameMap reader.
/// Extracts package symbol names (UClass, UProperty, DataTable row keys, gameplay identifiers) directly from
/// package headers without loading engine binaries or extracting archives to disk.
/// </summary>
public static class UnrealUassetNameReader
{
    public const uint PackageFileTag = 0x9E2A83C1u;
    public const int MaxHeaderReadBytes = 2 * 1024 * 1024;
    public const int MaxNameCount = 65_536;
    public const int MaxCustomVersions = 512;
    public const int MaxFStringChars = 1024;

    public static UnrealUassetHeaderInfo? TryInspectFile(string path, int maxNames = 4096, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 48) return null;
            int toRead = (int)Math.Min(fs.Length, MaxHeaderReadBytes);
            byte[] buf = new byte[toRead];
            int total = 0;
            while (total < toRead)
            {
                ct.ThrowIfCancellationRequested();
                int n = fs.Read(buf, total, toRead - total);
                if (n <= 0) break;
                total += n;
            }
            return TryParse(buf.AsSpan(0, total), maxNames, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    public static UnrealUassetHeaderInfo? TryParse(ReadOnlySpan<byte> data, int maxNames = 4096, CancellationToken ct = default)
    {
        maxNames = Math.Clamp(maxNames, 1, MaxNameCount);
        if (data.Length < 48) return null;

        int pos = 0;
        if (!TryReadUInt32(data, ref pos, out uint tag) || tag != PackageFileTag)
            return null;

        if (!TryReadInt32(data, ref pos, out int legacyVer) || legacyVer > -4 || legacyVer < -12)
            return null;

        if (legacyVer != -4)
        {
            if (!TryReadInt32(data, ref pos, out _)) return null; // LegacyUE3Version
        }

        if (!TryReadInt32(data, ref pos, out int verUe4) || verUe4 < 0 || verUe4 > 2000)
            return null;

        int verUe5 = 0;
        if (legacyVer <= -8)
        {
            if (!TryReadInt32(data, ref pos, out verUe5) || verUe5 < 0 || verUe5 > 5000)
                return null;
        }

        if (!TryReadInt32(data, ref pos, out _)) return null; // FileVersionLicenseeUE4

        // UE 5.4+ (legacyVer <= -9) may include FPackageFileVersion / SavedHash before custom versions;
        // validate standard UE4 (-6/-7) & UE5 (-8) CustomVersion array cleanly.
        if (legacyVer <= -2)
        {
            if (!TryReadInt32(data, ref pos, out int customCount) || customCount < 0 || customCount > MaxCustomVersions)
                return null;
            long customBytes = (long)customCount * 20L; // 16B GUID + 4B int32 Version
            if (pos + customBytes > data.Length) return null;
            pos += (int)customBytes;
        }

        if (!TryReadInt32(data, ref pos, out int totalHeaderSize) || totalHeaderSize < pos)
            return null;

        if (!TryReadFString(data, ref pos, out string folderName))
            return null;

        if (!TryReadUInt32(data, ref pos, out _)) return null; // PackageFlags
        if (!TryReadInt32(data, ref pos, out int nameCount) || nameCount < 0 || nameCount > MaxNameCount)
            return null;
        if (!TryReadInt32(data, ref pos, out int nameOffset) || nameOffset < pos || nameOffset > data.Length)
            return null;

        bool hasHashes = verUe4 >= 504 || verUe5 > 0 || verUe4 == 0;
        var names = new List<string>(Math.Min(nameCount, maxNames));
        int nPos = nameOffset;
        int limit = Math.Min(nameCount, maxNames);
        for (int i = 0; i < limit; i++)
        {
            if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
            if (!TryReadFString(data, ref nPos, out string entry))
                break;
            if (hasHashes)
            {
                if (nPos + 4 > data.Length) break;
                nPos += 4; // NonCasePreservingHash (u16) + CasePreservingHash (u16)
            }
            if (entry.Length > 0)
                names.Add(entry);
        }

        if (nameCount > 0 && names.Count == 0)
            return null;

        return new UnrealUassetHeaderInfo(legacyVer, verUe4, verUe5, totalHeaderSize, folderName, nameCount, nameOffset, names);
    }

    static bool TryReadInt32(ReadOnlySpan<byte> data, ref int pos, out int value)
    {
        if (pos < 0 || pos + 4 > data.Length) { value = 0; return false; }
        value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        return true;
    }

    static bool TryReadUInt32(ReadOnlySpan<byte> data, ref int pos, out uint value)
    {
        if (pos < 0 || pos + 4 > data.Length) { value = 0; return false; }
        value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        return true;
    }

    static bool TryReadFString(ReadOnlySpan<byte> data, ref int pos, out string value)
    {
        value = "";
        if (!TryReadInt32(data, ref pos, out int len)) return false;
        if (len == 0) return true;
        if (len > 0)
        {
            if (len > MaxFStringChars || (long)pos + len > data.Length) return false;
            var slice = data.Slice(pos, len);
            pos += len;
            int actual = slice.Length > 0 && slice[^1] == 0 ? slice.Length - 1 : slice.Length;
            value = Encoding.UTF8.GetString(slice[..actual]);
            return true;
        }
        if (len == int.MinValue) return false;
        int chars = -len;
        if (chars > MaxFStringChars || (long)pos + (long)chars * 2L > data.Length) return false;
        var u16 = data.Slice(pos, chars * 2);
        pos += chars * 2;
        int byteLen = u16.Length >= 2 && u16[^1] == 0 && u16[^2] == 0 ? u16.Length - 2 : u16.Length;
        value = Encoding.Unicode.GetString(u16[..byteLen]);
        return true;
    }
}
