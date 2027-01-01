using System.Buffers.Binary;

namespace CheatL.Core.SaveFiles;

// Data only. See the format references in the Wave 13 report. A raw block has no
// magic or declared output size and must not be used for format detection.
internal sealed class FastLzEnvelope
{
    static ReadOnlySpan<byte> Six => [0x89,54,80,75,13,10,26,10];
    const int Limit = 16 * 1024 * 1024;
    const int ChunkLimit = 4096;
    readonly record struct Block(int Level, bool Checksum, int Size);
    readonly List<Block> blocks = [];
    readonly byte[]? header;
    readonly MemoryStream payload = new();
    readonly int budget;
    public string Name { get; }
    public byte[] Bytes => payload.ToArray();

    public static bool Matches(ReadOnlySpan<byte> data) => data.StartsWith("FLZ"u8) || data.StartsWith(Six);
    static InvalidDataException Bad() => new("压缩存档不完整或校验失败，请保留原档。");
    static void Check(bool ok) { if (!ok) throw Bad(); }

    public FastLzEnvelope(ReadOnlySpan<byte> data,string name)
    {
        Check(data.Length <= SaveFormatDetector.MaximumBytes && Matches(data));
        budget = Math.Min(Limit, Math.Max(65536, data.Length * 128));
        if (data.StartsWith(Six))
        {
            data = data[8..];
            var info = Chunk(ref data,1,out int options,out int extra);
            Check(options==0 && extra==0 && info.Length is >=12 and <=266 && info[^1]==0 &&
                BinaryPrimitives.ReadUInt16LittleEndian(info[8..])==info.Length-10);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(info);
            Check(size>0 && size<=(ulong)budget);
            Name = SaveFormatDetector.Utf8.GetString(info[10..^1]);
            Check(Name is not ("." or "..") && !Name.Any(char.IsControl) && Name.IndexOfAny(['/', '\\', ':'])<0);
            header = info.ToArray();
            while (!data.IsEmpty)
            {
                var chunk = Chunk(ref data,17,out int flag,out int expected);
                Check(flag is 0 or 1 && expected is >0 and <=131072);
                Append(chunk,expected,flag==1,null);
            }
            Check((ulong)payload.Length==size);
        }
        else
        {
            Name = name;
            while (!data.IsEmpty)
            {
                Check(data.Length>=6 && data.StartsWith("FLZ"u8) && (data[3]&~0x11)==0);
                bool compressed=(data[3]&1)!=0, checksum=(data[3]&16)!=0;
                data=data[4..];
                Check(data.Length >= (checksum?4:0)+(compressed?4:2));
                uint? adler = checksum ? BinaryPrimitives.ReadUInt32BigEndian(data) : null;
                if (checksum) data=data[4..];
                int packed=BinaryPrimitives.ReadUInt16BigEndian(data);
                int expected=compressed ? BinaryPrimitives.ReadUInt16BigEndian(data[2..]) : packed;
                data=data[(compressed?4:2)..];
                Check(packed>0 && packed<=data.Length);
                Append(data[..packed],expected,compressed,adler);
                data=data[packed..];
            }
        }
        Check(blocks.Count>0);
    }

    static ReadOnlySpan<byte> Chunk(ref ReadOnlySpan<byte> data,int type,out int options,out int extra)
    {
        Check(data.Length>=16 && BinaryPrimitives.ReadUInt16LittleEndian(data)==type);
        options=BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        int size=BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        uint hash=BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        extra=BinaryPrimitives.ReadInt32LittleEndian(data[12..]);
        Check(size>0 && size<=data.Length-16);
        var chunk=data.Slice(16,size);
        Check(CompressedSaveReader.Adler32(chunk)==hash);
        data=data[(16+size)..];
        return chunk;
    }

    void Append(ReadOnlySpan<byte> input,int expected,bool compressed,uint? adler)
    {
        Check(!input.IsEmpty && expected>0 && payload.Length+expected<=budget && blocks.Count<ChunkLimit);
        int level=compressed ? (input[0]>>5)+1 : 0;
        if (compressed)
        {
            var decoded=Decode(input,expected);
            Check(adler==null || CompressedSaveReader.Adler32(decoded)==adler);
            payload.Write(decoded);
        }
        else
        {
            Check(expected==input.Length && (adler==null || CompressedSaveReader.Adler32(input)==adler));
            payload.Write(input);
        }
        blocks.Add(new(level,adler.HasValue,expected));
    }

