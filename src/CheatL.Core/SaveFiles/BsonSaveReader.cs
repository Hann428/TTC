using System.Buffers.Binary;

namespace CheatL.Core.SaveFiles;

internal sealed class BsonSaveReader(byte[] bytes) : BinaryTreeReader(bytes, SaveFormat.Bson)
{
    protected override SaveLayout Read() => Tree.Finish(Document("", false, 0, Data.Length), "BSON");
    int Length() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    List<SaveFieldNode> Document(string parent, bool array, int depth, int limit)
    {
        int start = Pos, n = Length();
        Require(n >= 5 && n <= limit - start);
        int end = start + n;
        var list = new List<SaveFieldNode>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        while (Pos < end - 1)
        {
            Node(depth + 1);
            byte type = Byte();
            int len = Data.AsSpan(Pos, Math.Min(257, end - Pos - 1)).IndexOf((byte)0);
            Require(len > 0);
            var key = Text((ulong)len, true);
            Require(Byte() == 0 && (!array || key == list.Count.ToString(Inv)));
            var path = Child(parent, key, unique);
            list.Add(Element(type, path, key, depth + 1, end - 1));
            Require(Pos < end);
        }
        Require(Pos == end - 1 && Byte() == 0);
        TrackDocument(start, end);
        return list;
    }

    string CString(int end)
    {
        Require(Pos < end && end <= Data.Length);
        int n = Data.AsSpan(Pos,end-Pos).IndexOf((byte)0);
        Require(n >= 0);
        string text = Text((ulong)n);
        Require(Byte() == 0);
        return text;
    }

    SaveFieldNode Element(byte type, string path, string key, int depth, int limit)
    {
        int start = Pos;
        switch (type)
        {
            case 1:
                return Real(path,key,8,true,allowNonFiniteReadOnly:true);
            case 2 or 14:
                int n = Length();
                Require(n >= 1 && n <= limit - Pos);
                string str = Text((ulong)n - 1);
                Require(Byte() == 0);
                if (type == 14) return Tree.Leaf(path,key,"Symbol",str,reason:"BSON 符号只读。");
                return StringValue(path, key, start, str, b => [.. Bytes((ulong)b.Length + 1, 4, true), .. b, 0]);
            case 3 or 4:
                return Tree.Branch(path, key, type == 3 ? "Document" : "Array", Document(path, type == 4, depth, limit));
            case 5:
                int count = Length();
                byte subtype = Byte();
                Require(count >= 0 && count <= limit - Pos);
                if (subtype == 2)
                {
                    Require(count >= 4 && Length() == count - 4);
                    count -= 4;
                }
                Take(count);
                return Tree.Leaf(path, key, "Binary", count.ToString(Inv));
            case 6: // Deprecated BSON undefined has no payload.
                return Tree.Leaf(path, key, "Undefined", "", reason: "未定义的值，仅保留原样。");
            case 7:
                return Tree.Leaf(path, key, "ObjectId", Convert.ToHexString(Take(12)));
            case 8:
                byte boolean = Byte();
                Require(boolean <= 1);
                return Boolean(path, key, boolean == 1, 0, 1);
            case 9 or 17 or 19:
                return Tree.Leaf(path, key, type == 9 ? "Date" : type == 17 ? "Timestamp" : "Decimal128",
                                 Convert.ToHexString(Take(type == 19 ? 16 : 8)));
            case 11:
                // The filter is metadata. Preserve the bytes without compiling the expression.
                string pattern = CString(limit);
                string options = CString(limit);
                Require(options.All("ilmsux".Contains) && options.SequenceEqual(options.Distinct().Order()));
                return Tree.Leaf(path,key,"Regex",pattern,reason:"保留原始过滤条件。");
            case 0x7f or 0xff:
                return Tree.Leaf(path,key,type == 0x7f ? "MaxKey" : "MinKey","");
            case 10:
                return Tree.Leaf(path, key, "Null", "null");
            case 16 or 18:
                return FixedInt(path, key, type == 16 ? 4 : 8, true);
            default:
                throw Bad();
        }
    }
}
