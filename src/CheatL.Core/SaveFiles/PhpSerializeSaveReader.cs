using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

// Parse the data grammar directly. Never instantiate classes or follow object references.
internal sealed class PhpSerializeSaveReader(byte[] bytes)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    readonly SaveTree tree = new(SaveFormat.PhpSerialized, bytes);
    int position, nodes;
    static InvalidDataException Bad() => new("PHP 序列化记录的类型、长度或边界无效。");

    internal static bool Matches(ReadOnlySpan<byte> data, string suffix) =>
        suffix is ".ser" or ".serialized" or ".php" ||
        suffix is ("" or ".sav" or ".save" or ".dat" or ".bin") &&
        (data.SequenceEqual("N;"u8) || data is [(byte)'a' or (byte)'s' or (byte)'d' or (byte)'i' or (byte)'b' or (byte)'O' or (byte)'C', (byte)':', ..]);

    internal SaveLayout Read()
    {
        var root = Value("/root", "root", 0);
        if (position != bytes.Length) throw Bad();
        return tree.Finish([root]);
    }

    char Next() => position < bytes.Length ? (char)bytes[position++] : throw Bad();
    void Expect(char c) { if (Next() != c) throw Bad(); }

    string Until(char stop)
    {
        int start = position;
        while (Next() != stop)
            if (position - start > 100) throw Bad();
        return SaveFormatDetector.Utf8.GetString(bytes, start, position - start - 1);
    }

    int Size() => int.TryParse(Until(':'), NumberStyles.None, Inv, out int n) ? n : throw Bad();

    string Text()
    {
        int n = Size();
        Expect('"');
        if (n > bytes.Length - position - 2) throw Bad();
        string value = SaveFormatDetector.Utf8.GetString(bytes, position, n);
        position += n;
        Expect('"');
        Expect(';');
        return value;
    }

    static string Integer(string text) => long.TryParse(text, NumberStyles.AllowLeadingSign, Inv, out long i)
        && i.ToString(Inv) == text ? text : throw Bad();

    static string Number(string text) => !text.Any(char.IsWhiteSpace)
        && double.TryParse(text, NumberStyles.Float, Inv, out double n) && double.IsFinite(n) ? text : throw Bad();

    static (string,byte[]) Encode(char tag, string target)
    {
        string encoded = tag switch
        {
            'i' => "i:" + Integer(target) + ";",
            'd' => "d:" + Number(target) + ";",
            'b' => target switch { "true" => "b:1;", "false" => "b:0;", _ => throw Bad() },
            's' => "s:" + SaveFormatDetector.Utf8.GetByteCount(target).ToString(Inv) + ":\"" + target + "\";",
            _ => throw Bad()
        };
        return (target, SaveFormatDetector.Utf8.GetBytes(encoded));
    }

    SaveFieldNode Value(string path, string key, int depth)
    {
        if (depth > 32 || ++nodes > SaveTree.MaximumNodes || path.Length > 768) throw Bad();
        int start = position;
        char tag = Next();
        if (tag == 'N')
        {
            Expect(';');
            return tree.Leaf(path, key, "Null", "null", reason:"空值没有可编辑的标量类型。");
        }
        Expect(':');
        if (tag == 'a')
        {
            int count = Size();
            if (count > SaveTree.MaximumNodes - nodes) throw Bad();
            Expect('{');
            var fields = new List<SaveFieldNode>(count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; ++i)
            {
                char kind = Next();
                Expect(':');
                string child = kind switch { 'i' => Integer(Until(';')), 's' => Text(), _ => throw Bad() };
                if (child.Length > 256 || !seen.Add(child)) throw Bad();
                fields.Add(Value(SaveTree.Path(path, child), child, depth + 1));
            }
            Expect('}');
            return tree.Branch(path, key, "Array", fields);
        }
        (string type, string raw) = tag switch
        {
            's' => ("PhpString", Text()),
            'i' => ("Integer", Integer(Until(';'))),
            'd' => ("Float", Number(Until(';'))),
            'b' => ("Boolean", Until(';') switch { "0" => "false", "1" => "true", _ => throw Bad() }),
            _ => throw Bad()
        };
        if (raw.Length > SaveFormatDetector.MaximumTargetLength) return tree.Leaf(path,key,type,raw);
        return tree.Leaf(path, key, type, raw, target => Encode(tag, target), start, position-start);
    }
}
