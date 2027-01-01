using System.Text;

namespace CheatL.Core.SaveFiles;

// RPG Maker MV stores the LZ-String sextet stream, not standard base64 of an LZW byte buffer.
internal static class RpgMakerLzString
{
    const int Limit = SaveFormatDetector.MaximumBytes;
    const int DictionaryLimit = Limit / 4;
    static ReadOnlySpan<byte> Alphabet => "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"u8;

    readonly record struct Entry(int Prefix, char Tail, char First, int Length);

    internal static byte[] Decode(ReadOnlySpan<byte> compressed)
    {
        if (compressed.Length is < 4 or > Limit || compressed.Length % 4 != 0) throw InvalidEnvelope();
        int symbols = compressed.Length;
        while (symbols > 0 && compressed[symbols - 1] == '=') symbols--;
        if (symbols == 0 || compressed.Length - symbols > 3) throw InvalidEnvelope();

        var bits = new BitReader(compressed[..symbols]);
        return Expand(ref bits);
    }

    // compressToUTF16 stores 15 bits per code unit plus 32, followed by one mandatory space.
    internal static byte[] DecodeUtf16(string text)
    {
        if (text.Length < 2 || text.Length > Limit || text[^1] != ' ') throw InvalidEnvelope();
        var bits = new BitReader(text.AsSpan(0, text.Length - 1));
        return Expand(ref bits);
    }

    static byte[] Expand(ref BitReader bits)
    {
        int firstKind = bits.Read(2);
        if (firstKind == 2)
        {
            bits.Complete();
            return [];
        }
        if (firstKind > 1) throw InvalidEnvelope();

        var dictionary = new List<Entry> { default, default, default };
        int previous = AddLiteral(dictionary, (char)bits.Read(firstKind == 0 ? 8 : 16));
        using var decoded = new MemoryStream();
        var encoding = SaveFormatDetector.Utf8.GetEncoder();
        byte[] encoded = new byte[8 * 1024];
        char[] scratch = new char[128];
        Append(dictionary, previous, decoded, encoding, encoded, ref scratch);
        int width = 3;
        int untilGrow = 4;
        while (true)
        {
            int code = bits.Read(width);
            if (code == 2)
            {
                bits.Complete();
                int remaining = encoding.GetBytes(ReadOnlySpan<char>.Empty, encoded, flush: true);
                if (remaining > Limit - decoded.Length) throw ExceedsLimit();
                decoded.Write(encoded, 0, remaining);
                return decoded.ToArray();
            }
            if (code < 2)
            {
                code = AddLiteral(dictionary, (char)bits.Read(code == 0 ? 8 : 16));
                AdvanceWidth(ref width, ref untilGrow);
            }
            if (code == dictionary.Count)
                code = AddLink(dictionary, previous, dictionary[previous].First);
            else
            {
                if (code < 3 || code >= dictionary.Count) throw InvalidEnvelope();
                AddLink(dictionary, previous, dictionary[code].First);
            }
            Append(dictionary, code, decoded, encoding, encoded, ref scratch);
            previous = code;
            AdvanceWidth(ref width, ref untilGrow);
        }
    }

    internal static byte[] Encode(byte[] payload) => Encode(payload, false);

    internal static byte[] Encode(byte[] payload, bool utf16)
    {
        if (payload.Length > Limit) throw ExceedsLimit();
        string text = SaveFormatDetector.Utf8.GetString(payload);
        var dictionary = new Dictionary<(int Prefix, char Tail), int>();
        var firstUse = new Dictionary<int, char>();
        using var encoded = new MemoryStream();
        var writer = new BitWriter(encoded, utf16);
        int nextCode = 3;
        int prefix = 0;
        int width = 2;
        int untilGrow = 2;
        foreach (char tail in text)
        {
            var literal = (0, tail);
            if (!dictionary.TryGetValue(literal, out int literalCode))
            {
                dictionary.Add(literal, literalCode = NextCode());
                firstUse.Add(literalCode, tail);
            }
            if (prefix == 0)
            {
                prefix = literalCode;
                continue;
            }
            if (dictionary.TryGetValue((prefix, tail), out int extended))
            {
                prefix = extended;
                continue;
            }
            Emit(prefix);
            dictionary.Add((prefix, tail), NextCode());
            prefix = literalCode;
        }
        if (prefix != 0) Emit(prefix);
        writer.Write(2, width);
        writer.Complete();
        return encoded.ToArray();

        int NextCode()
        {
            if (nextCode >= DictionaryLimit) throw ExceedsLimit();
            return nextCode++;
        }

        void Emit(int code)
        {
            if (firstUse.Remove(code, out char literal))
            {
                bool wide = literal > 255;
                writer.Write(wide ? 1 : 0, width);
                writer.Write(literal, wide ? 16 : 8);
                AdvanceWidth(ref width, ref untilGrow);
            }
            else writer.Write(code, width);
            AdvanceWidth(ref width, ref untilGrow);
        }
    }

