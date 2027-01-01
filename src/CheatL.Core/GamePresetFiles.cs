using System.Text;
using System.Text.Json;

namespace CheatL.Core;

public enum GamePresetInput
{
    Text,
    Boolean,
    Number,
    BooleanString,
    NumberString,
}

public sealed record GamePresetField(string Pointer, string Label, string Current, GamePresetInput Input, string? Note)
{
    public bool IsSwitch => Input is GamePresetInput.Boolean or GamePresetInput.BooleanString;
}

// 字段说明里可选声明"一次改多项"的快捷派生（例如把燃油、电池两个消耗倍率一起置零）。
public sealed record GamePresetQuickAction(string Name, string? Title, IReadOnlyList<(string Pointer, string Target)> Changes);

public sealed class GamePresetProfile
{
    sealed record ProfileFile(string? Name, string? TitlePointer, string? EditableScope, string? Activation,
        FieldFile?[]? Fields, QuickActionFile?[]? QuickActions);
    sealed record FieldFile(string? Pointer, string? Label, string? Input, string? Note);
    sealed record QuickActionFile(string? Name, string? Title, ChangeFile?[]? Changes);
    sealed record ChangeFile(string? Pointer, string? Target);
    internal sealed record FieldRule(string Pointer, string Label, GamePresetInput Input, string? Note);
    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    GamePresetProfile(string name, string? titlePointer, string? editableScope, string? activation, FieldRule[] rules,
        GamePresetQuickAction[] quickActions)
    {
        Name = name;
        TitlePointer = titlePointer;
        EditableScope = editableScope;
        Activation = activation;
        Rules = rules;
        QuickActions = quickActions;
    }

    public string Name { get; }
    public string? TitlePointer { get; }
    internal string? EditableScope { get; }
    public string? Activation { get; }
    internal IReadOnlyList<FieldRule> Rules { get; }
    public IReadOnlyList<GamePresetQuickAction> QuickActions { get; }

    public static GamePresetProfile Load(string path)
    {
        byte[] bytes = GamePresetSession.ReadJsonFile(path);
        GameConfigSession.ValidateJson(bytes);
        var profile = JsonSerializer.Deserialize<ProfileFile>(bytes, JsonOptions);
        if (profile?.Name is not { Length: > 0 and <= 120 } name
            || string.IsNullOrWhiteSpace(name) || profile.Fields is not { Length: > 0 and <= 120 } fields)
            throw new InvalidDataException("字段说明须有名称，并定义 1 至 120 个标量字段。");
        if (profile.TitlePointer is { } title && !ValidPointer(title))
            throw new InvalidDataException("预设标题路径须为 JSON Pointer。");
        if (profile.EditableScope is { } scope && !ValidPointer(scope))
            throw new InvalidDataException("可编辑范围须为 JSON Pointer。");

        var rules = new List<FieldRule>();
        var pointers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (field?.Pointer is not { } pointer || !ValidPointer(pointer)
                || field.Label is not { Length: > 0 and <= 100 } label || string.IsNullOrWhiteSpace(label)
                || pointer == profile.TitlePointer || !pointers.Add(pointer))
                throw new InvalidDataException("字段说明含无效或重复路径。");
            if (profile.EditableScope is { } editable && !IsInside(pointer, editable))
                throw new InvalidDataException($"字段 {pointer} 超出可编辑范围 {editable}。");
            var input = field.Input switch
            {
                "text" => GamePresetInput.Text,
                "boolean" => GamePresetInput.Boolean,
                "number" => GamePresetInput.Number,
                "boolean-string" => GamePresetInput.BooleanString,
                "number-string" => GamePresetInput.NumberString,
                _ => throw new InvalidDataException($"字段 {pointer} 缺少支持的输入类型。"),
            };
            rules.Add(new(pointer, label, input, field.Note));
        }

