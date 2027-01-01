// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;

namespace CheatL.Core;

public readonly record struct GodotPackVersion(uint Format, uint Major, uint Minor, uint Patch, bool Embedded)
{
    public string Version => $"{Major}.{Minor}.{Patch}";
}

public readonly record struct GodotPackLocation(long Start, long End)
{
    public const uint Magic = 0x43504447;

    public static string? FindSidecar(string executable)
    {
        try { return ReadSidecar(executable)?.Path; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static GodotPackVersion? ReadVersion(string executable)
    {
        try
        {
            using var image = File.OpenRead(executable);
            return LocatePackage(executable, image)?.Version;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static (string Path, GodotPackLocation? Embedded, GodotPackVersion Version)?
        LocatePackage(string executable, Stream image)
    {
        // A recognizable header preserves the package's priority even if no installed reader
        // supports its format or engine version. Only a missing or malformed header is skipped.
        if (FindEmbedded(image) is { } embedded && ReadVersion(image, embedded, true) is { } embeddedVersion)
            return (executable, embedded, embeddedVersion);
        if (ReadSidecar(executable) is { } sidecar)
            return (sidecar.Path, null, sidecar.Version);
        return null;
    }

    static (string Path, GodotPackVersion Version)? ReadSidecar(string executable)
    {
        string sameName = Path.ChangeExtension(executable, ".pck");
        if (ReadSidecarVersion(sameName) is { } version) return (sameName, version);
        string appended = executable + ".pck";
        if (!string.Equals(appended, sameName, StringComparison.OrdinalIgnoreCase)
            && ReadSidecarVersion(appended) is { } appendedVersion)
            return (appended, appendedVersion);
        return null;
    }

    static GodotPackVersion? ReadSidecarVersion(string path)
    {
        try
        {
            using var pack = File.OpenRead(path);
            return ReadVersion(pack, new(0, pack.Length), false);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException
            || e is UnauthorizedAccessException && Directory.Exists(path))
        {
            return null;
        }
    }

    static GodotPackVersion? ReadVersion(Stream stream, GodotPackLocation location, bool embedded)
    {
        Span<byte> header = stackalloc byte[20];
        if (location.End - location.Start < header.Length || !ReadAt(stream, location.Start, header)
            || BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic) return null;
        uint format = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        uint major = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        uint minor = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        uint patch = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        return major is > 0 and <= 255 && minor <= 255 && patch <= 65535
            ? new(format, major, minor, patch, embedded) : null;
    }

    public static GodotPackLocation? FindEmbedded(Stream image)
    {
        if (!image.CanRead || !image.CanSeek) return null;
        Span<byte> dos = stackalloc byte[64];
        if (!ReadAt(image, 0, dos) || !dos[..2].SequenceEqual("MZ"u8)) return null;
        long peOffset = BinaryPrimitives.ReadUInt32LittleEndian(dos[60..]);
        Span<byte> pe = stackalloc byte[26];
        if (peOffset < dos.Length || !ReadAt(image, peOffset, pe) || !pe[..4].SequenceEqual("PE\0\0"u8)) return null;
        int minimumOptionalSize = (BinaryPrimitives.ReadUInt16LittleEndian(pe[4..]),
            BinaryPrimitives.ReadUInt16LittleEndian(pe[24..])) switch
        {
            (0x14c, 0x10b) => 96,
            (0x8664 or 0xaa64, 0x20b) => 112,
            _ => 0
        };
        if (minimumOptionalSize == 0) return null;
        int sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(pe[6..]);
        int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(pe[20..]);
        long sectionTable = peOffset + 24 + optionalSize;
        long headersEnd = sectionTable + sectionCount * 40;
        if (sectionCount is < 1 or > 96 || optionalSize < minimumOptionalSize || headersEnd > image.Length) return null;

        Span<byte> section = stackalloc byte[40];
        Span<byte> alignedHeader = stackalloc byte[11];
        for (int i = 0; i < sectionCount; i++)
        {
            if (!ReadAt(image, sectionTable + i * 40, section)) return null;
            if (!section[..4].SequenceEqual("pck\0"u8)) continue;
            long start = BinaryPrimitives.ReadUInt32LittleEndian(section[20..]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(section[16..]);
            if (start < headersEnd || size < alignedHeader.Length || start > image.Length - size) break;
            if (!ReadAt(image, start, alignedHeader)) break;
            int alignment = alignedHeader.IndexOf("GDPC"u8);
            if (alignment < 0) break;
            long end = start + size;
            long header = start + alignment;
            return Footer(image, end, headersEnd) is { } footer && footer.Start == header
                ? footer : new(header, end);
        }
        return Footer(image, image.Length, headersEnd)
            ?? (SecurityDirectoryOffset(image, peOffset, BinaryPrimitives.ReadUInt16LittleEndian(pe[24..]), optionalSize, headersEnd) is { } certStart
                ? Footer(image, certStart, headersEnd)
                : null);
    }

    static long? SecurityDirectoryOffset(Stream image, long peOffset, ushort optMagic, int optionalSize, long headersEnd)
    {
        int dirOffset = optMagic switch
        {
            0x10b => 128,
            0x20b => 144,
            _ => 0
        };
        if (dirOffset == 0 || optionalSize < dirOffset + 8) return null;
        Span<byte> entry = stackalloc byte[8];
        if (!ReadAt(image, peOffset + 24 + dirOffset, entry)) return null;
        long certStart = BinaryPrimitives.ReadUInt32LittleEndian(entry);
        long certSize = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
        return certStart > headersEnd && certSize > 0 && certStart <= image.Length - certSize
            ? certStart
            : null;
    }

    static GodotPackLocation? Footer(Stream image, long end, long headersEnd)
    {
        Span<byte> footer = stackalloc byte[12];
        long payloadEnd = end - footer.Length;
        if (!ReadAt(image, payloadEnd, footer) || BinaryPrimitives.ReadUInt32LittleEndian(footer[8..]) != Magic)
            return null;
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(footer);
        if (payloadEnd < headersEnd || size < 4 || size > (ulong)(payloadEnd - headersEnd)) return null;
        long start = payloadEnd - (long)size;
        Span<byte> magic = stackalloc byte[4];
        return ReadAt(image, start, magic) && BinaryPrimitives.ReadUInt32LittleEndian(magic) == Magic
            ? new(start, payloadEnd) : null;
    }

    static bool ReadAt(Stream image, long offset, Span<byte> data)
    {
        if (offset < 0 || offset > image.Length - data.Length) return false;
        image.Position = offset;
        image.ReadExactly(data);
        return true;
    }
}
