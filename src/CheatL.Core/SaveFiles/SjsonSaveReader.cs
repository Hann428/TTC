using System.Globalization;
using System.Text.Json;

namespace CheatL.Core.SaveFiles;

// Parse the data subset only. Preserve comments, separators and key spelling outside edited tokens.
internal sealed class SjsonSaveReader(byte[] bytes)
{
    readonly SaveTree tree = new(SaveFormat.Sjson,bytes);
    int pos;
    bool relaxed;
    static InvalidDataException Bad() => new("此文件的格式不完整或含有不支持的写法，已停止修改。");
    byte Next => pos < bytes.Length ? bytes[pos] : (byte)0;
    bool Eat(char ch)
    {
        if (Next!=ch) return false;
        pos++;
        return true;
    }

    bool Space()
    {
        int start=pos;
        while (pos<bytes.Length)
        {
            if (Next is 9 or 10 or 13 or 32) { pos++; continue; }
            if (Next=='#' || bytes.AsSpan(pos).StartsWith("//"u8))
            {
                relaxed=true;
                while (pos<bytes.Length && Next is not (10 or 13)) pos++;
                continue;
            }
            if (!bytes.AsSpan(pos).StartsWith("/*"u8)) break;
            relaxed=true;
            int end=bytes.AsSpan(pos+2).IndexOf("*/"u8);
            if (end<0) throw Bad();
            pos+=end+4;
        }
        return start!=pos;
    }

    internal static bool LooksLikeObject(byte[] input)
    {
        var prefix=input.AsSpan();
        if (prefix.StartsWith(SaveFormatDetector.Utf8Bom)) prefix=prefix[3..];
        prefix=prefix.TrimStart(" \t\r\n"u8);
        return prefix.StartsWith("{"u8) || prefix.StartsWith("//"u8) || prefix.StartsWith("/*"u8);
    }

    internal SaveLayout Read(bool requireDialect=false)
    {
        if (bytes.Length is 0 or > SaveFormatDetector.MaximumBytes || bytes.AsSpan().Contains((byte)0)) throw Bad();
        _=SaveFormatDetector.Utf8.GetCharCount(bytes);
        pos=bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        Space();
        bool array=Eat('['), root=array || Eat('{');
        var fields=Container("",0,array,root);
        Space();
        if (pos!=bytes.Length || fields.Count==0 || requireDialect && !relaxed) throw Bad();
        return tree.Finish(fields,"SJSON");
    }

    string Quoted()
    {
        var reader=new Utf8JsonReader(bytes.AsSpan(pos));
        if (!reader.Read() || reader.TokenType!=JsonTokenType.String || reader.BytesConsumed>65536) throw Bad();
        pos+=checked((int)reader.BytesConsumed);
        return reader.GetString()!;
    }

    string Key()
    {
        if (Next=='"') return Quoted();
        int start=pos;
        while (pos<bytes.Length && (Next>=128 || char.IsAsciiLetterOrDigit((char)Next) || Next is 95 or 45 or 46))
            pos++;
        if (pos==start || pos-start>1024) throw Bad();
        relaxed=true;
        return SaveFormatDetector.Utf8.GetString(bytes,start,pos-start);
    }

    List<SaveFieldNode> Container(string parent,int depth,bool array,bool explicitBounds)
    {
        if (depth>32 || parent.Length>768) throw Bad();
        List<SaveFieldNode> result=[];
        HashSet<string> keys=new(StringComparer.Ordinal);
        char close=array?']':'}';
        Space();
        while (pos<bytes.Length && (!explicitBounds || Next!=close))
        {
            string key=array ? result.Count.ToString(CultureInfo.InvariantCulture) : Key();
            if (string.IsNullOrWhiteSpace(key) || key.Length>256 || key=="__type" || !keys.Add(key)) throw Bad();
            if (!array)
            {
                Space();
                if (Eat('=')) relaxed=true;
                else if (!Eat(':')) throw Bad();
                Space();
            }
            string path=SaveTree.Path(parent,key);
            if (Eat('{')) result.Add(tree.Branch(path,key,"Object",Container(path,depth+1,false,true)));
            else if (Eat('[')) result.Add(tree.Branch(path,key,"Array",Container(path,depth+1,true,true)));
            else result.Add(Scalar(path,key));
            bool separated=Space();
            if (Eat(','))
            {
                Space();
                if (Next==close || pos==bytes.Length) relaxed=true;
            }
            else if (Next!=close && pos<bytes.Length)
            {
                if (!separated) throw Bad();
                relaxed=true;
            }
        }
        if (explicitBounds && !Eat(close)) throw Bad();
        return result;
    }

    SaveFieldNode Scalar(string path,string key)
    {
        int start=pos;
        if (Next=='"') _=Quoted();
        else
            while (pos<bytes.Length && Next is not (9 or 10 or 13 or 32 or 44 or 93 or 125 or 35 or 47)) pos++;
        if (start==pos || pos-start>65536) throw Bad();
        var token=bytes.AsSpan(start,pos-start);
        string type=Kind(token);
        string raw=SaveFormatDetector.Utf8.GetString(token);
        if (type=="String") raw=JsonSerializer.Deserialize<string>(raw)!;
        if (type=="Null" || raw.Length>SaveFormatDetector.MaximumTargetLength)
            return tree.Leaf(path,key,type,raw,reason:"空值或超长文字只能查看。");
        return tree.Leaf(path,key,type,raw,s=>
        {
            if (type=="String")
            {
                _=SaveFormatDetector.Utf8.GetByteCount(s);
                return (s,JsonSerializer.SerializeToUtf8Bytes(s));
            }
            if (s.Length==0 || s!=s.Trim()) throw Bad();
            var data=SaveFormatDetector.Utf8.GetBytes(s);
            try { if (Kind(data)!=type) throw Bad(); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw Bad(); }
            return (s,data);
        },start,pos-start);
    }

    static string Kind(ReadOnlySpan<byte> token)
    {
        var reader=new Utf8JsonReader(token);
        if (!reader.Read() || reader.BytesConsumed!=token.Length) throw Bad();
        switch (reader.TokenType)
        {
            case JsonTokenType.Null: return "Null";
            case JsonTokenType.True or JsonTokenType.False: return "Boolean";
            case JsonTokenType.String: _=reader.GetString(); return "String";
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out _)) return "Int64";
                if (reader.TryGetUInt64(out _)) return "UInt64";
                if (token.IndexOfAny((byte)'.',(byte)'e',(byte)'E')<0 ||
                    !reader.TryGetDouble(out double n) || !double.IsFinite(n) ||
                    n==0 && SaveTree.NonzeroMantissa(SaveFormatDetector.Utf8.GetString(token))) throw Bad();
                return "Float64";
            default: throw Bad();
        }
    }
}
