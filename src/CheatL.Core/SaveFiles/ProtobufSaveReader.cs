using System.Buffers.Binary;
using System.Globalization;

namespace CheatL.Core.SaveFiles;

public enum ProtobufScalarType { Fixed32, Fixed64, SFixed32, SFixed64, Float, Double }

/// <summary>Inspect wire records. A fixed width is not proof of a scalar's meaning.</summary>
public static class ProtobufSaveReader
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static InvalidDataException Bad() => new("Protobuf 字段号、线类型、长度或已知类型不匹配，已拒绝写入。");

    /// <summary>Bind independently known types to field numbers of this exact, unwrapped snapshot.
    /// All occurrences must have the declared width. An empty map permits inspection only.</summary>
    public static SaveDocument Bind(SaveDocument document, IReadOnlyDictionary<int, ProtobufScalarType> knownTypes)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(knownTypes);
        if (document.Format != SaveFormat.Protobuf || knownTypes.Count > SaveTree.MaximumNodes ||
            !ReferenceEquals(document.Layout.Payload, document.Snapshot.Bytes)) throw Bad();
        var copy = knownTypes.ToDictionary();
        if (copy.Values.Any(t => !Enum.IsDefined(t))) throw Bad();
        var layout = Read(document.Snapshot.Bytes, copy);
        return new SaveDocument(document.FilePath, document.Snapshot, layout with { Reparse = data => Read(data, copy) });
    }

    internal static SaveLayout Read(byte[] data, IReadOnlyDictionary<int, ProtobufScalarType>? types = null)
    {
        if (data.Length is 0 or > SaveFormatDetector.MaximumBytes) throw Bad();
        var tree = new SaveTree(SaveFormat.Protobuf, data);
        var fields = new List<SaveFieldNode>();
        var counts = new Dictionary<int, int>();
        int pos = 0;
        ulong Varint()
        {
            ulong value = 0;
            for (int n = 0; n < 10; n++)
            {
                if (pos >= data.Length) throw Bad();
                byte b = data[pos++];
                if (n == 9 && b > 1 || n > 0 && b == 0) throw Bad();
                value |= (ulong)(b & 127) << (7*n);
                if (b < 128) return value;
            }
            throw Bad();
        }

        while (pos < data.Length)
        {
            ulong tag = Varint();
            if (tag > uint.MaxValue || fields.Count >= SaveTree.MaximumNodes) throw Bad();
            int number = (int)(tag >> 3), wire = (int)(tag & 7);
            if (number == 0 || number is >= 19000 and <= 19999) throw Bad();
            int index = counts.GetValueOrDefault(number);
            counts[number] = index + 1;
            string name = string.Create(Inv, $"{number}[{index}]");
            string path = SaveTree.Path("", name);
            int start = pos;
            string label, content;
            if (wire == 0)
            {
                label = "Varint";
                content = Varint().ToString(Inv);
            }
            else
            {
                ulong size = wire switch { 1 => 8, 2 => Varint(), 5 => 4, _ => throw Bad() };
                if (size > (ulong)(data.Length - pos)) throw Bad();
                label = wire switch { 1 => "I64", 5 => "I32", _ => "LEN" };
                content = wire == 2 ? size.ToString(Inv) + " B" : Convert.ToHexString(data.AsSpan(pos, (int)size));
                pos += (int)size;
            }
            if (types != null && types.TryGetValue(number, out var type))
            {
                int width = type is ProtobufScalarType.Float or ProtobufScalarType.Fixed32 or ProtobufScalarType.SFixed32 ? 4 : 8;
                if (wire != (width == 4 ? 5 : 1)) throw Bad();
                string value = Decode(type, data.AsSpan(start, width));
                fields.Add(tree.Leaf(path, name, type.ToString(), value, target =>
                {
                    var bytes = Encode(type, target, width);
                    return (Decode(type, bytes), bytes);
                }, start, width));
            }
            else
                fields.Add(tree.Leaf(path, name, label, content, reason: wire is 0 or 2
                    ? "变长字段或不透明字节串仅供查看。" : "线类型仅能确认宽度，须提供已知标量类型。"));
        }
        if (types != null && types.Keys.Any(k => !counts.ContainsKey(k))) throw Bad();
        return tree.Finish(fields, "Protobuf");
    }

    static string Decode(ProtobufScalarType type, ReadOnlySpan<byte> b) => type switch
    {
        ProtobufScalarType.Fixed32 => BinaryPrimitives.ReadUInt32LittleEndian(b).ToString(Inv),
        ProtobufScalarType.Fixed64 => BinaryPrimitives.ReadUInt64LittleEndian(b).ToString(Inv),
        ProtobufScalarType.SFixed32 => BinaryPrimitives.ReadInt32LittleEndian(b).ToString(Inv),
        ProtobufScalarType.SFixed64 => BinaryPrimitives.ReadInt64LittleEndian(b).ToString(Inv),
        ProtobufScalarType.Float when BinaryPrimitives.ReadSingleLittleEndian(b) is var f && float.IsFinite(f) => f.ToString("R", Inv),
        ProtobufScalarType.Double when BinaryPrimitives.ReadDoubleLittleEndian(b) is var d && double.IsFinite(d) => d.ToString("R", Inv),
        _ => throw Bad()
    };

    static byte[] Encode(ProtobufScalarType type, string text, int width)
    {
        if (text.Length is 0 or > 128 || text.Trim() != text) throw Bad();
        var b = new byte[width];
        const NumberStyles integer = NumberStyles.AllowLeadingSign;
        switch (type)
        {
            case ProtobufScalarType.Fixed32 when uint.TryParse(text, NumberStyles.None, Inv, out uint u):
                BinaryPrimitives.WriteUInt32LittleEndian(b, u); break;
            case ProtobufScalarType.Fixed64 when ulong.TryParse(text, NumberStyles.None, Inv, out ulong ul):
                BinaryPrimitives.WriteUInt64LittleEndian(b, ul); break;
            case ProtobufScalarType.SFixed32 when int.TryParse(text, integer, Inv, out int i):
                BinaryPrimitives.WriteInt32LittleEndian(b, i); break;
            case ProtobufScalarType.SFixed64 when long.TryParse(text, integer, Inv, out long l):
                BinaryPrimitives.WriteInt64LittleEndian(b, l); break;
            case ProtobufScalarType.Float when float.TryParse(text, NumberStyles.Float, Inv, out var f)
                && float.IsFinite(f) && (f != 0 || !SaveTree.NonzeroMantissa(text)):
                BinaryPrimitives.WriteSingleLittleEndian(b, f); break;
            case ProtobufScalarType.Double when double.TryParse(text, NumberStyles.Float, Inv, out var d)
                && double.IsFinite(d) && (d != 0 || !SaveTree.NonzeroMantissa(text)):
                BinaryPrimitives.WriteDoubleLittleEndian(b, d); break;
            default: throw Bad();
        }
        return b;
    }
}
