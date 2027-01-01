using System.Text;

namespace CheatL.Core.SaveFiles;

// Java file NBT: named big-endian TAG_Compound root, not the network/Bedrock variant.
internal sealed class NbtSaveReader(byte[] bytes) : BinaryTreeReader(bytes, SaveFormat.Nbt)
{
    protected override SaveLayout Read()
    {
        Require(Byte() == 10);
        string name = ModifiedUtf(true);
        Require(!name.Any(char.IsControl));
        return Tree.Finish(Compound("", 0), name.Length == 0 ? "NBT" : "NBT · " + name);
    }

    string ModifiedUtf(bool key)
    {
        int n = (int)Unsigned(2);
        Require(n <= Remaining && (!key || n <= 256));
        var input = Take(n);
        var chars = new StringBuilder(n);
        for (int i = 0; i < n; i++)
        {
            int a = input[i];
            if (a is > 0 and < 128)
                chars.Append((char)a);
            else
            {
                Require(a is >= 0xc0 and <= 0xef && ++i < n && (input[i] & 0xc0) == 0x80);
                int b = input[i] & 63;
                if (a < 0xe0)
                {
                    int value = ((a & 31) << 6) | b;
                    Require(value == 0 || value >= 128);
                    chars.Append((char)value);
                }
                else
                {
                    Require(++i < n && (input[i] & 0xc0) == 0x80);
                    int value = ((a & 15) << 12) | (b << 6) | (input[i] & 63);
                    Require(value >= 2048);
                    chars.Append((char)value);
                }
            }
        }
        string text = chars.ToString();
        _ = Utf8.GetByteCount(text); // reject unmatched surrogate halves
        return text;
    }

    // Java modified UTF encodes supplementary characters as two three-byte surrogate units.
    static byte[] EncodeText(string value)
    {
        _=Utf8.GetByteCount(value);
        using var buffer=new MemoryStream();
        buffer.WriteByte(0);buffer.WriteByte(0);
        foreach (char c in value)
        {
            if (c is > (char)0 and < (char)128) buffer.WriteByte((byte)c);
            else
            {
                if (c>2047)
                {
                    buffer.WriteByte((byte)(224|(c>>12)));
                    buffer.WriteByte((byte)(128|((c>>6)&63)));
                }
                else buffer.WriteByte((byte)(192|(c>>6)));
                buffer.WriteByte((byte)(128|(c&63)));
            }
        }
        var result=buffer.ToArray();
        if (result.Length-2>ushort.MaxValue) throw Bad();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(result,(ushort)(result.Length-2));
        return result;
    }

    List<SaveFieldNode> Compound(string path, int depth)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<SaveFieldNode>();
        while (true)
        {
            byte type = Byte();
            if (type == 0)
                return list;
            string key = ModifiedUtf(true);
            list.Add(Value(type, Child(path, key, unique), key, depth + 1));
        }
    }

    SaveFieldNode Value(byte type, string path, string key, int depth)
    {
        Node(depth);
        switch (type)
        {
            case 1 or 2 or 3 or 4:
                return FixedInt(path, key, 1 << (type - 1));
            case 5 or 6:
                return Real(path, key, type == 5 ? 4 : 8);
            case 8:
                int start=Pos;
                string text=ModifiedUtf(false);
                return text.Length>SaveFormatDetector.MaximumTargetLength || text.Any(char.IsControl)
                    ? Tree.Leaf(path,key,"String",text) : Leaf(path,key,"String",text,start,v=>(v,EncodeText(v)));
            case 10:
                return Tree.Branch(path, key, "Compound", Compound(path, depth));
            case 7 or 9 or 11 or 12:
                byte element = type switch
                {
                    7 => 1,
                    11 => 3,
                    12 => 4,
                    _ => Byte()
                };
                int count = Count(Unsigned(4));
                Require(element <= 12 && (element != 0 || count == 0));
                var list = new List<SaveFieldNode>();
                for (int i = 0; i < count; i++)
                {
                    var index = i.ToString(Inv);
                    list.Add(Value(element, Child(path, index), index, depth + 1));
                }
                return Tree.Branch(path, key, type == 9 ? "List" : "Array", list);
            default:
                throw Bad();
        }
    }
}