        var quickActions = new List<GamePresetQuickAction>();
        var actionNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in profile.QuickActions ?? Array.Empty<QuickActionFile?>())
        {
            if (action?.Name is not { Length: > 0 and <= 60 } actionName || string.IsNullOrWhiteSpace(actionName)
                || !actionNames.Add(actionName))
                throw new InvalidDataException("快捷派生须有 1 至 60 字符的唯一名称。");
            if (action.Title is { Length: > 180 }) throw new InvalidDataException($"快捷派生 {actionName} 的标题超长。");
            if (action.Changes is not { Length: > 0 and <= 32 } changes)
                throw new InvalidDataException($"快捷派生 {actionName} 须包含 1 至 32 项改动。");
            var seenPointers = new HashSet<string>(StringComparer.Ordinal);
            var actionChanges = new List<(string Pointer, string Target)>();
            foreach (var change in changes)
            {
                if (change?.Pointer is not { } pointer || !ValidPointer(pointer) || !seenPointers.Add(pointer))
                    throw new InvalidDataException($"快捷派生 {actionName} 含无效或重复路径。");
                if (profile.EditableScope is { } actionScope && !IsInside(pointer, actionScope))
                    throw new InvalidDataException($"快捷派生 {actionName} 的 {pointer} 超出可编辑范围 {actionScope}。");
                if (change.Target is not { Length: > 0 and <= 4096 } target)
                    throw new InvalidDataException($"快捷派生 {actionName} 的 {pointer} 缺少目标值。");
                actionChanges.Add((pointer, target));
            }
            quickActions.Add(new(actionName, string.IsNullOrWhiteSpace(action.Title) ? null : action.Title!.Trim(),
                actionChanges.ToArray()));
        }

        return new(name, profile.TitlePointer, profile.EditableScope, profile.Activation, rules.ToArray(),
            quickActions.ToArray());
    }

    static bool ValidPointer(string pointer) => pointer.Length is > 0 and <= 512 && pointer[0] == '/';
    internal static bool IsInside(string pointer, string scope) =>
        pointer.Length > scope.Length && pointer[scope.Length] == '/' && pointer.StartsWith(scope, StringComparison.Ordinal);
}

public sealed class GamePresetChange
{
    internal GamePresetChange(GamePresetSession session, byte[] bytes, string preview)
    {
        Session = session;
        Bytes = bytes;
        Preview = preview;
    }

    internal GamePresetSession Session { get; }
    internal byte[] Bytes { get; }
    public string Preview { get; }
}

public sealed record GamePresetExportReceipt(string Path, string Sha256);

// Import and export are user-selected file operations, independent of a game connection.
public sealed class GamePresetSession
{
    readonly byte[] sourceJson;
    readonly Dictionary<string, GameConfigField> fields;