    internal static byte[] Decode(ReadOnlySpan<byte> src,int size)
    {
        Check(!src.IsEmpty && size is >0 and <=131072);
        int level=(src[0]>>5)+1;
        Check(level is 1 or 2);
        var dst=new byte[size];
        int i=0, j=0;
        while (i<src.Length)
        {
            int tag=i==0 ? src[i]&31 : src[i];
            i++;
            if (tag<32)
            {
                int count=tag+1;
                Check(count<=src.Length-i && count<=size-j);
                src.Slice(i,count).CopyTo(dst.AsSpan(j));
                i+=count;
                j+=count;
                continue;
            }
            int length=(tag>>5)+2;
            if (length==9)
            {
                int next;
                do
                {
                    Check(i<src.Length);
                    next=src[i++];
                    length+=next;
                    Check(length<=size-j);
                } while (level==2 && next==255);
            }
            Check(i<src.Length);
            int distance=((tag&31)<<8)+src[i++]+1;
            if (level==2 && distance==8192)
            {
                Check(i+2<=src.Length);
                distance+=BinaryPrimitives.ReadUInt16BigEndian(src[i..]);
                i+=2;
            }
            Check(distance<=j && length<=size-j);
            for (int p=0;p<length;p++,j++) dst[j]=dst[j-distance];
        }
        Check(j==size);
        return dst;
    }

    // Greedy three-byte matches. A short trailing literal keeps the output
    // compatible with legacy readers. Overlap is valid for repeated runs.
    internal static byte[] Encode(ReadOnlySpan<byte> src,int level)
    {
        Check(level is 1 or 2 && src.Length is >0 and <=131072);
        using var output=new MemoryStream();
        var last=new int[8192];
        int pos=0, start=0;
        while (pos+6<=src.Length)
        {
            int hash=((src[pos]*257+src[pos+1])*257+src[pos+2]) & 8191;
            int match=last[hash]-1;
            last[hash]=pos+1;
            int distance=pos-match;
            if (match<0 || distance>8191) { pos++; continue; }
            int len=0, limit=Math.Min(level==1?264:512,src.Length-pos-3);
            while (len<limit && src[match+len]==src[pos+len]) len++;
            if (len<3) { pos++; continue; }
            Literals(output,src[start..pos]);
            int gap=distance-1;
            output.WriteByte((byte)((Math.Min(7,len-2)<<5) | (gap>>8)));
            if (len>=9)
            {
                int extra=len-9;
                if (level==2 && extra>=255) { output.WriteByte(255); extra-=255; }
                output.WriteByte((byte)extra);
            }
            output.WriteByte((byte)gap);
            start=pos+=len;
        }
        Literals(output,src[start..]);
        var result=output.ToArray();
        if (level==2) result[0]|=32;
        return result;
    }

    static void Literals(Stream output,ReadOnlySpan<byte> literals)
    {
        while (!literals.IsEmpty)
        {
            int count=Math.Min(32,literals.Length);
            output.WriteByte((byte)(count-1));
            output.Write(literals[..count]);
            literals=literals[count..];
        }
    }

    public byte[] Repack(byte[] edited)
    {
        Check(edited.Length is >0 and <=Limit);
        using var output=new MemoryStream();
        if (header!=null)
        {
            output.Write(Six);
            var info=(byte[])header.Clone();
            BinaryPrimitives.WriteUInt64LittleEndian(info,(ulong)edited.Length);
            WriteChunk(output,1,0,info,0);
        }
        Span<byte> frame=stackalloc byte[12];
        int at=0, n=0;
        while (at<edited.Length)
        {
            Check(n<ChunkLimit);
            var block=blocks[Math.Min(n,blocks.Count-1)];
            int chunk=n+1<blocks.Count ? block.Size : header==null ? 63400 : 131072;
            int size=Math.Min(chunk,edited.Length-at);
            var raw=edited.AsSpan(at,size);
            byte[] bytes=block.Level==0 ? raw.ToArray() : Encode(raw,block.Level);
            bool compressed=block.Level!=0;
            if (header!=null) WriteChunk(output,17,(ushort)(compressed?1:0),bytes,size);
            else
            {
                if (bytes.Length>ushort.MaxValue) { compressed=false; bytes=raw.ToArray(); }
                "FLZ"u8.CopyTo(frame);
                frame[3]=(byte)((compressed?1:0)|(block.Checksum?16:0));
                if (block.Checksum) BinaryPrimitives.WriteUInt32BigEndian(frame[4..],CompressedSaveReader.Adler32(raw));
                int pos=block.Checksum?8:4;
                BinaryPrimitives.WriteUInt16BigEndian(frame[pos..],(ushort)bytes.Length);
                if (compressed) BinaryPrimitives.WriteUInt16BigEndian(frame[(pos+2)..],(ushort)size);
                output.Write(frame[..(pos+(compressed?4:2))]);
                output.Write(bytes);
            }
            at+=size;
            n++;
        }
        var result=output.ToArray();
        Check(new FastLzEnvelope(result,Name).Bytes.AsSpan().SequenceEqual(edited));
        return result;
    }

    static void WriteChunk(Stream output,ushort id,ushort flags,byte[] content,int size)
    {
        Span<byte> h=stackalloc byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(h,id);
        BinaryPrimitives.WriteUInt16LittleEndian(h[2..],flags);
        BinaryPrimitives.WriteInt32LittleEndian(h[4..],content.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..],CompressedSaveReader.Adler32(content));
        BinaryPrimitives.WriteInt32LittleEndian(h[12..],size);
        output.Write(h);
        output.Write(content);
    }
}
