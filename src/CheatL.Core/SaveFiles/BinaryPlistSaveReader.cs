using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

// Parse the object table, not a platform deserializer. References are indexes,
// not byte offsets. A shared edited child is copied on write, including ancestors.
internal sealed class BinaryPlistSaveReader(byte[] bytes)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly Encoding Utf16 = new UnicodeEncoding(true,false,true);
    sealed record Item(byte[] Prefix, int[] Refs);
    readonly SaveTree tree = new(SaveFormat.BinaryPlist,bytes);
    Item[] objects = [];
    int[] uses = [];
    bool[] visiting = [];
    int root, refSize, offsetSize, visits, expandedText;
    static InvalidDataException Bad() => new("二进制属性列表的偏移、引用或类型无效。");
    static void Check(bool ok) { if (!ok) throw Bad(); }
    static bool Width(int n) => n is 1 or 2 or 4 or 8;

    static ulong ReadUInt(ReadOnlySpan<byte> data)
    {
        Check(Width(data.Length));
        ulong x=0;
        foreach (byte value in data) x=(x<<8)|value;
        return x;
    }

    static byte[] Num(ulong value,int width)
    {
        var result = new byte[width];
        for (int i=width-1;i>=0;i--) { result[i]=(byte)value; value>>=8; }
        Check(value==0);
        return result;
    }

    static int Fit(int size, int max)
    {
        while (size < 8 && (ulong)max >= (1UL << (8*size))) size*=2;
        return size;
    }

    static int Length(ReadOnlySpan<byte> data,ref int start)
    {
        int n=data[0]&15;
        if (n<15) return n;
        Check(data.Length>=3 && data[1] is >=0x10 and <=0x13);
        int size=1<<(data[1]&15);
        start+=1+size;
        Check(start<=data.Length);
        return checked((int)ReadUInt(data.Slice(2,size)));
    }

    static byte[] TextToken(string value)
    {
        bool ascii=value.All(char.IsAscii);
        int n=value.Length, tag=ascii ? 0x50 : 0x60;
        byte[] raw=ascii ? Encoding.ASCII.GetBytes(value) : Utf16.GetBytes(value);
        return n<15 ? [(byte)(tag+n),..raw] : [(byte)(tag+15),0x12,..Num((ulong)n,4),..raw];
    }

    Item ParseObject(ReadOnlySpan<byte> slice,int count)
    {
        Check(slice.Length>0);
        int start=1, kind=slice[0]>>4, tag=slice[0]&15;
        switch (kind)
        {
            case 0:
                Check(tag is 8 or 9 && slice.Length==1);
                break;
            case 1:
                Check(tag<=4 && slice.Length==1+(1<<tag));
                break;
            case 2:
                Check(tag is 2 or 3 && slice.Length==1+(1<<tag));
                break;
            case 3:
                Check(tag == 3 && slice.Length == 9 && double.IsFinite(BinaryPrimitives.ReadDoubleBigEndian(slice[1..])));
                break;
            case 4:
                int bytesInBlob = Length(slice, ref start);
                Check(bytesInBlob >= 0 && slice.Length - start == bytesInBlob);
                break;
            case 5: case 6:
                int n=Length(slice,ref start);
                Check(n<=65536 && slice.Length-start==n*(kind==5?1:2));
                if (kind==5) Check(slice[start..].IndexOfAnyInRange((byte)128,byte.MaxValue)<0);
                break;
            case 10: case 13:
                int children=Length(slice,ref start);
                Check(children<=SaveTree.MaximumNodes);
                int total=kind==13 ? children*2 : children;
                Check(slice.Length-start==total*refSize);
                var refs=new int[total];
                for(int i=0;i<total;i++)
                {
                    int r=checked((int)ReadUInt(slice.Slice(start+i*refSize,refSize)));
                    Check(r<count);
                    refs[i]=r;
                }
                return new(slice[..start].ToArray(),refs);
            default: throw Bad();
        }
        return new(slice.ToArray(),[]);
    }

    internal SaveLayout Read()
    {
        Check(bytes.Length>=41 && bytes.AsSpan().StartsWith("bplist00"u8));
        var trailer=bytes.AsSpan(bytes.Length-32);
        Check(trailer[..5].IndexOfAnyExcept((byte)0)<0);
        offsetSize=trailer[6]; refSize=trailer[7];
        int n=checked((int)ReadUInt(trailer[8..16]));
        root=checked((int)ReadUInt(trailer[16..24]));
        int table=checked((int)ReadUInt(trailer[24..]));
        Check(Width(offsetSize) && Width(refSize) && n is >0 and <= SaveTree.MaximumNodes && root<n
              && table>8 && bytes.Length-32-table==n*offsetSize);
        objects=new Item[n];
        uses=new int[n];
        visiting=new bool[n];
        int[] offsets=new int[n];
        for(int i=0;i<n;i++)
        {
            offsets[i]=checked((int)ReadUInt(bytes.AsSpan(table+i*offsetSize,offsetSize)));
            Check(offsets[i]>=8 && offsets[i]<table);
        }
        int end=table;
        foreach (int i in Enumerable.Range(0,n).OrderByDescending(i=>offsets[i]))
        {
            Check(offsets[i]<end);
            objects[i]=ParseObject(bytes.AsSpan(offsets[i],end-offsets[i]),n);
            end=offsets[i];
        }
        Check(end==8 && objects[root].Prefix[0]>>4 is 10 or 13);
        var top=Visit(root,"","",0);
        Check(uses.All(n=>n>0));
        return tree.Finish(top.Children.ToList()) with { Rewrite=Rewrite };
    }

    string Text(int id)
    {
        var data=objects[id].Prefix;
        int kind=data[0]>>4, start=1;
        Check(kind is 5 or 6);
        _=Length(data,ref start);
        return (kind==5 ? Encoding.ASCII : Utf16).GetString(data,start,data.Length-start);
    }

    string Key(Item item,int i) => item.Prefix[0]>>4==13 ? Text(item.Refs[i]) : i.ToString(Inv);

    SaveFieldNode Visit(int id,string path,string key,int depth)
    {
        Check(depth<=32 && !visiting[id] && ++visits<=SaveTree.MaximumNodes && path.Length<=768);
        uses[id]++;
        var item=objects[id];
        var token=item.Prefix;
        int kind=token[0]>>4;
        if (kind is 10 or 13)
        {
            visiting[id]=true;
            int n=kind==13 ? item.Refs.Length/2 : item.Refs.Length;
            var fields=new List<SaveFieldNode>(n);
            var keys=new HashSet<string>(StringComparer.Ordinal);
            for (int i=0;i<n;i++)
            {
                if (kind==13) uses[item.Refs[i]]++;
                string child=Key(item,i);
                Check(child.Length is >0 and <=256 && keys.Add(child));
                fields.Add(Visit(item.Refs[item.Refs.Length-n+i],SaveTree.Path(path,child),child,depth+1));
            }
            visiting[id]=false;
            return tree.Branch(path,key,kind==13?"Dictionary":"Array",fields);
        }
        if (kind==0)
            return tree.Leaf(path,key,"Boolean",token[0]==9?"true":"false",s=> s switch
                { "true"=>("true",[9]),"false"=>("false",[8]),_=>throw Bad() });
        if (kind==1)
        {
            int width=token.Length-1;
            Int128 value=width==16 ? BinaryPrimitives.ReadInt128BigEndian(token.AsSpan(1)) :
                width==8 ? BinaryPrimitives.ReadInt64BigEndian(token.AsSpan(1)) : (Int128)ReadUInt(token.AsSpan(1));
            return tree.Leaf(path,key,"Integer",value.ToString(Inv),s=>
            {
                if (!Int128.TryParse(s,NumberStyles.AllowLeadingSign,Inv,out var parsed)) throw Bad();
                int size=parsed<long.MinValue || parsed>long.MaxValue ? 16 : parsed<0 ? 8 :
                    parsed<=255 ? 1 : parsed<=65535 ? 2 : parsed<=uint.MaxValue ? 4 : 8;
                var raw=new byte[16];
                BinaryPrimitives.WriteInt128BigEndian(raw,parsed);
                int log=size switch { 1=>0,2=>1,4=>2,8=>3,_=>4 };
                return (parsed.ToString(Inv),[(byte)(16+log),..raw[(16-size)..]]);
            });
        }
        if (kind==2)
        {
            bool single=token.Length==5;
            double number=single ? BinaryPrimitives.ReadSingleBigEndian(token.AsSpan(1)) :
                BinaryPrimitives.ReadDoubleBigEndian(token.AsSpan(1));
            Check(double.IsFinite(number));
            string Format(double d) => single ? ((float)d).ToString("R",Inv) : d.ToString("R",Inv);
            return tree.Leaf(path,key,single?"Single":"Double",Format(number),s=>
            {
                if (!double.TryParse(s,NumberStyles.Float,Inv,out var d) || !double.IsFinite(d)
                    || single && !float.IsFinite((float)d)) throw Bad();
                byte[] raw=new byte[token.Length];
                raw[0]=token[0];
                if(single) BinaryPrimitives.WriteSingleBigEndian(raw.AsSpan(1),(float)d);
                else BinaryPrimitives.WriteDoubleBigEndian(raw.AsSpan(1),d);
                return (Format(d),raw);
            });
        }
        if (kind == 3)
            return tree.Leaf(path, key, "Date", BinaryPrimitives.ReadDoubleBigEndian(token.AsSpan(1)).ToString("R", Inv));
        if (kind == 4)
        {
            int start = 1;
            return tree.Leaf(path, key, "Binary", Length(token, ref start).ToString(Inv));
        }
        expandedText=checked(expandedText+token.Length);
        Check(expandedText<=SaveFormatDetector.MaximumBytes);
        var text=Text(id);
        if (text.Length>SaveFormatDetector.MaximumTargetLength || text.Any(char.IsControl))
            return tree.Leaf(path,key,"String",text);
        return tree.Leaf(path,key,"String",text,s=>(s,TextToken(s)));
    }

    byte[] Rewrite(IReadOnlyList<SaveEdit> edits)
    {
        var changes=edits.ToDictionary(e=>e.Path,StringComparer.Ordinal);
        var pending=(int[])uses.Clone();
        var output=objects.ToList();
        int Map(int id,string path)
        {
            var original=objects[id];
            Item changed;
            if (changes.TryGetValue(path,out var edit)) changed=new(edit.Replacement,[]);
            else
            {
                if (original.Refs.Length==0) return id;
                int[]? refs=null;
                int first=original.Prefix[0]>>4==13 ? original.Refs.Length/2 : 0;
                for (int i=first;i<original.Refs.Length;i++)
                {
                    int child=original.Refs[i];
                    int mapped=Map(child,SaveTree.Path(path,Key(original,i-first)));
                    if (mapped!=child) (refs??=(int[])original.Refs.Clone())[i]=mapped;
                }
                if (refs==null) return id;
                changed=new(original.Prefix,refs);
            }
            if (--pending[id]==0) { output[id]=changed; return id; }
            Check(output.Count<SaveTree.MaximumNodes);
            output.Add(changed);
            return output.Count-1;
        }
        int newRoot=Map(root,"");
        int width=Fit(refSize,output.Count-1);
        using var buffer=new MemoryStream();
        buffer.Write("bplist00"u8);
        var offsets=new List<int>();
        foreach (var item in output)
        {
            offsets.Add(checked((int)buffer.Position));
            buffer.Write(item.Prefix);
            foreach (int index in item.Refs) buffer.Write(Num((ulong)index,width));
            Check(buffer.Length<=SaveFormatDetector.MaximumBytes);
        }
        int table=(int)buffer.Position;
        int size=Fit(offsetSize,table);
        foreach (int at in offsets) buffer.Write(Num((ulong)at,size));
        buffer.Write(bytes.AsSpan(bytes.Length-32,6));
        buffer.WriteByte((byte)size); buffer.WriteByte((byte)width);
        foreach(int n in new[]{output.Count,newRoot,table}) buffer.Write(Num((ulong)n,8));
        Check(buffer.Length<=SaveFormatDetector.MaximumBytes);
        return buffer.ToArray();
    }
}