    public GamePresetSession(string source)
    {
        SourcePath = FullJsonPath(source);
        using var file = new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] original = GameConfigSession.ReadConfigBytes(file);
        SourceSha256 = GameConfigSession.Hash(original);
        sourceJson = StripUtf8Preamble(original);
        fields = GameConfigSession.ValidateJson(sourceJson).ToDictionary(field => field.Pointer, StringComparer.Ordinal);
    }

    public string SourcePath { get; }
    public string SourceSha256 { get; }

    public IReadOnlyList<GamePresetField> Fields(GamePresetProfile? profile)
    {
        if (profile == null) return fields.Values.Select(FromSource).ToArray();

        _ = ReadTitle(profile);
        var described = profile.Rules.Select(rule =>
            Resolve(RequireField(rule.Pointer), rule.Label, rule.Input, rule.Note)).ToArray();
        if (profile.EditableScope is not { } scope) return described;

        var covered = described.Select(field => field.Pointer).ToHashSet(StringComparer.Ordinal);
        var remaining = fields.Values.Where(field => GamePresetProfile.IsInside(field.Pointer, scope)
            && field.Pointer != profile.TitlePointer && !covered.Contains(field.Pointer)).Select(FromSource);
        return described.Concat(remaining).ToArray();
    }

    public string? ReadTitle(GamePresetProfile? profile)
    {
        if (profile?.TitlePointer is not { } pointer) return null;
        var title = RequireField(pointer);
        if (title.Kind != "String") throw new InvalidDataException("预设标题须为已存在的 JSON 字符串。");
        return JsonSerializer.Deserialize<string>(title.RawValue);
    }

    public GamePresetChange Preview(GamePresetProfile? profile, string pointer, string target, string? title = null)
        => PreviewMany(profile, new[] { (pointer, target) }, title);

    // 一次派生可包含多项改动（例如把燃油、电池两个消耗倍率一起置零）。
    // 仍然是"只读原文件 + 生成新副本"，不覆盖任何既有预设。
    public GamePresetChange PreviewMany(GamePresetProfile? profile,
        IReadOnlyList<(string Pointer, string Target)> changes, string? title = null)
    {
        if (changes is not { Count: > 0 and <= 32 })
            throw new InvalidDataException("请提供 1 至 32 项改动。");
        var available = Fields(profile);
        byte[] updated = sourceJson;
        var details = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (pointer, target) in changes)
        {
            var field = available.SingleOrDefault(candidate => candidate.Pointer == pointer)
                ?? throw new InvalidDataException("所选字段不在当前预设的可编辑字段中。");
            if (!seen.Add(pointer)) throw new InvalidDataException($"字段 {pointer} 重复。");
            if (target.Length > 4096) throw new InvalidDataException("目标值超过 4096 字符。");
            var (original, encoded, next) = GameConfigSession.PreviewJson(updated, pointer, Encode(field.Input, target));
            updated = next;
            if (details.Length > 0) details.Append("\n\n");
            details.Append($"{field.Label}（{pointer}）\n{original.RawValue} → {encoded}");
        }
        if (profile?.TitlePointer is { } titlePointer && !string.IsNullOrWhiteSpace(title))
        {
            string newTitle = title.Trim();
            if (newTitle.Length > 180) throw new InvalidDataException("预设标题最长 180 字符。");
            string? currentTitle = ReadTitle(profile);
            if (!string.Equals(currentTitle, newTitle, StringComparison.Ordinal))
            {
                var titleChange = GameConfigSession.PreviewJson(updated, titlePointer, JsonSerializer.Serialize(newTitle));
                updated = titleChange.Bytes;
                details.Append($"\n\n预设标题（{titlePointer}）\n{currentTitle} → {newTitle}");
            }
        }
        if (updated.Length > GameConfigSession.MaximumBytes)
            throw new InvalidDataException("导出预设超过 1 MiB。");
        return new(this, updated, $"来源 {SourcePath}\n\n{details}");
    }

    public GamePresetExportReceipt Export(GamePresetChange change, string destination)
    {
        if (!ReferenceEquals(change.Session, this)) throw new InvalidDataException("请预览当前导入文件的更改。");
        string output = FullJsonPath(destination);
        if (File.Exists(output)) throw new IOException("目标文件已存在，请换一个新的文件名。");

        using var source = new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (GameConfigSession.Hash(GameConfigSession.ReadConfigBytes(source)) != SourceSha256)
            throw new InvalidDataException("原预设已变化，请重新导入后预览。");

        string temporary = Path.Combine(Path.GetDirectoryName(output)!, $".ttc-preset-{Guid.NewGuid():N}.tmp");
        bool temporaryCreated = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryCreated = true;
                file.Write(change.Bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, output, overwrite: false);
            temporaryCreated = false;

            string expected = GameConfigSession.Hash(change.Bytes);
            using var readback = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (GameConfigSession.Hash(GameConfigSession.ReadConfigBytes(readback)) != expected)
                throw new IOException("预设已生成，文件读回摘要未匹配。");
            return new(output, expected);
        }
        finally
        {
            if (temporaryCreated) File.Delete(temporary);
        }
    }

    GameConfigField RequireField(string pointer) => fields.TryGetValue(pointer, out var field)
        ? field : throw new InvalidDataException($"导入文件缺少字段 {pointer}。");

    static GamePresetField FromSource(GameConfigField field) =>
        Resolve(field, GameConfigSession.Unescape(field.Pointer[(field.Pointer.LastIndexOf('/') + 1)..]), field.Kind switch
        {
            "Boolean" => GamePresetInput.Boolean,
            "Number" => GamePresetInput.Number,
            _ => GamePresetInput.Text,
        }, null);

    static GamePresetField Resolve(GameConfigField field, string label, GamePresetInput input, string? note)
    {
        string expected = input switch
        {
            GamePresetInput.Boolean => "Boolean",
            GamePresetInput.Number => "Number",
            _ => "String",
        };
        if (field.Kind != expected) throw new InvalidDataException($"字段 {field.Pointer} 的原值类型与字段说明不符。");

        string current = field.Kind == "String"
            ? JsonSerializer.Deserialize<string>(field.RawValue)!
            : field.RawValue;
        if (input is GamePresetInput.BooleanString or GamePresetInput.NumberString) _ = Encode(input, current);
        return new(field.Pointer, label, current, input, note);
    }

    static string Encode(GamePresetInput input, string target)
    {
        if (input == GamePresetInput.Text) return JsonSerializer.Serialize(target);
        if (input is GamePresetInput.Boolean or GamePresetInput.BooleanString)
        {
            if (!bool.TryParse(target, out bool value)) throw new InvalidDataException("请选择开启或关闭。");
            string literal = value ? "true" : "false";
            return input == GamePresetInput.BooleanString ? JsonSerializer.Serialize(literal) : literal;
        }

        using var number = JsonDocument.Parse(target, new JsonDocumentOptions { MaxDepth = 2 });
        if (number.RootElement.ValueKind != JsonValueKind.Number
            || !number.RootElement.TryGetDouble(out double valueRead) || !double.IsFinite(valueRead))
            throw new InvalidDataException("请输入有限数字，小数点使用英文句点。");
        string numeric = number.RootElement.GetRawText();
        return input == GamePresetInput.NumberString ? JsonSerializer.Serialize(numeric) : numeric;
    }

    internal static byte[] ReadJsonFile(string path)
    {
        using var file = new FileStream(FullJsonPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
        return StripUtf8Preamble(GameConfigSession.ReadConfigBytes(file));
    }

    static byte[] StripUtf8Preamble(byte[] bytes) =>
        bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes[Encoding.UTF8.Preamble.Length..] : bytes;

    static string FullJsonPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (!Path.GetExtension(full).Equals(".json", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(full).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("请选择 JSON 文件。");
        return full;
    }
}
