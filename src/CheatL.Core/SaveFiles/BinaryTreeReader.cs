using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

// No object deserialization. Every editable span belongs to a fully consumed,
// bounded tree. SaveBackupManager reopens the serialized result before publishing.
internal abstract class BinaryTreeReader(byte[] bytes, SaveFormat format)
{
    protected readonly byte[] Data = bytes;
    protected readonly SaveTree Tree = new(format, bytes);
    protected static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    protected static readonly UTF8Encoding Utf8 = new(false, true);
    protected int Pos;
    protected int Remaining => Data.Length - Pos;
    protected int Names;
    readonly int nodeLimit = format == SaveFormat.OdinBinary ? SaveTree.LargeOdinLimit
        : format is SaveFormat.MessagePack or SaveFormat.Bson or SaveFormat.Cbor ? SaveTree.LargeDocumentLimit
        : SaveTree.MaximumNodes;
    int nodes;
    bool sawNonFinite;
    protected bool NamedDocument { get; private set; }
    readonly List<(int Start, int End)> bsonDocuments = [];

    internal static SaveLayout? Detect(byte[] b, string ext)
    {
        if (b.Length < 2)
            return null;
        BinaryTreeReader? reader =
            ext is ".res" or ".scn" || b.AsSpan().StartsWith("RSRC"u8) ? new GodotResourceSaveReader(b)
            : ext is ".msgpack" or ".mpack" or ".mpk" ? new MessagePackSaveReader(b)
            : ext == ".nrbf" ? new NrbfSaveReader(b)
            : ext == ".cbor" || b.AsSpan().StartsWith([ (byte)0xd9, (byte)0xd9, (byte)0xf7 ]) ? new CborSaveReader(b)
            : ext == ".bson" ? new BsonSaveReader(b)
            : ext is ".odin" or ".odin8" ? new OdinBinarySaveReader(b,ext == ".odin8")
            : b[0] == 4 && b[1] == 8 ? new RubyMarshalSaveReader(b)
            : NrbfSaveReader.Matches(b) ? new NrbfSaveReader(b)
            : GodotVariantSaveReader.Matches(b) ? new GodotVariantSaveReader(b) :
            b.Length >= 5 && b[^1] == 0 && BinaryPrimitives.ReadInt32LittleEndian(b) == b.Length
                ? new BsonSaveReader(b)
            : OdinBinarySaveReader.Matches(b) ? new OdinBinarySaveReader(b,false)
            : b[0] == 10 && b.Length >= 4 && b[^1] == 0 ? new NbtSaveReader(b)
            : b[0] is >= 0x81 and <= 0x9f or 0xdc or 0xdd or 0xde or 0xdf ? new MessagePackSaveReader(b)
            : b[0] is >= 0xa1 and <= 0xbb ? new CborSaveReader(b) : null;
        if (reader == null)
            return null;
        try
        {
            // Deep trees are accepted only with an explicit format. Keep the more
            // conservative heuristics for untyped files that might be random bytes.
            reader.NamedDocument=ext is ".bson" or ".cbor" or ".msgpack" or ".mpk" or ".mpack";
            SaveLayout layout = reader.Read();
            Require(reader.NamedDocument || !reader.sawNonFinite || layout.Slots.Count>0);
            Require(reader.Remaining == 0 && layout.Fields.Count > 0);
            Require(reader.Names > 0 || reader is GodotVariantSaveReader or OdinBinarySaveReader || reader is CborSaveReader && ext == ".cbor" || reader is MessagePackSaveReader && ext is ".msgpack" or ".mpack" or ".mpk");
            return layout with
            {
                Rewrite = reader.Rewrite
            };
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            if (reader is GodotResourceSaveReader)
                return SaveLayout.ReadOnly(SaveFormat.GodotResource,Bad().Message);
            if (ext is ".cbor" or ".bson" or ".odin" or ".odin8")
                return SaveLayout.ReadOnly(reader is OdinBinarySaveReader ? SaveFormat.OdinBinary : reader is BsonSaveReader ? SaveFormat.Bson : SaveFormat.Cbor, Bad().Message);
            return reader is RubyMarshalSaveReader
                ? SaveLayout.ReadOnly(SaveFormat.RubyMarshal, "不支持的 Ruby Marshal 引用、类型或结构。") : null;
        }
    }

