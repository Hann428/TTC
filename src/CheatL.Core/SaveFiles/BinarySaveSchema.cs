using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CheatL.Core.SaveFiles;

public enum BinaryFieldKind
{
    Byte,
    SByte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Float32,
    Float64
}

public sealed record BinaryScalarFieldSpec(
    string Id,
    string Label,
    int Offset,
    BinaryFieldKind Kind,
    SaveByteOrder Endian = SaveByteOrder.Little,
    double? Min = null,
    double? Max = null,
    string Note = "");

public sealed record BinaryArrayGroupSpec(
    string Id,
    string Label,
    int BaseOffset,
    int Count,
    int Stride,
    IReadOnlyList<BinaryScalarFieldSpec> Fields,
    int? NameOffset = null,
    int NameLength = 0,
    string NameEncoding = "utf-8",
    IReadOnlyList<string>? EntryNames = null,
    int? FilterByteOffset = null,
    byte? FilterByteEquals = null,
    int MaxEntries = 256);

/// <summary>
/// Cross-game generic declarative schema (.ttc-save.json) for inspecting and safely editing fixed-width
/// fields and repeating struct arrays inside custom binary save files. Supports SHA-256 backup, preview diff,
/// atomic write, readback verification, and 1-click rollback via <see cref="SaveBackupManager"/>.
/// </summary>
public sealed class BinarySaveSchema
{
    public const string CurrentSchemaVersion = "cheatl.binary_save_schema/1";
    const int MaxSchemaBytes = 512 * 1024;
    const int MaxTotalSlots = 12000;

    public BinarySaveSchema(
        string title,
        IReadOnlyList<BinaryScalarFieldSpec> scalars,
        IReadOnlyList<BinaryArrayGroupSpec>? arrays = null,
        string description = "",
        int? expectedFileSize = null,
        int? minFileSize = null,
        int? maxFileSize = null,
        SaveByteOrder defaultEndian = SaveByteOrder.Little,
        string filePattern = "")
    {
        Title = string.IsNullOrWhiteSpace(title) ? "二进制偏移模板" : title.Trim();
        Description = description ?? "";
        ExpectedFileSize = expectedFileSize;
        MinFileSize = minFileSize;
        MaxFileSize = maxFileSize;
        DefaultEndian = defaultEndian;
        FilePattern = filePattern ?? "";
        if (FilePattern.Length > 255 || FilePattern.Any(c => char.IsControl(c) || "<>:\"/\\|[];".Contains(c))
            || FilePattern is "." or ".." || FilePattern.EndsWith(' ') || FilePattern.EndsWith('.'))
            throw new InvalidDataException("filePattern 只接受单个文件名以及 * 或 ? 通配符。");
        Scalars = Array.AsReadOnly((scalars ?? []).ToArray());
        Arrays = Array.AsReadOnly((arrays ?? []).Select(g => g with
        {
            Fields = Array.AsReadOnly(g.Fields.ToArray()),
            EntryNames = g.EntryNames is null ? null : Array.AsReadOnly(g.EntryNames.ToArray())
        }).ToArray());
        ValidateDefinition();
    }

    public string Title { get; }
    public string Description { get; }
    public int? ExpectedFileSize { get; }
    public int? MinFileSize { get; }
    public int? MaxFileSize { get; }
    public SaveByteOrder DefaultEndian { get; }
    public string FilePattern { get; }
    public IReadOnlyList<BinaryScalarFieldSpec> Scalars { get; }
    public IReadOnlyList<BinaryArrayGroupSpec> Arrays { get; }

    public static BinarySaveSchema LoadFromFile(string path)
    {
        string normalized = SavePaths.Normalize(path);
        SavePaths.CheckLinks(normalized);
        using var stream = new FileStream(normalized, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length > MaxSchemaBytes) throw new InvalidDataException("结构模板文件超过 512 KiB 上限。");
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("读取期间模板长度已改变。");
        using var reader = new StreamReader(new MemoryStream(bytes), SaveFormatDetector.Utf8, detectEncodingFromByteOrderMarks: true);
        return ParseJson(reader.ReadToEnd());
    }

