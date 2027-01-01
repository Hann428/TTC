// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;

namespace CheatL.GodotProbe;

internal static class Godot4PackedScene
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    const uint InlineName = 1u << 31;
    const uint DeferredPath = 1u << 30;
    const uint ResourceUids = 2;
    const uint ScriptClass = 8;

    readonly record struct ExternalReference(uint Index);

    // Only exported Godot 4.3 desktop PackedScenes with a direct root script provide a hint.
    internal static string? RootScript(byte[] bytes)
    {
        if (bytes.Length < 64 || !bytes.AsSpan(0, 4).SequenceEqual("RSRC"u8)
            || !bytes.AsSpan(^4).SequenceEqual("RSRC"u8)) return null;
        try
        {
            using var stream = new MemoryStream(bytes, false);
            using var reader = new BinaryReader(stream, Utf8);
            stream.Position = 4;
            if (reader.ReadUInt32() != 0 || reader.ReadUInt32() != 0
                || reader.ReadUInt32() != 4 || reader.ReadUInt32() is not (3 or 4) || reader.ReadUInt32() != 6
                || Word(reader) != "PackedScene") return null;
            reader.ReadUInt64(); // Import metadata offset.
            uint flags = reader.ReadUInt32();
            if ((flags & ~(1u | ResourceUids | ScriptClass)) != 0) return null;
            reader.ReadUInt64(); // Resource UID.
            if ((flags & ScriptClass) != 0) Word(reader);
            Skip(reader, 44); // Reserved header words.

            var strings = new string[Count(reader)];
            for (int i = 0; i < strings.Length; i++) strings[i] = Word(reader);
            var external = new (string Kind, string Path)[Count(reader)];
            for (int i = 0; i < external.Length; i++)
            {
                external[i] = (Word(reader), Word(reader));
                if ((flags & ResourceUids) != 0) reader.ReadUInt64();
            }
            var offsets = new ulong[Count(reader)];
            for (int i = 0; i < offsets.Length; i++)
            {
                Word(reader);
                offsets[i] = reader.ReadUInt64();
            }
            long footer = bytes.Length - 4;
            if (offsets.Length == 0 || offsets.Any(offset => offset < (ulong)stream.Position || offset >= (ulong)footer)
                || offsets.Distinct().Count() != offsets.Length) return null;
            stream.Position = (long)offsets[^1];
            if (Word(reader) != "PackedScene") return null;
            var properties = new HashSet<string>(StringComparer.Ordinal);
            Dictionary<string, object?>? bundle = null;
            int propertyCount = Count(reader);
            for (int i = 0; i < propertyCount; i++)
            {
                string name = Name(reader, strings);
                if (!properties.Add(name)) return null;
                object? value = Variant(reader, strings);
                if (name == "_bundled") bundle = value as Dictionary<string, object?>;
            }
            if (stream.Position != footer || bundle == null || bundle.ContainsKey("base_scene")
                || bundle.GetValueOrDefault("version") is not 3
                || bundle.GetValueOrDefault("node_count") is not int nodeCount || nodeCount <= 0
                || bundle.GetValueOrDefault("names") is not string[] names
                || bundle.GetValueOrDefault("nodes") is not int[] nodes
                || bundle.GetValueOrDefault("variants") is not object?[] variants
                || nodes.Length < 7 || nodes[0] != -1 || nodes[1] != -1 || nodes[4] != -1
                || (uint)nodes[2] >= (uint)names.Length || nodes[5] < 0
                || nodes[5] > (nodes.Length - 7) / 2 || nodeCount > nodes.Length / 7) return null;

            ExternalReference? root = null;
            int rootPropertyEnd = 6 + nodes[5] * 2;
            for (int i = 6; i < rootPropertyEnd; i += 2)
            {
                uint flagsAndName = (uint)nodes[i];
                uint index = flagsAndName & (DeferredPath - 1);
                uint value = (uint)nodes[i + 1];
                if ((flagsAndName & InlineName) != 0 || index >= (uint)names.Length || value >= (uint)variants.Length)
                    return null;
                if (names[index] != "script") continue;
                if ((flagsAndName & DeferredPath) != 0 || root != null || variants[value] is not ExternalReference reference)
                    return null;
                root = reference;
            }
            if (root is not { Index: var externalIndex } || externalIndex >= (uint)external.Length) return null;
            var script = external[externalIndex];
            return script.Kind is "Script" or "GDScript" && script.Path.EndsWith(".gd", StringComparison.Ordinal)
                && Godot4ProjectSettings.IsResourcePath(script.Path) ? script.Path : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or DecoderFallbackException)
        {
            return null;
        }
    }

    static object? Variant(BinaryReader reader, string[] strings, int depth = 0)
    {
        if (depth >= 8) throw new InvalidDataException("场景变体嵌套超过预算");
        uint kind = reader.ReadUInt32();
        switch (kind)
        {
            case 1: return null; // Nil.
            case 2: Skip(reader, 4); return null;
            case 3: return reader.ReadInt32();
            case 5 or 44: return Word(reader); // String and StringName.
            case 24: // Resource references. Only indices into the external resource table are eligible.
                return reader.ReadUInt32() switch
                {
                    0 => null,
                    2 => ReadUnusedIndex(reader),
                    3 => new ExternalReference(reader.ReadUInt32()),
                    _ => throw new InvalidDataException("不支持的场景资源引用")
                };
            case 26:
                int pairs = Count(reader, sharedFlag: true);
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < pairs; i++)
                {
                    if (Variant(reader, strings, depth + 1) is not string key
                        || !map.TryAdd(key, Variant(reader, strings, depth + 1)))
                        throw new InvalidDataException("场景字典键无效或重复");
                }
                return map;
            case 30:
                var values = new object?[Count(reader, sharedFlag: true)];
                for (int i = 0; i < values.Length; i++) values[i] = Variant(reader, strings, depth + 1);
                return values;
            case 32:
                var integers = new int[Count(reader)];
                for (int i = 0; i < integers.Length; i++) integers[i] = reader.ReadInt32();
                return integers;
            case 34:
                var names = new string[Count(reader)];
                for (int i = 0; i < names.Length; i++) names[i] = Word(reader);
                return names;
            case 22:
                int parts = reader.ReadUInt16() + (reader.ReadUInt16() & 0x7fff);
                if (parts > 8192) throw new InvalidDataException("场景节点路径超过预算");
                for (int i = 0; i < parts; i++) Name(reader, strings);
                return null;
            default:
                int words = kind switch
                {
                    4 => 1,
                    10 or 45 or 40 or 41 => 2,
                    12 or 47 => 3,
                    11 or 13 or 14 or 20 or 46 or 50 or 51 => 4,
                    15 or 18 => 6,
                    16 => 9,
                    17 => 12,
                    52 => 16,
                    _ => throw new InvalidDataException("不支持的场景变体类型")
                };
                Skip(reader, words * 4);
                return null;
        }
    }

    static object? ReadUnusedIndex(BinaryReader reader)
    {
        reader.ReadUInt32();
        return null;
    }

    static int Count(BinaryReader reader, bool sharedFlag = false)
    {
        uint count = reader.ReadUInt32();
        if (sharedFlag) count &= ~InlineName;
        if (count > 8192 || count > (ulong)(reader.BaseStream.Length - reader.BaseStream.Position) / 4)
            throw new InvalidDataException("场景表超出预算");
        return (int)count;
    }

    static void Skip(BinaryReader reader, int length)
    {
        var stream = reader.BaseStream;
        if (length > stream.Length - stream.Position) throw new EndOfStreamException();
        stream.Position += length;
    }

    static string Name(BinaryReader reader, string[] strings)
    {
        uint index = reader.ReadUInt32();
        if ((index & InlineName) != 0) return Word(reader, index & ~InlineName);
        if (index >= (uint)strings.Length) throw new InvalidDataException("场景字符串索引无效");
        return strings[index];
    }

    static string Word(BinaryReader reader, uint? size = null)
    {
        uint length = size ?? reader.ReadUInt32();
        if (length > 8192 || length > (ulong)(reader.BaseStream.Length - reader.BaseStream.Position))
            throw new InvalidDataException("场景字符串超出预算");
        var bytes = reader.ReadBytes((int)length);
        if (bytes.Length > 0 && bytes[^1] == 0) Array.Resize(ref bytes, bytes.Length - 1);
        string text = Utf8.GetString(bytes);
        return text.Contains('\0') ? throw new InvalidDataException("无效场景字符串") : text;
    }
}