    protected abstract SaveLayout Read();
    protected virtual void FinishRewrite(byte[] data) { }
    protected static InvalidDataException Bad() => new("二进制存档类型、长度、键名或标量超出支持范围。");
    protected static void Require(bool ok)
    {
        if (!ok)
            throw Bad();
    }
    protected void Node(int depth)
    {
        Require(depth <= (NamedDocument ? 96 : 32) && ++nodes <= nodeLimit);
    }

    protected int Count(ulong count)
    {
        Require(count <= (ulong)(nodeLimit - nodes) && count <= (ulong)Remaining);
        return (int)count;
    }

    protected ReadOnlySpan<byte> Take(int size)
    {
        Require(size >= 0 && size <= Remaining);
        int start = Pos;
        Pos += size;
        return Data.AsSpan(start, size);
    }

    protected byte Byte() => Take(1)[0];

    protected ulong Unsigned(int size, bool little = false)
    {
        var span = Take(size);
        ulong value = 0;
        for (int i = 0; i < size; i++)
            value = (value << 8) | span[little ? size - i - 1 : i];
        return value;
    }

    protected static long Signed(ulong value, int size) =>
        (long)(value << (64 - size * 8)) >> (64 - size * 8);

    protected static byte[] Bytes(ulong value, int size, bool little = false)
    {
        byte[] result = new byte[size];
        for (int i = 0; i < size; i++)
        {
            result[little ? i : size - 1 - i] = (byte)value;
            value >>= 8;
        }
        return result;
    }

    protected string Text(ulong length, bool key = false)
    {
        Require(length <= (key ? 256UL : 65536UL));
        return Utf8.GetString(Take((int)length));
    }

    protected string Child(string parent, string key, HashSet<string>? unique = null)
    {
        Require(!string.IsNullOrWhiteSpace(key) && key.Length <= 256 && !key.Any(char.IsControl));
        if (unique != null)
        {
            Require(unique.Add(key));
            Names++;
        }
        var path = SaveTree.Path(parent, key);
        Require(path.Length <= 768);
        return path;
    }

    protected SaveFieldNode Leaf(string path, string key, string type, string raw, int start,
        Func<string, (string, byte[])> encode) =>
        Tree.Leaf(path, key, type, raw, encode, start, Pos - start);

    protected SaveFieldNode Boolean(string path, string key, bool val, byte no, byte yes) =>
        Leaf(path, key, "Bool", val ? "true" : "false", Pos - 1, s => s switch
        {
            "true" => ("true", new[] { yes }),
            "false" => ("false", new[] { no }),
            _ => throw Bad()
        });

    protected SaveFieldNode FixedInt(string path, string key, int width, bool little = false)
    {
        int start = Pos;
        long value = Signed(Unsigned(width, little), width);
        return Leaf(path, key, "Int" + width * 8, value.ToString(Inv), start, s =>
        {
            if (!long.TryParse(s, NumberStyles.AllowLeadingSign, Inv, out long n)
                || Signed((ulong)n, width) != n)
                throw Bad();
            return (n.ToString(Inv), Bytes((ulong)n, width, little));
        });
    }

    protected SaveFieldNode FixedUInt(string path, string key, int width, bool little = false, bool variableTag = false)
    {
        int start = Pos;
        ulong value = Unsigned(width, little);
        ulong max = width >= 8 ? ulong.MaxValue : (1UL << (width * 8)) - 1;
        return Leaf(path, key, variableTag ? "Integer" : "UInt" + width * 8, value.ToString(Inv), start, s =>
        {
            if (!ulong.TryParse(s, NumberStyles.None, Inv, out ulong n) || n > max)
                throw Bad();
            return (n.ToString(Inv), Bytes(n, width, little));
        });
    }

