using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CheatL.Core.SaveFiles;

public enum SaveFormat
{
    Json, Base64Json, Ini, GodotText, UnrealGvas, Unknown,
    UnrealGvasModern, Xml, Plist, RpgMakerMv, RpgMakerMz, Sqlite, Compressed, StructuredBinary,
    MessagePack, Bson, Cbor, Nbt, Nrbf, GodotVariant, RubyMarshal, KeyValues, Clausewitz, LuaTable, BinaryPlist, Toml, Yaml, Csv, Tsv, PhpSerialized, Pickle, Properties, EasySave3, Sol, JsonLines, UnityYaml, Protobuf, OdinBinary, Sjson, GodotResource
}

public sealed record SaveFieldNode(string Path, string DisplayKey, string ValueType, string RawValue,
    bool CanEdit, string ReadOnlyReason, IReadOnlyList<SaveFieldNode> Children);

public sealed class SaveDocument
{
    internal SaveDocument(string path, SaveFileSnapshot snapshot, SaveLayout layout)
    {
        FilePath = path;
        Snapshot = snapshot;
        Layout = layout;
    }

    public string FilePath { get; }
    public string Sha256 => Snapshot.Sha256;
    public int ByteLength => Snapshot.Bytes.Length;
    public SaveFormat Format => Layout.Format;
    public BinarySaveInspection? BinaryInspection => Layout.BinaryInspection;
    public string ClassName => Layout.ClassName;
    public string ReadOnlyReason => Layout.ReadOnlyReason;
    public bool IsEncryptedReadOnly => Format == SaveFormat.Unknown && Layout.Slots.Count == 0
        && SaveFormatDetector.IsEncryptedBytes(Snapshot.Bytes, Layout.ReadOnlyReason);
    public IReadOnlyList<SaveFieldNode> Fields => Layout.Fields;
    internal SaveFileSnapshot Snapshot { get; }
    internal SaveLayout Layout { get; }
}

internal sealed record SaveFileSnapshot(byte[] Bytes, DateTime LastWriteUtc, string Sha256)
{
    internal SqliteJournal? Journal {get;init;}
    internal bool Matches(SaveFileSnapshot other) => LastWriteUtc == other.LastWriteUtc && Sha256 == other.Sha256;
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

internal sealed record SaveEdit(string Path, int Offset, int Length, string Before, string After, byte[] Replacement);
internal sealed record SaveSlot(SaveFieldNode Field, int Offset, int Length, Func<string, (string, byte[])> Encode);

internal sealed record SaveLayout(SaveFormat Format, string ClassName, string ReadOnlyReason,
    IReadOnlyList<SaveFieldNode> Fields, IReadOnlyDictionary<string, SaveSlot> Slots,
    byte[] Payload, Func<byte[], byte[]> Wrap)
{
    internal Action<byte[], IReadOnlyList<SaveEdit>>? UpdateLengths { get; init; }
    internal bool VerifiedGvasTail { get; init; }
    internal BinarySaveInspection? BinaryInspection { get; init; }
    internal Func<byte[], byte[]>? VerifiedEnvelopeWrap { get; init; }
    internal Func<IReadOnlyList<SaveEdit>, byte[]>? Rewrite { get; init; }
    internal Func<byte[], SaveLayout>? Reparse { get; init; }

    internal static SaveLayout ReadOnly(SaveFormat format, string reason) =>
        new(format, "", reason, [], new Dictionary<string, SaveSlot>(), [], bytes => bytes);
}

internal sealed class SaveTree(SaveFormat format, byte[] payload)
{
    internal const int MaximumNodes = 200_000;
    internal const int LargeNodeLimit = 250_000;
    internal const int LargeLuaLimit = 250_000;
    internal const int LargeDocumentLimit = 250_000;
    internal const int LargeOdinLimit = 524_288;
    readonly int nodeLimit = format is SaveFormat.OdinBinary or SaveFormat.StructuredBinary ? LargeOdinLimit :
        format is SaveFormat.Bson or SaveFormat.MessagePack or SaveFormat.Cbor ? LargeDocumentLimit :
        format == SaveFormat.LuaTable ? LargeLuaLimit :
        format is SaveFormat.Csv or SaveFormat.Tsv ? 300_000 : format is SaveFormat.Json or SaveFormat.JsonLines or SaveFormat.EasySave3
        or SaveFormat.UnrealGvas or SaveFormat.UnrealGvasModern or SaveFormat.Xml or SaveFormat.Plist
        ? LargeNodeLimit : MaximumNodes;
    readonly long maxPathCharacters = 67_108_864L;
    const int MaximumPathLength = 768;
    int nodes;
    long pathCharacters;
    readonly Dictionary<string, SaveSlot> slots = new(StringComparer.Ordinal);

