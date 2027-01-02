using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheatL.Core.SaveFiles;

public sealed record UnityPlayerPrefsTarget(string Company, string Product)
{
    public string DisplayPath => $@"HKCU\Software\{Company}\{Product}";
}

public sealed record UnityPlayerPrefsBackup(string BackupPath, string Sha256, DateTimeOffset CreatedUtc);

public sealed class UnityPlayerPrefsDocument
{
    internal UnityPlayerPrefsDocument(UnityPlayerPrefsTarget target, PlayerPrefsValue[] values, string sha256, List<SaveFieldNode> fields)
    {
        Target = target;
        Values = values;
        Sha256 = sha256;
        Fields = fields.AsReadOnly();
        Structure = GroupFields(fields.Select(field => (Field: field, Parts: KeyParts(field.DisplayKey))).ToArray(),
            "/prefs-group", 0);
    }

    public UnityPlayerPrefsTarget Target { get; }
    public string Sha256 { get; }
    public IReadOnlyList<SaveFieldNode> Fields { get; }
    public IReadOnlyList<SaveFieldNode> Structure { get; }
    internal PlayerPrefsValue[] Values { get; }

    static string[] KeyParts(string key)
    {
        string[] parts = key.Split(['.', '/', '\\']);
        // The key's spelling is a display hint. The leaf always retains the verified storage path.
        return parts.Length <= 16 && parts.All(part => !string.IsNullOrWhiteSpace(part)) ? parts : [key];
    }

    static IReadOnlyList<SaveFieldNode> GroupFields((SaveFieldNode Field, string[] Parts)[] fields, string parent, int level)
    {
        var result = fields.Where(item => item.Parts.Length <= level + 1).Select(item => item.Field).ToList();
        foreach (var group in fields.Where(item => item.Parts.Length > level + 1)
            .GroupBy(item => item.Parts[level], StringComparer.Ordinal))
        {
            string path = SaveTree.Path(parent, group.Key);
            result.Add(new(path, group.Key, "分组", "", false, "", GroupFields(group.ToArray(), path, level + 1)));
        }
        return result.AsReadOnly();
    }
}

public sealed class UnityPlayerPrefsPreview
{
    internal UnityPlayerPrefsPreview(UnityPlayerPrefsStore owner, UnityPlayerPrefsDocument original,
        PlayerPrefsValue[] replacement, List<SaveFieldChange> changes)
    {
        Owner = owner;
        Original = original;
        Replacement = replacement;
        Changes = changes.AsReadOnly();
    }

    public IReadOnlyList<SaveFieldChange> Changes { get; }
    internal UnityPlayerPrefsStore Owner { get; }
    internal UnityPlayerPrefsDocument Original { get; }
    internal PlayerPrefsValue[] Replacement { get; }
}

internal sealed record PlayerPrefsValue(string Name, uint Kind, byte[] Bytes);

internal interface IPlayerPrefsKey : IDisposable
{
    IReadOnlyList<PlayerPrefsValue> Read();
    PlayerPrefsValue? ReadValue(string name);
    void WriteValue(PlayerPrefsValue value);
}

internal interface IPlayerPrefsBackend
{
    IPlayerPrefsKey Open(UnityPlayerPrefsTarget target, bool writable);
}