    protected SaveFieldNode Real(string path, string key, int width, bool little = false, bool allowNonFiniteReadOnly = false)
    {
        int start = Pos;
        string Format(ulong bits) => width switch
        {
            2 => BitConverter.UInt16BitsToHalf((ushort)bits).ToString("R", Inv),
            4 => BitConverter.UInt32BitsToSingle((uint)bits).ToString("R", Inv),
            8 => BitConverter.UInt64BitsToDouble(bits).ToString("R", Inv),
            _ => throw Bad()
        };
        bool Valid(ulong bits) => width switch
        {
            2 => Half.IsFinite(BitConverter.UInt16BitsToHalf((ushort)bits)),
            4 => float.IsFinite(BitConverter.UInt32BitsToSingle((uint)bits)),
            _ => double.IsFinite(BitConverter.UInt64BitsToDouble(bits))
        };
        ulong initial = Unsigned(width, little);
        if (!Valid(initial))
        {
            sawNonFinite=true;
            if (allowNonFiniteReadOnly)
                return Tree.Leaf(path, key, "Float" + width * 8, Format(initial), reason: "非有限浮点值，保持只读。");
            throw Bad();
        }
        return Leaf(path, key, "Float" + width * 8, Format(initial), start, s =>
        {
            if (!double.TryParse(s, NumberStyles.Float, Inv, out var d) || !double.IsFinite(d))
                throw Bad();
            ulong raw = width switch
            {
                2 => BitConverter.HalfToUInt16Bits((Half)d),
                4 => BitConverter.SingleToUInt32Bits((float)d),
                _ => BitConverter.DoubleToUInt64Bits(d)
            };
            Require(Valid(raw) && (double.Parse(Format(raw), Inv) != 0 || !SaveTree.NonzeroMantissa(s)));
            return (Format(raw), Bytes(raw, width, little));
        });
    }

    protected SaveFieldNode VariableInt(string path, string key, int start, Int128 n, Func<Int128, byte[]> write) =>
        Leaf(path, key, "Integer", n.ToString(Inv), start, s =>
        {
            if (!Int128.TryParse(s, NumberStyles.AllowLeadingSign, Inv, out var parsed))
                throw Bad();
            return (parsed.ToString(Inv), write(parsed));
        });

    protected SaveFieldNode StringValue(string path, string key, int start, string value, Func<byte[], byte[]> wrap)
    {
        if (value.Length > SaveFormatDetector.MaximumTargetLength || value.Any(char.IsControl))
            return Tree.Leaf(path, key, "String", value);
        return Leaf(path, key, "String", value, start, s => (s, wrap(Utf8.GetBytes(s))));
    }

    protected void TrackDocument(int start, int end) => bsonDocuments.Add((start, end));

    byte[] Rewrite(IReadOnlyList<SaveEdit> changes)
    {
        SaveEdit[] edits = changes.OrderBy(e => e.Offset).ToArray();
        int[] offsets = new int[edits.Length];
        long[] delta = new long[edits.Length + 1];
        for (int i = 0; i < edits.Length; i++)
        {
            offsets[i] = edits[i].Offset;
            delta[i + 1] = delta[i] + edits[i].Replacement.Length - edits[i].Length;
        }
        long size = Data.Length + delta[^1];
        Require(size is > 0 and <= 16 * 1024 * 1024);
        var output = new byte[(int)size];
        int read = 0, write = 0;
        foreach (var e in edits)
        {
            Require(e.Offset >= read && e.Length <= Data.Length - e.Offset);
            Data.AsSpan(read, e.Offset - read).CopyTo(output.AsSpan(write));
            write += e.Offset - read;
            e.Replacement.CopyTo(output, write);
            write += e.Replacement.Length;
            read = e.Offset + e.Length;
        }
        Data.AsSpan(read).CopyTo(output.AsSpan(write));
        int Map(int pos)
        {
            int idx = Array.BinarySearch(offsets, pos);
            return checked(pos + (int)delta[idx < 0 ? ~idx : idx]);
        }
        foreach (var (start, end) in bsonDocuments)
        {
            int newStart = Map(start);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(newStart), Map(end) - newStart);
        }
        FinishRewrite(output);
        return output;
    }
}
