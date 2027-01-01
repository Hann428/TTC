namespace CheatL.Core.SaveFiles;

// RFC 8949 text-key maps and arrays. Only the optional outer self-described tag is accepted.
internal sealed class CborSaveReader(byte[] bytes) : BinaryTreeReader(bytes, SaveFormat.Cbor)
{
    ulong Argument(byte tag)
    {
        int value = tag & 31;
        if (value < 24)
            return (ulong)value;
        Require(value <= 27);
        return Unsigned(1 << (value - 24));
    }

    static byte[] Head(int major, ulong n)
    {
        if (n < 24)
            return [(byte)(major * 32 + (int)n)];
        int width = n <= byte.MaxValue ? 0 : n <= ushort.MaxValue ? 1 : n <= uint.MaxValue ? 2 : 3;
        return [(byte)(major * 32 + 24 + width), .. Bytes(n, 1 << width)];
    }

    protected override SaveLayout Read()
    {
        byte tag = Byte();
        if (tag == 0xd9)
        {
            Require(Unsigned(2) == 55799);
            tag = Byte();
        }
        Require(tag >> 5 is 4 or 5);
        return Tree.Finish(Container(tag, "", 0), "CBOR");
    }

    List<SaveFieldNode> Container(byte header, string parent, int depth)
    {
        bool map = (header >> 5) == 5, indefinite = (header & 31) == 31;
        int n = indefinite ? int.MaxValue : Count(Argument(header));
        var list = new List<SaveFieldNode>();
        HashSet<string>? keys = map ? new(StringComparer.Ordinal) : null;
        for (int i = 0; i < n; i++)
        {
            if (indefinite)
            {
                Require(Remaining > 0);
                if (Data[Pos] == 0xff) { Pos++; break; }
            }
            string key;
            if (map)
            {
                byte tag = Byte();
                Require(tag >> 5 == 3);
                key = Text(Argument(tag), true);
            }
            else
                key = i.ToString(Inv);
            list.Add(Value(Child(parent, key, keys), key, depth + 1));
        }
        return list;
    }

    SaveFieldNode Value(string path, string key, int depth)
    {
        Node(depth);
        int start = Pos;
        byte tag = Byte();
        int major = tag >> 5;
        if (major == 7)
            return tag switch
            {
                0xf4 or 0xf5 => Boolean(path, key, tag == 0xf5, 0xf4, 0xf5),
                0xf6 => Tree.Leaf(path, key, "Null", "null"),
                0xf9 or 0xfa or 0xfb => Real(path, key, 2 << (tag - 0xf9), allowNonFiniteReadOnly:true),
                _ => throw Bad()
            };
        if (major is 4 or 5)
            return Tree.Branch(path, key, major == 4 ? "Array" : "Map", Container(tag, path, depth));
        if (NamedDocument && tag is 0x1a or 0x1b)
            return FixedUInt(path,key,tag==0x1a ? 4 : 8,variableTag:true);
        if (tag is 0x5f or 0x7f)
        {
            // Validate UTF-8 per chunk. Only the edited string is encoded as definite length.
            var result = new System.Text.StringBuilder();
            int size = 0, chunks = 0;
            while (true)
            {
                byte chunk = Byte();
                if (chunk == 0xff) break;
                Require(++chunks <= 4096 && (chunk >> 5) == major);
                ulong length = Argument(chunk);
                Require(length <= (ulong)(65536 - size));
                size += (int)length;
                if (major == 3) result.Append(Text(length)); else Take((int)length);
            }
            return major == 3
                ? StringValue(path, key, start, result.ToString(), b => [.. Head(3, (ulong)b.Length), .. b])
                : Tree.Leaf(path, key, "Binary", size.ToString(Inv));
        }
        ulong n = Argument(tag);
        switch (major)
        {
            case 0 or 1:
                return VariableInt(path, key, start, major == 0 ? (Int128)n : -1 - (Int128)n, number =>
                {
                    var value = number < 0 ? -1 - number : number;
                    Require(value <= ulong.MaxValue);
                    return Head(number < 0 ? 1 : 0, (ulong)value);
                });
            case 2:
                Require(n <= (ulong)Remaining);
                Take((int)n);
                return Tree.Leaf(path, key, "Binary", n.ToString(Inv));
            case 3:
                return StringValue(path, key, start, Text(n), data => [.. Head(3, (ulong)data.Length), .. data]);
            default:
                throw Bad();
        }
    }
}