    // A finite 0 returned by TryParse can still mean an unrepresentably small non-zero scalar.
    internal static bool NonzeroMantissa(ReadOnlySpan<char> value)
    {
        int end = value.IndexOfAny('e', 'E');
        return (end < 0 ? value : value[..end]).IndexOfAnyInRange('1', '9') >= 0;
    }

    internal static string Path(string parent, string key) =>
        parent + "/" + key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    internal SaveFieldNode Branch(string path, string key, string type, List<SaveFieldNode> children)
    {
        CheckNode(path, key);
        return new(path, key, type, "", false, "", children.AsReadOnly());
    }

    internal SaveFieldNode Leaf(string path, string key, string type, string value,
        Func<string, (string, byte[])>? encode = null, int offset = 0, int length = 0, string reason = "")
    {
        CheckNode(path, key);
        var node = new SaveFieldNode(path, key, type, value, encode != null, reason, []);
        if (encode != null && !slots.TryAdd(path, new(node, offset, length, encode)))
            throw new InvalidDataException("存档包含重复属性路径。");
        return node;
    }

    void CheckNode(string path, string key)
    {
        if (++nodes > nodeLimit || (pathCharacters += path.Length) > maxPathCharacters || path.Length > MaximumPathLength || key.Any(char.IsControl))
            throw new InvalidDataException("存档节点、字段名或路径超出解析范围。");
    }

    internal SaveLayout Finish(List<SaveFieldNode> fields, string className = "", Func<byte[], byte[]>? wrap = null) =>
        new(format, className, slots.Count > 0 ? "" : "当前格式未发现可安全编辑的标量。",
            fields.AsReadOnly(), slots, payload, wrap ?? (bytes => bytes));
}

public static class SaveFormatDetector
{
    public const int MaximumBytes = 32 * 1024 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    internal const int MaximumTargetLength = 4096;

    public static SaveDocument Open(string path) => Open(path, null);

