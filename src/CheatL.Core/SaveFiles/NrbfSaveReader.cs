using System.Buffers.Binary;
using System.Globalization;

namespace CheatL.Core.SaveFiles;

// Parse the NRBF wire records only. Never resolve a type, activate a class or call a formatter.
internal sealed class NrbfSaveReader(byte[] bytes) : BinaryTreeReader(bytes, SaveFormat.Nrbf)
{
    internal static bool Matches(byte[] bytes) =>
        bytes.Length >= 19 && bytes[0] == 0 &&
        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(9)) == 1 &&
        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(13)) == 0;

    int Number() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    string Identifier()
    {
        int length = 0;
        for (int i = 0; i < 3; i++)
        {
            byte part = Byte();
            length |= (part & 127) << (7 * i);
            if ((part & 128) != 0) continue;
            Require(length is > 0 and <= 4096 && (i == 0 || part != 0));
            string name = Text((uint)length);
            Require(!string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl));
            return name;
        }
        throw Bad();
    }

    protected override SaveLayout Read()
    {
        Require(Byte() == 0);
        int root = Number();
        Require(root > 0 && Number() == -1 && Number() == 1 && Number() == 0);
        var libraries = new HashSet<int>();
        byte record = Byte();
        while (record == 12) // BinaryLibrary
        {
            int id = Number();
            Require(id > 0 && libraries.Count < 32 && libraries.Add(id));
            _ = Identifier();
            record = Byte();
        }
        objects.Add(root);
        if (record is 7 or 15)
        {
            Require(Number()==root);
            var array=PrimitiveArray(Child("","items",new()),"items",record,null);
            Require(Byte()==11 && Remaining==0);
            return Tree.Finish([array],"NRBF");
        }
        Require(record is 4 or 5 && Number() == root);
        string name = Identifier();
        int n = Count((uint)Number());
        Require(n > 0 && n <= 4096);
        var fields = new string[n];
        for (int i = 0; i < n; i++) fields[i] = Identifier();
        var kinds=Take(n);
        var types=new byte[n];
        var special=new string?[n];
        for (int i=0;i<n;i++)
        {
            if (kinds[i] is 0 or 7) types[i]=Byte();
            else
            {
                Require(kinds[i]==3);
                special[i]=Identifier();
                Require(special[i] is "System.Guid" or "System.Decimal" or "System.DateTime");
            }
        }
        if (record == 5) Require(libraries.Contains(Number()));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var children = new List<SaveFieldNode>(n);
        var pending = new Dictionary<int,(int Index,string Path,string Key,byte Type)>();
        for (int i = 0; i < n; i++)
        {
            Node(1);
            string key = fields[i], path = Child("", key, keys);
            if (special[i] is { } system)
            {
                children.Add(SystemValue(path,key,system));
                continue;
            }
            if (kinds[i]==0) { children.Add(Primitive(path,key,types[i])); continue; }
            // A primitive array may follow its member or be emitted once after the class body.
            // No general object graph, alias resolution, or runtime type activation.
            byte tag=Byte();
            int id=Number();
            Require(id>0 && objects.Add(id));
            if (tag==9)
            {
                pending.Add(id,(i,path,key,types[i]));
                children.Add(null!); // filled before the tree can be returned
            }
            else children.Add(PrimitiveArray(path,key,tag,types[i]));
        }
        while (pending.Count>0)
        {
            byte tag=Byte();
            Require(pending.Remove(Number(),out var slot));
            children[slot.Index]=PrimitiveArray(slot.Path,slot.Key,tag,slot.Type);
        }
        Require(Byte() == 11 && Remaining == 0);
        return Tree.Finish(children, "NRBF · " + name);
    }

    SaveFieldNode PrimitiveArray(string path,string key,byte tag,byte? declared)
    {
        Require(tag is 7 or 15);
        if (tag==7) Require(Byte()==0 && Number()==1); // single, zero-based
        int length=Count((uint)Number());
        if (tag==7) Require(Byte()==0); // primitive elements
        byte type=Byte();
        Require(declared==null || type==declared);
        Require(type is 1 or 2 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 13 or 14 or 15 or 16);
        var items=new List<SaveFieldNode>(length);
        for (int i=0;i<length;i++)
        {
            Node(2);
            string index=i.ToString(Inv);
            items.Add(Primitive(Child(path,index),index,type));
        }
        return Tree.Branch(path,key,"Array",items);
    }

    SaveFieldNode Primitive(string path,string key,byte type) => type switch
    {
        1 => Bit(path,key),
        2 => Natural(path,key,1),
        5 => DecimalField(path,key),
        6 => Real(path,key,8,true),
        7 => FixedInt(path,key,2,true),
        8 => FixedInt(path,key,4,true),
        9 => FixedInt(path,key,8,true),
        10 => FixedInt(path,key,1,true),
        11 => Real(path,key,4,true),
        13 => DateField(path,key),
        14 => FixedUInt(path,key,2,true),
        15 => FixedUInt(path,key,4,true),
        16 => FixedUInt(path,key,8,true),
        _ => throw Bad()
    };

    readonly HashSet<int> objects = [];
    readonly Dictionary<int,string> metadata = [];

    SaveFieldNode Opaque(string path,string key,string type,int start) =>
        Tree.Leaf(path,key,type,$"{Pos-start} B",reason:"此项保留原值，不影响修改其他数字。");

    SaveFieldNode DecimalField(string path,string key)
    {
        int start=Pos;
        string value=Identifier();
        Require(value.Length<=32 && decimal.TryParse(value,NumberStyles.AllowLeadingSign |
            NumberStyles.AllowDecimalPoint,Inv,out var parsed) && parsed.ToString(Inv)==value);
        return Opaque(path,key,"System.Decimal",start);
    }

    SaveFieldNode DateField(string path,string key)
    {
        int start=Pos;
        Require((Unsigned(8,true) & 0x3fffffffffffffffUL)<=(ulong)DateTime.MaxValue.Ticks);
        return Opaque(path,key,"System.DateTime",start);
    }

    // Only the exact system value layouts below can be skipped. No type resolution,
    // general object graphs, callbacks, formatter activation or unknown byte counts.
    SaveFieldNode SystemValue(string path,string key,string type)
    {
        int start=Pos;
        byte record=Byte();
        int id=Number();
        Require(id!=0 && objects.Add(id));
        if (record==1)
        {
            Require(metadata.TryGetValue(Number(),out var declared) && declared==type);
        }
        else
        {
            Require(record==4 && Identifier()==type);
            (string[] names,byte[] types) = type switch
            {
                "System.Guid" => (new string[]{"_a","_b","_c","_d","_e","_f","_g","_h","_i","_j","_k"},
                                  new byte[]{8,7,7,2,2,2,2,2,2,2,2}),
                "System.DateTime" => (["ticks","dateData"],[9,16]),
                "System.Decimal" => (["flags","hi","lo","mid"],[8,8,8,8]),
                _ => throw Bad()
            };
            Require(Number()==names.Length);
            foreach (var member in names) Require(Identifier()==member);
            Require(Take(names.Length).IndexOfAnyExcept((byte)0)<0 && Take(types.Length).SequenceEqual(types));
            metadata.Add(id,type);
        }
        if (type=="System.DateTime")
        {
            ulong ticks=Unsigned(8,true);
            Require(ticks<=(ulong)DateTime.MaxValue.Ticks && (Unsigned(8,true)&0x3fffffffffffffffUL)==ticks);
        }
        else
        {
            var data=Take(16);
            if (type=="System.Decimal")
            {
                uint flags=BinaryPrimitives.ReadUInt32LittleEndian(data);
                Require((flags & 0x7f00ffffu)==0 && ((flags>>16)&255)<=28);
            }
        }
        return Opaque(path,key,type,start);
    }

    SaveFieldNode Bit(string path, string key)
    {
        byte bit = Byte();
        Require(bit <= 1);
        return Boolean(path, key, bit == 1, 0, 1);
    }

    SaveFieldNode Natural(string path, string key, int width)
    {
        int start = Pos;
        string original = Unsigned(width, true).ToString(Inv);
        return Leaf(path, key, width == 1 ? "Byte" : "UInt32", original, start, s =>
        {
            if (!uint.TryParse(s, NumberStyles.None, Inv, out uint value) || width == 1 && value > 255)
                throw Bad();
            return (value.ToString(Inv), Bytes(value, width, true));
        });
    }
}