public sealed class UnityPlayerPrefsStore
{
    internal const int MaximumValues = 512;
    internal const int MaximumValueBytes = 64 * 1024;
    const int MaximumRawBytes = 512 * 1024;
    const int MaximumBackupBytes = 2 * 1024 * 1024;
    const int MaximumNameChars = 512;
    const int MaximumChanges = 64;
    const string Schema = "cheatl.unity_playerprefs_backup/1";
    const string BackupPrefix = "unity-playerprefs-";
    static readonly object WriteGate = new();
    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12
    };
    static readonly HashSet<string> ReservedParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "Classes", "Clients", "Microsoft", "Windows", "Windows NT", "Policies", "WOW6432Node",
        "ODBC", "RegisteredApplications", "Uninstall", "AppEvents", "Control Panel", "Environment"
    };

    readonly string backupDirectory;
    readonly IPlayerPrefsBackend backend;

    sealed record BackupDocument(string Schema, UnityPlayerPrefsTarget Target, DateTimeOffset CreatedUtc,
        string PriorHash, string ExpectedHash, PlayerPrefsValue[] Before);

    public UnityPlayerPrefsStore(string backupDirectory) : this(backupDirectory, new WindowsPlayerPrefsBackend()) { }

    internal UnityPlayerPrefsStore(string backupDirectory, IPlayerPrefsBackend backend)
    {
        this.backupDirectory = Path.TrimEndingDirectorySeparator(SavePaths.Normalize(backupDirectory));
        if (this.backupDirectory == Path.GetPathRoot(this.backupDirectory))
            throw new InvalidDataException("备份目录须为独立本地文件夹。");
        this.backend = backend;
    }

    public UnityPlayerPrefsDocument Inspect(UnityPlayerPrefsTarget target)
    {
        ValidateTarget(target);
        using var key = backend.Open(target, writable: false);
        var values = ReadStable(key);
        var fields = new List<SaveFieldNode>();
        var displayNames = values.Select(value => PlayerPrefsScalar.DisplayName(value.Name))
            .GroupBy(name => name, Names).ToDictionary(group => group.Key, group => group.Count(), Names);
        foreach (var value in values)
        {
            string display = PlayerPrefsScalar.DisplayName(value.Name);
            if (PlayerPrefsScalar.IsHidden(display)) continue;
            var scalar = PlayerPrefsScalar.Decode(value);
            string reason = displayNames[display] > 1 ? "解码后字段名重复，保留只读。"
                : !PlayerPrefsScalar.IsUnityValue(value.Name) ? "未核实 Unity 键名后缀，保留原值。"
                : scalar == null ? "注册表类型或数值表示不支持改写。" : "";
            fields.Add(new(SaveTree.Path("", value.Name), display, scalar?.Type ?? $"REG_{value.Kind}",
                scalar?.Value ?? $"<{value.Bytes.Length} 字节>", reason.Length == 0, reason, []));
        }
        return new(target, values, Hash(values), fields);
    }

    public UnityPlayerPrefsPreview Preview(UnityPlayerPrefsDocument document, IReadOnlyDictionary<string, string> edits)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Count is 0 or > MaximumChanges) throw new InvalidDataException("每次预览可选择 1 到 64 个 PlayerPrefs 字段。");
        var fields = document.Fields.ToDictionary(field => field.Path, StringComparer.Ordinal);
        foreach (var path in edits.Keys)
            if (!fields.TryGetValue(path, out var field) || !field.CanEdit)
                throw new InvalidDataException("预览包含不存在或只读的 PlayerPrefs 字段。");

        var replacement = new PlayerPrefsValue[document.Values.Length];
        var changes = new List<SaveFieldChange>();
        for (int index = 0; index < document.Values.Length; index++)
        {
            var original = document.Values[index];
            string path = SaveTree.Path("", original.Name);
            var modified = edits.TryGetValue(path, out var target) ? PlayerPrefsScalar.Encode(original, target) : original;
            replacement[index] = modified;
            if (!SameValue(original, modified))
                changes.Add(new(path, fields[path].RawValue, PlayerPrefsScalar.Decode(modified)!.Value));
        }
        return new(this, document, ValidateValues(replacement), changes);
    }

    public UnityPlayerPrefsBackup Apply(UnityPlayerPrefsPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!ReferenceEquals(preview.Owner, this) || preview.Changes.Count == 0)
            throw new InvalidDataException("须先在当前页面核对此次变更预览。");
        return Change(preview.Original, preview.Replacement);
    }

    public IReadOnlyList<UnityPlayerPrefsBackup> ListBackups(UnityPlayerPrefsDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        SavePaths.CheckLinks(backupDirectory);
        if (!Directory.Exists(backupDirectory)) return [];
        var results = new List<UnityPlayerPrefsBackup>();
        string pattern = $"{BackupPrefix}{document.Sha256}-*.json";
        foreach (string path in Directory.EnumerateFiles(backupDirectory, pattern))
        {
            try
            {
                var (backup, info) = ReadBackup(path);
                if (SameTarget(backup.Target, document.Target) && backup.ExpectedHash == document.Sha256)
                    results.Add(info);
            }
            catch (Exception error) when (IsStorageError(error)) { }
        }
        return results.OrderByDescending(info => info.CreatedUtc).ThenBy(info => info.BackupPath, StringComparer.Ordinal).Take(100).ToArray();
    }

    /// <summary>
    /// Lists all historical backups belonging to the same Unity (Company, Product) target,
    /// including backups taken before the game updated playtime/other keys.
    /// </summary>
    public IReadOnlyList<(UnityPlayerPrefsBackup Backup, bool ExactHashMatch)> ListAllTargetBackups(UnityPlayerPrefsDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        SavePaths.CheckLinks(backupDirectory);
        if (!Directory.Exists(backupDirectory)) return [];
        var results = new List<(UnityPlayerPrefsBackup Backup, bool ExactHashMatch)>();
        foreach (string path in Directory.EnumerateFiles(backupDirectory, $"{BackupPrefix}*.json"))
        {
            try
            {
                var (backup, info) = ReadBackup(path);
                if (SameTarget(backup.Target, document.Target))
                    results.Add((info, backup.ExpectedHash == document.Sha256));
            }
            catch (Exception error) when (IsStorageError(error)) { }
        }
        return results
            .OrderByDescending(x => x.ExactHashMatch)
            .ThenByDescending(x => x.Backup.CreatedUtc)
            .ThenBy(x => x.Backup.BackupPath, StringComparer.Ordinal)
            .Take(200)
            .ToArray();
    }

    public UnityPlayerPrefsBackup Restore(UnityPlayerPrefsDocument document, UnityPlayerPrefsBackup backup)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(backup);
        var (saved, actual) = ReadBackup(backup.BackupPath);
        if (actual != backup || !SameTarget(saved.Target, document.Target) || saved.ExpectedHash != document.Sha256)
            throw new InvalidDataException("该备份与当前 PlayerPrefs 位置、摘要或版本不符。请先重新读取。");
        return Change(document, saved.Before);
    }

    /// <summary>
    /// Restores any verified historical backup for the same (Company, Product) target,
    /// even if the game has updated unrelated keys since the backup was taken.
    /// </summary>
    public UnityPlayerPrefsBackup RestoreHistorical(UnityPlayerPrefsDocument document, UnityPlayerPrefsBackup backup)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(backup);
        var (saved, actual) = ReadBackup(backup.BackupPath);
        if (actual != backup || !SameTarget(saved.Target, document.Target))
            throw new InvalidDataException("该历史备份校验失败或不属于当前 Unity PlayerPrefs 目标。");
        return Change(document, saved.Before);
    }

    UnityPlayerPrefsBackup Change(UnityPlayerPrefsDocument current, PlayerPrefsValue[] replacement)
    {
        ValidateTarget(current.Target);
        var alterations = ValidateChanges(current.Values, replacement, current.Fields);
        string replacementHash = Hash(replacement);
        lock (WriteGate)
        {
            using var key = backend.Open(current.Target, writable: true);
            if (Hash(ReadStable(key)) != current.Sha256)
                throw new InvalidDataException("PlayerPrefs 已变化，请重新读取和预览。");
            var backup = CreateBackup(current, replacementHash);
            if (Hash(ReadStable(key)) != current.Sha256)
                throw new InvalidDataException("备份期间 PlayerPrefs 已变化，未写入。");

            var attempted = new List<(PlayerPrefsValue Before, PlayerPrefsValue After)>();
            try
            {
                foreach (var edit in alterations)
                {
                    if (!SameValue(key.ReadValue(edit.Before.Name), edit.Before))
                        throw new InvalidDataException("应用期间字段已变化。");
                    attempted.Add(edit);
                    key.WriteValue(edit.After);
                    if (!SameValue(key.ReadValue(edit.After.Name), edit.After))
                        throw new IOException("PlayerPrefs 字段回读不一致。");
                }
                if (Hash(ReadStable(key)) != replacementHash)
                    throw new IOException("PlayerPrefs 整体回读不一致。");
            }
            catch (Exception error) when (IsStorageError(error))
            {
                bool recovered = RollBack(key, attempted, current.Sha256);
                string status = recovered ? "PlayerPrefs 批次未完成，已回滚并验证。" : "PlayerPrefs 批次未完成，回滚未能完整验证。";
                throw new IOException($"{status} 备份位置 {backup.BackupPath}", error);
            }
            return backup;
        }
    }

    static bool RollBack(IPlayerPrefsKey key, List<(PlayerPrefsValue Before, PlayerPrefsValue After)> attempted, string originalHash)
    {
        for (int index = attempted.Count - 1; index >= 0; index--)
        {
            var (before, after) = attempted[index];
            try
            {
                if (SameValue(key.ReadValue(after.Name), after)) key.WriteValue(before);
            }
            catch (Exception error) when (IsStorageError(error)) { }
        }
        try { return Hash(ReadStable(key)) == originalHash; }
        catch (Exception error) when (IsStorageError(error)) { return false; }
    }

    static List<(PlayerPrefsValue Before, PlayerPrefsValue After)> ValidateChanges(PlayerPrefsValue[] current,
        PlayerPrefsValue[] replacement, IReadOnlyList<SaveFieldNode> fields)
    {
        if (current.Length != replacement.Length) throw new InvalidDataException("禁止新增或删除 PlayerPrefs 值。");
        var editable = fields.Where(field => field.CanEdit).Select(field => field.Path).ToHashSet(StringComparer.Ordinal);
        var changes = new List<(PlayerPrefsValue, PlayerPrefsValue)>();
        for (int index = 0; index < current.Length; index++)
        {
            var before = current[index];
            var after = replacement[index];
            if (SameValue(before, after)) continue;
            if (before.Name != after.Name || before.Kind != after.Kind || !editable.Contains(SaveTree.Path("", before.Name))
                || PlayerPrefsScalar.Decode(before)?.Type != PlayerPrefsScalar.Decode(after)?.Type
                || PlayerPrefsScalar.Decode(after) == null)
                throw new InvalidDataException("PlayerPrefs 备份包含不安全的字段变更。");
            changes.Add((before, after));
        }
        if (changes.Count is 0 or > MaximumChanges) throw new InvalidDataException("PlayerPrefs 可应用的改动数须为 1 到 64。");
        return changes;
    }

    UnityPlayerPrefsBackup CreateBackup(UnityPlayerPrefsDocument current, string replacementHash)
    {
        var created = DateTimeOffset.UtcNow;
        string path = Path.Combine(backupDirectory, $"{BackupPrefix}{replacementHash}-{created:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        SavePaths.CheckLinks(backupDirectory);
        Directory.CreateDirectory(backupDirectory);
        SavePaths.CheckLinks(backupDirectory);
        byte[] contents = JsonSerializer.SerializeToUtf8Bytes(
            new BackupDocument(Schema, current.Target, created, current.Sha256, replacementHash, current.Values), Json);
        if (contents.Length > MaximumBackupBytes) throw new InvalidDataException("PlayerPrefs 备份超出上限，未写入。");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(contents);
            stream.Flush(flushToDisk: true);
        }
        var (_, receipt) = ReadBackup(path);
        if (receipt.Sha256 != SaveFileSnapshot.Hash(contents)) throw new IOException("PlayerPrefs 备份回读不一致，未写入。");
        return receipt;
    }

    (BackupDocument Backup, UnityPlayerPrefsBackup Receipt) ReadBackup(string path)
    {
        string full = SavePaths.Normalize(path);
        if (!string.Equals(Path.GetDirectoryName(full), backupDirectory, SavePaths.Comparison)
            || !Path.GetFileName(full).StartsWith(BackupPrefix, StringComparison.Ordinal)
            || !Path.GetExtension(full).Equals(".json", StringComparison.Ordinal))
            throw new InvalidDataException("该文件不在 PlayerPrefs 备份目录内。");
        SavePaths.CheckLinks(full);
        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumBackupBytes) throw new InvalidDataException("PlayerPrefs 备份超出上限。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        BackupDocument? backup;
        try { backup = JsonSerializer.Deserialize<BackupDocument>(bytes, Json); }
        catch (JsonException error) { throw new InvalidDataException("PlayerPrefs 备份格式无效。", error); }
        if (backup == null || backup.Schema != Schema || backup.Target == null || backup.Before == null
            || backup.ExpectedHash is not { Length: 64 } || !backup.ExpectedHash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("PlayerPrefs 备份结构无效。");
        ValidateTarget(backup.Target);
        var validated = ValidateValues(backup.Before);
        if (Hash(validated) != backup.PriorHash) throw new InvalidDataException("PlayerPrefs 原值摘要不符。");
        return (backup with { Before = validated }, new(full, SaveFileSnapshot.Hash(bytes), backup.CreatedUtc));
    }

    static PlayerPrefsValue[] ReadStable(IPlayerPrefsKey key)
    {
        var first = ValidateValues(key.Read());
        if (Hash(first) != Hash(ValidateValues(key.Read())))
            throw new InvalidDataException("读取期间 PlayerPrefs 内容已变化，请退出游戏后重试。");
        return first;
    }

    static PlayerPrefsValue[] ValidateValues(IReadOnlyList<PlayerPrefsValue> values)
    {
        if (values.Count > MaximumValues) throw new InvalidDataException("PlayerPrefs 值数量超出安全上限。");
        var names = new HashSet<string>(Names);
        int bytes = 0;
        foreach (var value in values)
        {
            if (value == null || value.Name is not { Length: <= MaximumNameChars }
                || value.Name.Any(char.IsControl) || !names.Add(value.Name)
                || value.Bytes is not { Length: <= MaximumValueBytes } || (bytes += value.Bytes.Length) > MaximumRawBytes)
                throw new InvalidDataException("PlayerPrefs 含重复字段、异常名称或超出快照上限。");
            PlayerPrefsScalar.RequireValidText(value.Name);
        }
        return values.OrderBy(value => value.Name, StringComparer.Ordinal).ToArray();
    }

    static string Hash(PlayerPrefsValue[] values) => SaveFileSnapshot.Hash(JsonSerializer.SerializeToUtf8Bytes(values, Json));
    static bool SameValue(PlayerPrefsValue? left, PlayerPrefsValue right) => left != null && left.Name == right.Name
        && left.Kind == right.Kind && left.Bytes.AsSpan().SequenceEqual(right.Bytes);
    static bool SameTarget(UnityPlayerPrefsTarget left, UnityPlayerPrefsTarget right) =>
        Names.Equals(left.Company, right.Company) && Names.Equals(left.Product, right.Product);
    static bool IsStorageError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException;

    internal static void ValidateTarget(UnityPlayerPrefsTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!ValidSegment(target.Company) || !ValidSegment(target.Product) || ReservedParents.Contains(target.Company))
            throw new InvalidDataException("请选择 HKCU\\Software 下的 Unity 公司和产品，不能选择系统键或其它注册表位置。");
    }

    static bool ValidSegment(string value)
    {
        if (value is not { Length: > 0 and <= 128 } || value != value.Trim() || value is "." or ".."
            || value.AsSpan().IndexOfAny('\\', '/', ':') >= 0 || value.Any(char.IsControl)) return false;
        PlayerPrefsScalar.RequireValidText(value);
        return true;
    }
}
