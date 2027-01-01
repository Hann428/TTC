using System.Text;

namespace CheatL.Core.SaveFiles;

// Wire records only. Never resolve a type name, load an assembly or instantiate the serialized type.
internal sealed class OdinBinarySaveReader(byte[] bytes, bool utf8Names) : BinaryTreeReader(bytes, SaveFormat.OdinBinary)
{
    static readonly UnicodeEncoding Wide = new(false,false,true);
    readonly List<string> types = [];
    readonly HashSet<int> objects = [];
    int typedNodes;

    internal static bool Matches(ReadOnlySpan<byte> data)
    {
        if (data.Length < 7 || data[0] is < 1 or > 4) return false;
        int offset = 1;
        if (data[0] is 1 or 3)
        {
            if (data[1] > 1) return false;
            int n = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data[2..]);
            if (n is <= 0 or > 256) return false;
            offset = 6 + (n << data[1]);
        }
        return offset < data.Length && data[offset] is 0x2f or 0x2e;
    }

    int Int() => unchecked((int)Unsigned(4,true));

    string StringData(int limit)
    {
        byte width = Byte();
        int n = Int();
        Require(width <= 1 && n >= 0 && n <= limit);
        if (width == 1) return Wide.GetString(Take(n*2));
        // Sirenix's compact strings store one byte per character. The UTF-8 variant
        // is opt-in because non-ASCII bytes do not reliably distinguish the two.
        return (utf8Names ? (Encoding)Utf8 : Encoding.Latin1).GetString(Take(n));
    }

    string NodeType()
    {
        byte kind = Byte();
        if (kind == 0x2e) return "Node";
        int index = Int();
        if (kind == 0x2f)
        {
            Require(index == types.Count);
            string type = StringData(2048);
            Require(!string.IsNullOrWhiteSpace(type) && !type.Any(char.IsControl));
            types.Add(type);
        }
        else Require(kind == 0x30 && index >= 0 && index < types.Count);
        typedNodes++;
        return types[index];
    }

    protected override SaveLayout Read()
    {
        Require(Matches(Data));
        byte kind = Byte();
        string key = kind is 1 or 3 ? StringData(256) : "root";
        var root = ObjectNode(Child("",key),key,kind,1);
        if (Remaining == 1) Require(Byte() == 0x31);
        Require(typedNodes > 0 && Remaining == 0);
        return Tree.Finish([root],"Odin Binary");
    }

    SaveFieldNode ObjectNode(string path, string key, byte tag, int depth)
    {
        string type = NodeType();
        if (tag <= 2)
        {
            int id = Int();
            Require(id >= 0 && objects.Add(id));
        }
        var members = new List<SaveFieldNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            byte t = Byte();
            if (t == 5) break;
            members.Add(Entry(path,t,depth+1,members.Count,seen));
        }
        return Tree.Branch(path,key,type,members);
    }

    SaveFieldNode Entry(string parent, byte tag, int depth, int i, HashSet<string>? names)
    {
        Node(depth);
        Require(tag is 1 or 2 or 3 or 4 or 6 or 8 or >= 9 and <= 0x2e or 0x32 or 0x33);
        bool named = tag is 0x32 ? true : tag is 0x33 ? false : (tag & 1) == 1;
        Require(!named || names != null);
        string key = named ? StringData(256) : i.ToString(Inv);
        string path = Child(parent,key,names);
        switch (tag)
        {
            case <= 4: return ObjectNode(path,key,tag,depth);
            case 6:
                int count = Count(Unsigned(8,true));
                var list = new List<SaveFieldNode>();
                for (int j=0; j<count; j++) list.Add(Entry(path,Byte(),depth+1,j,null));
                Require(Byte() == 7);
                return Tree.Branch(path,key,"Array",list);
            case 8:
                int size = Int(), stride = Int();
                Require(size >= 0 && stride is 1 or 2 or 4 or 8 or 16 && size <= Remaining/stride);
                Take(size*stride);
                return Tree.Leaf(path,key,"PrimitiveArray",size.ToString(Inv),reason:"未声明数组元素类型。");
            case 9 or 10:
                int id = Int();
                Require(objects.Contains(id));
                return Tree.Leaf(path,key,"Reference",id.ToString(Inv),reason:"仅显示引用编号。");
            case 0x0b or 0x0c:
                return Tree.Leaf(path,key,"ExternalRef",Int().ToString(Inv),reason:"仅显示外部引用。");
            case 0x0d or 0x0e:
                return Tree.Leaf(path,key,"ExternalRef",Convert.ToHexString(Take(16)),reason:"仅显示外部引用。");
            case 0x32 or 0x33:
                return Tree.Leaf(path,key,"ExternalRef",StringData(65536),reason:"仅显示外部引用。");
            case 0x17 or 0x18: return FixedInt(path,key,4,true);
            case 0x19 or 0x1a: return FixedUInt(path,key,4,true);
            case 0x1b or 0x1c: return FixedInt(path,key,8,true);
            case 0x1d or 0x1e: return FixedUInt(path,key,8,true);
            case 0x1f or 0x20: return Real(path,key,4,true,allowNonFiniteReadOnly:true);
            case 0x21 or 0x22: return Real(path,key,8,true,allowNonFiniteReadOnly:true);
            case 0x27 or 0x28: return Tree.Leaf(path,key,"String",StringData(65536),reason:"保留原始字符串编码。");
            case 0x2b or 0x2c:
                byte b = Byte();
                Require(b <= 1);
                return Boolean(path,key,b == 1,0,1);
            case 0x2d or 0x2e: return Tree.Leaf(path,key,"Null","null");
            default:
                int width = tag switch
                {
                    >= 0x0f and <= 0x12 => 1,
                    >= 0x13 and <= 0x16 or 0x25 or 0x26 => 2,
                    0x23 or 0x24 or 0x29 or 0x2a => 16,
                    _ => throw Bad()
                };
                return Tree.Leaf(path,key,"Opaque",Convert.ToHexString(Take(width)),reason:"保留原始类型。");
        }
    }
}