    public static SaveDocument Open(string path, SaveDecryptionOptions? decryptionOptions)
    {
        string localPath = SavePaths.Normalize(path);
        SaveFileSnapshot snapshot;
        try { snapshot = ReadSnapshot(localPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("无法取得存档的稳定只读副本。请检查路径、访问权限并关闭正在使用该文件的程序。", error);
        }
        if (decryptionOptions is { HasSecret: true })
            return new(localPath, snapshot, StandardSaveEnvelopeReader.OpenEncrypted(localPath, snapshot.Bytes, decryptionOptions));
        if (SqliteSaveReader.HasMagic(snapshot.Bytes) && SqliteSaveReader.HasSidecar(localPath))
        {
            try
            {
                var journal=SqliteJournal.Capture(localPath);
                if (!snapshot.Matches(ReadSnapshot(localPath))) throw SqliteJournal.Bad();
                var layout=SqliteSaveReader.Read(journal.Committed(snapshot.Bytes));
                journal.Verify(localPath);
                return new(localPath,snapshot with { Journal=journal },layout);
            }
            catch(Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            { return new(localPath,snapshot,SaveLayout.ReadOnly(SaveFormat.Sqlite,SqliteJournal.Bad().Message)); }
        }
        return new(localPath, snapshot, Parse(localPath, snapshot.Bytes));
    }

    public static string BuildRedactedFingerprint(SaveDocument document) =>
        StandardSaveEnvelopeReader.BuildRedactedFingerprint(document.FilePath, document.Snapshot.Bytes, document.ReadOnlyReason);

    internal static SaveFileSnapshot ReadSnapshot(string path, int maxBytes = MaximumBytes)
    {
        SavePaths.CheckLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        DateTime before = File.GetLastWriteTimeUtc(path);
        if (stream.Length > maxBytes) throw new InvalidDataException($"文件超过 {maxBytes / (1024 * 1024)} MiB 读取上限。");
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        DateTime after = File.GetLastWriteTimeUtc(path);
        if (before != after || stream.Length != bytes.Length)
            throw new IOException("读取时存档变化，请重新打开文件。");
        return new(bytes, after, SaveFileSnapshot.Hash(bytes));
    }

    internal static SaveLayout Parse(string path, byte[] bytes)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".db" or ".sqlite" or ".sqlite3" or ".s3db")
            return TryParse(SaveFormat.Sqlite, () => SqliteSaveReader.Read(bytes));
        if (UnsupportedArchive(bytes) is { } archive)
            return SaveLayout.ReadOnly(SaveFormat.Compressed, $"这是 {archive} 压缩包，目前只能查看，不能在这里修改。请保留原件。")
                with { ClassName = archive };
        if (FastLzEnvelope.Matches(bytes) || extension is ".flz" or ".fastlz" or ".6pk")
            return FastLzEnvelope.Matches(bytes)
                ? TryParse(SaveFormat.Compressed, () => CompressedSaveReader.Read(bytes,path))
                : SaveLayout.ReadOnly(SaveFormat.Compressed,"未找到完整的压缩存档，请保留原档。");
        if (CompressedSaveReader.UnityLayers(bytes,path) is { } layered) return layered;
        // Unwrap before extension-specific parsers can mistake an encoded body for
        // ordinary XML, YAML, or encrypted ES3. Never recurse into an encoding chain.
        if (extension is ".es3" or ".xml" or ".yaml" or ".yml" or ".json" or ".ini" or ".cfg" or ".txt"
            or ".sav" or ".save" or ".dat" or ".bin" or ".b64" or ".base64")
        {
            try
            {
                if (TextEnvelope(path, extension, bytes) is { } wrapped) return wrapped;
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException
                or ArgumentException or OverflowException or IOException)
            {
                return SaveLayout.ReadOnly(SaveFormat.Compressed, "无法核对存档内容，请保留原件。");
            }
        }
        if (extension is ".pb" or ".protobuf" or ".pbdata")
            return TryParse(SaveFormat.Protobuf, () => ProtobufSaveReader.Read(bytes));
        if (extension is ".sjson" or ".jsonc" or ".es3" or ".sol" or ".ndjson" or ".jsonl")
        {
            if (CompressedSaveReader.Identify(bytes,extension))
                return TryParse(SaveFormat.Compressed, () => CompressedSaveReader.Read(bytes,path));
            var kind = extension switch { ".sjson" or ".jsonc" => SaveFormat.Sjson, ".es3" => SaveFormat.EasySave3, ".sol" => SaveFormat.Sol, _ => SaveFormat.JsonLines };
            return TryParse(kind, () => TypedSave(bytes,extension)!);
        }
        if (SolSaveReader.HasMagic(bytes))
            return TryParse(SaveFormat.Sol, () => new SolSaveReader(bytes).Read());
        if (bytes.AsSpan().StartsWith("bplist00"u8))
            return TryParse(SaveFormat.BinaryPlist, () => new BinaryPlistSaveReader(bytes).Read());
        if (bytes.AsSpan().StartsWith("GVAS"u8))
            return TryParse(SaveFormat.UnrealGvas, () => GvasSaveReader.Read(bytes));
        if (UePlzSaveEnvelope.TryRead(bytes) is { } ueEnvelope)
            return ueEnvelope;
        if (SgdBinarySaveReader.Identify(bytes))
            return TryParse(SaveFormat.StructuredBinary, () => SgdBinarySaveReader.Read(bytes));
        if (DsonSaveReader.Identify(bytes))
            return TryParse(SaveFormat.StructuredBinary, () => DsonSaveReader.Read(bytes));
        if (LengthPrefixedJsonSaveReader.TryRead(bytes) is { } embeddedJsonLayout)
            return embeddedJsonLayout;
        if (SqliteSaveReader.HasMagic(bytes))
            return TryParse(SaveFormat.Sqlite, () => SqliteSaveReader.Read(bytes));
        if (bytes.AsSpan().StartsWith("GDEC"u8))
            return SaveLayout.ReadOnly(SaveFormat.Unknown, "只读（Godot 加密存档 GDEC，可在下方输入密码/密钥解锁，或改用快捷窗实时修改内存）。");
        if (bytes is [0x50, 0x4B, 0x03, 0x04, ..] && bytes.Length >= 8
            && (System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)) & 1) != 0)
            return SaveLayout.ReadOnly(SaveFormat.Unknown, "只读（密码保护的加密 ZIP 存档，可在下方输入密码解锁，或改用快捷窗实时修改内存）。");
        if (bytes.AsSpan().StartsWith("RSCC"u8))
            return SaveLayout.ReadOnly(SaveFormat.Unknown, "只读（未支持 Godot 专用压缩容器）。");
        if (extension is ".rpgsave" or ".rmmzsave")
        {
            var rpg = extension == ".rpgsave" ? SaveFormat.RpgMakerMv : SaveFormat.RpgMakerMz;
            return TryParse(rpg, () => RpgMakerSaveReader.Read(bytes, rpg));
        }
        if (HasUtf16Bom(bytes) && extension is not (".xml" or ".plist" or ".csv" or ".tsv" or ".tres" or ".tscn" or ".godot"))
            return TryParse(SaveFormat.Ini, () => ReadUtf16(bytes, extension));
        if (bytes is [0x80, <= 5, ..])
        {
            var pickle = TryParse(SaveFormat.Pickle, () => new PickleSaveReader(bytes).Read());
            if (pickle.Payload.Length > 0) return pickle;
            if (extension is ".sav" or ".save" or ".bin" or ".dat" or ".odin" or ".odin8" or ""
                && CompressedSaveReader.TryPicklerLayout(bytes, Path.GetFileName(path)) is { } picklerFrom80)
                return picklerFrom80;
            if (PickleSaveReader.TryReadReadOnly(bytes) is { } inertPickle)
                return inertPickle;
            return pickle;
        }
        if (extension is ".lz4" or ".lz4b" || bytes is [4,34,77,24,..])
            return TryParse(SaveFormat.Compressed, () => CompressedSaveReader.Read(bytes,path));
        if (extension is ".sav" or ".save" or ".bin" or ".dat" or ".odin" or ".odin8" or "" &&
            Lz4SaveBlock.TryUnpack(bytes,out var block) && block != null)
            return TryParse(SaveFormat.Compressed, () => CompressedSaveReader.BlockLayout(block,Path.GetFileName(path)));
        if (BinaryTreeReader.Detect(bytes, extension) is { } tree) return tree;
        if (extension is ".sav" or ".save" or ".bin" or ".dat" or ".odin" or ".odin8" or ""
            && CompressedSaveReader.TryPicklerLayout(bytes, Path.GetFileName(path)) is { } pickler)
            return pickler;
        if (extension is ".odin" or ".odin8" or ".bson" or ".cbor" or ".res" or ".scn" or ".nrbf" or ".msgpack" or ".mpack" or ".mpk")
            return SaveLayout.ReadOnly(SaveFormat.Unknown,"二进制存档类型或结构不受支持。");
        if (CompressedSaveReader.Identify(bytes, extension))
        {
            if (CompressedSaveReader.IsHeuristicZlibOnly(bytes, extension))
            {
                try { return CompressedSaveReader.Read(bytes, path); }
                catch (InvalidDataException) { /* False-positive 2-byte RFC1950 header; fall through to Base64/binary */ }
                catch (Exception error) when (error is JsonException or InvalidOperationException or DecoderFallbackException or OverflowException or ArgumentException)
                {
                    return SaveLayout.ReadOnly(SaveFormat.Compressed, "只读（文本编码、格式结构或长度不受支持）。");
                }
            }
            else
            {
                return TryParse(SaveFormat.Compressed, () => CompressedSaveReader.Read(bytes, path));
            }
        }
        if (PickleSaveReader.Matches(bytes, extension))
            return TryParse(SaveFormat.Pickle, () => new PickleSaveReader(bytes).Read());
        if (extension == ".properties")
            return TryParse(SaveFormat.Properties, () => PropertiesSaveReader.Read(bytes));
        if (extension is ".csv" or ".tsv")
            return TryParse(extension == ".csv" ? SaveFormat.Csv : SaveFormat.Tsv, () => ConfigTableSaveReader.Read(bytes,path));
        if (PhpSerializeSaveReader.Matches(bytes, extension))
            return TryParse(SaveFormat.PhpSerialized, () => new PhpSerializeSaveReader(bytes).Read());
        if (extension == ".cfg" && TextSaveReader.ConfigFormat(bytes) == SaveFormat.GodotText)
            return TryParse(SaveFormat.GodotText, () => TextSaveReader.Read(bytes, SaveFormat.GodotText, configFile: true));
        if (UnityYamlSaveReader.Matches(bytes))
            return TryParse(SaveFormat.UnityYaml, () => new UnityYamlSaveReader(bytes).Read());
        if (extension is ".yaml" or ".yml" && UnityYamlSaveReader.HasSequence(bytes))
            return TryParse(SaveFormat.Yaml, () => new UnityYamlSaveReader(bytes, plain:true).Read());
        if (extension is ".toml" or ".yaml" or ".yml")
            return TryParse(extension == ".toml" ? SaveFormat.Toml : SaveFormat.Yaml, () => ConfigTableSaveReader.Read(bytes,path));
        if (extension is ".lua" or ".sav" or ".save" or ".dat" or ".bin" &&
            bytes.AsSpan().IndexOfAnyInRange((byte)0,(byte)8) >= 0)
        {
            try
            {
                var raw = CompressedSaveReader.Inflate(bytes);
                if (extension != ".lua" && PhpSerializeSaveReader.Matches(raw,extension))
                    return TryParse(SaveFormat.Compressed, () => new PhpSerializeSaveReader(raw).Read() with
                        { Format = SaveFormat.Compressed, ClassName = "Deflate · PhpSerialized", Wrap = CompressedSaveReader.Deflate });
                if (LuaTableSaveReader.Detect(raw,".lua") is { Slots.Count: > 0 } luaPayload)
                    return luaPayload with { Format = SaveFormat.Compressed, ClassName = "Deflate · LuaTable",
                        Wrap = CompressedSaveReader.Deflate };
            }
            catch (InvalidDataException) { }
        }
        if (LuaTableSaveReader.Detect(bytes,extension) is { } lua) return lua;
        if (extension is ".rxdata" or ".rvdata" or ".rvdata2")
            return SaveLayout.ReadOnly(SaveFormat.RubyMarshal, "Ruby Marshal 版本或引用结构不受支持。");
        if (BraceSaveReader.Detect(bytes, Path.GetFileName(path)) is { } braces) return braces;
        if (XmlSaveReader.Identify(bytes, extension) is { } xml)
            return TryParse(xml, () => XmlSaveReader.Read(bytes, xml));

