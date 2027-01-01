using System.Buffers.Binary;

namespace CheatL.Core.SaveFiles;

// A raw block has no magic. Require a little-endian decoded length and complete structural
// validation of its payload before offering any edit. Frames and blocks share the same codec.
internal static class Lz4SaveBlock
{
    internal static bool TryUnpack(ReadOnlySpan<byte> data, out byte[]? value)
    {
        value = null;
        if (data.Length < 6) return false;
        int n = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (n <= 0 || n > 16*1024*1024 || n > Math.Max(65536L, data.Length * 256L)) return false;
        using var buffer = new MemoryStream();
        if (!Decode(data[4..],buffer,n,false) || buffer.Length != n) return false;
        value = buffer.ToArray();
        return true;
    }

    // K4os.Compression.LZ4.LZ4Pickler v0 wire format:
    // byte 0 = (sizeCode << 6) | version(0); sizeCode: 0 = uncompressed, 1/2/3 = 1/2/4-byte LE (orig - comp) diff.
    internal static bool TryUnpackPickler(ReadOnlySpan<byte> data, out byte[]? value)
    {
        value = null;
        if (data.Length < 2) return false;
        byte header = data[0];
        if ((header & 0x3F) != 0) return false;
        int sizeCode = header >> 6;
        if (sizeCode == 0)
        {
            if (data.Length - 1 > 16 * 1024 * 1024) return false;
            value = data[1..].ToArray();
            return true;
        }
        int diffBytes = 1 << (sizeCode - 1);
        if (data.Length <= 1 + diffBytes) return false;
        long diff = diffBytes switch
        {
            1 => data[1],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(1, 2)),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(1, 4)),
            _ => -1
        };
        if (diff < 0) return false;
        ReadOnlySpan<byte> compressed = data[(1 + diffBytes)..];
        long expected = compressed.Length + diff;
        if (expected <= 0 || expected > 16 * 1024 * 1024 || expected > Math.Max(65536L, compressed.Length * 256L))
            return false;
        using var buffer = new MemoryStream((int)expected);
        if (!Decode(compressed, buffer, (int)expected, false) || buffer.Length != expected) return false;
        value = buffer.ToArray();
        return true;
    }

    internal static byte[] EncodePickler(ReadOnlySpan<byte> data)
    {
        byte[] compressed = Encode(data, prefix: false);
        int diff = data.Length - compressed.Length;
        if (diff <= 0)
        {
            byte[] raw = new byte[1 + data.Length];
            raw[0] = 0x00;
            data.CopyTo(raw.AsSpan(1));
            return raw;
        }
        int diffBytes = diff <= 0xFF ? 1 : diff <= 0xFFFF ? 2 : 4;
        byte header = diffBytes switch { 1 => 0x40, 2 => 0x80, _ => 0xC0 };
        byte[] output = new byte[1 + diffBytes + compressed.Length];
        output[0] = header;
        if (diffBytes == 1) output[1] = (byte)diff;
        else if (diffBytes == 2) BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(1, 2), (ushort)diff);
        else BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(1, 4), (uint)diff);
        compressed.CopyTo(output.AsSpan(1 + diffBytes));
        return output;
    }

    static int Length(ReadOnlySpan<byte> src, ref int index, int n, int available)
    {
        if (n == 15)
        {
            byte extra;
            do
            {
                if (index >= src.Length) return -1;
                extra = src[index++];
                if (available - n < extra) return -1;
                n += extra;
            } while (extra == 255);
        }
        return n > available ? -1 : n;
    }

    internal static bool Decode(ReadOnlySpan<byte> src, MemoryStream dst, int limit, bool linked)
    {
        int begin = (int)dst.Length, ip = 0, lastMatch = -1;
        if (begin > limit || src.IsEmpty) return false;
        while (ip < src.Length)
        {
            byte token = src[ip++];
            int n = Length(src,ref ip,token >> 4,limit - (int)dst.Length);
            if (n < 0 || n > src.Length - ip) return false;
            dst.Write(src.Slice(ip,n));
            ip += n;
            if (ip == src.Length)
                return dst.Length > begin && (lastMatch < 0 || n >= 5 && dst.Length - lastMatch >= 12);
            if (src.Length - ip < 2) return false;
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(src[ip..]);
            ip += 2;
            lastMatch = (int)dst.Length;
            if (offset == 0 || offset > lastMatch - (linked ? 0 : begin)) return false;
            int match = Length(src,ref ip,token & 15,limit - lastMatch - 4);
            if (match < 0) return false;
            int end = lastMatch + match + 4;
            dst.SetLength(end);
            var buffer = dst.GetBuffer();
            // The producer and consumer ranges overlap for runs shorter than the match.
            for (int j = lastMatch; j < end; j++) buffer[j] = buffer[j-offset];
            dst.Position = end;
        }
        return false;
    }

    static void Extra(MemoryStream output, int length)
    {
        if (length < 15) return;
        length -= 15;
        while (length >= 255) { output.WriteByte(255); length -= 255; }
        output.WriteByte((byte)length);
    }

    internal static byte[] Encode(ReadOnlySpan<byte> data, bool prefix = false)
    {
        using var output = new MemoryStream();
        if (prefix)
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size,data.Length);
            output.Write(size);
        }
        int[] last = new int[1 << 14];
        int start = 0, i = 0;
        while (i <= data.Length - 12)
        {
            int key = (int)(unchecked(BinaryPrimitives.ReadUInt32LittleEndian(data[i..])*2654435761u) >> 18);
            int prev = last[key]-1;
            last[key] = i+1;
            if (prev < 0 || i-prev > ushort.MaxValue || !data.Slice(prev,4).SequenceEqual(data.Slice(i,4)))
            {
                i++;
                continue;
            }
            int length = 4;
            while (i+length < data.Length-5 && data[prev+length] == data[i+length]) length++;
            int literals = i-start;
            output.WriteByte((byte)((Math.Min(literals,15) << 4) | Math.Min(length-4,15)));
            Extra(output,literals);
            output.Write(data[start..i]);
            output.WriteByte((byte)(i-prev));
            output.WriteByte((byte)((i-prev)>>8));
            Extra(output,length-4);
            i += length;
            start = i;
        }
        int tail = data.Length-start;
        output.WriteByte((byte)(Math.Min(15,tail)<<4));
        Extra(output,tail);
        output.Write(data[start..]);
        return output.ToArray();
    }
}
