using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

// Local Shared Object container. Only data markers below are accepted. No type
// name is resolved and neither externalizable values nor object graphs are loaded.
internal sealed class SolSaveReader(byte[] bytes)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly UTF8Encoding Utf8 = SaveFormatDetector.Utf8;
    static ReadOnlySpan<byte> Signature => [84,67,83,79,0,4,0,0,0,0];
    const int Limit = SaveTree.MaximumNodes;
    readonly SaveTree tree = new(SaveFormat.Sol, bytes);
    readonly List<string> strings = [];
    readonly List<(int At,int Length,int Index,bool Reference)> tokens = [];
    readonly List<(bool Dynamic,string[] Members)> traits = [];
    int position, nodes;
    long expanded;

    internal static bool HasMagic(ReadOnlySpan<byte> data) =>
        data.Length >= 16 && data[0]==0 && data[1]==0xbf && data[6..].StartsWith(Signature);

    static InvalidDataException Bad() => new("SOL 文件头、长度、AMF 标量、对象或引用不受支持，已拒绝写入。");
    static void Check(bool valid) { if (!valid) throw Bad(); }
    ReadOnlySpan<byte> Take(int size)
    {
        Check(size>=0 && size<=bytes.Length-position);
        position+=size;
        return bytes.AsSpan(position-size,size);
    }

    int Byte() => Take(1)[0];
    int U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    int U32() => checked((int)BinaryPrimitives.ReadUInt32BigEndian(Take(4)));
    string Text(int size)
    {
        Check(size <= 1024*1024);
        return Utf8.GetString(Take(size));
    }

    internal SaveLayout Read()
    {
        Check(HasMagic(bytes) && bytes.Length<=SaveFormatDetector.MaximumBytes);
        position=2;
        Check(U32()==bytes.Length-6);
        Take(Signature.Length);
        string name=Text(U16());
        Check(name.Length is > 0 and <= 512 && !name.Any(char.IsControl));
        int version=U32();
        Check(version is 0 or 3);
        var roots=new List<SaveFieldNode>();
        var keys=new HashSet<string>(StringComparer.Ordinal);
        while (position<bytes.Length)
        {
            string key=version==0 ? Text(U16()) : String3();
            Check(keys.Add(key));
            roots.Add(Value("",key,version,0));
            Check(Byte()==0);
        }
        Check(roots.Count>0);
        var layout=tree.Finish(roots,"SOL · AMF"+version) with
        {
            UpdateLengths=(data,_)=>BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(2),checked((uint)(data.Length-6)))
        };
        return tokens.Count==0 ? layout : layout with { Rewrite=edits=>Rewrite(layout,edits) };
    }

    // U29 uses three continuation groups of seven bits and a final eight-bit group.
    int U29()
    {
        int n=0;
        for (int i=0;i<3;i++)
        {
            int b=Byte();
            n=n<<7 | (b&127);
            if (b<128) { Check(i==0 || n >= (1<<(7*i))); return n; }
        }
        int full=n<<8 | Byte();
        Check(full>=0x200000);
        return full;
    }

    static byte[] Var(int n)
    {
        Check(n is >=0 and <0x20000000);
        static byte More(int n) => (byte)(128 | (n&127));
        if (n<128) return [(byte)n];
        if (n<16384) return [More(n>>7),(byte)(n&127)];
        if (n<0x200000) return [More(n>>14),More(n>>7),(byte)(n&127)];
        return [More(n>>22),More(n>>15),More(n>>8),(byte)(n&255)];
    }

    string String3()
    {
        int start=position;
        int n=U29(), index=n>>1;
        string text;
        if ((n&1)!=0)
        {
            text=Text(index);
            index=text.Length==0 ? -1 : strings.Count;
            if (index>=0) strings.Add(text);
        }
        else
        {
            Check(index<strings.Count);
            text=strings[index];
        }
        Check((expanded+=text.Length)<=SaveFormatDetector.MaximumBytes && tokens.Count<Limit*4);
        tokens.Add((start,position-start,index,(n&1)==0));
        return text;
    }

    static byte[] StringBytes(string text,int width)
    {
        byte[] raw=Utf8.GetBytes(text);
        if (width==0) return [..Var(2*raw.Length+1),..raw];
        var result=new byte[width+raw.Length];
        if (width==2) BinaryPrimitives.WriteUInt16BigEndian(result,checked((ushort)raw.Length));
        else BinaryPrimitives.WriteUInt32BigEndian(result,(uint)raw.Length);
        raw.CopyTo(result,width);
        return result;
    }

    // Changing an inline string to empty changes the AMF3 string table. Remap
    // references to unchanged definitions and detach aliases of an edited value.
    byte[] Rewrite(SaveLayout layout,IReadOnlyList<SaveEdit> edits)
    {
        var patch=edits.ToDictionary(e=>e.Offset);
        var result=edits.ToList();
        var indices=new Dictionary<int,int>();
        int next=0;
        long size=bytes.Length+edits.Sum(e=>(long)e.Replacement.Length-e.Length);
        foreach (var t in tokens)
        {
            if (patch.TryGetValue(t.At,out var changed))
            {
                if (changed.After.Length!=0) next++;
                continue;
            }
            if (!t.Reference)
            {
                if (t.Index>=0) indices.Add(t.Index,next++);
                continue;
            }
            byte[] replacement;
            if (indices.TryGetValue(t.Index,out int slot))
            {
                if (slot==t.Index) continue;
                replacement=Var(slot<<1);
            }
            else
            {
                replacement=StringBytes(strings[t.Index],0);
                indices.Add(t.Index,next++);
            }
            Check((size+=replacement.Length-t.Length)<=SaveFormatDetector.MaximumBytes);
            result.Add(new("",t.At,t.Length,"","",replacement));
        }
        Check(size<=SaveFormatDetector.MaximumBytes);
        return SaveBackupManager.ReplaceFields(layout,SaveFormat.Sol,bytes,result,out _);
    }

    SaveFieldNode Value(string prefix,string key,int version,int depth)
    {
        Check(++nodes<=Limit && depth<=40 && key.Length is >0 and <=512 && !key.Any(char.IsControl));
        string path=SaveTree.Path(prefix,key);
        Check(path.Length<=768);
        int marker=Byte();
        int at=position;
        SaveFieldNode Leaf(string kind,string value,Func<string,(string,byte[])>? encode,int start)
            =>tree.Leaf(path,key,kind,value,encode,start,position-start,encode==null ? "不可修改的 SOL 数据。" : "");

        if (version==0 && marker==17) return Value(prefix,key,3,depth+1);
        if (version==0 ? marker is 5 or 6 : marker is 0 or 1)
            return Leaf("Null",version==0 ? marker==5?"null":"undefined" : marker==1?"null":"undefined",null,at);
        if (version==0 ? marker==0 : marker==5)
        {
            double value=BinaryPrimitives.ReadDoubleBigEndian(Take(8));
            Check(double.IsFinite(value));
            return Leaf("Float64",value.ToString("R",Inv),target=>
            {
                if (!double.TryParse(target,NumberStyles.Float,Inv,out var n) || !double.IsFinite(n) ||
                    n == 0 && SaveTree.NonzeroMantissa(target)) throw Bad();
                byte[] result=new byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(result,n);
                return (n.ToString("R",Inv),result);
            },at);
        }
        if (version==0 ? marker==1 : marker is 2 or 3)
        {
            int n=version==0 ? Byte() : marker-2;
            Check(n<=1);
            return Leaf("Boolean",n==1?"true":"false",target=>
            {
                if (!bool.TryParse(target,out bool value)) throw Bad();
                return (value?"true":"false",[(byte)((version==0?0:2)+(value?1:0))]);
            },version==0?at:at-1);
        }
        if (version==3 && marker==4)
        {
            int value=U29()<<3>>3;
            return Leaf("Int29",value.ToString(Inv),target=>
            {
                if (!int.TryParse(target,NumberStyles.AllowLeadingSign,Inv,out int n) || n is < -268435456 or > 268435455)
                    throw Bad();
                return (n.ToString(Inv),Var(n&0x1fffffff));
            },at);
        }
        if (version==0 ? marker is 2 or 12 : marker==6)
        {
            int width=version==3 ? 0 : marker==2 ? 2 : 4;
            string value=width==0 ? String3() : Text(width==2?U16():U32());
            return Leaf("SolString",value,value.Length<=SaveFormatDetector.MaximumTargetLength
                ? text=>(text,StringBytes(text,width)) : null,at);
        }
        var children=new List<SaveFieldNode>();
        var keys=new HashSet<string>(StringComparer.Ordinal);
        void Add(string name)
        {
            Check(keys.Add(name));
            children.Add(Value(path,name,version,depth+1));
        }
        void Sequence(int n)
        {
            Check(n<=Limit-nodes);
            for (int i=0;i<n;i++) Add(i.ToString(Inv));
        }
        void Named3()
        {
            for (string field=String3();field.Length!=0;field=String3()) Add(field);
        }
        string kind;
        if (version==0 && marker is 3 or 8)
        {
            kind=marker==3?"Object":"AssociativeArray";
            int declared=marker==8?U32():0;
            Check(declared<=Limit);
            while (true)
            {
                int size=U16();
                if (size==0) { Check(Byte()==9); break; }
                Add(Text(size));
            }
            Check(declared==0 || declared==children.Count);
        }
        else if (version==0 && marker==10)
        {
            kind="Array";
            Sequence(U32());
        }
        else if (version==3 && marker is 9 or 10 or 17)
        {
            int header=U29();
            Check((header&1)==1); // no object/array references
            if (marker==9)
            {
                kind="Array";
                Named3();
                Sequence(header>>1);
            }
            else if (marker==10)
            {
                kind="Object";
                (bool Dynamic,string[] Members) trait;
                if ((header&2)==0)
                {
                    Check((header>>2)<traits.Count);
                    trait=traits[header>>2];
                }
                else
                {
                    Check((header&4)==0 && String3().Length==0 && (header>>4)<=Limit-nodes);
                    trait=((header&8)!=0,new string[header>>4]);
                    for (int i=0;i<trait.Members.Length;i++) trait.Members[i]=String3();
                    traits.Add(trait);
                }
                foreach (var member in trait.Members) Add(member);
                if (trait.Dynamic) Named3();
            }
            else
            {
                kind="Dictionary";
                Check((header>>1)<=Limit-nodes && Byte()<=1);
                for (int i=0;i<(header>>1);i++)
                {
                    string label=Byte() switch
                    {
                        4 => (U29()<<3>>3).ToString(Inv),
                        6 => String3(),
                        _ => throw Bad()
                    };
                    Add(label);
                }
            }
        }
        else throw Bad();
        return tree.Branch(path,key,kind,children);
    }
}
