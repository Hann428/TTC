// SPDX-License-Identifier: GPL-3.0-or-later
// Built from the project's Godot 3 reader and Godot 4 RSRC layout.
// Smaz codebook copyright (c) 2006-2009 Salvatore Sanfilippo, BSD-3-Clause.
// See research/godot-translation-NOTICE.txt.
using System.Text;

namespace CheatL.Core;

// Optimized tables store a pair of hashes, never the source keys. Query only known IDs.
internal sealed class GodotNameTable
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    readonly Dictionary<int, Bucket> buckets = [];
    sealed record Bucket(uint Seed, Dictionary<uint,string> Values);
    int slots;
    public string Locale { get; private set; } = "";
    public Dictionary<string,string> Plain { get; } = new(StringComparer.Ordinal);
    public int Count { get; private set; }

    internal static uint Hash(ReadOnlySpan<byte> key, uint seed)
    {
        uint h = seed == 0 ? 0x1000193 : seed;
        foreach (byte value in key) h = unchecked(h * 0x1000193 ^ value);
        return h;
    }

    internal string? Lookup(string key)
    {
        if (slots == 0 || key.Length is < 1 or > 96 || key.Any(char.IsControl)) return null;
        Span<byte> bytes = stackalloc byte[288];
        int n = Encoding.UTF8.GetBytes(key, bytes);
        int index = (int)(Hash(bytes[..n], 0) % (uint)slots);
        return buckets.TryGetValue(index, out var bucket)
            ? bucket.Values.GetValueOrDefault(Hash(bytes[..n], bucket.Seed)) : null;
    }

    static void Require(bool ok)
    {
        if (!ok) throw new InvalidDataException();
    }

    internal static GodotNameTable Read(byte[] data)
    {
        using var stream = new MemoryStream(data, false);
        using var reader = new BinaryReader(stream, Utf8);
        uint Word() => reader.ReadUInt32();
        int Size(int max)
        {
            uint n = Word();
            Require(n <= max);
            return (int)n;
        }
        byte[] Bytes(int n)
        {
            Require(n <= stream.Length-stream.Position);
            return reader.ReadBytes(n);
        }
        string Text(int? size = null)
        {
            int n = size ?? Size(65_536);
            Require(n > 0);
            byte[] raw = Bytes(n);
            Require(raw[^1] == 0 && !raw.AsSpan(0,n-1).Contains((byte)0));
            return Utf8.GetString(raw, 0, n-1);
        }
        string StringValue()
        {
            Require(Word() is 5 or 44);
            return Text();
        }
        uint[] Words(int max)
        {
            int n = Size(max);
            Require(n > 0 && n <= (stream.Length-stream.Position)/4);
            var result = new uint[n];
            for (int j=0; j<n; j++) result[j]=Word();
            return result;
        }

        const uint magic = 0x43525352;
        Require(Word()==magic && Word()==0 && Word()==0);
        uint major=Word(), minor=Word(), version=Word();
        Require((major==3 && version is 2 or 3) || (major==4 && minor<=6 && version is 5 or 6));
        string type=Text();
        Require(type is "Translation" or "OptimizedTranslation" or "PHashTranslation");
        Require(reader.ReadUInt64()==0);
        if (major==4)
        {
            Require((Word() & ~7u)==0);
            _=reader.ReadUInt64();
        }
        for (int i=0; i<(major==4 ? 11 : 14); i++) Require(Word()==0);
        var names=new string[Size(256)];
        for (int i=0; i<names.Length; i++) names[i]=Text();
        Require(Word()==0 && Word()==1 && Text().StartsWith("local://", StringComparison.Ordinal));
        Require(reader.ReadUInt64()==(ulong)stream.Position && Text()==type);

        var table=new GodotNameTable();
        uint[]? hashes=null, entries=null;
        byte[]? strings=null;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        int count=Size(32);
        for (int i=0; i<count; i++)
        {
            uint id=Word();
            string name=(id & 0x80000000)!=0 ? Text(checked((int)(id & 0x7fffffff))) :
                id<names.Length ? names[id] : throw new InvalidDataException();
            Require(seen.Add(name));
            uint kind=Word();
            switch (name,kind)
            {
                case ("locale",5): table.Locale=Text(); break;
                case ("resource_name",5): _=Text(); break;
                case ("resource_local_to_scene",2): Require(Word()<=1); break;
                case ("script",1): break;
                case ("messages" or "_messages",26) when type=="Translation":
                    int n=Size(32768);
                    for (int j=0; j<n; j++) Require(table.Plain.TryAdd(StringValue(),StringValue()));
                    break;
                case ("messages" or "_messages",34) when type=="Translation":
                    int length=Size(65536);
                    Require(length%2==0);
                    for (int j=0; j<length; j+=2) Require(table.Plain.TryAdd(Text(),Text()));
                    break;
                case ("hash_table",32): hashes=Words(65536); break;
                case ("bucket_table",32): entries=Words(196608); break;
                case ("strings",31):
                    strings=Bytes(Size(data.Length));
                    _=Bytes((4-strings.Length%4)%4);
                    break;
                default: throw new InvalidDataException();
            }
        }
        Require(Word()==magic && stream.Position==stream.Length && table.Locale.Length is > 0 and <= 32);
        if (type=="Translation")
        {
            Require(hashes==null && entries==null && strings==null && table.Plain.Count is > 0 and <= 32768);
            table.Count=table.Plain.Count;
        }
        else if (hashes!=null && entries!=null && strings!=null)
            table.LoadBuckets(hashes,entries,strings);
        else throw new InvalidDataException();
        return table;
    }

    void LoadBuckets(uint[] hashes,uint[] table,byte[] blob)
    {
        slots=hashes.Length;
        var taken=new bool[table.Length];
        int output=0;
        for (int i=0; i<slots; i++)
        {
            uint p=hashes[i];
            if (p==uint.MaxValue) continue;
            Require(p<table.Length-1 && table[p] is > 0 and <=4096 && p+2UL+table[p]*4UL<=(ulong)table.Length);
            for (uint j=p; j<p+2+4*table[p]; j++) { Require(!taken[j]); taken[j]=true; }
            var bucket = new Bucket(table[p+1], []);
            buckets.Add(i,bucket);
            for (uint j=0; j<table[p]; j++)
            {
                uint at=p+2+j*4, offset=table[at+1], length=table[at+2], original=table[at+3];
                Require(++Count<=32768 && (ulong)offset+length<=(ulong)blob.Length && original<=65536 && length<=original);
                // Long dialogue is outside the naming budget.
                if (original is 0 or > 768) continue;
                output+=(int)original;
                Require(output<=4*1024*1024 && length>0);
                var span=blob.AsSpan((int)offset,(int)length);
                string text=(length==original ? Utf8.GetString(span) : Utf8.GetString(Decode(span,(int)original))).TrimEnd('\0');
                Require(!text.Contains('\0') && bucket.Values.TryAdd(table[at],text));
            }
        }
        Require(Count>0 && !taken.Contains(false));
    }

    static readonly string[] Words=[" ","the","e","t","a","of","o","and","i","n","s","e ","r"," th"," t","in","he","th","h","he ","to","\r\n","l","s ","d"," a","an","er","c"," o","d ","on"," of","re","of ","t ",", ","is","u","at","   ","n ","or","which","f","m","as","it","that","\n","was","en","  "," w","es"," an"," i","\r","f ","g","p","nd"," s","nd ","ed ","w","ed","http://","for","te","ing","y ","The"," c","ti","r ","his","st"," in","ar","nt",","," to","y","ng"," h","with","le","al","to ","b","ou","be","were"," b","se","o ","ent","ha","ng ","their","\"","hi","from"," f","in ","de","ion","me","v",".","ve","all","re ","ri","ro","is ","co","f t","are","ea",". ","her"," m","er "," p","es ","by","they","di","ra","ic","not","s, ","d t","at ","ce","la","h ","ne","as ","tio","on ","n t","io","we"," a ","om",", a","s o","ur","li","ll","ch","had","this","e t","g ","e\r\n"," wh","ere"," co","e o","a ","us"," d","ss","\n\r\n","\r\n\r","=\""," be"," e","s a","ma","one","t t","or ","but","el","so","l ","e s","s,","no","ter"," wa","iv","ho","e a"," r","hat","s t","ns","ch ","wh","tr","ut","/","have","ly ","ta"," ha"," on","tha","-"," l","ati","en ","pe"," re","there","ass","si"," fo","wa","ec","our","who","its","z","fo","rs",">","ot","un","<","im","th ","nc","ate","><","ver","ad"," we","ly","ee"," n","id"," cl","ac","il","</","rt"," wi","div","e, "," it","whi"," ma","ge","x","e c","men",".com"];
    static byte[] Decode(ReadOnlySpan<byte> input,int expected)
    {
        if(expected is <1 or >768)throw new InvalidDataException("翻译解压大小越界");
        var result=new byte[expected];int at=0,written=0;
        while(at<input.Length)
        {
            byte code=input[at++];ReadOnlySpan<byte> part;
            if(code<254)part=Encoding.ASCII.GetBytes(Words[code]);
            else
            {
                if(at>=input.Length)throw new InvalidDataException("翻译压缩数据截断");
                int count=code==254?1:input[at++]+1;
                if(count>input.Length-at)throw new InvalidDataException("翻译字面串截断");
                part=input.Slice(at,count);at+=count;
            }
            if(part.Length>expected-written)throw new InvalidDataException("翻译解压超出声明大小");
            part.CopyTo(result.AsSpan(written));written+=part.Length;
        }
        if(written!=expected)throw new InvalidDataException("翻译解压长度不符");
        return result;
    }
}
