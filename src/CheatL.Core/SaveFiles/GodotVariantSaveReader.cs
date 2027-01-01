using System.Buffers.Binary;

namespace CheatL.Core.SaveFiles;

// Little-endian FileAccess.store_var. The high bit of a collection count marks
// sharing, not an extra element. Typed collections and object tags are not decoded.
internal sealed class GodotVariantSaveReader(byte[] bytes) : BinaryTreeReader(bytes, SaveFormat.GodotVariant)
{
    const uint Wide = 1u << 16;
    uint Word() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    const uint dictionaryTag = 27, arrayTag = 28;

    internal static bool Matches(byte[] data)
    {
        if (data.Length < 12 || data.Length % 4 != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data) != data.Length - 4) return false;
        uint root = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        return root is 1 or 2 or 3 or 4 or 27 or 28 || root == (Wide | 2) || root == (Wide | 3);
    }

    protected override SaveLayout Read()
    {
        Require(Word() == Data.Length - 4);
        var tag = Word();
        if (tag == dictionaryTag || tag == arrayTag)
            return Tree.Finish(Container("", 0, tag == dictionaryTag), "Godot Variant");
        return Tree.Finish([Value(tag, "/value", "value", 0)], "Godot Variant");
    }

    string StringData(bool key = false)
    {
        uint length = Word();
        string value = Text(length, key);
        int pad = (int)((4 - (length & 3)) & 3);
        Require(Take(pad).IndexOfAnyExcept((byte)0) < 0);
        return value;
    }

    static byte[] EncodeText(byte[] text)
    {
        var encoded = new byte[4 + ((text.Length + 3) & ~3)];
        BinaryPrimitives.WriteInt32LittleEndian(encoded, text.Length);
        text.CopyTo(encoded, 4);
        return encoded;
    }

    List<SaveFieldNode> Container(string path, int depth, bool dictionary)
    {
        int count = Count(Word() & 0x7fffffffu);
        Require(count <= Remaining / (dictionary ? 12 : 4));
        var names = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<SaveFieldNode>(count);
        for (int i = 0; i < count; i++)
        {
            string key = i.ToString(Inv);
            if (dictionary)
            {
                var tag = Word();
                key = tag switch
                {
                    4 => StringData(true),
                    2 => Signed(Word(), 4).ToString(Inv),
                    0x10002 => Signed(Unsigned(8, true), 8).ToString(Inv),
                    _ => throw Bad()
                };
            }
            result.Add(Value(Word(), Child(path, key, dictionary ? names : null), key, depth + 1));
        }
        return result;
    }

    SaveFieldNode Value(uint tag, string path, string key, int depth)
    {
        Node(depth);
        int start = Pos;
        switch (tag)
        {
            case 0: return Tree.Leaf(path, key, "Nil", "null");
            case 1:
                uint flag = Word();
                Require(flag <= 1);
                return Leaf(path, key, "Bool", flag == 1 ? "true" : "false", start, s => s switch
                {
                    "true" => ("true", new byte[] { 1, 0, 0, 0 }),
                    "false" => ("false", new byte[4]),
                    _ => throw Bad()
                });
            case 2: return FixedInt(path, key, 4, true);
            case Wide | 2: return FixedInt(path, key, 8, true);
            case 3: return Real(path, key, 4, true);
            case Wide | 3: return Real(path, key, 8, true);
            case 4: return StringValue(path, key, start, StringData(), EncodeText);
            case 27: case 28:
                return Tree.Branch(path, key, tag == dictionaryTag ? "Dictionary" : "Array",
                    Container(path, depth, tag == dictionaryTag));
            default: throw Bad();
        }
    }

    protected override void FinishRewrite(byte[] data) =>
        BinaryPrimitives.WriteInt32LittleEndian(data, data.Length - 4);
}
