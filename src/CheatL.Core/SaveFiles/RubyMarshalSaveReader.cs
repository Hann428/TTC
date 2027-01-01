using System.Globalization;

namespace CheatL.Core.SaveFiles;

// Parse the on-disk tags only. Never resolve a Ruby class or invoke a loader.
// Object links, hooks and unknown metadata could change the meaning of other edits.
internal sealed class RubyMarshalSaveReader(byte[] bytes) : BinaryTreeReader(bytes, SaveFormat.RubyMarshal)
{
    readonly List<string> symbols = [];

    protected override SaveLayout Read()
    {
        var first = Record("", "");
        if (Remaining == 0) return Tree.Finish(first.Children.ToList());
        // VX Ace can serialize a header and contents via two separate Marshal.dump
        // calls. Start fresh symbol tables and disjoint paths for the two records.
        var reader = new RubyMarshalSaveReader(Data);
        var header = reader.Record("/header", "header");
        reader.symbols.Clear();
        var body = reader.Record("/contents", "contents");
        Pos = reader.Pos;
        return reader.Tree.Finish([header, body]);
    }

    SaveFieldNode Record(string path, string name)
    {
        Require(Byte() == 4 && Byte() == 8);
        var tag = (char)Byte();
        Require(tag is '[' or '{' or 'o');
        return Container(tag, path, name, 0);
    }

    int Packed()
    {
        int start = Pos;
        int n = (sbyte)Byte();
        if (n == 0) return 0;
        if (n >= 6) return n - 5;
        if (n <= -6) return n + 5;
        Require(n is >= -4 and <= 4);
        int width = Math.Abs(n);
        long value = (long)Unsigned(width, little: true);
        if (n < 0) value -= 1L << (8 * width);
        int result = checked((int)value);
        Require(Data.AsSpan(start, Pos - start).SequenceEqual(Pack(result)));
        return result;
    }

    static byte[] Pack(int n)
    {
        if (n == 0) return [0];
        if (n is >= -123 and <= 122) return [unchecked((byte)(n + Math.Sign(n) * 5))];
        int width = 1;
        while (width < 4 && (n >> (8 * width)) != (n < 0 ? -1 : 0)) width++;
        return [unchecked((byte)(width * Math.Sign(n))), .. Bytes(unchecked((uint)n), width, little: true)];
    }

    string Symbol()
    {
        var tag = (char)Byte();
        int n = Packed();
        if (tag == ';')
        {
            Require((uint)n < symbols.Count);
            return symbols[n];
        }
        Require(tag == ':' && n > 0 && symbols.Count < 16384);
        var name = Text((ulong)n, key: true);
        Require(!name.Any(char.IsControl));
        symbols.Add(name);
        return name;
    }

    string ReadString(bool ivar, bool key) => ReadString(ivar, key, out _, out _, out _);

    string ReadString(bool ivar, bool key, out int start, out int length, out bool ascii)
    {
        ascii = false;
        if (ivar) Require(Byte() == '"');
        start = Pos;
        string value = Text(checked((ulong)Packed()), key);
        length = Pos - start;
        if (ivar)
        {
            Require(Packed() == 1);
            string metadata = Symbol();
            if (metadata == "E")
            {
                byte encoding = Byte();
                ascii = encoding == 'F';
                Require(encoding == 'T' || encoding == 'F' && value.All(char.IsAscii));
            }
            else
            {
                Require(metadata == "encoding" && Byte() == '"' && Text(checked((ulong)Packed()), true) == "UTF-8");
            }
        }
        return value;
    }

    string ReadKey()
    {
        if (Data.AsSpan(Pos).IsEmpty) throw Bad();
        if (Data[Pos] is (byte)':' or (byte)';') return Symbol();
        return (char)Byte() switch
        {
            'i' => Packed().ToString(Inv),
            '"' => ReadString(false, true),
            'I' => ReadString(true, true),
            _ => throw Bad()
        };
    }

    SaveFieldNode Container(char tag, string path, string key, int depth)
    {
        Node(depth);
        string type = tag switch { 'o' => Symbol(), '[' => "Array", _ => "Hash" };
        int n = Count(checked((ulong)Packed()));
        var fields = new List<SaveFieldNode>(n);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
        {
            string name = tag switch { '[' => i.ToString(Inv), 'o' => Symbol(), _ => ReadKey() };
            Require(tag != 'o' || name.StartsWith('@') && name.Length > 1);
            fields.Add(Value(Child(path, name, unique), name, depth + 1));
        }
        return Tree.Branch(path, key, type, fields);
    }

    SaveFieldNode Value(string path, string key, int depth)
    {
        char tag = (char)Byte();
        if (tag is '[' or '{' or 'o') return Container(tag, path, key, depth);
        Node(depth);
        int start = Pos;
        switch (tag)
        {
            case 'i':
                return VariableInt(path, key, start, Packed(), n =>
                    n >= -(1 << 30) && n < 1 << 30 ? Pack((int)n) : throw Bad());
            case 'f':
                string raw = Text(checked((ulong)Packed()), true);
                return Leaf(path, key, "Double", RealText(raw), start, s =>
                {
                    string value = RealText(s);
                    byte[] data = Utf8.GetBytes(value);
                    return (value, [.. Pack(data.Length), .. data]);
                });
            case 'T': case 'F':
                return Boolean(path, key, tag == 'T', (byte)'F', (byte)'T');
            case '0':
                return Tree.Leaf(path, key, "Nil", "nil");
            case 'I': case '"':
                var text = ReadString(tag == 'I', false, out int offset, out int length, out bool ascii);
                if (text.Length > SaveFormatDetector.MaximumTargetLength || text.Any(char.IsControl))
                    return Tree.Leaf(path, key, "String", text);
                return Tree.Leaf(path, key, "String", text, s =>
                {
                    Require(!ascii || s.All(char.IsAscii));
                    byte[] data = Utf8.GetBytes(s);
                    return (s, [.. Pack(data.Length), .. data]);
                }, offset, length);
            case ':': case ';':
                Pos--;
                return Tree.Leaf(path, key, "Symbol", Symbol());
            default:
                throw Bad();
        }
    }

    static string RealText(string text) =>
        double.TryParse(text, NumberStyles.Float, Inv, out var value) && double.IsFinite(value)
        && !text.Any(char.IsControl) ? value.ToString("R", Inv) : throw Bad();
}
