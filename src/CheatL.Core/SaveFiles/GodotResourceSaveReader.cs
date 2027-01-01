using System.Buffers.Binary;

namespace CheatL.Core.SaveFiles;

// Godot 4 binary resource, little-endian v5/v6. No class loading or external resource resolution.
internal sealed class GodotResourceSaveReader(byte[] bytes) : BinaryTreeReader(bytes,SaveFormat.GodotResource)
{
    uint Word() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    ulong LongWord() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
    string Name(uint? encodedLength=null, int max=4096)
    {
        uint length=encodedLength ?? Word();
        Require(length>=1 && length<=max+1);
        string text=Text(length-1);
        Require(Byte()==0 && !text.Contains('\0'));
        return text;
    }

    protected override SaveLayout Read()
    {
        Require(Take(4).SequenceEqual("RSRC"u8) && Word()==0 && Word()==0);
        Require(Word()==4);
        uint minor=Word(), version=Word();
        Require(minor<=6 && version is 5 or 6);
        string type=Name();
        Require(type.Length!=0 && LongWord()==0);
        uint flags=Word();
        Require((flags & ~15u)==0);
        _=LongWord(); // UID slot exists even when UIDs are disabled
        if ((flags & 8)!=0) _=Name();
        for (int i=0;i<11;i++) Require(Word()==0);
        var names=new string[Count(Word())];
        for (int i=0;i<names.Length;i++) names[i]=Name();
        int external=Count(Word());
        for (int i=0;i<external;i++)
        {
            _=Name(); _=Name();
            if ((flags & 2)!=0) _=LongWord();
        }
        int count=Count(Word());
        Require(count is > 0 and <=4096);
        int[] offsets=new int[count];
        for (int i=0;i<count;i++)
        {
            _=Name();
            offsets[i]=checked((int)LongWord());
            Require(offsets[i]<Data.Length-4 && (i==0 || offsets[i]>offsets[i-1]));
        }
        var resources=new List<SaveFieldNode>(count);
        for (int i=0;i<count;i++)
        {
            Require(Pos==offsets[i]);
            string resource=Name();
            Require(resource.Length!=0 && !resource.Any(char.IsControl));
            string index=i.ToString(Inv), parent=Child("",index);
            int fields=Count(Word());
            HashSet<string> unique=new(StringComparer.Ordinal);
            var values=new List<SaveFieldNode>(fields);
            for (int j=0;j<fields;j++)
            {
                Node(1);
                uint id=Word();
                string key;
                if ((id & 0x80000000u)!=0) key=Name(id & 0x7fffffffu,256);
                else { Require(id<names.Length); key=names[id]; }
                string path=Child(parent,key,unique);
                var value=Word() switch
                {
                    1 => Tree.Leaf(path,key,"Nil","null",reason:"空值只能查看。"),
                    2 => Bool(path,key),
                    3 => FixedInt(path,key,4,true),
                    40 => FixedInt(path,key,8,true),
                    4 => Real(path,key,(flags & 4)!=0 ? 8 : 4,true),
                    41 => Real(path,key,8,true),
                    5 => Tree.Leaf(path,key,"String",Name(null,65536),reason:"文字仅供查看。"),
                    _ => throw Bad()
                };
                values.Add(value);
            }
            resources.Add(Tree.Branch(parent,index,resource,values));
        }
        Require(Remaining==4 && Take(4).SequenceEqual("RSRC"u8));
        return Tree.Finish(resources,"Godot RSRC");
    }

    SaveFieldNode Bool(string path,string key)
    {
        int start=Pos;
        uint value=Word();
        Require(value<=1);
        return Leaf(path,key,"Boolean",value==1?"true":"false",start,s=>s switch
        {
            "true"=>("true",new byte[]{1,0,0,0}),
            "false"=>("false",new byte[]{0,0,0,0}),
            _=>throw Bad()
        });
    }
}
