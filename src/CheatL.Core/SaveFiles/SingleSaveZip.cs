using System.Text;
using static CheatL.Core.SaveFiles.CompressedSaveReader;

namespace CheatL.Core.SaveFiles;

// Accept one standard single-disk member. Keep its name, compression method,
// timestamp and comments when rewriting; no member is ever extracted to disk.
internal sealed class SingleSaveZip(byte[] source, string name, int method, int packedAt,
    int packedLength, int plainLength, uint crc, int centralAt, int endRecordAt,
    int descriptorByteCount)
{
    internal string Name { get; } = name;

    internal static SingleSaveZip Read(byte[] bytes, bool allowFolders = false)
    {
        int end = FindEndRecord(bytes);
        if (U16(bytes, end + 4) != 0 || U16(bytes, end + 6) != 0
            || U16(bytes, end + 8) != 1 || U16(bytes, end + 10) != 1)
            throw Invalid("ZIP 必须只有一个文件且不能分卷。");
        uint centralSize = U32(bytes, end + 12), centralPosition = U32(bytes, end + 16);
        if (centralPosition < 30 || centralPosition > end || centralSize != end - centralPosition || centralSize < 46)
            throw Bad();
        int central = (int)centralPosition;
        if (U32(bytes, central) != 0x02014B50 || U32(bytes, central + 42) != 0 || U16(bytes, central + 34) != 0)
            throw Bad();
        int flags = U16(bytes, central + 8), method = U16(bytes, central + 10);
        if ((flags & ~0x080E) != 0 || method is not (0 or 8) || method == 0 && (flags & 6) != 0)
            throw Invalid("ZIP 加密或不支持的压缩方式。");
        uint crc = U32(bytes, central + 16), packed = U32(bytes, central + 20), plain = U32(bytes, central + 24);
        if (plain > SaveFormatDetector.MaximumBytes)
            throw SaveDeflateFrames.ExpandedLimit();
        if (packed > central || method == 0 && packed != plain) throw Bad();
        int nameLength = U16(bytes, central + 28), extraLength = U16(bytes, central + 30), commentLength = U16(bytes, central + 32);
        if (nameLength is 0 or > 1024 || 46 + nameLength + extraLength + commentLength != centralSize) throw Bad();
        var nameData = bytes.AsSpan(central + 46, nameLength);
        if ((flags & 0x800) == 0 && nameData.IndexOfAnyInRange((byte)128, byte.MaxValue) >= 0)
            throw Invalid("ZIP 旧编码成员名称不受支持。");
        string name = SaveFormatDetector.Utf8.GetString(nameData);
        uint attributes = U32(bytes, central + 38);
        bool directory = allowFolders && name.EndsWith('/');
        var parts = (directory ? name[..^1] : name).Split('/');
        if ((!allowFolders && parts.Length > 2) || parts.Length > 32
            || parts.Any(x => x is "" or "." or ".." || x.EndsWith('.') || x != x.Trim()
                || x.IndexOfAny(['\\', ':']) >= 0 || x.Any(char.IsControl) || SavePaths.IsProtectedName(x))
            || (directory ? plain != 0 || (attributes >> 28) is not (0 or 4)
                          : (attributes & 0x10) != 0 || (attributes >> 28) is not (0 or 8)))
            throw Invalid("ZIP 路径、目录或链接不受支持。");
        CheckExtra(bytes.AsSpan(central + 46 + nameLength, extraLength));
        if (U32(bytes, 0) != 0x04034B50 || U16(bytes, 6) != flags || U16(bytes, 8) != method || U16(bytes, 26) != nameLength)
            throw Bad();
        int localExtra = U16(bytes, 28), data = 30 + nameLength + localExtra;
        if (data > central || packed > central - data || !bytes.AsSpan(30, nameLength).SequenceEqual(nameData)) throw Bad();
        CheckExtra(bytes.AsSpan(30 + nameLength, localExtra));
        int descriptor = central - data - (int)packed;
        uint localCrc = U32(bytes, 14), localPacked = U32(bytes, 18), localPlain = U32(bytes, 22);
        if ((flags & 8) == 0)
        {
            if (descriptor != 0 || localCrc != crc || localPacked != packed || localPlain != plain) throw Bad();
        }
        else
        {
            if (descriptor is not (12 or 16)
                || localCrc != 0 && localCrc != crc || localPacked != 0 && localPacked != packed
                || localPlain != 0 && localPlain != plain) throw Bad();
            int at = central - descriptor;
            if (descriptor == 16)
            {
                if (U32(bytes, at) != 0x08074B50) throw Bad();
                at += 4;
            }
            if (U32(bytes, at) != crc || U32(bytes, at + 4) != packed || U32(bytes, at + 8) != plain) throw Bad();
        }
        return new(bytes, name, method, data, (int)packed, (int)plain, crc, central, end, descriptor);
    }

    internal byte[] Unpack()
    {
        var body = source.AsSpan(packedAt, packedLength);
        var payload = method == 0 ? body.ToArray() : Inflate(body);
        if (payload.Length != plainLength || Crc32(payload) != crc)
            throw Invalid("ZIP 成员长度或 CRC32 不匹配。");
        return payload;
    }

    internal byte[] Pack(byte[] payload)
    {
        byte[] body = method == 0 ? payload : Deflate(payload);
        int shift = body.Length - packedLength, newCentral = centralAt + shift;
        var result = new byte[source.Length + shift];
        source.AsSpan(0, packedAt).CopyTo(result);
        body.CopyTo(result, packedAt);
        source.AsSpan(packedAt + packedLength).CopyTo(result.AsSpan(packedAt + body.Length));
        uint nextCrc = Crc32(payload);
        if (descriptorByteCount == 0 || U32(source, 14) != 0) WriteU32(result, 14, nextCrc);
        if (descriptorByteCount == 0 || U32(source, 18) != 0) WriteU32(result, 18, (uint)body.Length);
        if (descriptorByteCount == 0 || U32(source, 22) != 0) WriteU32(result, 22, (uint)payload.Length);
        if (descriptorByteCount > 0) PatchCounts(result, newCentral - 12, nextCrc, body.Length, payload.Length);
        PatchCounts(result, newCentral + 16, nextCrc, body.Length, payload.Length);
        WriteU32(result, endRecordAt + shift + 16, (uint)newCentral);
        return result;
    }

    static void PatchCounts(byte[] bytes, int offset, uint crc, int packed, int plain)
    {
        WriteU32(bytes, offset, crc);
        WriteU32(bytes, offset + 4, (uint)packed);
        WriteU32(bytes, offset + 8, (uint)plain);
    }

    internal static int FindEndRecord(byte[] bytes)
    {
        int earliest = Math.Max(0, bytes.Length - 22 - ushort.MaxValue);
        for (int i = bytes.Length - 22; i >= earliest; i--)
            if (U32(bytes, i) == 0x06054B50 && U16(bytes, i + 20) == bytes.Length - i - 22)
                return i;
        throw Bad();
    }

    static void CheckExtra(ReadOnlySpan<byte> extra)
    {
        while (!extra.IsEmpty)
        {
            if (extra.Length < 4 || U16(extra, 2) > extra.Length - 4) throw Bad();
            if (U16(extra, 0) is 0x0001 or 0x9901 or 0x7075)
                throw Invalid("ZIP64、AES 或替代成员路径扩展不受支持。");
            extra = extra[(4 + U16(extra, 2))..];
        }
    }

    static InvalidDataException Bad() => Invalid("ZIP 目录、成员头或校验记录损坏。");
}
