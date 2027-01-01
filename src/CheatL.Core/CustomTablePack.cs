using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CheatL.Core;

public enum CustomTableBindingKind { EngineField, SessionAddress }

public sealed record CustomTableGameHint(string ProcessName = "", string EngineFamily = "generic")
{
    // Optional compatibility hint from the local version catalog, never an identity credential.
    public string VersionFingerprint { get; init; } = "";

    public bool AppliesTo(CustomTableGameHint current) =>
        (VersionFingerprint.Length==0 || string.Equals(VersionFingerprint,current.VersionFingerprint,StringComparison.OrdinalIgnoreCase)) &&
        (string.IsNullOrEmpty(ProcessName) || ProcessName.Equals(current.ProcessName, StringComparison.OrdinalIgnoreCase))
        && (EngineFamily == "generic" || EngineFamily == current.EngineFamily);
}

// These preferences are independent of a live session. An address entry has no locator.
public sealed record CustomTableEntry(string Id, string Label, CustomTableBindingKind BindingKind,
    string ValueType, string TargetValue, bool LockPreferred = false, string? EngineField = null, string? LastObserved = null,
    string Group = "")
{
    // Display metadata only. Importing a table never registers a key.
    // New scaled entries store the player's editable number (without the unit suffix).
    // Missing metadata in a v1 document means a legacy raw number.
    public double EditScale { get; init; } = 1;
    public string EditUnit { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public FieldLinks? Links { get; init; }
    public bool Scaled => EditScale!=1 || EditUnit.Length!=0;
    public EngineAttribute AsField(string raw) => new(EngineField ?? "",raw,ValueType,EditScale:EditScale,EditUnit:EditUnit);
    public bool SameUnits(EngineAttribute field) => field.EditScale==EditScale && field.EditUnit==EditUnit;

    public CustomTableEntry BindUnits(EngineAttribute field)
    {
        if (SessionOnly || EngineField!=field.Name || ValueType!=field.Type || Scaled && !SameUnits(field))
            throw new InvalidDataException("数值的显示方式已变化，请重新核对后添加。");
        if (SameUnits(field)) return this;
        var updated=this with { EditScale=field.EditScale, EditUnit=field.EditUnit,
            TargetValue=EngineValueFormat.Input(field with {Value=TargetValue}) };
        if (!ValidUnits(updated) || !CustomTablePack.ValidValue(updated.TargetValue,updated,true))
            throw new InvalidDataException("无法按游戏画面的数字换算此项。");
        return updated;
    }

    internal static bool ValidUnits(CustomTableEntry entry) =>
        double.IsFinite(entry.EditScale) && entry.EditScale>0 &&
        CustomTablePack.ValidText(entry.EditUnit,24,displayMetadata:true) && entry.EditUnit.Trim()==entry.EditUnit &&
        (!entry.Scaled || !entry.SessionOnly && entry.ValueType!="Bool");

    public string HotkeyHint { get; init; } = "";
    public bool SessionOnly => BindingKind == CustomTableBindingKind.SessionAddress;
}

public sealed record CustomTablePack(string PackName, DateTimeOffset CreatedUtc, CustomTableGameHint GameHint,
    IReadOnlyList<CustomTableEntry> Entries, string GameNote = "", string AuthorVersionNote = "")
{
    public bool Shared { get; init; }
    bool UsesHints => GameHint.VersionFingerprint.Length>0 || Entries.Any(e=>e.HotkeyHint.Length>0 || e.Scaled);
    public const string Schema = "cheatl.ttc_table/1";
    public const string LegacySchema = "cheatl.table_pack/1";
    public const int MaximumBytes = 1024 * 1024;
    public const int MaximumEntries = 256;
    public const int MaximumTitleLength = 120;
    public const int MaximumNoteLength = 240;
    public const int MaximumGroupLength = 40;
    const int MaximumDepth = 8;
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly Regex FieldName = new(
        """\A[\p{L}_$][\p{L}\p{M}\p{Nd}_$]*(?:\.[\p{L}_$][\p{L}\p{M}\p{Nd}_$]*|\[(?:"[^"\[\]\\/:;]+"|[\p{L}\p{M}\p{Nd}_.#@$ -]+)\]|[#@][0-9]+)*\z""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static CustomTablePack ReadLocal(string path)
    {
        string source=ExportManifest.Target(path,false,reading:true);
        using var file=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read);
        return Read(file);
    }

    public static CustomTablePack Read(Stream input) => ReadCore(input, null);

    // Check an externally supplied digest over the exact bytes, including any BOM.
    public static CustomTablePack ReadVerified(Stream input, string expectedSha256)
    {
        if (expectedSha256 is not { Length: 64 } || !expectedSha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("TTC 摘要格式无效。");
        return ReadCore(input, expectedSha256);
    }

    static CustomTablePack ReadCore(Stream input, string? digest)
    {
        using var data = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        while (true)
        {
            int remaining = MaximumBytes - (int)data.Length;
            int count = input.Read(buffer, 0, Math.Min(buffer.Length, remaining + 1));
            if (count == 0) break;
            if (count > remaining) throw new InvalidDataException("TTC 文件超过 1 MiB。");
            data.Write(buffer, 0, count);
        }

        ReadOnlyMemory<byte> bytes = data.GetBuffer().AsMemory(0, (int)data.Length);
        if (digest != null && !Convert.ToHexString(SHA256.HashData(bytes.Span)).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("TTC 文件摘要不匹配。");
        if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        try
        {
            _ = Utf8.GetCharCount(bytes.Span);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = MaximumDepth });
            return ReadPack(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            throw new InvalidDataException("TTC 文件的 JSON 或 UTF-8 编码无效。", ex);
        }
    }

    static CustomTablePack ReadPack(JsonElement root)
    {
        var fields = ReadObject(root, "schema", "pack_name", "created_utc", "game_hint", "entries", "game_note", "author_version_note", "share_sha256");
        bool legacy = ReadString(fields, "schema") switch
        {
            Schema => false,
            LegacySchema => true,
            _ => throw new InvalidDataException("不支持此 TTC 文件格式。")
        };
        if (legacy && (fields.ContainsKey("game_note") || fields.ContainsKey("author_version_note")))
            throw new InvalidDataException("旧格式含有未定义的 TTC 备注字段。");
        string name = legacy ? ReadString(fields, "pack_name") : ReadOptionalString(fields, "pack_name");
        if (legacy && string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("旧格式的表标题不能为空。");
        string date = ReadString(fields, "created_utc");
        if (!(date.EndsWith('Z') || date.EndsWith("+00:00", StringComparison.Ordinal))
            || !fields["created_utc"].TryGetDateTimeOffset(out var createdUtc))
            throw new InvalidDataException("TTC 文件创建时间须为 ISO 8601 UTC 时间。");

        if (!fields.TryGetValue("game_hint", out var gameHint)) throw new InvalidDataException("TTC 文件缺少游戏提示。");
        bool shared=fields.ContainsKey("share_sha256");
        if (legacy && shared) throw new InvalidDataException("旧表不支持分享扩展。");
        var hints = shared ? ReadObject(gameHint, "process_name","engine_family","version_fingerprint")
            : ReadObject(gameHint, "process_name", "engine_family");
        if (!fields.TryGetValue("entries", out var entries) || entries.ValueKind != JsonValueKind.Array
            || entries.GetArrayLength() > MaximumEntries)
            throw new InvalidDataException("TTC 表最多包含 256 项。");

        var pack = new CustomTablePack(name, createdUtc,
            new(ReadString(hints, "process_name"), ReadString(hints, "engine_family"))
            { VersionFingerprint = ReadOptionalString(hints,"version_fingerprint") },
            Array.AsReadOnly(entries.EnumerateArray().Select(item => ReadEntry(item, legacy,shared)).ToArray()),
            ReadOptionalString(fields, "game_note"), ReadOptionalString(fields, "author_version_note")) { Shared=shared };
        pack.Validate(legacy);
        if (shared && !string.Equals(ReadString(fields,"share_sha256"),pack.ContentDigest(),StringComparison.Ordinal))
            throw new InvalidDataException("分享表内容与摘要不一致。");
        return pack;
    }

    static CustomTableEntry ReadEntry(JsonElement item, bool legacy,bool shared)
    {
        var fields = ReadObject(item, "id", "label", "binding_kind", "engine_field", "value_type", "target_value",
            "lock_preferred", "last_observed", "session_only", "group", "hotkey_hint","edit_scale","edit_unit");
        double scale=1;
        if (fields.ContainsKey("edit_scale") || fields.ContainsKey("edit_unit"))
        {
            if (!shared || legacy || !fields.TryGetValue("edit_scale",out var number)
                || number.ValueKind!=JsonValueKind.Number || !number.TryGetDouble(out scale) || !fields.ContainsKey("edit_unit"))
                throw new InvalidDataException("表包中的数值换算信息不完整。");
        }
        if (!shared && fields.ContainsKey("hotkey_hint")) throw new InvalidDataException("热键提示缺少分享摘要。");
        if (legacy && fields.ContainsKey("group"))
            throw new InvalidDataException("旧格式含有未定义的 TTC 分组字段。");
        var kind = ReadString(fields, "binding_kind") switch
        {
            "engine_field" => CustomTableBindingKind.EngineField,
            "session_address" => CustomTableBindingKind.SessionAddress,
            _ => throw new InvalidDataException("不支持此 TTC 表绑定类型。")
        };
        string? engineField = null;
        string? lastObserved = null;
        if (kind == CustomTableBindingKind.EngineField)
        {
            if (fields.ContainsKey("session_only") || fields.ContainsKey("last_observed"))
                throw new InvalidDataException("引擎字段条目包含不适用的本局字段。");
            engineField = ReadString(fields, "engine_field");
        }
        else
        {
            if (fields.ContainsKey("engine_field") || !ReadBoolean(fields, "session_only"))
                throw new InvalidDataException("本局条目须声明 session_only，且不可携带定位字段。");
            if (fields.ContainsKey("last_observed")) lastObserved = ReadString(fields, "last_observed");
        }

        return new(ReadString(fields, "id"), ReadString(fields, "label"), kind, ReadString(fields, "value_type"),
            ReadString(fields, "target_value"), ReadBoolean(fields, "lock_preferred"), engineField, lastObserved,
            ReadOptionalString(fields, "group")) { HotkeyHint=ReadOptionalString(fields,"hotkey_hint"),
                EditScale=scale,EditUnit=ReadOptionalString(fields,"edit_unit") };
    }

    static Dictionary<string, JsonElement> ReadObject(JsonElement element, params string[] keys)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("TTC 文件需要 JSON 对象。");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!keys.Contains(property.Name, StringComparer.Ordinal) || !fields.TryAdd(property.Name, property.Value))
                throw new InvalidDataException("TTC 文件包含未知或重复的字段。");
        return fields;
    }

    static string ReadString(Dictionary<string, JsonElement> fields, string key) =>
        fields.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new InvalidDataException($"TTC 文件字段 {key} 须为字符串。");

    static string ReadOptionalString(Dictionary<string, JsonElement> fields, string key) =>
        fields.ContainsKey(key) ? ReadString(fields, key) : "";

    static bool ReadBoolean(Dictionary<string, JsonElement> fields, string key) =>
        fields.TryGetValue(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : throw new InvalidDataException($"TTC 文件字段 {key} 须为布尔值。");

    public void Write(Stream output)
    {
        Validate();
        var payload=Encode(Shared || UsesHints ? ContentDigest() : null);
        output.Write(payload);
    }

    // Hash canonical data without the digest field. This detects accidental corruption,
    // but does not authenticate the author or any claims in the user-supplied notes.
    string ContentDigest()=>Convert.ToHexString(SHA256.HashData(Encode(null)));

    byte[] Encode(string? digest)
    {
        using var data = new MemoryStream();
        using (var writer = new Utf8JsonWriter(data, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", Schema);
            if (digest!=null) writer.WriteString("share_sha256",digest);
            if (PackName.Length > 0) writer.WriteString("pack_name", PackName);
            if (GameNote.Length > 0) writer.WriteString("game_note", GameNote);
            if (AuthorVersionNote.Length > 0) writer.WriteString("author_version_note", AuthorVersionNote);
            writer.WriteString("created_utc", CreatedUtc.UtcDateTime);
            writer.WriteStartObject("game_hint");
            writer.WriteString("process_name", GameHint.ProcessName);
            writer.WriteString("engine_family", GameHint.EngineFamily);
            if (GameHint.VersionFingerprint.Length>0) writer.WriteString("version_fingerprint", GameHint.VersionFingerprint);
            writer.WriteEndObject();
            writer.WriteStartArray("entries");
            foreach (var entry in Entries) WriteEntry(writer, entry);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (data.Length > MaximumBytes) throw new InvalidDataException("TTC 文件超过 1 MiB。");
        return data.ToArray();
    }

    static void WriteEntry(Utf8JsonWriter writer, CustomTableEntry entry)
    {
        writer.WriteStartObject();
        writer.WriteString("id", entry.Id);
        writer.WriteString("label", entry.Label);
        if (entry.HotkeyHint.Length>0) writer.WriteString("hotkey_hint",entry.HotkeyHint);
        if (entry.Group.Length > 0) writer.WriteString("group", entry.Group);
        writer.WriteString("binding_kind", entry.SessionOnly ? "session_address" : "engine_field");
        if (!entry.SessionOnly) writer.WriteString("engine_field", entry.EngineField);
        writer.WriteString("value_type", entry.ValueType);
        if (entry.LastObserved is { } observed) writer.WriteString("last_observed", observed);
        if (entry.Scaled)
        {
            writer.WriteNumber("edit_scale",entry.EditScale);
            writer.WriteString("edit_unit",entry.EditUnit);
        }
        writer.WriteString("target_value", entry.TargetValue);
        writer.WriteBoolean("lock_preferred", entry.LockPreferred);
        if (entry.SessionOnly) writer.WriteBoolean("session_only", true);
        writer.WriteEndObject();
    }

    public static string ValidateExportPath(string path) => ExportManifest.Target(path, false);

    public string WriteAtomic(string path) => WriteAtomicWithManifest(path).Sha256;

    public ExportManifest WriteAtomicWithManifest(string path)
    {
        string target = ExportManifest.Target(path, false);
        string directory = Path.GetDirectoryName(target) ?? throw new InvalidDataException("缺少存放目录。");
        using var buffer = new MemoryStream();
        Write(buffer);
        byte[] payload = buffer.ToArray();
        string digest = Convert.ToHexString(SHA256.HashData(payload));
        buffer.Position = 0;
        var check = ReadVerified(buffer, digest);
        if (check.PackName != PackName || check.CreatedUtc != CreatedUtc || check.GameHint != GameHint
            || check.GameNote != GameNote || check.AuthorVersionNote != AuthorVersionNote || !check.Entries.SequenceEqual(Entries))
            throw new InvalidDataException("TTC 导出回读不一致。");

        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $".ttc-{Guid.NewGuid():N}.tmp");
        bool owned = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                owned = true;
                file.Write(payload);
                file.Flush(flushToDisk: true);
                file.Position = 0;
                _ = ReadVerified(file, digest);
            }
            var manifest = ExportManifest.Measure(temp, false, Entries.Count, PackName, GameNote, payload);
            File.Move(temp, ExportManifest.Target(target, false), overwrite: true);
            owned = false;
            return manifest;
        }
        finally
        {
            if (owned)
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string NameKey(string text) => text.Trim().Normalize(NormalizationForm.FormC);

    internal void Validate(bool legacy = false)
    {
        if (!ValidText(PackName, MaximumTitleLength, displayMetadata: !legacy)
            || !ValidText(GameNote, MaximumNoteLength, displayMetadata: true)
            || !ValidText(AuthorVersionNote, MaximumNoteLength, displayMetadata: true))
            throw new InvalidDataException("TTC 表标题或备注含控制符或超长。");
        if (GameHint == null || !ValidText(GameHint.ProcessName, 260, displayMetadata: true)
            || GameHint.ProcessName != GameHint.ProcessName.Trim() || GameHint.ProcessName is "." or ".."
            || GameHint.ProcessName.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0
            || GameHint.EngineFamily is not ("unreal" or "godot3" or "godot4" or "generic"))
            throw new InvalidDataException("TTC 文件的游戏提示须为进程名与受支持的引擎类型。");
        if (GameHint.VersionFingerprint is not { } fp || fp.Length!=0 && (fp.Length!=64 || !fp.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("版本指纹无效。");
        if (Entries == null || Entries.Count > MaximumEntries) throw new InvalidDataException("TTC 表最多包含 256 项。");

        var keys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Entries)
        {
            if (entry == null || entry.Id is not { Length: > 0 and <= 64 }
                || !entry.Id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') || !ids.Add(entry.Id)
                || !ValidText(entry.Label, 120, displayMetadata: true) || string.IsNullOrWhiteSpace(entry.Label))
                throw new InvalidDataException("TTC 表条目编号或名称无效，编号不可重复。");
            if (entry.HotkeyHint is not { } shortcut || shortcut.Length>0 &&
                (entry.SessionOnly || !Hotkey.IsMatch(shortcut) || !keys.Add(shortcut)))
                throw new InvalidDataException("热键提示不合法或重复。");
            if (!ValidText(entry.Group, MaximumGroupLength, displayMetadata: true))
                throw new InvalidDataException("TTC 表分组标签含控制符或超长。");

            bool validBinding = entry.BindingKind switch
            {
                CustomTableBindingKind.EngineField => entry.EngineField is { } field
                    && ValidText(field, 512, displayMetadata: true) && FieldName.IsMatch(field) && entry.LastObserved == null,
                CustomTableBindingKind.SessionAddress => entry.EngineField == null,
                _ => false
            };
            if (!validBinding) throw new InvalidDataException("TTC 表条目的引擎字段名或本局绑定无效。");
            if (!CustomTableEntry.ValidUnits(entry) || !ValidValue(entry.TargetValue, entry, allowEmpty: true)
                || entry.LastObserved is { } observed && !ValidValue(observed, entry, allowEmpty: false))
                throw new InvalidDataException("TTC 表条目的存储类型或数值无效。");
        }
    }

    static readonly Regex Hotkey = new(
        @"\A(?:Ctrl\+(?:Alt\+)?(?:Shift\+)?|Alt\+(?:Shift\+)?|Shift\+)(?:[A-Z]|D[0-9]|NumPad[0-9]|F(?:[1-9]|1[0-9]|2[0-4])|Home|End|Insert|Delete|PageUp|PageDown|Up|Down|Left|Right|Space|Add|Subtract|Multiply|Divide|Decimal)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool ValidText(string? value, int maxLength, bool displayMetadata = false)
    {
        if (value == null || value.Length > maxLength) return false;
        for (int i = 0; i < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, i, out var rune)
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator
                || displayMetadata && Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
                return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    internal static bool ValidValue(string value, CustomTableEntry entry, bool allowEmpty)
    {
        if (!ValidText(value, 128) || value != value.Trim()) return false;
        if (entry.Scaled && value.Length>0)
        {
            string? raw=EngineValueFormat.Raw(entry.AsField(""),value);
            if (string.IsNullOrEmpty(raw)) return false;
            value=raw;
        }
        if (entry.ValueType == "Bool")
            return !entry.SessionOnly && (value is "true" or "false" || allowEmpty && value.Length == 0);
        if (entry.ValueType is "SByte" or "UInt32" or "UInt64")
        {
            if (allowEmpty && value.Length == 0) return true;
            return entry.ValueType switch
            {
                "SByte" => sbyte.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
                "UInt32" => uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
                "UInt64" => ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
                _ => false
            };
        }
        if (entry.ValueType is not ("Byte" or "Int16" or "UInt16" or "Int32" or "Int64" or "Float32" or "Float64")
            || !Enum.TryParse<NumberKind>(entry.ValueType, out var kind))
            return false;
        if (allowEmpty && value.Length == 0) return true;
        try
        {
            _ = Numbers.Encode(value, kind);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return false;
        }
    }
}
