// SPDX-License-Identifier: GPL-3.0-or-later
// PCK v1 layout: Godot 3 core/io/file_access_pack.cpp. Read-only, no extraction or execution.
using System.Diagnostics;
using System.Text;
using CheatL.Core;
namespace CheatL.GodotProbe;

public sealed record PackText(string Path, string Text);
public sealed record PackBytes(string Path, byte[] Bytes);
public sealed class PackReadBudget(long maximumBytes = 8 * 1048576)
{
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly long maxBytes = maximumBytes > 0 ? maximumBytes : 8 * 1048576;
    public long Bytes { get; private set; }
    public void Charge(int count)
    {
        if (count < 0 || Bytes + count > maxBytes || clock.Elapsed.TotalSeconds > 3)
            throw new InvalidDataException("资源名称读取达到预算上限");
        Bytes += count;
    }
}

public static class GodotPack
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    public static IReadOnlyList<PackText> ReadTexts(Stream stream, Func<string, bool> select, PackReadBudget budget)
        => ReadBytes(stream,select,budget,65536).Select(e=>new PackText(e.Path,Utf8.GetString(e.Bytes))).ToArray();
    public static IReadOnlyList<PackText> ReadGodot4Texts(Stream stream, Func<string, bool> select,
        PackReadBudget budget, GodotPackLocation? embedded = null)
        => ReadGodot4Bytes(stream, select, budget, embedded, 65536)
            .Select(e => new PackText(e.Path, Utf8.GetString(e.Bytes))).ToArray();
    public static IReadOnlyList<PackBytes> ReadGodot4Bytes(Stream stream, Func<string, bool> select,
        PackReadBudget budget, GodotPackLocation? embedded = null, int maximumEntry = 262144)
    {
        if (maximumEntry is < 1 or > 262144) throw new ArgumentOutOfRangeException(nameof(maximumEntry));
        var index = GodotPackIndex.Read(stream, budget, embedded);
        if (index.Major != 4 || index.Format is not (2 or 3))
            throw new InvalidDataException("当前入口仅支持 Godot 4 PCK v2/v3 资源包");
        var result = new List<PackBytes>();
        foreach (var entry in index.Entries)
        {
            if (entry.Encrypted || !select(entry.Path)) continue;
            if (entry.Size > (ulong)maximumEntry || result.Count >= 2048)
                throw new InvalidDataException("属性资源超出读取上限");
            int count = (int)entry.Size;
            budget.Charge(count);
            var data = new byte[count];
            if (count > 0)
            {
                stream.Position = (long)entry.Offset;
                stream.ReadExactly(data);
            }
            result.Add(new(entry.Path, data));
        }
        return result;
    }
    public static IReadOnlyList<PackBytes> ReadBytes(Stream stream, Func<string, bool> select, PackReadBudget budget, int maximumEntry = 262144)
    {
        if(maximumEntry is < 1 or > 262144) throw new ArgumentOutOfRangeException(nameof(maximumEntry));
        if (!stream.CanSeek || !stream.CanRead) throw new InvalidDataException("资源包必须可只读定位");
        using var reader = new BinaryReader(stream, Utf8, leaveOpen: true);
        byte[] Bytes(int count)
        {
            budget.Charge(count);
            var data = reader.ReadBytes(count);
            if (data.Length != count) throw new InvalidDataException("资源包内容截断");
            return data;
        }
        uint U32() => BitConverter.ToUInt32(Bytes(4));
        ulong U64() => BitConverter.ToUInt64(Bytes(8));
        stream.Position = 0;
        if (U32() != 0x43504447 || U32() != 1) throw new InvalidDataException("暂不支持此 PCK 格式");
        uint major = U32(); U32(); U32();
        if (major != 3) throw new InvalidDataException("当前仅支持 Godot 3 资源目录");
        Bytes(64);
        uint count = U32();
        if (count > 50000) throw new InvalidDataException("资源目录条目过多");
        var selected = new List<(string Path, ulong Offset, ulong Size)>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        for (uint i = 0; i < count; i++)
        {
            uint n = U32();
            if (n == 0 || n > 1024) throw new InvalidDataException("资源路径长度无效");
            var path = Utf8.GetString(Bytes((int)n)).TrimEnd('\0');
            if (!path.StartsWith("res://", StringComparison.Ordinal) || path.Any(char.IsControl) || !paths.Add(path))
                throw new InvalidDataException("资源路径无效或重复");
            ulong offset = U64(), size = U64(); Bytes(16);
            if (offset > (ulong)stream.Length || size > (ulong)stream.Length - offset)
                throw new InvalidDataException("资源偏移超出文件范围");
            if (select(path))
            {
                if (size > (ulong)maximumEntry || selected.Count >= 2048) throw new InvalidDataException("属性资源超出读取上限");
                selected.Add((path, offset, size));
            }
            if (stream.Position > 4 * 1048576) throw new InvalidDataException("资源目录超出读取上限");
        }
        long end = stream.Position;
        var result = new List<PackBytes>();
        foreach (var entry in selected)
        {
            if (entry.Offset < (ulong)end) throw new InvalidDataException("资源内容与目录重叠");
            stream.Position = (long)entry.Offset;
            result.Add(new(entry.Path, Bytes((int)entry.Size)));
        }
        return result;
    }
}
