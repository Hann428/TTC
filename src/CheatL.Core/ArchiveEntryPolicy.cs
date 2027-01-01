using System.IO.Compression;
using CheatL.Core.SaveFiles;

namespace CheatL.Core;

// Virtual paths only. Never combine an archive name with a filesystem root.
internal static class ArchiveEntryPolicy
{
    internal const int MaximumEntries = 8192;

    internal static bool SafeName(string name, bool directory = false)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 1024 || name.Any(char.IsControl)
            || name.IndexOfAny(['\\', ':', '%', '?', '*', '"', '<', '>', '|']) >= 0) return false;
        if (directory && name.EndsWith('/')) name = name[..^1];
        var parts = name.Split('/');
        return parts.Length <= 32 && parts.All(p => p.Length is > 0 and <= 255
            && p == p.Trim() && !p.EndsWith('.') && !SavePaths.IsProtectedName(p));
    }

    internal static bool Readable(ZipArchiveEntry entry, int limit, bool allowDirectory = false)
    {
        bool directory = allowDirectory && entry.FullName.EndsWith('/') && entry.Length == 0;
        return !entry.IsEncrypted && entry.Length >= 0 && entry.Length <= limit
            && (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) == 0
            && ((entry.ExternalAttributes >> 16) & 0xF000) != 0xA000
            && SafeName(entry.FullName, directory);
    }

    internal static byte[] Read(ZipArchiveEntry entry, int limit)
    {
        if (!Readable(entry, limit, true)) throw new InvalidDataException("此条目不能安全读取。");
        using var stream = entry.Open();
        byte[] bytes = new byte[checked((int)entry.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || CompressedSaveReader.Crc32(bytes) != entry.Crc32)
            throw new InvalidDataException("压缩包内的文件不完整，请换一份原件。");
        return bytes;
    }
}