        if (TryDecodeUtf16Json(bytes, extension, out byte[] utf8FromUtf16, out Encoding? utf16Encoding, out bool hadUtf16Bom))
        {
            return TryParse(SaveFormat.Json, () => JsonSaveReader.Read(utf8FromUtf16, SaveFormat.Json, changed =>
                WrapUtf16(changed, utf16Encoding!, hadUtf16Bom)));
        }

        int offset = bytes.AsSpan().StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
        while (offset < bytes.Length && bytes[offset] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') offset++;
        if (offset < bytes.Length && bytes[offset] is (byte)'{' or (byte)'[' && extension is not (".ini" or ".cfg" or ".tres" or ".tscn"))
        {
            var json = TryParse(SaveFormat.Json, () => JsonSaveReader.Read(bytes));
            if (json.Payload.Length > 0 || extension == ".json" || json.Format == SaveFormat.EasySave3)
                return json;
            if (Relaxed(bytes,extension) is { } relaxed) return relaxed;
            if (extension == ".save" && bytes[offset] == (byte)'{')
                return TryParse(SaveFormat.GodotText, () => JsonSaveReader.ReadLines(bytes));
        }
        if (offset < bytes.Length && bytes[offset]=='/' && Relaxed(bytes,extension) is { } commented)
            return commented;
        if (offset < bytes.Length && JsonSaveReader.TryDecodeBase64Raw(bytes, offset, out var decodedB64, out int end, out bool b64LineBreaks))
        {
            int decStart = decodedB64.AsSpan().StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
            while (decStart < decodedB64.Length && decodedB64[decStart] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') decStart++;
            SaveLayout Base64(SaveLayout inner) => inner with
            {
                Format = inner.Format == SaveFormat.Json ? SaveFormat.Base64Json : inner.Format,
                ClassName = "Base64 · " + (inner.ClassName.Length == 0 ? inner.Format : inner.ClassName),
                Wrap = edited => WrapBase64(bytes, offset, end, inner.Wrap(edited), b64LineBreaks),
                Rewrite = inner.Rewrite is { } rw ? changes => WrapBase64(bytes, offset, end, rw(changes), b64LineBreaks) : null
            };
            if (HasUtf16Bom(decodedB64))
                return TryParse(SaveFormat.Ini, () => Base64(ReadUtf16(decodedB64, extension)));
            if (decStart < decodedB64.Length && decodedB64[decStart] is (byte)'{' or (byte)'[')
            {
                var parsed = TryParse(SaveFormat.Base64Json, () => JsonSaveReader.Read(decodedB64));
                if (parsed.Payload.Length > 0) return Base64(parsed);
                if (decodedB64[decStart] == '{') return parsed;
                return TryParse(SaveFormat.Ini, () => Base64(TextSaveReader.Read(decodedB64, SaveFormat.Ini)));
            }
            if (CompressedSaveReader.Identify(decodedB64, ""))
            {
                return TryParse(SaveFormat.Compressed, () => Base64(CompressedSaveReader.Read(decodedB64, path)));
            }
            if (XmlSaveReader.Identify(decodedB64, "") is { } b64Xml)
            {
                return TryParse(b64Xml, () =>
                {
                    var inner = XmlSaveReader.Read(decodedB64, b64Xml);
                    return inner with
                    {
                        ClassName = $"Base64 · {b64Xml}",
                        Wrap = edited => WrapBase64(bytes, offset, end, inner.Wrap(edited), b64LineBreaks),
                        Rewrite = inner.Rewrite is { } rewrite ? edits => WrapBase64(bytes,offset,end,rewrite(edits),b64LineBreaks) : null
                    };
                });
            }
            if (decodedB64.AsSpan().Contains((byte)'=') && !decodedB64.AsSpan().Contains((byte)0))
            {
                var ini = TryParse(SaveFormat.Ini, () => TextSaveReader.Read(decodedB64, SaveFormat.Ini));
                if (ini.Slots.Count > 0) return Base64(ini);
            }
            if (BinaryTreeReader.Detect(decodedB64, "") is { } b64Tree)
            {
                return b64Tree with
                {
                    ClassName = $"Base64 · {b64Tree.ClassName}",
                    Wrap = edited => WrapBase64(bytes, offset, end, b64Tree.Wrap(edited), b64LineBreaks),
                    Rewrite = b64Tree.Rewrite is { } r ? edits => WrapBase64(bytes, offset, end, r(edits), b64LineBreaks) : null
                };
            }
            if (StandardSaveEnvelopeReader.TryParseStandardChain(path, bytes) is { } b64Chained)
                return b64Chained;
            if (IsLikelyEncryptedPayload(decodedB64))
                return SaveLayout.ReadOnly(SaveFormat.Unknown,
                    "只读（Base64 载荷为高熵密文或加密存档，暂不支持直接编辑；请改用快捷窗实时修改内存）。");
        }
        if (StandardSaveEnvelopeReader.TryParseStandardChain(path, bytes) is { } stdChained)
            return stdChained;
        if (extension == ".json") return SaveLayout.ReadOnly(SaveFormat.Json, "只读（JSON 结构不受支持）。");
        if (extension is ".ini" or ".cfg")
            return TryParse(SaveFormat.Ini, () => TextSaveReader.Read(bytes, SaveFormat.Ini));
        if (extension == ".save" && bytes.AsSpan().Contains((byte)0))
            return TryParse(SaveFormat.Unknown, () => BinarySaveStreamInspector.Read(bytes));
        if (extension is ".tres" or ".tscn")
            return TryParse(SaveFormat.GodotText,()=>TextSaveReader.Resource(bytes,extension));
        if (extension is ".save" or ".godot")
            return TryParse(SaveFormat.GodotText, () => TextSaveReader.Read(bytes, SaveFormat.GodotText));
        return TryParse(SaveFormat.Unknown, () => BinarySaveStreamInspector.Read(bytes));
    }

    internal static string? UnsupportedArchive(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0x37,0x7A,0xBC,0xAF,0x27,0x1C,..] => "7z",
        [0xFD,0x37,0x7A,0x58,0x5A,0x00,..] => "XZ",
        [0x52,0x61,0x72,0x21,0x1A,0x07,0x00,..] or [0x52,0x61,0x72,0x21,0x1A,0x07,0x01,0x00,..] => "RAR",
        _ => null
    };

