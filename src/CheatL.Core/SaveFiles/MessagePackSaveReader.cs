namespace CheatL.Core.SaveFiles;

internal sealed class MessagePackSaveReader(byte[] bytes) : BinaryTreeReader(bytes, SaveFormat.MessagePack)
{
    internal static bool Identify(byte[] bytes) => Detect(bytes, ".msgpack") != null;

    internal static SaveLayout Read(byte[] bytes) =>
        Detect(bytes, ".msgpack") ?? throw Bad();

    protected override SaveLayout Read() => Tree.Finish(Container(Byte(), "", 0), "MessagePack");

    ulong StringSize(byte tag) => tag switch
    {
        >= 0xa0 and <= 0xbf => (ulong)(tag & 31),
        0xd9 or 0xda or 0xdb => Unsigned(1 << (tag - 0xd9)),
        _ => throw Bad()
    };

    string ReadMapKey()
    {
        byte tag = Byte();
        if (tag is >= 0xa0 and <= 0xbf or 0xd9 or 0xda or 0xdb)
            return Text(StringSize(tag), key: true);
        if (tag <= 0x7f)
            return tag.ToString(Inv);
        if (tag >= 0xe0)
            return ((sbyte)tag).ToString(Inv);
        if (tag is >= 0xcc and <= 0xcf)
            return Unsigned(1 << (tag - 0xcc)).ToString(Inv);
        if (tag is >= 0xd0 and <= 0xd3)
        {
            int width = 1 << (tag - 0xd0);
            return Signed(Unsigned(width), width).ToString(Inv);
        }
        throw Bad();
    }

    List<SaveFieldNode> Container(byte tag, string parent, int depth)
    {
        bool map = tag is >= 0x80 and <= 0x8f or 0xde or 0xdf;
        int n = Count(tag switch
        {
            >= 0x80 and <= 0x9f => (ulong)(tag & 15),
            0xdc or 0xde => Unsigned(2),
            0xdd or 0xdf => Unsigned(4),
            _ => throw Bad()
        });
        var result = new List<SaveFieldNode>();
        HashSet<string>? unique = map ? new(StringComparer.Ordinal) : null;
        for (int i = 0; i < n; i++)
        {
            var key = map ? ReadMapKey() : i.ToString(Inv);
            result.Add(Value(Child(parent, key, unique), key, depth + 1));
        }
        return result;
    }

    SaveFieldNode Value(string path, string key, int depth)
    {
        Node(depth);
        int start = Pos;
        var tag = Byte();
        switch (tag)
        {
            case >= 0x80 and <= 0x9f or 0xdc or 0xdd or 0xde or 0xdf:
                return Tree.Branch(path, key, tag is >= 0x90 and <= 0x9f or 0xdc or 0xdd ? "Array" : "Map",
                                   Container(tag, path, depth));
            case >= 0xa0 and <= 0xbf or 0xd9 or 0xda or 0xdb:
                return StringValue(path, key, start, Text(StringSize(tag)), s => s.Length switch
                {
                    < 32 => [(byte)(0xa0 + s.Length), .. s],
                    <= 255 => [0xd9, (byte)s.Length, .. s],
                    _ => [0xda, .. Bytes((ulong)s.Length, 2), .. s]
                });
            case 0xc0:
                return Tree.Leaf(path, key, "Null", "null");
            case 0xc2 or 0xc3:
                return Boolean(path, key, tag == 0xc3, 0xc2, 0xc3);
            case 0xca or 0xcb:
                return Real(path, key, tag == 0xca ? 4 : 8, allowNonFiniteReadOnly:true);
            case 0xc4 or 0xc5 or 0xc6:
                var length = Unsigned(1 << (tag - 0xc4));
                Require(length <= (ulong)Remaining);
                Take((int)length);
                return Tree.Leaf(path, key, "Binary", length.ToString(Inv));
            case >= 0xd4 and <= 0xd8:
            {
                int extLen = 1 << (tag - 0xd4);
                sbyte extType = unchecked((sbyte)Byte());
                Take(extLen);
                return Tree.Leaf(path, key, "Binary", $"ext({extType}, {extLen}B)");
            }
            case 0xc7 or 0xc8 or 0xc9:
            {
                ulong extLen = Unsigned(1 << (tag - 0xc7));
                sbyte extType = unchecked((sbyte)Byte());
                Require(extLen <= (ulong)Remaining);
                Take((int)extLen);
                return Tree.Leaf(path, key, "Binary", $"ext({extType}, {extLen}B)");
            }
            default:
                if (NamedDocument && tag is 0xce or 0xcf)
                    return FixedUInt(path,key,tag==0xce ? 4 : 8,variableTag:true);
                Int128 n;
                if (tag <= 0x7f)
                    n = tag;
                else if (tag >= 0xe0)
                    n = (sbyte)tag;
                else if (tag is >= 0xcc and <= 0xcf)
                    n = Unsigned(1 << (tag - 0xcc));
                else if (tag is >= 0xd0 and <= 0xd3)
                {
                    int width = 1 << (tag - 0xd0);
                    n = Signed(Unsigned(width), width);
                }
                else
                    throw Bad();
                return VariableInt(path, key, start, n, WriteInt);
        }
    }

    static byte[] WriteInt(Int128 value)
    {
        Require(value >= long.MinValue && value <= ulong.MaxValue);
        if (value >= -32 && value <= 127)
            return [(byte)value];
        int i = value >= 0 ? value <= byte.MaxValue ? 0 : value <= ushort.MaxValue ? 1 : value <= uint.MaxValue ? 2 : 3
                       : value >= sbyte.MinValue ? 0 : value >= short.MinValue ? 1 : value >= int.MinValue ? 2 : 3;
        return [(byte)((value < 0 ? 0xd0 : 0xcc) + i), .. Bytes((ulong)value, 1 << i)];
    }
}
