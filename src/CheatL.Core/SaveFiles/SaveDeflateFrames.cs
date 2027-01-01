namespace CheatL.Core.SaveFiles;

// Validate the RFC 1951 end-of-stream and expanded length before the framework inflates.
// DeflateStream can otherwise accept a truncated stream once it has emitted a valid text prefix.
internal static class SaveDeflateFrames
{
    static readonly int[] LengthBase = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43,
        51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];
    static readonly int[] CodeLengthOrder = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];
    static readonly Huffman FixedLiterals = new([.. Enumerable.Repeat(8, 144), .. Enumerable.Repeat(9, 112),
        .. Enumerable.Repeat(7, 24), .. Enumerable.Repeat(8, 8)]);
    static readonly Huffman FixedDistances = new(Enumerable.Repeat(5, 32).ToArray());

    internal static int Verify(ReadOnlySpan<byte> payload, int limit, int window = 32768)
    {
        int length = Measure(payload, limit, out int consumed, window);
        if (consumed != payload.Length) throw Bad();
        return length;
    }

    internal static int Measure(ReadOnlySpan<byte> payload, int limit, out int consumed, int window = 32768)
    {
        int output = 0, blocks = 0;
        var bits = new Bits(payload);
        bool last;
        do
        {
            if (++blocks > 32768) throw Bad();
            last = bits.Read(1) == 1;
            int kind = bits.Read(2);
            if (kind == 0)
            {
                bits.Align();
                int length = bits.Read(16);
                if (bits.Read(16) != (length ^ 0xFFFF)) throw Bad();
                bits.SkipBytes(length);
                output += length;
                if (output > limit) throw ExpandedLimit();
                continue;
            }
            var (literals, distances) = kind switch
            {
                1 => (FixedLiterals, FixedDistances),
                2 => DynamicTrees(ref bits),
                _ => throw Bad(),
            };
            while (true)
            {
                int symbol = literals.Read(ref bits);
                if (symbol == 256) break;
                if (symbol < 256) output++;
                else
                {
                    int lengthIndex = symbol - 257;
                    if (lengthIndex >= LengthBase.Length) throw Bad();
                    int lengthExtra = lengthIndex is < 8 or 28 ? 0 : (lengthIndex - 4) / 4;
                    int length = LengthBase[lengthIndex] + bits.Read(lengthExtra);
                    int distanceCode = distances.Read(ref bits);
                    if (distanceCode > 29) throw Bad();
                    int extra = distanceCode < 4 ? 0 : distanceCode / 2 - 1;
                    int distance = (distanceCode < 4 ? distanceCode + 1 : ((2 + (distanceCode & 1)) << extra) + 1)
                        + bits.Read(extra);
                    if (distance > output || distance > window) throw Bad();
                    output += length;
                }
                if (output > limit) throw ExpandedLimit();
            }
        } while (!last);
        bits.Align();
        consumed = bits.BytePosition;
        return output;
    }

    static (Huffman Literals, Huffman Distances) DynamicTrees(ref Bits bits)
    {
        int literalCount = bits.Read(5) + 257, distanceCount = bits.Read(5) + 1, codeCount = bits.Read(4) + 4;
        if (literalCount > 286) throw Bad();
        Span<int> codeLengths = stackalloc int[19];
        codeLengths.Clear();
        for (int i = 0; i < codeCount; i++) codeLengths[CodeLengthOrder[i]] = bits.Read(3);
        var codeTree = new Huffman(codeLengths);
        Span<int> lengths = stackalloc int[literalCount + distanceCount];
        for (int index = 0; index < lengths.Length;)
        {
            int length = codeTree.Read(ref bits);
            if (length < 16)
            {
                lengths[index++] = length;
                continue;
            }
            int count = length switch
            {
                16 when index != 0 => bits.Read(2) + 3,
                17 => bits.Read(3) + 3,
                18 => bits.Read(7) + 11,
                _ => throw Bad(),
            };
            if (count > lengths.Length - index) throw Bad();
            lengths.Slice(index, count).Fill(length == 16 ? lengths[index - 1] : 0);
            index += count;
        }
        if (lengths[256] == 0) throw Bad();
        return (new(lengths[..literalCount]), new(lengths[literalCount..]));
    }

    ref struct Bits
    {
        readonly ReadOnlySpan<byte> input;
        int position;
        internal Bits(ReadOnlySpan<byte> input) => this.input = input;
        internal readonly int BytePosition => position / 8;
        internal int Read(int count)
        {
            if (count == 0) return 0;
            if (position + count > input.Length * 8) throw Bad();
            int index = position / 8, shift = position % 8, value = input[index];
            if (shift + count > 8) value |= input[index + 1] << 8;
            if (shift + count > 16) value |= input[index + 2] << 16;
            position += count;
            return (value >> shift) & ((1 << count) - 1);
        }
        internal void Align() => position = (position + 7) & ~7;
        internal void SkipBytes(int count)
        {
            if (count > input.Length - BytePosition) throw Bad();
            position += count * 8;
        }
    }

    sealed class Huffman
    {
        readonly int[] counts = new int[16], firstCode = new int[16], firstSymbol = new int[16];
        readonly int[] symbols;
        readonly int maxBits;
        internal Huffman(ReadOnlySpan<int> lengths)
        {
            foreach (int length in lengths)
            {
                if (length == 0) continue;
                counts[length]++;
                maxBits = Math.Max(maxBits, length);
            }
            int code = 0, next = 0;
            for (int length = 1; length <= maxBits; length++)
            {
                code = (code + counts[length - 1]) << 1;
                if (code + counts[length] > 1 << length) throw Bad();
                firstCode[length] = code;
                firstSymbol[length] = next;
                next += counts[length];
            }
            symbols = new int[next];
            Span<int> cursors = stackalloc int[16];
            firstSymbol.AsSpan().CopyTo(cursors);
            for (int i = 0; i < lengths.Length; i++)
                if (lengths[i] != 0) symbols[cursors[lengths[i]]++] = i;
        }
        internal int Read(ref Bits bits)
        {
            int code = 0;
            for (int length = 1; length <= maxBits; length++)
            {
                code = (code << 1) | bits.Read(1);
                int index = code - firstCode[length];
                if ((uint)index < (uint)counts[length]) return symbols[firstSymbol[length] + index];
            }
            throw Bad();
        }
    }

    internal static InvalidDataException ExpandedLimit() => new("只读（压缩内容大小或压缩比超限）。");
    static InvalidDataException Bad() => new("只读（Deflate 数据块截断、损坏或包含尾随内容）。");
}