    static void AdvanceWidth(ref int width, ref int untilGrow)
    {
        if (--untilGrow > 0) return;
        untilGrow = 1 << width;
        width++;
    }

    static int AddLiteral(List<Entry> dictionary, char literal) => Add(dictionary, new(0, literal, literal, 1));

    static int AddLink(List<Entry> dictionary, int prefix, char tail)
    {
        var parent = dictionary[prefix];
        return Add(dictionary, new(prefix, tail, parent.First, parent.Length + 1));
    }

    static int Add(List<Entry> dictionary, Entry entry)
    {
        if (dictionary.Count >= DictionaryLimit) throw ExceedsLimit();
        int index = dictionary.Count;
        dictionary.Add(entry);
        return index;
    }

    static void Append(List<Entry> dictionary, int code, MemoryStream decoded, Encoder encoding, byte[] encoded, ref char[] scratch)
    {
        int length = dictionary[code].Length;
        if (length > Limit - decoded.Length) throw ExceedsLimit();
        if (length > scratch.Length) Array.Resize(ref scratch, Math.Max(length, scratch.Length * 2));
        for (int i = length - 1; i >= 0; i--)
        {
            var entry = dictionary[code];
            scratch[i] = entry.Tail;
            code = entry.Prefix;
        }
        var pending = scratch.AsSpan(0, length);
        while (!pending.IsEmpty)
        {
            // The encoder carries a high surrogate across LZ phrases before validating the pair.
            encoding.Convert(pending, encoded, flush: false, out int charsUsed, out int bytesUsed, out _);
            if (bytesUsed > Limit - decoded.Length) throw ExceedsLimit();
            decoded.Write(encoded, 0, bytesUsed);
            pending = pending[charsUsed..];
        }
    }

    static InvalidDataException InvalidEnvelope() => new("RPG Maker MV 存档的 LZ-String 数据截断或格式无效。");
    static InvalidDataException ExceedsLimit() => new("RPG Maker MV 存档的压缩或解压数据超出上限。");

    ref struct BitReader
    {
        readonly ReadOnlySpan<byte> symbols;
        readonly ReadOnlySpan<char> wide;
        readonly int bits;
        int Length => bits == 15 ? wide.Length : symbols.Length;
        int at;
        int left;
        int sextet;

        internal BitReader(ReadOnlySpan<byte> symbols) { this.symbols = symbols; bits = 6; }
        internal BitReader(ReadOnlySpan<char> wide) { this.wide = wide; bits = 15; }

        internal int Read(int width)
        {
            int value = 0;
            for (int bit = 0; bit < width; bit++)
            {
                if (left == 0)
                {
                    if (at >= Length) throw InvalidEnvelope();
                    sextet = bits == 15 ? wide[at++] - 32 : Value(symbols[at++]);
                    if ((uint)sextet >= (1u << bits)) throw InvalidEnvelope();
                    left = bits;
                }
                value |= (sextet >> --left & 1) << bit;
            }
            return value;
        }

        internal void Complete()
        {
            if (Read(left == 0 ? bits : left) != 0 || at != Length) throw InvalidEnvelope();
        }

        static int Value(byte symbol) => symbol switch
        {
            >= (byte)'A' and <= (byte)'Z' => symbol - 'A',
            >= (byte)'a' and <= (byte)'z' => symbol - 'a' + 26,
            >= (byte)'0' and <= (byte)'9' => symbol - '0' + 52,
            (byte)'+' => 62,
            (byte)'/' => 63,
            _ => throw InvalidEnvelope()
        };
    }

    sealed class BitWriter(MemoryStream output, bool utf16)
    {
        int sextet;
        int used;
        readonly int bits = utf16 ? 15 : 6;

        internal void Write(int value, int width)
        {
            for (int bit = 0; bit < width; bit++)
            {
                sextet = (sextet << 1) | (value >> bit & 1);
                if (++used != bits) continue;
                if (utf16)
                {
                    WriteSymbol((byte)((sextet + 32) & 255));
                    WriteSymbol((byte)((sextet + 32) >> 8));
                }
                else WriteSymbol(Alphabet[sextet]);
                sextet = 0;
                used = 0;
            }
        }

        internal void Complete()
        {
            Write(0, bits - used);
            if (utf16) { WriteSymbol(32); WriteSymbol(0); return; }
            while (output.Length % 4 != 0) WriteSymbol((byte)'=');
        }

        void WriteSymbol(byte symbol)
        {
            if (output.Length >= Limit) throw ExceedsLimit();
            output.WriteByte(symbol);
        }
    }
}