    public static BinarySaveSchema ParseJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("结构模板内容为空。");
        if (json.Length > MaxSchemaBytes || Encoding.UTF8.GetByteCount(json) > MaxSchemaBytes)
            throw new InvalidDataException("结构模板内容超过 512 KiB 上限。");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false
            });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("结构模板 JSON 格式无效或包含重复属性。", error);
        }
        using var docScope = doc;
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("结构模板根节点必须为 JSON 对象。");

        if (root.TryGetProperty("schema", out var version) &&
            (version.ValueKind != JsonValueKind.String || version.GetString() != CurrentSchemaVersion))
            throw new InvalidDataException("无法识别结构模板版本。");
        string title = ReadString(root, "title", "二进制结构模板");
        string desc = ReadString(root, "description", "");
        SaveByteOrder defaultEndian = ParseEndian(ReadString(root, "defaultEndian", "little"), SaveByteOrder.Little);
        int? expectedSize = ReadOptionalInt(root, "expectedFileSize");
        int? minSize = ReadOptionalInt(root, "minFileSize");
        int? maxSize = ReadOptionalInt(root, "maxFileSize");
        string filePattern = ReadString(root, "filePattern", "");

        var scalars = new List<BinaryScalarFieldSpec>();
        if (TryReadArray(root, "scalars", out var scalarsEl))
        {
            int idx = 0;
            foreach (var item in scalarsEl.EnumerateArray())
                scalars.Add(ParseField(item, $"field_{idx++}", defaultEndian));
        }

        var arrays = new List<BinaryArrayGroupSpec>();
        if (TryReadArray(root, "arrays", out var arraysEl))
        {
            int gIdx = 0;
            foreach (var arr in arraysEl.EnumerateArray())
            {
                if (arr.ValueKind != JsonValueKind.Object) throw new InvalidDataException("数组组定义必须为 JSON 对象。");
                string gId = ReadString(arr, "id", $"group_{gIdx++}");
                string gLabel = ReadString(arr, "label", gId);
                int baseOffset = ReadOffset(arr, "baseOffset");
                int count = ReadOffset(arr, "count");
                int stride = ReadOffset(arr, "stride");
                if (stride <= 0 || stride > 65536)
                    throw new InvalidDataException($"数组组 {gLabel} 的步长 stride 无效（{stride}）。");
                int? nameOff = arr.TryGetProperty("nameOffset", out _) ? ReadOffset(arr, "nameOffset") : null;
                int nameLen = arr.TryGetProperty("nameLength", out _) ? ReadOffset(arr, "nameLength") : 0;
                string nameEnc = ReadString(arr, "nameEncoding", "utf-8");
                int? filterOff = arr.TryGetProperty("filterByteOffset", out _) ? ReadOffset(arr, "filterByteOffset") : null;
                int? filterValue = ReadOptionalInt(arr, "filterByteEquals");
                if (filterValue is < 0 or > 255) throw new InvalidDataException("过滤字节值超出范围。");
                byte? filterEq = (byte?)filterValue;
                int maxEntries = arr.TryGetProperty("maxEntries", out _) ? ReadOffset(arr, "maxEntries") : 256;

                List<string>? entryNames = null;
                if (TryReadArray(arr, "entryNames", out var namesEl))
                {
                    entryNames = [];
                    foreach (var n in namesEl.EnumerateArray())
                        entryNames.Add(n.ValueKind == JsonValueKind.String ? n.GetString()! : throw new InvalidDataException("条目名必须是字符串。"));
                }

                var subFields = new List<BinaryScalarFieldSpec>();
                if (TryReadArray(arr, "fields", out var fieldsEl))
                {
                    int fIdx = 0;
                    foreach (var f in fieldsEl.EnumerateArray())
                        subFields.Add(ParseField(f, $"f_{fIdx++}", defaultEndian));
                }
                if (subFields.Count == 0) throw new InvalidDataException("数组组缺少字段。");

                arrays.Add(new BinaryArrayGroupSpec(
                    gId, gLabel, baseOffset, count, stride, subFields,
                    nameOff, nameLen, nameEnc, entryNames, filterOff, filterEq, maxEntries));
            }
        }

        if (scalars.Count == 0 && arrays.Count == 0)
            throw new InvalidDataException("结构模板中未定义任何标量字段或结构体数组。");

        return new BinarySaveSchema(title, scalars, arrays, desc, expectedSize, minSize, maxSize, defaultEndian, filePattern);
    }

    void ValidateDefinition()
    {
        if (ExpectedFileSize is < 0 || MinFileSize is < 0 || MaxFileSize is < 0 || MinFileSize > MaxFileSize
            || ExpectedFileSize < MinFileSize || ExpectedFileSize > MaxFileSize)
            throw new InvalidDataException("模板文件大小范围无效。");
        var rootIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int limit = ExpectedFileSize ?? MaxFileSize ?? int.MaxValue;
        foreach (var field in Scalars) ValidateField(field, limit, rootIds);
        foreach (var group in Arrays)
        {
            CheckId(group.Id, rootIds);
            if (group.Count is < 0 or > 4096 || group.Stride is <= 0 or > 65536 || group.BaseOffset < 0
                || (long)group.BaseOffset + (long)group.Count * group.Stride > limit || group.MaxEntries is < 1 or > 1024
                || group.NameLength is < 0 or > 128 || group.NameOffset is < 0
                || (long?)group.NameOffset + group.NameLength > group.Stride || (group.NameLength > 0 && !group.NameOffset.HasValue)
                || group.FilterByteOffset.HasValue != group.FilterByteEquals.HasValue
                || group.FilterByteOffset is < 0 || group.FilterByteOffset >= group.Stride)
                throw new InvalidDataException($"数组组 {group.Id} 的记录范围或过滤条件无效。");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in group.Fields) ValidateField(field, group.Stride, ids);
        }
    }

    static void CheckId(string id, HashSet<string> ids)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl) || !ids.Add(id))
            throw new InvalidDataException("字段或数组组的标识为空、重复或含控制字符。");
    }

    static void ValidateField(BinaryScalarFieldSpec field, int limit, HashSet<string> ids)
    {
        CheckId(field.Id, ids);
        if (!Enum.IsDefined(field.Kind) || !Enum.IsDefined(field.Endian) || field.Offset < 0
            || (long)field.Offset + SizeOf(field.Kind) > limit)
            throw new InvalidDataException($"字段 {field.Id} 的类型或字节范围无效。");
        if (field.Min is double min && !double.IsFinite(min) || field.Max is double max && !double.IsFinite(max)
            || field.Min > field.Max)
            throw new InvalidDataException($"字段 {field.Id} 的值域无效。");
    }

    public string ToJson()
    {
        var root = new JsonObject
        {
            ["schema"] = CurrentSchemaVersion,
            ["title"] = Title,
            ["description"] = Description,
            ["defaultEndian"] = DefaultEndian == SaveByteOrder.Big ? "big" : "little"
        };
        if (ExpectedFileSize.HasValue) root["expectedFileSize"] = ExpectedFileSize.Value;
        if (MinFileSize.HasValue) root["minFileSize"] = MinFileSize.Value;
        if (MaxFileSize.HasValue) root["maxFileSize"] = MaxFileSize.Value;
        if (!string.IsNullOrWhiteSpace(FilePattern)) root["filePattern"] = FilePattern;

        var scalarsArr = new JsonArray();
        foreach (var s in Scalars)
            scalarsArr.Add(SerializeField(s));
        root["scalars"] = scalarsArr;

        if (Arrays.Count > 0)
        {
            var arraysArr = new JsonArray();
            foreach (var a in Arrays)
            {
                var obj = new JsonObject
                {
                    ["id"] = a.Id,
                    ["label"] = a.Label,
                    ["baseOffset"] = $"0x{a.BaseOffset:X}",
                    ["count"] = a.Count,
                    ["stride"] = $"0x{a.Stride:X}",
                    ["maxEntries"] = a.MaxEntries
                };
                if (a.NameOffset.HasValue) obj["nameOffset"] = $"0x{a.NameOffset.Value:X}";
                if (a.NameLength > 0) obj["nameLength"] = a.NameLength;
                if (!string.IsNullOrWhiteSpace(a.NameEncoding)) obj["nameEncoding"] = a.NameEncoding;
                if (a.FilterByteOffset.HasValue) obj["filterByteOffset"] = $"0x{a.FilterByteOffset.Value:X}";
                if (a.FilterByteEquals.HasValue) obj["filterByteEquals"] = a.FilterByteEquals.Value;
                if (a.EntryNames is { Count: > 0 })
                {
                    var nArr = new JsonArray();
                    foreach (string n in a.EntryNames) nArr.Add(n);
                    obj["entryNames"] = nArr;
                }
                var fArr = new JsonArray();
                foreach (var f in a.Fields) fArr.Add(SerializeField(f));
                obj["fields"] = fArr;
                arraysArr.Add(obj);
            }
            root["arrays"] = arraysArr;
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public BinarySaveSchema WithAddedScalars(IEnumerable<BinaryScalarFieldSpec> additions)
    {
        var merged = new List<BinaryScalarFieldSpec>(Scalars);
        var usedIds = new HashSet<string>(Scalars.Select(s => s.Id).Concat(Arrays.Select(g => g.Id)), StringComparer.OrdinalIgnoreCase);
        foreach (var add in additions)
        {
            if (add.Offset < 0) continue;
            long end = (long)add.Offset + SizeOf(add.Kind);
            if (merged.Any(f => f.Offset < end && (long)f.Offset + SizeOf(f.Kind) > add.Offset)
                || Arrays.Any(g => IntersectsRecordField(g, add.Offset, end))) continue;
            string id = string.IsNullOrWhiteSpace(add.Id) ? $"off_0x{add.Offset:X}" : add.Id;
            while (!usedIds.Add(id)) id += "_";
            merged.Add(add with { Id = id });
        }
        return new BinarySaveSchema(Title, merged, Arrays, Description, ExpectedFileSize, MinFileSize, MaxFileSize, DefaultEndian, FilePattern);
    }

    // Only records touched by this suggestion can conflict, even for sparse repeated fields.
    static bool IntersectsRecordField(BinaryArrayGroupSpec group, int start, long end)
    {
        if (end <= group.BaseOffset) return false;
        long first = Math.Max(0, ((long)start - group.BaseOffset) / group.Stride);
        long last = Math.Min(group.Count - 1L, (end - 1 - group.BaseOffset) / group.Stride);
        for (long i = first; i <= last; i++)
        {
            long record = group.BaseOffset + i * group.Stride;
            if (group.Fields.Any(f => record + f.Offset < end && record + f.Offset + SizeOf(f.Kind) > start))
                return true;
        }
        return false;
    }

    public bool MatchesFile(string filePath, int byteLength)
    {
        return (FilePattern.Length != 0 || ExpectedFileSize.HasValue) && AcceptsFile(filePath, byteLength);
    }

    public bool AcceptsFile(string filePath, int byteLength) =>
        MatchesFileSize(byteLength) && (FilePattern.Length == 0 ||
            System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(FilePattern, Path.GetFileName(filePath), ignoreCase: true));

    /// <summary>
    /// Searches an optional user-installed schema folder (e.g. %LocalAppData%\CheatL\save-schemas) for a
    /// matching .ttc-save.json template. Always returns null when the folder is empty (clean install).
    /// </summary>
    public static BinarySaveSchema? TryFindMatchingSchema(string schemaDirectory, string filePath, int byteLength)
    {
        if (string.IsNullOrWhiteSpace(schemaDirectory) || !Directory.Exists(schemaDirectory)) return null;
        try
        {
            foreach (string file in Directory.EnumerateFiles(schemaDirectory, "*.ttc-save.json").Take(64))
            {
                try
                {
                    var schema = LoadFromFile(file);
                    if (schema.MatchesFile(filePath, byteLength)) return schema;
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    public static BinarySaveSchema FromScalarSpecs(string title, IEnumerable<BinaryScalarFieldSpec> scalars, int? expectedFileSize = null)
        => new BinarySaveSchema(title, [], [], "由对比或数值定位生成的通用二进制结构模板", expectedFileSize).WithAddedScalars(scalars);

    internal static bool TryGetVerifiedCompressedPayload(
        SaveDocument document,
        out byte[] payload,
        out Func<byte[], byte[]> wrap,
        out string envelopeTag)
    {
        payload = [];
        wrap = static bytes => bytes;
        envelopeTag = "";
        if (document.Format != SaveFormat.Compressed
            || document.Layout.VerifiedEnvelopeWrap is not { } envelopeWrap
            || document.BinaryInspection is not { Streams.Count: 1 }
            || document.BinaryInspection.Streams[0].Payload is not { Length: > 0 } inner)
            return false;
        payload = inner;
        wrap = envelopeWrap;
        envelopeTag = string.IsNullOrWhiteSpace(document.BinaryInspection.Streams[0].Tag)
            ? "Compressed"
            : document.BinaryInspection.Streams[0].Tag;
        return true;
    }

    public static bool SupportsBinarySchema(SaveDocument document) =>
        document.Format == SaveFormat.Unknown || TryGetVerifiedCompressedPayload(document, out _, out _, out _);

    public static int TargetByteLength(SaveDocument document) =>
        TryGetVerifiedCompressedPayload(document, out byte[] inner, out _, out _) ? inner.Length : document.ByteLength;

    /// <summary>
    /// Cross-game generic locator for raw binary saves and verified whole-file compressed binary saves
    /// (GZip / Zlib / Deflate / Zip / Zstd / checksummed LZ4):
    /// - 1 value: finds exact Int32 (or Int16 when no Int32 hits) occurrences in the target payload.
    /// - 2+ values: finds tight Byte/Int16/Int32 clusters within <paramref name="windowBytes"/> so a user
    ///   entering 2–4 visible game numbers (e.g. HP, MP, Strength) gets direct editable offsets without a template.
    /// </summary>
    public static IReadOnlyList<BinaryScalarFieldSpec> FindValueSpecs(
        SaveDocument document,
        IReadOnlyList<long> values,
        int windowBytes = 64,
        SaveByteOrder endian = SaveByteOrder.Little,
        int maxResults = 32)
    {
        byte[] target = TryGetVerifiedCompressedPayload(document, out byte[] inner, out _, out _)
            ? inner
            : document.Snapshot.Bytes;
        return FindValueSpecsInBytes(target, values, windowBytes, endian, maxResults);
    }

    /// <summary>
    /// Locates exact integer or decimal Float32 scalar values in a raw or verified compressed binary save.
    /// Integer-only inputs delegate to <see cref="FindValueSpecs"/> (preserving cluster matching);
    /// a single decimal value (e.g. "709.8") scans aligned/unaligned IEEE-754 Float32 values within tight display precision.
    /// </summary>
    public static IReadOnlyList<BinaryScalarFieldSpec> FindTokenSpecs(
        SaveDocument document,
        string rawInput,
        int windowBytes = 64,
        SaveByteOrder endian = SaveByteOrder.Little,
        int maxResults = 32)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return [];
        var parts = rawInput.Split([' ', ',', ';', '，', '；', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return [];
        bool allIntegers = true;
        var ints = new List<long>(parts.Length);
        foreach (string p in parts)
        {
            if (long.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                ints.Add(v);
            else { allIntegers = false; break; }
        }
        if (allIntegers)
            return FindValueSpecs(document, ints, windowBytes, endian, maxResults);

        if (parts.Length == 1
            && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float targetFloat)
            && float.IsFinite(targetFloat))
        {
            byte[] bytes = TryGetVerifiedCompressedPayload(document, out byte[] inner, out _, out _)
                ? inner
                : document.Snapshot.Bytes;
            bool big = endian == SaveByteOrder.Big;
            int cap = Math.Clamp(maxResults, 1, 64);
            int dot = parts[0].IndexOf('.');
            int decimals = dot >= 0 ? Math.Clamp(parts[0].Length - dot - 1, 1, 5) : 1;
            float tol = MathF.Max(MathF.Pow(10f, -decimals) * 0.55f, MathF.Abs(targetFloat) * 1e-5f);
            var hits = new List<BinaryScalarFieldSpec>();
            for (int i = 0; i + 4 <= bytes.Length && hits.Count < cap; i++)
            {
                float cur = big
                    ? BinaryPrimitives.ReadSingleBigEndian(bytes.AsSpan(i, 4))
                    : BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i, 4));
                if (float.IsFinite(cur) && MathF.Abs(cur - targetFloat) <= tol)
                    hits.Add(new($"val_0x{i:X}_f32", $"数值 {parts[0]} (+0x{i:X} · Float32)", i, BinaryFieldKind.Float32, endian));
            }
            return hits;
        }
        throw new FormatException($"无法解析数值「{rawInput}」，请输入逗号/空格分隔的整数，或单个小数（如 709.8）。");
    }

    public static IReadOnlyList<BinaryScalarFieldSpec> FindValueSpecsInBytes(
        byte[] bytes,
        IReadOnlyList<long> values,
        int windowBytes = 64,
        SaveByteOrder endian = SaveByteOrder.Little,
        int maxResults = 32)
    {
        if (bytes.Length == 0 || values.Count == 0) return [];
        bool big = endian == SaveByteOrder.Big;
        int cap = Math.Clamp(maxResults, 1, 64);

        if (values.Count == 1)
        {
            long target = values[0];
            var found = new List<BinaryScalarFieldSpec>();
            if (target is >= int.MinValue and <= int.MaxValue)
            {
                int v32 = (int)target;
                for (int i = 0; i + 4 <= bytes.Length && found.Count < cap; i++)
                {
                    int cur = big ? BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(i, 4))
                        : BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i, 4));
                    if (cur == v32)
                        found.Add(new($"val_0x{i:X}_i32", $"数值 {target} (+0x{i:X} · Int32)", i, BinaryFieldKind.Int32, endian));
                }
            }
            if (found.Count == 0 && target is >= short.MinValue and <= short.MaxValue)
            {
                short v16 = (short)target;
                for (int i = 0; i + 2 <= bytes.Length && found.Count < cap; i++)
                {
                    short cur = big ? BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(i, 2))
                        : BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i, 2));
                    if (cur == v16)
                        found.Add(new($"val_0x{i:X}_i16", $"数值 {target} (+0x{i:X} · Int16)", i, BinaryFieldKind.Int16, endian));
                }
            }
            return found;
        }

        // 2+ values: anchor on the highest-discriminative value (largest absolute magnitude, preferring >=256)
        static ulong UnsignedMagnitude(long v) => v < 0 ? unchecked((ulong)(-v)) : (ulong)v;
        int anchorIdx = 0;
        for (int k = 1; k < values.Count; k++)
        {
            if (UnsignedMagnitude(values[k]) > UnsignedMagnitude(values[anchorIdx])) anchorIdx = k;
        }

        List<(int Offset, BinaryFieldKind Kind)> FindOccurrences(long v, int start, int end, int limit)
        {
            var hits = new List<(int, BinaryFieldKind)>();
            int lo = Math.Max(0, start);
            int hi = Math.Min(bytes.Length, end);
            if (v is >= int.MinValue and <= int.MaxValue)
            {
                int v32 = (int)v;
                for (int i = lo; i + 4 <= hi && hits.Count < limit; i++)
                {
                    int cur = big ? BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(i, 4))
                        : BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i, 4));
                    if (cur == v32) hits.Add((i, BinaryFieldKind.Int32));
                }
            }
            if (v is >= short.MinValue and <= short.MaxValue)
            {
                short v16 = (short)v;
                for (int i = lo; i + 2 <= hi && hits.Count < limit; i++)
                {
                    short cur = big ? BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(i, 2))
                        : BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i, 2));
                    if (cur == v16 && !hits.Any(h => h.Item1 == i)) hits.Add((i, BinaryFieldKind.Int16));
                }
            }
            if (v is >= 0 and <= 255)
            {
                byte v8 = (byte)v;
                for (int i = lo; i < hi && hits.Count < limit; i++)
                {
                    if (bytes[i] == v8 && !hits.Any(h => h.Item1 == i)) hits.Add((i, BinaryFieldKind.Byte));
                }
            }
            return hits;
        }

        var anchors = FindOccurrences(values[anchorIdx], 0, bytes.Length, 4096);
        int win = Math.Clamp(windowBytes, 16, 256);
        var bestClusters = new List<(int Span, List<(int Offset, BinaryFieldKind Kind, long Val)> Items)>();

        foreach (var (aOff, aKind) in anchors)
        {
            int wStart = Math.Max(0, aOff - win);
            int wEnd = Math.Min(bytes.Length, aOff + win);
            var matched = new List<(int Offset, BinaryFieldKind Kind, long Val)> { (aOff, aKind, values[anchorIdx]) };
            bool allFound = true;

            for (int k = 0; k < values.Count; k++)
            {
                if (k == anchorIdx) continue;
                var localHits = FindOccurrences(values[k], wStart, wEnd, 64)
                    .Where(h =>
                    {
                        int hEnd = h.Offset + SizeOf(h.Kind);
                        return !matched.Any(m => h.Offset < m.Offset + SizeOf(m.Kind) && m.Offset < hEnd);
                    })
                    .OrderBy(h => Math.Abs(h.Offset - aOff))
                    .ToList();
                if (localHits.Count == 0) { allFound = false; break; }
                matched.Add((localHits[0].Offset, localHits[0].Kind, values[k]));
            }
            if (!allFound) continue;

            int minOff = matched.Min(m => m.Offset);
            int maxOff = matched.Max(m => m.Offset);
            int span = maxOff - minOff;
            if (span <= win)
                bestClusters.Add((span, matched.OrderBy(m => m.Offset).ToList()));
            if (bestClusters.Count >= 64) break;
        }

        var result = new List<BinaryScalarFieldSpec>();
        var seen = new HashSet<(int, BinaryFieldKind)>();
        int clusterNo = 0;
        foreach (var cluster in bestClusters.OrderBy(c => c.Span).Take(4))
        {
            clusterNo++;
            foreach (var item in cluster.Items)
            {
                if (result.Count >= cap || !seen.Add((item.Offset, item.Kind))) continue;
                result.Add(new BinaryScalarFieldSpec(
                    $"clu{clusterNo}_0x{item.Offset:X}_{item.Kind}",
                    $"簇#{clusterNo} 数值 {item.Val} (+0x{item.Offset:X})",
                    item.Offset, item.Kind, endian));
            }
        }
        return result;
    }

    public SaveDocument ApplyTo(SaveDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (TryGetVerifiedCompressedPayload(document, out byte[] inner, out Func<byte[], byte[]> wrap, out string envelopeTag))
        {
            if (!AcceptsFile(document.FilePath, inner.Length))
                throw new InvalidDataException("存档文件名或解压后长度与模板不匹配。");
            var innerLayout = BuildLayout(inner);
            string className = $"{envelopeTag} · {innerLayout.ClassName}";
            var wrappedLayout = innerLayout with
            {
                Format = SaveFormat.Compressed,
                ClassName = className,
                Wrap = wrap,
                VerifiedEnvelopeWrap = wrap,
                BinaryInspection = document.BinaryInspection,
                Reparse = replacement => ReparseCompressed(replacement, document.FilePath, className),
            };
            return new SaveDocument(document.FilePath, document.Snapshot, wrappedLayout);
        }
        if (!AcceptsFile(document.FilePath, document.ByteLength))
            throw new InvalidDataException("存档文件名或长度与模板不匹配。");
        var layout = BuildLayout(document.Snapshot.Bytes);
        return new SaveDocument(document.FilePath, document.Snapshot, layout);
    }

    SaveLayout ReparseCompressed(byte[] replacement, string filePath, string className)
    {
        var envelope = CompressedSaveReader.Read(replacement, filePath);
        if (envelope.BinaryInspection is not { Streams.Count: 1 }
            || envelope.BinaryInspection.Streams[0].Payload is not { Length: > 0 } inner)
            throw new InvalidDataException("重压缩后的二进制存档无法通过封装校验。");
        return BuildLayout(inner) with
        {
            Format = SaveFormat.Compressed,
            ClassName = className,
            BinaryInspection = envelope.BinaryInspection,
        };
    }

    public static SaveDocument OpenWithSchema(string path, BinarySaveSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        var baseDoc = SaveFormatDetector.Open(path);
        return schema.ApplyTo(baseDoc);
    }

    public bool MatchesFileSize(int length)
    {
        if (ExpectedFileSize.HasValue && length != ExpectedFileSize.Value) return false;
        if (MinFileSize.HasValue && length < MinFileSize.Value) return false;
        if (MaxFileSize.HasValue && length > MaxFileSize.Value) return false;
        return true;
    }

    internal SaveLayout BuildLayout(byte[] bytes)
    {
        if (ExpectedFileSize.HasValue && bytes.Length != ExpectedFileSize.Value)
            throw new InvalidDataException($"当前文件长度 {bytes.Length:N0} B，与模板要求长度 {ExpectedFileSize.Value:N0} B 不符（请确认选对了对应存档文件）。");
        if (MinFileSize.HasValue && bytes.Length < MinFileSize.Value)
            throw new InvalidDataException($"当前文件长度 {bytes.Length:N0} B 小于模板最小长度 {MinFileSize.Value:N0} B。");
        if (MaxFileSize.HasValue && bytes.Length > MaxFileSize.Value)
            throw new InvalidDataException($"当前文件长度 {bytes.Length:N0} B 超过模板最大长度 {MaxFileSize.Value:N0} B。");

        if (Scalars.Any(f => (long)f.Offset + SizeOf(f.Kind) > bytes.Length)
            || Arrays.Any(g => (long)g.BaseOffset + (long)g.Count * g.Stride > bytes.Length))
            throw new InvalidDataException("模板声明的字节范围超出当前存档。");

        // Validate even filtered records and records beyond the UI display limit. Each byte can be
        // claimed only once, so work is bounded by the size of the already bounded file.
        var claimed = new System.Collections.BitArray(bytes.Length);
        void Claim(int start, int size)
        {
            for (int i = start; i < start + size; i++)
            {
                if (claimed[i]) throw new InvalidDataException("模板中的可写字段范围重叠。");
                claimed[i] = true;
            }
        }
        foreach (var field in Scalars) Claim(field.Offset, SizeOf(field.Kind));
        foreach (var group in Arrays)
        {
            for (int i = 0; i < group.Count; i++)
            {
                int record = group.BaseOffset + i * group.Stride;
                foreach (var field in group.Fields) Claim(record + field.Offset, SizeOf(field.Kind));
            }
        }
        var tree = new SaveTree(SaveFormat.Unknown, bytes);
        var rootNodes = new List<SaveFieldNode>();
        int totalSlots = 0;

        if (Scalars.Count > 0)
        {
            var scalarNodes = new List<SaveFieldNode>();
            foreach (var spec in Scalars)
            {
                if (totalSlots >= MaxTotalSlots) break;
                int size = SizeOf(spec.Kind);
                string path = SaveTree.Path("/binary", spec.Id);
                string raw = Decode(bytes, spec.Offset, spec.Kind, spec.Endian);
                string label = string.IsNullOrWhiteSpace(spec.Label) ? $"+0x{spec.Offset:X}" : spec.Label;
                var localSpec = spec;
                scalarNodes.Add(tree.Leaf(
                    path, label, FormatTypeLabel(spec.Kind, spec.Endian), raw,
                    value => Encode(value, localSpec.Kind, localSpec.Endian, localSpec.Min, localSpec.Max),
                    spec.Offset, size));
                totalSlots++;
            }
            if (scalarNodes.Count > 0)
                rootNodes.Add(tree.Branch("/binary", $"{Title}（标量）", "二进制标量", scalarNodes));
        }

        foreach (var group in Arrays)
        {
            if (totalSlots >= MaxTotalSlots) break;
            string groupPath = SaveTree.Path("/binary", group.Id);
            var entryNodes = new List<SaveFieldNode>();
            int emitted = 0;

            for (int i = 0; i < group.Count && emitted < group.MaxEntries && totalSlots < MaxTotalSlots; i++)
            {
                int entryBase = group.BaseOffset + i * group.Stride;

                if (group.FilterByteOffset.HasValue && group.FilterByteEquals.HasValue)
                {
                    int fOff = entryBase + group.FilterByteOffset.Value;
                    if (fOff < 0 || fOff >= bytes.Length || bytes[fOff] != group.FilterByteEquals.Value)
                        continue;
                }

                string entryName = ResolveEntryName(bytes, group, entryBase, i);
                string entryKey = string.IsNullOrWhiteSpace(entryName) ? $"#{i}" : $"#{i} {entryName}";
                string entryPath = SaveTree.Path(groupPath, $"{i:D4}");
                var fieldNodes = new List<SaveFieldNode>();

                foreach (var f in group.Fields)
                {
                    if (totalSlots >= MaxTotalSlots) break;
                    int absOff = entryBase + f.Offset;
                    int size = SizeOf(f.Kind);
                    string fPath = SaveTree.Path(entryPath, f.Id);
                    string raw = Decode(bytes, absOff, f.Kind, f.Endian);
                    string display = string.IsNullOrWhiteSpace(entryName)
                        ? $"{group.Label} #{i} · {f.Label}"
                        : $"{entryName} · {f.Label}";
                    var localF = f;
                    fieldNodes.Add(tree.Leaf(
                        fPath, display, FormatTypeLabel(f.Kind, f.Endian), raw,
                        value => Encode(value, localF.Kind, localF.Endian, localF.Min, localF.Max),
                        absOff, size));
                    totalSlots++;
                }

                if (fieldNodes.Count > 0)
                {
                    entryNodes.Add(tree.Branch(entryPath, entryKey, $"{group.Label}条目", fieldNodes));
                    emitted++;
                }
            }

            if (entryNodes.Count > 0)
                rootNodes.Add(tree.Branch(groupPath, $"{group.Label}（{entryNodes.Count} 项）", "二进制数组", entryNodes));
        }

        if (totalSlots == 0)
            throw new InvalidDataException("模板在当前文件范围内未匹配到任何有效偏移字段（请核对文件长度或过滤条件）。");

        var layout = tree.Finish(rootNodes, $"二进制模板 · {Title}");
        return layout with { Reparse = BuildLayout };
    }

    public static BinaryFieldKind FromSaveScalarType(SaveScalarType type) => type switch
    {
        SaveScalarType.Int16 => BinaryFieldKind.Int16,
        SaveScalarType.Int64 => BinaryFieldKind.Int64,
        SaveScalarType.Float32 => BinaryFieldKind.Float32,
        _ => BinaryFieldKind.Int32
    };

    public static int SizeOf(BinaryFieldKind kind) => kind switch
    {
        BinaryFieldKind.Byte or BinaryFieldKind.SByte => 1,
        BinaryFieldKind.Int16 or BinaryFieldKind.UInt16 => 2,
        BinaryFieldKind.Int32 or BinaryFieldKind.UInt32 or BinaryFieldKind.Float32 => 4,
        BinaryFieldKind.Int64 or BinaryFieldKind.UInt64 or BinaryFieldKind.Float64 => 8,
        _ => 4
    };

    static string FormatTypeLabel(BinaryFieldKind kind, SaveByteOrder endian) =>
        SizeOf(kind) == 1 || endian == SaveByteOrder.Little ? kind.ToString() : $"{kind} (BE)";

    static string Decode(byte[] bytes, int offset, BinaryFieldKind kind, SaveByteOrder endian)
    {
        var span = bytes.AsSpan(offset, SizeOf(kind));
        bool big = endian == SaveByteOrder.Big;
        return kind switch
        {
            BinaryFieldKind.Byte => span[0].ToString(CultureInfo.InvariantCulture),
            BinaryFieldKind.SByte => unchecked((sbyte)span[0]).ToString(CultureInfo.InvariantCulture),
            BinaryFieldKind.Int16 => (big ? BinaryPrimitives.ReadInt16BigEndian(span) : BinaryPrimitives.ReadInt16LittleEndian(span)).ToString(CultureInfo.InvariantCulture),
            BinaryFieldKind.UInt16 => (big ? BinaryPrimitives.ReadUInt16BigEndian(span) : BinaryPrimitives.ReadUInt16LittleEndian(span)).ToString(CultureInfo.InvariantCulture),
            BinaryFieldKind.Int32 => (big ? BinaryPrimitives.ReadInt32BigEndian(span) : BinaryPrimitives.ReadInt32LittleEndian(span)).ToString(CultureInfo.InvariantCulture),
            BinaryFieldKind.UInt32 => (big ? BinaryPrimitives.ReadUInt32BigEndian(span) : BinaryPrimitives.ReadUInt32LittleEndian(span)).ToString(CultureInfo.InvariantCulture),
            BinaryFieldKind.Int64 => (big ? BinaryPrimitives.ReadInt64BigEndian(span) : BinaryPrimitives.ReadInt64LittleEndian(span)).ToString(CultureInfo.InvariantCulture),
            BinaryFieldKind.UInt64 => (big ? BinaryPrimitives.ReadUInt64BigEndian(span) : BinaryPrimitives.ReadUInt64LittleEndian(span)).ToString(CultureInfo.InvariantCulture),
            BinaryFieldKind.Float32 => FiniteText(big ? BinaryPrimitives.ReadSingleBigEndian(span) : BinaryPrimitives.ReadSingleLittleEndian(span), "G9"),
            BinaryFieldKind.Float64 => FiniteText(big ? BinaryPrimitives.ReadDoubleBigEndian(span) : BinaryPrimitives.ReadDoubleLittleEndian(span), "G17"),
            _ => "0"
        };
    }

    static string FiniteText(double value, string format) => double.IsFinite(value)
        ? value.ToString(format, CultureInfo.InvariantCulture)
        : throw new InvalidDataException("模板字段的存档原值不是有限浮点数。");

    static (string Normalized, byte[] Encoded) Encode(string input, BinaryFieldKind kind, SaveByteOrder endian, double? min, double? max)
    {
        string trimmed = input.Trim();
        bool big = endian == SaveByteOrder.Big;
        byte[] buf = new byte[SizeOf(kind)];

        void CheckRange(double v)
        {
            if (min.HasValue && v < min.Value)
                throw new ArgumentException($"输入值 {v} 小于允许下限 {min.Value}。");
            if (max.HasValue && v > max.Value)
                throw new ArgumentException($"输入值 {v} 超过允许上限 {max.Value}。");
        }

        switch (kind)
        {
            case BinaryFieldKind.Byte:
                if (!byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte b))
                    throw new ArgumentException("请输入 0–255 的无符号整数。");
                CheckRange(b);
                buf[0] = b;
                return (b.ToString(CultureInfo.InvariantCulture), buf);
            case BinaryFieldKind.SByte:
                if (!sbyte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out sbyte sb))
                    throw new ArgumentException("请输入 -128–127 的有符号整数。");
                CheckRange(sb);
                buf[0] = unchecked((byte)sb);
                return (sb.ToString(CultureInfo.InvariantCulture), buf);
            case BinaryFieldKind.Int16:
                if (!short.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out short i16))
                    throw new ArgumentException("请输入有效的 Int16 整数。");
                CheckRange(i16);
                if (big) BinaryPrimitives.WriteInt16BigEndian(buf, i16); else BinaryPrimitives.WriteInt16LittleEndian(buf, i16);
                return (i16.ToString(CultureInfo.InvariantCulture), buf);
            case BinaryFieldKind.UInt16:
                if (!ushort.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort u16))
                    throw new ArgumentException("请输入有效的 UInt16 整数。");
                CheckRange(u16);
                if (big) BinaryPrimitives.WriteUInt16BigEndian(buf, u16); else BinaryPrimitives.WriteUInt16LittleEndian(buf, u16);
                return (u16.ToString(CultureInfo.InvariantCulture), buf);
            case BinaryFieldKind.Int32:
                if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i32))
                    throw new ArgumentException("请输入有效的 Int32 整数。");
                CheckRange(i32);
                if (big) BinaryPrimitives.WriteInt32BigEndian(buf, i32); else BinaryPrimitives.WriteInt32LittleEndian(buf, i32);
                return (i32.ToString(CultureInfo.InvariantCulture), buf);
            case BinaryFieldKind.UInt32:
                if (!uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint u32))
                    throw new ArgumentException("请输入有效的 UInt32 整数。");
                CheckRange(u32);
                if (big) BinaryPrimitives.WriteUInt32BigEndian(buf, u32); else BinaryPrimitives.WriteUInt32LittleEndian(buf, u32);
                return (u32.ToString(CultureInfo.InvariantCulture), buf);
            case BinaryFieldKind.Int64:
                if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64))
                    throw new ArgumentException("请输入有效的 Int64 整数。");
                // Comparing a long as a double loses the low bits immediately above 2^53.
                const double pastInt64 = 9223372036854775808d;
                if (min is double lo && (lo >= pastInt64 || lo > long.MinValue && i64 < (long)Math.Ceiling(lo))
                    || max is double hi && (hi < long.MinValue || hi < pastInt64 && i64 > (long)Math.Floor(hi)))
                    throw new ArgumentException("Int64 目标超出模板允许范围。");
                if (big) BinaryPrimitives.WriteInt64BigEndian(buf, i64); else BinaryPrimitives.WriteInt64LittleEndian(buf, i64);
                return (i64.ToString(CultureInfo.InvariantCulture), buf);
            case BinaryFieldKind.UInt64:
                if (!ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong u64))
                    throw new ArgumentException("请输入有效的 UInt64 无符号整数。");
                const double pastUInt64 = 18446744073709551616d;
                if (min is double uLo && (uLo >= pastUInt64 || uLo > 0d && u64 < (ulong)Math.Ceiling(uLo))
                    || max is double uHi && (uHi < 0d || uHi < pastUInt64 && u64 > (ulong)Math.Floor(uHi)))
                    throw new ArgumentException("UInt64 目标超出模板允许范围。");
                if (big) BinaryPrimitives.WriteUInt64BigEndian(buf, u64); else BinaryPrimitives.WriteUInt64LittleEndian(buf, u64);
                return (u64.ToString(CultureInfo.InvariantCulture), buf);
            case BinaryFieldKind.Float32:
                if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float f32) || !float.IsFinite(f32))
                    throw new ArgumentException("请输入有效的有限 Float32 数值。");
                CheckRange(f32);
                if (big) BinaryPrimitives.WriteSingleBigEndian(buf, f32); else BinaryPrimitives.WriteSingleLittleEndian(buf, f32);
                return (f32.ToString("G9", CultureInfo.InvariantCulture), buf);
            case BinaryFieldKind.Float64:
                if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double f64) || !double.IsFinite(f64))
                    throw new ArgumentException("请输入有效的有限 Float64 数值。");
                CheckRange(f64);
                if (big) BinaryPrimitives.WriteDoubleBigEndian(buf, f64); else BinaryPrimitives.WriteDoubleLittleEndian(buf, f64);
                return (f64.ToString("G17", CultureInfo.InvariantCulture), buf);
            default:
                throw new ArgumentException("不支持的二进制字段类型。");
        }
    }

    static string ResolveEntryName(byte[] bytes, BinaryArrayGroupSpec group, int entryBase, int index)
    {
        static string CleanName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if (!char.IsControl(c)) sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        if (group.EntryNames is { Count: > 0 } && index < group.EntryNames.Count && !string.IsNullOrWhiteSpace(group.EntryNames[index]))
            return CleanName(group.EntryNames[index]);
        if (group.NameOffset.HasValue && group.NameLength > 0)
        {
            int off = entryBase + group.NameOffset.Value;
            if (off >= 0 && off + group.NameLength <= bytes.Length)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                Encoding enc;
                try { enc = Encoding.GetEncoding(string.IsNullOrWhiteSpace(group.NameEncoding) ? "utf-8" : group.NameEncoding); }
                catch { enc = Encoding.UTF8; }

                var slice = bytes.AsSpan(off, group.NameLength);
                if (enc.CodePage is 1200 or 1201) // UTF-16LE / UTF-16BE: scan 2-byte aligned 0x0000 terminator
                {
                    int evenLen = slice.Length & ~1;
                    int end = evenLen;
                    for (int i = 0; i < evenLen; i += 2)
                    {
                        if (slice[i] == 0 && slice[i + 1] == 0) { end = i; break; }
                    }
                    slice = slice[..end];
                }
                else
                {
                    int nul = slice.IndexOf((byte)0);
                    if (nul >= 0) slice = slice[..nul];
                }
                if (slice.Length > 0)
                {
                    try { return CleanName(enc.GetString(slice)); }
                    catch { return CleanName(Encoding.UTF8.GetString(slice)); }
                }
            }
        }
        return "";
    }

    static BinaryScalarFieldSpec ParseField(JsonElement el, string defaultId, SaveByteOrder defaultEndian)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("字段定义必须为 JSON 对象。");
        string id = ReadString(el, "id", defaultId);
        string label = ReadString(el, "label", id);
        int offset = ReadOffset(el, "offset");
        BinaryFieldKind kind = ParseKind(ReadString(el, "type", "Int32"));
        SaveByteOrder endian = ParseEndian(ReadString(el, "endian", ""), defaultEndian);
        double? min = ReadOptionalDouble(el, "min");
        double? max = ReadOptionalDouble(el, "max");
        string note = ReadString(el, "note", "");
        return new BinaryScalarFieldSpec(id, label, offset, kind, endian, min, max, note);
    }

    JsonObject SerializeField(BinaryScalarFieldSpec s)
    {
        var obj = new JsonObject
        {
            ["id"] = s.Id,
            ["label"] = s.Label,
            ["offset"] = $"0x{s.Offset:X}",
            ["type"] = s.Kind.ToString()
        };
        if (s.Endian != DefaultEndian) obj["endian"] = s.Endian == SaveByteOrder.Big ? "big" : "little";
        if (s.Min.HasValue) obj["min"] = s.Min.Value;
        if (s.Max.HasValue) obj["max"] = s.Max.Value;
        if (!string.IsNullOrWhiteSpace(s.Note)) obj["note"] = s.Note;
        return obj;
    }

    static BinaryFieldKind ParseKind(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "byte" or "uint8" or "u8" => BinaryFieldKind.Byte,
        "sbyte" or "int8" or "i8" => BinaryFieldKind.SByte,
        "int16" or "short" or "i16" => BinaryFieldKind.Int16,
        "uint16" or "ushort" or "u16" => BinaryFieldKind.UInt16,
        "int32" or "int" or "i32" => BinaryFieldKind.Int32,
        "uint32" or "uint" or "u32" => BinaryFieldKind.UInt32,
        "int64" or "long" or "i64" => BinaryFieldKind.Int64,
        "uint64" or "ulong" or "u64" => BinaryFieldKind.UInt64,
        "float32" or "float" or "single" or "f32" => BinaryFieldKind.Float32,
        "float64" or "double" or "f64" => BinaryFieldKind.Float64,
        _ => throw new InvalidDataException($"不支持的二进制字段类型：{raw}")
    };

    static SaveByteOrder ParseEndian(string raw, SaveByteOrder fallback) => raw.Trim().ToLowerInvariant() switch
    {
        "big" or "be" or "bigendian" => SaveByteOrder.Big,
        "little" or "le" or "littleendian" => SaveByteOrder.Little,
        "" => fallback,
        _ => throw new InvalidDataException($"未知字节序：{raw}")
    };

    static bool TryReadArray(JsonElement obj, string name, out JsonElement value)
    {
        if (!obj.TryGetProperty(name, out value)) return false;
        if (value.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"字段 {name} 必须是数组。");
        return true;
    }

    static string ReadString(JsonElement obj, string prop, string fallback)
    {
        if (!obj.TryGetProperty(prop, out var el)) return fallback;
        return el.ValueKind == JsonValueKind.String ? el.GetString()! : throw new InvalidDataException($"字段 {prop} 必须是字符串。");
    }

    static int? ReadOptionalInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind != JsonValueKind.Null ? ReadOffsetValue(el, prop) : null;

    static double? ReadOptionalDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out double value) || !double.IsFinite(value))
            throw new InvalidDataException($"字段 {prop} 必须是有限数值。");
        if (el.TryGetInt64(out long integer) && new System.Numerics.BigInteger(value) != integer)
            throw new InvalidDataException($"字段 {prop} 的整数限制无法精确表示。");
        if (el.TryGetUInt64(out ulong uInteger) && new System.Numerics.BigInteger(value) != uInteger)
            throw new InvalidDataException($"字段 {prop} 的无符号整数限制无法精确表示。");
        return value;
    }

    static int ReadOffset(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
            throw new InvalidDataException($"结构模板缺少必需字段：{prop}");
        return ReadOffsetValue(el, prop);
    }

    static int ReadOffsetValue(JsonElement el, string prop)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num)) return num;
        if (el.ValueKind == JsonValueKind.String)
        {
            string s = (el.GetString() ?? "").Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hex))
                return hex;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dec))
                return dec;
        }
        throw new InvalidDataException($"字段 {prop} 不是有效的整数或十六进制偏移（如 0x32）。");
    }
}
