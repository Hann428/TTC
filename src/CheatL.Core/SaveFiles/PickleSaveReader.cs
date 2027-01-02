using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace CheatL.Core.SaveFiles;

// A data grammar, not an unpickler. No types, callbacks, imports or external buffers.
// Only scalar memo reads are allowed. Containers form a tree, never a reference graph.
internal sealed class PickleSaveReader(byte[] bytes)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const int Limit = SaveTree.MaximumNodes;
    const int MaxInteger = 1024;
    sealed class Item(string kind, string value = "", int start = 0, int end = 0)
    {
        public string Kind => kind;
        public string Value => value;
        public int Start => start;
        public int End => end;
        public List<Item> Items { get; } = [];
        public bool Container => Kind is "Dict" or "List" or "Tuple";
    }

    readonly SaveTree tree = new(SaveFormat.Pickle, bytes);
    readonly List<Item> stack = [];
    readonly Stack<int> marks = [];
    readonly Dictionary<int, Item> memo = [];
    readonly List<(int Start, int End)> frames = [];
    readonly List<(Item Source, Item Copy)> copies = [];
    int at, start, frameEnd, protocol, operations, nodes;
    long expanded;

    internal static bool Matches(ReadOnlySpan<byte> b, string ext) =>
        ext is ".pkl" or ".pickle" || b is [0x80, <= 5, ..] ||
        b.Length >= 4 && b[^1] == '.' && (b.StartsWith("(d"u8) || b.StartsWith("(l"u8)
            || b.StartsWith("}q"u8) || b.StartsWith("]q"u8) || b.StartsWith("(V"u8));

    static InvalidDataException Bad() => new("Pickle 结构、引用、帧或数据类型不受支持，已拒绝编辑。");
    static void Check(bool ok) { if (!ok) throw Bad(); }
    ReadOnlySpan<byte> Take(int size)
    {
        Check(size >= 0 && size <= (frameEnd > 0 ? frameEnd : bytes.Length) - at);
        at += size;
        return bytes.AsSpan(at - size, size);
    }
    int Byte() => Take(1)[0];
    int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    int Size64() => checked((int)BinaryPrimitives.ReadUInt64LittleEndian(Take(8)));
    ReadOnlySpan<byte> Line(int max)
    {
        int n = bytes.AsSpan(at).IndexOf((byte)'\n');
        Check(n >= 0 && n <= max);
        return Take(n + 1)[..n];
    }

    int Floor => marks.TryPeek(out int index) ? index : 0;
    Item Top => stack.Count > Floor ? stack[^1] : throw Bad();
    int Mark() => marks.TryPop(out int index) ? index : throw Bad();
    void Atom(string kind, string value)
    {
        Check(++nodes <= Limit && (expanded += value.Length) <= SaveFormatDetector.MaximumBytes);
        stack.Add(new(kind, value, start, at));
    }

    void Collect(string kind, int index, bool append = false)
    {
        Check(index >= Floor && index <= stack.Count && (kind != "Dict" || (stack.Count - index) % 2 == 0));
        Item parent;
        if (append)
        {
            Check(index > Floor && stack[index-1].Kind == kind);
            parent = stack[index-1];
        }
        else
        {
            Check(++nodes <= Limit);
            parent = new(kind);
        }
        for (int i = index; i < stack.Count; i++) parent.Items.Add(stack[i]);
        stack.RemoveRange(index, stack.Count-index);
        if (!append) stack.Add(parent);
    }

    int Index(int op)
    {
        int key = op switch
        {
            'q' or 'h' => Byte(), 'r' or 'j' => I32(), 0x94 => memo.Count,
            _ => int.TryParse(Encoding.ASCII.GetString(Line(8)), NumberStyles.None, Inv, out int x) ? x : -1
        };
        Check(key is >= 0 and < Limit);
        return key;
    }

    internal SaveLayout Read()
    {
        if (bytes is [0x80, ..])
        {
            at++;
            protocol = Byte();
            Check(protocol is >= 2 and <= 5);
        }
        while (at < bytes.Length)
        {
            Check(++operations <= 100_000 && marks.Count <= 64);
            if (at == frameEnd) frameEnd = 0;
            start = at;
            int op = Byte();
            switch (op)
            {
                case 0x95:
                    Check(protocol >= 4 && frameEnd == 0);
                    int n = Size64();
                    Check(n > 0 && n <= bytes.Length - at);
                    frames.Add((at, frameEnd = at + n));
                    break;
                case '(': marks.Push(stack.Count); break;
                case '}': case ']': case ')':
                    Collect(op == '}' ? "Dict" : op == ']' ? "List" : "Tuple", stack.Count); break;
                case 'd': case 'l': case 't':
                    Collect(op == 'd' ? "Dict" : op == 'l' ? "List" : "Tuple", Mark()); break;
                case 'a': Collect("List", stack.Count - 1, true); break;
                case 'e': Collect("List", Mark(), true); break;
                case 's': Collect("Dict", stack.Count - 2, true); break;
                case 'u': Collect("Dict", Mark(), true); break;
                case 0x85: case 0x86: case 0x87:
                    Check(protocol >= 2);
                    Collect("Tuple", stack.Count - (op - 0x84)); break;
                case 'q': case 'r': case 'p': case 0x94:
                    Check((op != 0x94 || protocol >= 4) && memo.TryAdd(Index(op), Top)); break;
                case 'g': case 'h': case 'j':
                    if (!memo.TryGetValue(Index(op), out var src) || src.Container) throw Bad();
                    Atom(src.Kind, src.Value);
                    copies.Add((src, Top));
                    break;
                case 'N': Atom("None", "None"); break;
                case 0x88: case 0x89:
                    Check(protocol >= 2);
                    Atom("Boolean", op == 0x88 ? "true" : "false"); break;
                case 'K': Atom("Integer", Byte().ToString(Inv)); break;
                case 'M': Atom("Integer", BinaryPrimitives.ReadUInt16LittleEndian(Take(2)).ToString(Inv)); break;
                case 'J': Atom("Integer", I32().ToString(Inv)); break;
                case 0x8a: case 0x8b:
                    int len = op == 0x8a ? Byte() : I32();
                    Check(protocol >= 2 && len is >= 0 and <= MaxInteger);
                    Atom("Integer", new BigInteger(Take(len)).ToString(Inv)); break;
                case 'I': case 'L':
                    string number = Encoding.ASCII.GetString(Line(2500));
                    if (op == 'I' && number is "00" or "01") Atom("Boolean", number == "01" ? "true" : "false");
                    else Atom("Integer", Integer(op == 'L' && number.EndsWith('L') ? number[..^1] : number));
                    break;
                case 'F': case 'G':
                    double f = op == 'G' ? BinaryPrimitives.ReadDoubleBigEndian(Take(8)) :
                        double.TryParse(Encoding.ASCII.GetString(Line(128)), NumberStyles.Float, Inv, out var d) ? d : double.NaN;
                    Check(double.IsFinite(f));
                    Atom("Float", f.ToString("R", Inv)); break;
                case 'S': Atom("LegacyString", LegacyText(Line(1 << 20),quoted:true)); break;
                case 'T': case 'U':
                    int count = op=='T' ? I32() : Byte();
                    Check(count <= 1 << 20);
                    Atom("LegacyString", LegacyText(Take(count),quoted:false)); break;
                case 'V': Atom("String", RawUnicode(Line(1 << 20))); break;
                case 'X': case 0x8c: case 0x8d:
                    Check(op == 'X' || protocol >= 4);
                    int size = op == 'X' ? I32() : op == 0x8c ? Byte() : Size64();
                    Check(size <= 1 << 20);
                    Atom("String", SaveFormatDetector.Utf8.GetString(Take(size))); break;
                case '.':
                    Check(stack.Count == 1 && marks.Count == 0 && at == bytes.Length);
                    return tree.Finish([Present(Top, "", "root", 0)], "Pickle") with { Rewrite = Rewrite };
                default: throw Bad(); // No GLOBAL, extensions, reductions or constructors.
            }
        }
        throw Bad();
    }

    /// <summary>
    /// Strictly inert, zero-execution opcode walker for Python pickles that contain class objects
    /// (such as Ren'Py <c>log</c> saves with <c>RevertableDict</c>/<c>RevertableList</c>/<c>store.*</c>).
    /// Never instantiates types, never runs callbacks or imports, and marks every returned field strictly read-only.
    /// </summary>
    internal static SaveLayout? TryReadReadOnly(byte[] data, string reason = "只读（包含 Python 对象引用的 Pickle 存档，仅按操作码安全解析展示，绝不执行反序列化）。")
    {
        if (data.Length == 0 || data.Length > SaveFormatDetector.MaximumBytes) return null;
        try
        {
            var r = new PickleSaveReader(data);
            return r.ReadInertReadOnly(reason);
        }
        catch
        {
            return null;
        }
    }

    SaveLayout? ReadInertReadOnly(string reason)
    {
        if (bytes is [0x80, ..])
        {
            at++;
            protocol = Byte();
            Check(protocol is >= 2 and <= 5);
        }
        bool sawStop = false;
        while (at < bytes.Length)
        {
            if (++operations > 250_000 || marks.Count > 128) break;
            if (at == frameEnd) frameEnd = 0;
            start = at;
            int op = Byte();
            switch (op)
            {
                case 0x95: // FRAME
                    if (protocol < 4) return null;
                    int fn = Size64();
                    if (fn < 0 || fn > bytes.Length - at) return null;
                    frameEnd = at + fn;
                    break;
                case '(': marks.Push(stack.Count); break;
                case '0': if (stack.Count > Floor) stack.RemoveAt(stack.Count - 1); break; // POP
                case '1': // POP_MARK
                    int pm = Mark();
                    if (pm < stack.Count) stack.RemoveRange(pm, stack.Count - pm);
                    break;
                case '2': if (stack.Count > Floor) stack.Add(stack[^1]); break; // DUP
                case '}': case ']': case ')':
                    Collect(op == '}' ? "Dict" : op == ']' ? "List" : "Tuple", stack.Count); break;
                case 'd': case 'l': case 't':
                    Collect(op == 'd' ? "Dict" : op == 'l' ? "List" : "Tuple", Mark()); break;
                case 'a': if (stack.Count - 1 >= Floor) Collect("List", stack.Count - 1, true); break;
                case 'e': Collect("List", Mark(), true); break;
                case 's': if (stack.Count - 2 >= Floor) Collect("Dict", stack.Count - 2, true); break;
                case 'u': Collect("Dict", Mark(), true); break;
                case 0x85: case 0x86: case 0x87:
                    if (stack.Count < op - 0x84) return null;
                    Collect("Tuple", stack.Count - (op - 0x84)); break;
                case 0x8f: Collect("List", stack.Count); break; // EMPTY_SET
                case 0x90: Collect("List", Mark(), true); break; // ADDITEMS
                case 0x91: Collect("List", Mark()); break; // FROZENSET
                case 'q': case 'r': case 'p': case 0x94:
                    if (stack.Count > 0) memo[Index(op)] = Top;
                    break;
                case 'g': case 'h': case 'j':
                    int mKey = Index(op);
                    stack.Add(memo.TryGetValue(mKey, out var cached) ? cached : new Item("String", $"<ref:{mKey}>"));
                    break;
                case 'N': Atom("None", "None"); break;
                case 0x88: case 0x89: Atom("Boolean", op == 0x88 ? "true" : "false"); break;
                case 'K': Atom("Integer", Byte().ToString(Inv)); break;
                case 'M': Atom("Integer", BinaryPrimitives.ReadUInt16LittleEndian(Take(2)).ToString(Inv)); break;
                case 'J': Atom("Integer", I32().ToString(Inv)); break;
                case 0x8a: case 0x8b:
                    int blen = op == 0x8a ? Byte() : I32();
                    if (blen is < 0 or > MaxInteger) return null;
                    Atom("Integer", new BigInteger(Take(blen)).ToString(Inv)); break;
                case 'I': case 'L':
                    string number = Encoding.ASCII.GetString(Line(2500));
                    if (op == 'I' && number is "00" or "01") Atom("Boolean", number == "01" ? "true" : "false");
                    else Atom("Integer", Integer(op == 'L' && number.EndsWith('L') ? number[..^1] : number));
                    break;
                case 'F': case 'G':
                    double f = op == 'G' ? BinaryPrimitives.ReadDoubleBigEndian(Take(8)) :
                        double.TryParse(Encoding.ASCII.GetString(Line(128)), NumberStyles.Float, Inv, out var d) ? d : double.NaN;
                    Atom("Float", double.IsFinite(f) ? f.ToString("R", Inv) : "NaN"); break;
                case 'S': Atom("LegacyString", Encoding.ASCII.GetString(Line(1 << 20)).Trim('\'', '"')); break;
                case 'T': case 'U':
                    int tcnt = op == 'T' ? I32() : Byte();
                    if (tcnt is < 0 or > (1 << 20)) return null;
                    Atom("LegacyString", Encoding.UTF8.GetString(Take(tcnt))); break;
                case 'V': Atom("String", RawUnicode(Line(1 << 20))); break;
                case 'X': case 0x8c: case 0x8d:
                    int xsz = op == 'X' ? I32() : op == 0x8c ? Byte() : Size64();
                    if (xsz is < 0 or > (1 << 20)) return null;
                    Atom("String", Encoding.UTF8.GetString(Take(xsz))); break;
                case 'B': case 'C': case 0x8e: // BINBYTES / SHORT_BINBYTES / BINBYTES8
                    int bsz = op == 'B' ? I32() : op == 'C' ? Byte() : Size64();
                    if (bsz is < 0 or > (4 << 20)) return null;
                    Take(bsz);
                    Atom("Bytes", $"<{bsz} bytes>");
                    break;
                case 'c': // GLOBAL: module\nname\n (inert label only — NEVER resolved!)
                {
                    string mod = Encoding.UTF8.GetString(Line(256));
                    string cls = Encoding.UTF8.GetString(Line(256));
                    Atom("ClassRef", $"{mod}.{cls}");
                    break;
                }
                case 0x93: // STACK_GLOBAL: pops name, module (inert label only)
                {
                    string cls = stack.Count > Floor ? Pop().Value : "?";
                    string mod = stack.Count > Floor ? Pop().Value : "?";
                    Atom("ClassRef", $"{mod}.{cls}");
                    break;
                }
                case 'R': case 0x81: // REDUCE / NEWOBJ (inert wrapper — NEVER invokes constructor)
                {
                    Item args = stack.Count > Floor ? Pop() : new Item("None", "None");
                    Item cls = stack.Count > Floor ? Pop() : new Item("ClassRef", "object");
                    var obj = new Item("Dict", cls.Value);
                    if (cls.Value.Contains("Dict", StringComparison.OrdinalIgnoreCase) && args.Items.Count > 0 && args.Items[0].Kind == "Dict")
                    {
                        obj.Items.AddRange(args.Items[0].Items);
                    }
                    else if (args.Items.Count > 0)
                    {
                        obj.Items.Add(new Item("String", "__type__"));
                        obj.Items.Add(new Item("String", cls.Value));
                        for (int i = 0; i < args.Items.Count && i < 16; i++)
                        {
                            obj.Items.Add(new Item("String", $"arg{i}"));
                            obj.Items.Add(args.Items[i]);
                        }
                    }
                    else
                    {
                        obj.Items.Add(new Item("String", "__type__"));
                        obj.Items.Add(new Item("String", cls.Value));
                    }
                    stack.Add(obj);
                    break;
                }
                case 0x92: // NEWOBJ_EX: pops kwargs, args, cls
                {
                    Item kw = stack.Count > Floor ? Pop() : new Item("None", "None");
                    Item args = stack.Count > Floor ? Pop() : new Item("None", "None");
                    Item cls = stack.Count > Floor ? Pop() : new Item("ClassRef", "object");
                    var obj = new Item("Dict", cls.Value);
                    obj.Items.Add(new Item("String", "__type__"));
                    obj.Items.Add(new Item("String", cls.Value));
                    if (kw.Kind == "Dict") obj.Items.AddRange(kw.Items);
                    else if (args.Items.Count > 0)
                    {
                        obj.Items.Add(new Item("String", "args"));
                        obj.Items.Add(args);
                    }
                    stack.Add(obj);
                    break;
                }
                case 'b': // BUILD: attaches state dict/tuple onto top object (inert merge)
                {
                    Item state = stack.Count > Floor ? Pop() : new Item("None", "None");
                    Item target = stack.Count > Floor ? Top : new Item("Dict", "object");
                    if (target.Kind == "Dict")
                    {
                        if (state.Kind == "Dict") target.Items.AddRange(state.Items);
                        else if (state.Kind == "Tuple" && state.Items.Count > 0 && state.Items[0].Kind == "Dict")
                            target.Items.AddRange(state.Items[0].Items);
                    }
                    break;
                }
                case '.':
                    sawStop = true;
                    break;
                default:
                    return null;
            }
            if (sawStop) break;
        }

        if (!sawStop || stack.Count == 0) return null;
        var visited = new HashSet<Item>(ReferenceEqualityComparer.Instance);
        var rootNode = PresentReadOnly(stack[^1], "", "root", 0, reason, visited);
        if (rootNode == null) return null;
        return new SaveLayout(
            SaveFormat.Pickle,
            "Pickle · 只读操作码预览",
            reason,
            [rootNode],
            new Dictionary<string, SaveSlot>(),
            [],
            b => b);

        Item Pop()
        {
            var last = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return last;
        }
    }

    SaveFieldNode? PresentReadOnly(Item item, string prefix, string key, int depth, string reason, HashSet<Item> visiting)
    {
        if (depth > 16 || key.Length > 256 || prefix.Length > 640) return null;
        string safeKey = new string(key.Where(c => !char.IsControl(c)).Take(128).ToArray());
        if (safeKey.Length == 0) safeKey = "item";
        string path = SaveTree.Path(prefix, safeKey);
        if (!item.Container)
        {
            if (item.Kind is "Bytes" or "ClassRef" && item.Value.Length > 160) return null;
            return tree.Leaf(path, safeKey, item.Kind, item.Value, encode: null, reason: reason);
        }
        if (!visiting.Add(item)) return null;
        try
        {
            var children = new List<SaveFieldNode>();
            var usedKeys = new HashSet<string>(StringComparer.Ordinal);
            if (item.Kind == "Dict")
            {
                for (int i = 0; i + 1 < item.Items.Count && children.Count < 256; i += 2)
                {
                    var kItem = item.Items[i];
                    var vItem = item.Items[i + 1];
                    string label = kItem.Kind is "String" or "LegacyString" or "Integer" ? kItem.Value : $"k{i / 2}";
                    if (label == "__type__" && vItem.Kind == "String" && children.Count > 0) continue;
                    string unique = label;
                    int suffix = 1;
                    while (!usedKeys.Add(unique)) unique = $"{label}_{++suffix}";
                    var child = PresentReadOnly(vItem, path, unique, depth + 1, reason, visiting);
                    if (child != null) children.Add(child);
                }
            }
            else
            {
                for (int i = 0; i < item.Items.Count && children.Count < 128; i++)
                {
                    var child = PresentReadOnly(item.Items[i], path, i.ToString(Inv), depth + 1, reason, visiting);
                    if (child != null) children.Add(child);
                }
            }
            return children.Count == 0 ? null : tree.Branch(path, safeKey, item.Kind, children);
        }
        finally
        {
            visiting.Remove(item);
        }
    }

    static string Integer(string raw)
    {
        if (raw.Length is 0 or > 2500 || !BigInteger.TryParse(raw, NumberStyles.AllowLeadingSign, Inv, out var number)
            || number.GetByteCount() > MaxInteger || raw.Contains('\0')) throw Bad();
        return number.ToString(Inv);
    }

    // Protocol 0/1 strings can contain bytes with no declared charset. Only
    // unambiguous printable ASCII is editable. Never evaluate a quoted literal.
    static string LegacyText(ReadOnlySpan<byte> raw, bool quoted)
    {
        if (raw.IndexOfAnyExceptInRange((byte)32,(byte)126) >= 0) throw Bad();
        if (!quoted) return Encoding.ASCII.GetString(raw);
        Check(raw.Length>=2 && raw[0] is 34 or 39 && raw[^1]==raw[0]);
        var value = new StringBuilder();
        for (int i=1;i<raw.Length-1;i++)
        {
            if (raw[i]==raw[0]) throw Bad();
            if (raw[i]!='\\') { value.Append((char)raw[i]); continue; }
            if (++i>=raw.Length-1) throw Bad();
            if (raw[i] is 34 or 39 or 92) value.Append((char)raw[i]);
            else if (raw[i]=='x' && i+3 < raw.Length &&
                byte.TryParse(Encoding.ASCII.GetString(raw.Slice(i+1,2)),NumberStyles.AllowHexSpecifier,Inv,out var ch)
                && ch is >=32 and <=126)
            {
                value.Append((char)ch);
                i+=2;
            }
            else throw Bad();
        }
        return value.ToString();
    }

    static string RawUnicode(ReadOnlySpan<byte> raw)
    {
        var value = new StringBuilder();
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\\' && i + 1 < raw.Length)
            {
                byte c = raw[i+1];
                if (c == '\\') { value.Append(@"\\"); i++; continue; }
                if (c is (byte)'u' or (byte)'U')
                {
                    int n = c == 'u' ? 4 : 8;
                    if (i + 2 + n > raw.Length || !int.TryParse(Encoding.ASCII.GetString(raw.Slice(i+2,n)),
                        NumberStyles.AllowHexSpecifier, Inv, out int scalar) || !Rune.IsValid(scalar)) throw Bad();
                    value.Append(char.ConvertFromUtf32(scalar));
                    i += n+1;
                    continue;
                }
            }
            value.Append((char)raw[i]);
        }
        return value.ToString();
    }

    SaveFieldNode Present(Item item, string prefix, string key, int depth)
    {
        Check(depth <= 48 && key.Length <= 512 && prefix.Length <= 768);
        var path = SaveTree.Path(prefix, key);
        if (!item.Container)
            return tree.Leaf(path, key, item.Kind, item.Value,
                item.Kind == "None" ? null : target => Encode(item.Kind, target), item.Start, item.End - item.Start);
        if (item.Kind == "Dict") Check(item.Items.Count % 2 == 0);
        var fields = new List<SaveFieldNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < item.Items.Count; i++)
        {
            string label = i.ToString(Inv);
            if (item.Kind == "Dict")
            {
                var name = item.Items[i++];
                Check(name.Kind is "String" or "LegacyString" or "Integer" && seen.Add(name.Value));
                label = name.Value;
            }
            fields.Add(Present(item.Items[i], path, label, depth+1));
        }
        return tree.Branch(path, key, item.Kind, fields);
    }

    static (string, byte[]) Encode(string kind, string value)
    {
        string text;
        switch (kind)
        {
            case "Boolean":
                if (!bool.TryParse(value, out bool flag)) throw Bad();
                return (flag ? "true" : "false", flag ? "I01\n"u8.ToArray() : "I00\n"u8.ToArray());
            case "Integer":
                text = Integer(value);
                return (text, Encoding.ASCII.GetBytes("L"+text+"L\n"));
            case "Float":
                if (!double.TryParse(value, NumberStyles.Float, Inv, out double f) || !double.IsFinite(f)
                    || f == 0 && SaveTree.NonzeroMantissa(value)) throw Bad();
                text = f.ToString("R", Inv);
                return (text, Encoding.ASCII.GetBytes("F"+text+"\n"));
            case "LegacyString":
                if (value.Any(c => c is < ' ' or > '~')) throw Bad();
                text = value.Replace("\\","\\\\").Replace("'","\\'");
                return (value, Encoding.ASCII.GetBytes("S'"+text+"'\n"));
            case "String":
                var encoded = new StringBuilder("V");
                foreach (var rune in value.EnumerateRunes())
                    encoded.Append(rune.Value <= 65535 ? "\\u"+rune.Value.ToString("x4",Inv) : "\\U"+rune.Value.ToString("x8",Inv));
                return (value, Encoding.ASCII.GetBytes(encoded.Append('\n').ToString()));
            default: throw Bad();
        }
    }

    // Protocol 0 scalar opcodes are valid in every protocol. Preserve the surrounding
    // opcodes, framing and memo numbering. Detach an unchanged alias of an edited atom.
    byte[] Rewrite(IReadOnlyList<SaveEdit> edits)
    {
        var patch = edits.ToDictionary(e => e.Offset, e => (e.Length, e.Replacement));
        long length = bytes.Length + edits.Sum(e => (long)e.Replacement.Length - e.Length);
        foreach (var (src, copy) in copies)
        {
            if (!patch.ContainsKey(src.Start) || patch.ContainsKey(copy.Start)) continue;
            var raw = Encode(src.Kind, src.Value).Item2;
            length += raw.Length - (copy.End - copy.Start);
            Check(length <= SaveFormatDetector.MaximumBytes);
            patch.Add(copy.Start, (copy.End-copy.Start, raw));
        }
        Check(length <= SaveFormatDetector.MaximumBytes);
        using var buffer = new MemoryStream((int)length);
        int cursor = 0;
        var changes = patch.OrderBy(x => x.Key).ToArray();
        foreach (var (offset, (count, data)) in changes)
        {
            buffer.Write(bytes, cursor, offset-cursor);
            buffer.Write(data);
            cursor = offset+count;
        }
        buffer.Write(bytes, cursor, bytes.Length-cursor);
        var result = buffer.ToArray();
        int index = 0, delta = 0;
        void Advance(int limit)
        {
            while (index < changes.Length && changes[index].Key < limit)
            {
                var change = changes[index++].Value;
                delta += change.Replacement.Length - change.Length;
            }
        }
        foreach (var (begin, end) in frames)
        {
            Advance(begin);
            int adjusted = begin + delta;
            Advance(end);
            BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(adjusted-8), checked((ulong)(end+delta-adjusted)));
        }
        return result;
    }
}