    internal static bool IsEncryptedBytes(byte[] bytes, string readOnlyReason)
    {
        if (bytes.Length == 0) return false;
        if (bytes.AsSpan().StartsWith("GDEC"u8)) return true;
        if (bytes is [0x50, 0x4B, 0x03, 0x04, ..] && bytes.Length >= 8
            && (System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)) & 1) != 0)
            return true;
        if (!string.IsNullOrEmpty(readOnlyReason)
            && (readOnlyReason.Contains("高熵密文", StringComparison.Ordinal)
                || readOnlyReason.Contains("加密", StringComparison.Ordinal)))
            return true;
        if (bytes.Length >= 64 && IsLikelyEncryptedPayload(bytes))
            return true;
        return false;
    }

    static bool IsLikelyEncryptedPayload(ReadOnlySpan<byte> data)
    {
        if (data.Length < 64) return false;
        int sampleLen = Math.Min(data.Length, 16384);
        Span<int> counts = stackalloc int[256];
        for (int i = 0; i < sampleLen; i++) counts[data[i]]++;
        double entropy = 0;
        double inv = 1.0 / sampleLen;
        for (int b = 0; b < 256; b++)
        {
            if (counts[b] == 0) continue;
            double p = counts[b] * inv;
            entropy -= p * Math.Log2(p);
        }
        return entropy >= 7.5;
    }

    internal static SaveLayout? Relaxed(byte[] bytes,string extension)
    {
        if (extension is not (".save" or ".sav" or ".dat" or ".config" or "") ||
            !SjsonSaveReader.LooksLikeObject(bytes)) return null;
        var parsed=TryParse(SaveFormat.Sjson,()=>new SjsonSaveReader(bytes).Read(requireDialect:true));
        return parsed.Payload.Length>0 ? parsed : null;
    }

    static SaveLayout? TextEnvelope(string path, string extension, byte[] bytes)
    {
        string name = Path.GetFileName(path);
        if (extension is not (".b64" or ".base64"))
        {
            if (CompressedSaveReader.TextDeflate(bytes, name) is { } deflated) return deflated;
            // Other extensions already have a Base64 route below.
            if (extension is not (".xml" or ".es3" or ".yaml" or ".yml")) return null;
        }
        else name = Path.GetFileNameWithoutExtension(name);

        int start = bytes.AsSpan().StartsWith(Utf8Bom) ? 3 : 0;
        while (start < bytes.Length && bytes[start] is 9 or 10 or 13 or 32) start++;
        if (!JsonSaveReader.TryDecodeBase64Raw(bytes, start, out byte[] body, out int end, out bool lines))
            return extension is ".b64" or ".base64" ? SaveLayout.ReadOnly(SaveFormat.Unknown, "无法读取完整编码。") : null;
        var inner = CompressedSaveReader.Identify(body, "") ? CompressedSaveReader.Read(body, name)
            : CompressedSaveReader.TextDeflate(body, name) ?? CompressedSaveReader.ParsePlain(body, name, allowEncodedInner:false);
        if (inner == null || inner.Slots.Count == 0) return SaveLayout.ReadOnly(SaveFormat.Unknown, "无法核对编码内的存档内容。");
        byte[] Pack(byte[] edited) => WrapBase64(bytes, start, end, edited, lines);
        return inner with
        {
            Format = inner.Format == SaveFormat.Json ? SaveFormat.Base64Json : inner.Format,
            ClassName = "Base64 · " + (inner.ClassName.Length == 0 ? inner.Format.ToString() : inner.ClassName),
            Wrap = edited => Pack(inner.Wrap(edited)),
            Rewrite = inner.Rewrite is { } change ? edits => Pack(change(edits)) : null,
            Reparse = null
        };
    }

    internal static SaveLayout? TypedSave(byte[] data,string extension) => extension switch
    {
        ".pb" or ".protobuf" or ".pbdata" => ProtobufSaveReader.Read(data),
        ".sjson" or ".jsonc" => new SjsonSaveReader(data).Read(),
        ".es3" => Es3SaveReader.Read(data),
        ".sol" => new SolSaveReader(data).Read(),
        ".jsonl" or ".ndjson" => JsonSaveReader.ReadLines(data,SaveFormat.JsonLines),
        _ when UnityYamlSaveReader.Matches(data) => new UnityYamlSaveReader(data).Read(),
        _ when SolSaveReader.HasMagic(data) => new SolSaveReader(data).Read(),
        _ => null
    };

    static SaveLayout TryParse(SaveFormat format, Func<SaveLayout> parse)
    {
        try { return parse(); }
        catch (InvalidDataException error) { return SaveLayout.ReadOnly(format, error.Message); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or DecoderFallbackException
            or OverflowException or ArgumentException)
        {
            return SaveLayout.ReadOnly(format, "只读（文本编码、格式结构或长度不受支持）。");
        }
    }

    internal static bool HasUtf16Bom(ReadOnlySpan<byte> b) => b is [0xff, 0xfe, ..] or [0xfe, 0xff, ..];

    internal static SaveLayout ReadUtf16(byte[] bytes, string extension)
    {
        if (TryDecodeUtf16Json(bytes, extension, out var plain, out var encoding, out var bom))
        {
            var json = TryParse(SaveFormat.Json, () => JsonSaveReader.Read(plain, SaveFormat.Json,
                changed => WrapUtf16(changed, encoding!, bom)));
            if (json.Payload.Length != 0 || extension == ".json" || Utf8.GetString(plain).TrimStart().StartsWith('{'))
                return json;
        }
        if (extension == ".json") throw new InvalidDataException("UTF-16 JSON 结构无效。");
        return TextSaveReader.Read(bytes, SaveFormat.Ini);
    }

    static bool TryDecodeUtf16Json(byte[] bytes, string extension, out byte[] utf8Bytes, out Encoding? encoding, out bool hadBom)
    {
        utf8Bytes = [];
        encoding = null;
        hadBom = false;
        if (extension is ".ini" or ".cfg" or ".tres" or ".tscn" or ".xml" or ".plist")
            return false;
        if (bytes.Length < 4 || bytes.Length % 2 != 0)
            return false;
        // Reject UTF-32 BOMs
        if (bytes is [0xFF, 0xFE, 0x00, 0x00, ..] or [0x00, 0x00, 0xFE, 0xFF, ..])
            return false;

        int bomLen = 0;
        if (bytes is [0xFF, 0xFE, ..])
        {
            encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            bomLen = 2;
            hadBom = true;
        }
        else if (bytes is [0xFE, 0xFF, ..])
        {
            encoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
            bomLen = 2;
            hadBom = true;
        }
        else if (bytes[0] is (byte)'{' or (byte)'[' && bytes[1] == 0)
        {
            encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
        }
        else
        {
            return false;
        }

        try
        {
            string text = encoding.GetString(bytes, bomLen, bytes.Length - bomLen);
            ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();
            if (trimmed.IsEmpty || trimmed[0] is not ('{' or '['))
                return false;
            utf8Bytes = Utf8.GetBytes(text);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    static byte[] WrapUtf16(byte[] editedUtf8, Encoding encoding, bool hadBom)
    {
        string text = Utf8.GetString(editedUtf8);
        byte[] body = encoding.GetBytes(text);
        if (!hadBom) return body;
        byte[] preamble = encoding.GetPreamble();
        var merged = new byte[preamble.Length + body.Length];
        preamble.CopyTo(merged, 0);
        body.CopyTo(merged, preamble.Length);
        return merged;
    }

    static byte[] WrapBase64(byte[] original, int start, int end, byte[] changed, bool lineBreaks = false)
    {
        string b64 = Convert.ToBase64String(changed);
        if (lineBreaks)
        {
            string body = Utf8.GetString(original.AsSpan(start, end-start));
            var wrapped = new StringBuilder();
            int src = 0, pos = 0;
            while (src < body.Length && pos < b64.Length)
            {
                int row = src;
                while (src < body.Length && body[src] is not ('\r' or '\n')) src++;
                int take = Math.Min(src-row, b64.Length-pos);
                wrapped.Append(b64, pos, take);
                pos += take;
                int separator = src;
                while (src < body.Length && body[src] is '\r' or '\n') src++;
                if (separator < src && pos < b64.Length) wrapped.Append(body[separator..src]);
            }
            wrapped.Append(b64, pos, b64.Length-pos);
            b64 = wrapped.ToString();
        }
        byte[] encoded = Utf8.GetBytes(b64);
        var result = new byte[start + encoded.Length + original.Length - end];
        original.AsSpan(0, start).CopyTo(result);
        encoded.CopyTo(result.AsSpan(start));
        original.AsSpan(end).CopyTo(result.AsSpan(start + encoded.Length));
        return result;
    }
}

internal static class SavePaths
{
    internal static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string Normalize(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full)!;
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.AsSpan(root.Length).Contains(':')
            || OperatingSystem.IsWindows() && new DriveInfo(root).DriveType == DriveType.Network)
            throw new InvalidDataException("存档只支持本地普通文件路径。");
        var parts = full.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (OperatingSystem.IsWindows() && parts.Any(IsWindowsDevice))
            throw new InvalidDataException("存档只支持本地普通文件路径。");
        if (parts.Any(IsProtectedName) || IsBlockedSteamPath(parts))
            throw new InvalidDataException("不读取或修改 Steam 云同步与账号配置路径。");
        return full;
    }

    static bool IsBlockedSteamPath(string[] parts)
    {
        for (int i = 0; i + 1 < parts.Length; i++)
        {
            if (!parts[i].Equals("steam", StringComparison.OrdinalIgnoreCase)) continue;
            if (parts[i + 1].Equals("config", StringComparison.OrdinalIgnoreCase)) return true;
            if (parts[i + 1].Equals("userdata", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedSteamCloudGameSavePath(parts, i + 1)) return true;
            }
        }
        return false;
    }

    // Permit real game save payloads inside Steam\userdata\<numericUid>\<gameAppId>\remote|local,
    // while keeping Steam client config, AppID 7/760 client metadata, and all .vdf control files blocked.
    static bool IsAllowedSteamCloudGameSavePath(string[] parts, int userdataIndex)
    {
        if (userdataIndex + 3 >= parts.Length) return false;
        string accountId = parts[userdataIndex + 1];
        string appId = parts[userdataIndex + 2];
        string scope = parts[userdataIndex + 3];
        if (accountId.Length is < 1 or > 12 || !accountId.All(char.IsAsciiDigit)) return false;
        if (appId.Length is < 2 or > 10 || !appId.All(char.IsAsciiDigit) || appId is "7" or "760") return false;
        if (!scope.Equals("remote", StringComparison.OrdinalIgnoreCase)
            && !scope.Equals("local", StringComparison.OrdinalIgnoreCase))
            return false;
        string leaf = parts[^1];
        if (leaf.TrimEnd('.', ' ').EndsWith(".vdf", StringComparison.OrdinalIgnoreCase)
            || leaf.Contains(".vdf.", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    static readonly HashSet<string> ClientMetadata = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam_autocloud.vdf", "remotecache.vdf", "localconfig.vdf", "loginusers.vdf",
        "config.vdf", "libraryfolders.vdf", "shortcuts.vdf", "sharedconfig.vdf",
        "appinfo.vdf", "packageinfo.vdf", "steamapps.vdf", "serverbrowser.vdf",
        "usermappedconfig.vdf", "installscript.vdf", "steamcontroller.vdf"
    };

    internal static bool IsProtectedName(string name)
    {
        string clean = name.TrimEnd('.', ' ');
        if (ClientMetadata.Contains(clean)) return true;
        return clean.Contains(".vdf.", StringComparison.OrdinalIgnoreCase)
            && ClientMetadata.Contains(clean[..(clean.IndexOf(".vdf.", StringComparison.OrdinalIgnoreCase) + 4)]);
    }

    static bool IsWindowsDevice(string pathPart)
    {
        int dot = pathPart.IndexOf('.');
        string name = (dot < 0 ? pathPart : pathPart[..dot]).Trim().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || name.Length == 4 && name[..3] is "COM" or "LPT" && name[3] is >= '1' and <= '9' or '¹' or '²' or '³';
    }

    internal static void CheckLinks(string path)
    {
        // Touch each path component only after its parent is known to be an ordinary directory.
        var components = new Stack<string>();
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            components.Push(current);
        while (components.TryPop(out string? current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("不跟随符号链接、联接或其它重解析点。");
            }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
        }
    }
}
