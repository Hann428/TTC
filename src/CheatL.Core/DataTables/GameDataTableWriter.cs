using System.Collections.ObjectModel;
using System.IO.Compression;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.DataTables;

public sealed record GameDataTableChange(string SlotId, string FieldName, int LineNumber, string Before, string After)
{
    public string RecordTitle { get; init; } = "";
    public string Location => LineNumber > 0 ? $"行 {LineNumber}" : "结构节点";
}

public sealed class GameDataTablePreview
{
    internal GameDataTablePreview(GameDataTableWriter owner, GameDataTableDocument document,
        IReadOnlyList<GameDataTableChange> changes, byte[] bytes)
    { Owner = owner; Document = document; Changes = changes; Bytes = bytes; }
    public string FilePath => Document.FilePath;
    public IReadOnlyList<GameDataTableChange> Changes { get; }
    internal GameDataTableWriter Owner { get; }
    internal GameDataTableDocument Document { get; }
    internal byte[] Bytes { get; }
}

/// <summary>Preview is read-only. Write and restore are explicit and use the save editor's verified atomic transaction.</summary>
public sealed class GameDataTableWriter(string backupDirectory)
{
    readonly SaveBackupManager backups = new(backupDirectory);

    public IReadOnlyList<SaveBackupInfo> ListBackups(string filePath) =>
        GameDataTableParser.TrySplitZipEntryPath(filePath, out string zipPath, out _)
            ? backups.ListBackups(zipPath, GameDataTableParser.MaximumZipArchiveBytes)
            : backups.ListBackups(filePath);

    public GameDataTablePreview Preview(GameDataTableDocument document, IReadOnlyDictionary<string, string> edits)
    {
        if (document.ZipArchivePath is { } zipPath && document.ArchiveSnapshot is { } archiveSnap)
            _ = SaveBackupManager.VerifyFileSnapshot(zipPath, archiveSnap, GameDataTableParser.MaximumZipArchiveBytes);
        else
            _ = SaveBackupManager.VerifyFileSnapshot(document.FilePath, document.Snapshot);
        var changes = new List<GameDataTableChange>();
        var proposed = new Dictionary<string, string>(StringComparer.Ordinal);
        var recordTitles = document.Records.ToDictionary(record => record.StableId, record => record.DisplayKey, StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            if (!document.Slots.TryGetValue(edit.Key, out var slot) || edit.Value == null || edit.Value.Length > 4096
                || edit.Value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                throw new InvalidDataException("字段不在当前表内或拟改值超出安全范围。");
            string normalizedValue = Normalize(document.Format, slot.Field, edit.Value);
            if (normalizedValue == slot.Field.OriginalValue) continue;
            changes.Add(new(edit.Key, slot.Field.Name, slot.Field.LineNumber, slot.Field.OriginalValue, normalizedValue)
            {
                RecordTitle = recordTitles[edit.Key[..edit.Key.LastIndexOf('/')]]
            });
            proposed.Add(edit.Key, normalizedValue);
        }
        byte[] replacement;
        try { replacement = PatchAndValidate(document, proposed); }
        catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or InvalidOperationException)
        { throw new InvalidDataException("拟改值无法以原编码或格式安全表示。", ex); }
        return new(this, document, changes.AsReadOnly(), replacement);
    }

    internal static string Normalize(GameDataTableFormat format, GameDataTableField field, string value)
    {
        string type = field.ValueType;
        string classified = GameDataTableField.Classify(value);
        bool typeOk = type switch
        {
            // Integer literals must fit a supported integer type, even in a floating-point column.
            "Float" => classified == "Integer" || classified == "Float" && value.AsSpan().IndexOfAny('.', 'e', 'E') >= 0,
            "Integer" or "Boolean" => classified == type,
            "Null" => value == "null",
            _ => true
        };
        if (!typeOk)
            throw new InvalidDataException("拟改值必须保持原标量类型。");
        return (format, type) switch
        {
            (GameDataTableFormat.Json or GameDataTableFormat.Toml, "Boolean") => bool.Parse(value.Trim()) ? "true" : "false",
            (GameDataTableFormat.Toml, "Float") when classified == "Integer" => JsonNumberToken(value) + ".0",
            (GameDataTableFormat.Json or GameDataTableFormat.Toml, "Float" or "Integer") => JsonNumberToken(value),
            _ => value
        };
    }

    internal static byte[] PatchAndValidate(GameDataTableDocument document, IReadOnlyDictionary<string,string> edits)
    {
        byte[] replacement = Patch(document, edits);
        Validate(document, edits, replacement);
        return replacement;
    }

    // The invariant numeric input also accepts +.5, 01 and 1.e2. Keep the digits, including
    // low-order digits beyond Double precision, while spelling these forms as JSON numbers.
    static string JsonNumberToken(string input)
    {
        var value = input.AsSpan().Trim();
        bool negative = value[0] == '-';
        if (value[0] is '+' or '-') value = value[1..];
        int split = value.IndexOfAny('.', 'e', 'E');
        if (split < 0) split = value.Length;
        var whole = value[..split].TrimStart('0');
        string suffix = value[split..].ToString();
        if (suffix.StartsWith('.') && (suffix.Length == 1 || suffix[1] is 'e' or 'E'))
            suffix = suffix.Insert(1, "0");
        return (negative ? "-" : "") + (whole.IsEmpty ? "0" : whole.ToString()) + suffix;
    }

    static byte[] Patch(GameDataTableDocument document, IReadOnlyDictionary<string, string> edits)
    {
        using var output = new MemoryStream();
        int cursor = 0;
        foreach (var edit in edits.Select(p => (Slot: document.Slots[p.Key], Value: p.Value)).OrderBy(p => p.Slot.Offset))
        {
            if (edit.Slot.Offset < cursor) throw new InvalidDataException("修改槽位重叠。");
            output.Write(document.Snapshot.Bytes.AsSpan(cursor, edit.Slot.Offset - cursor));
            output.Write(edit.Slot.Encode(edit.Value));
            cursor = edit.Slot.Offset + edit.Slot.Length;
            if (output.Length > GameDataTableParser.Budget(document.FilePath)) throw new InvalidDataException("修改后数据表超出大小上限。");
        }
        output.Write(document.Snapshot.Bytes.AsSpan(cursor));
        return output.ToArray();
    }

    static void Validate(GameDataTableDocument original, IReadOnlyDictionary<string, string> edits, byte[] bytes)
    {
        static bool MatchesExpectedValue(GameDataTableFormat format, string expectedType, string expectedValue, GameDataTableField after, bool edited)
        {
            if (format == GameDataTableFormat.Json && edited && expectedType == "Float")
                return after.ValueType is "Float" or "Integer" && after.OriginalValue == expectedValue;
            if (edited && format is (GameDataTableFormat.Csv or GameDataTableFormat.Tsv or GameDataTableFormat.Xml or GameDataTableFormat.SectionKeyValue)
                && expectedType == "Float" && after.ValueType == "Integer")
                return after.OriginalValue == expectedValue;
            if (after.ValueType != expectedType) return false;
            if (format == GameDataTableFormat.Json && edited && expectedType == "Boolean")
                return string.Equals(after.OriginalValue, expectedValue, StringComparison.OrdinalIgnoreCase);
            return after.OriginalValue == expectedValue;
        }

        var updated = GameDataTableParser.Parse(original.FilePath, new(bytes, original.LastWriteUtc, SaveFileSnapshot.Hash(bytes)));
        if (updated.Format != original.Format || updated.EncodingName != original.EncodingName
            || updated.Records.Count != original.Records.Count || updated.FieldCount != original.FieldCount
            || original.Slots.Any(pair => !updated.Slots.TryGetValue(pair.Key, out var after)
                || after.Field.Name != pair.Value.Field.Name
                || !MatchesExpectedValue(original.Format, pair.Value.Field.ValueType,
                    edits.GetValueOrDefault(pair.Key, pair.Value.Field.OriginalValue), after.Field, edits.ContainsKey(pair.Key))))
            throw new InvalidDataException("写回后字段、类型、编码或目标值未通过重新解析核对。");
    }

    public SaveWriteReceipt Write(GameDataTablePreview preview)
    {
        if (!ReferenceEquals(preview.Owner, this) || preview.Changes.Count == 0)
            throw new InvalidDataException("请先在当前窗口预览实际改动。");
        var edits = new ReadOnlyDictionary<string, string>(preview.Changes.ToDictionary(c => c.SlotId, c => c.After));
        if (preview.Document.ZipArchivePath is { } zipPath && preview.Document.ZipEntryPath is { } entryPath
            && preview.Document.ArchiveSnapshot is { } archiveSnap)
        {
            RequireWritable(zipPath);
            byte[] rebuiltZip = RebuildZipReplacingEntry(archiveSnap.Bytes, entryPath, preview.Bytes);
            var receipt = backups.WriteValidatedFile(zipPath, archiveSnap, rebuiltZip,
                zipBytes =>
                {
                    byte[] extracted = GameDataTableParser.ReadZipEntryBytes(zipBytes, entryPath);
                    Validate(preview.Document, edits, extracted);
                },
                GameDataTableParser.MaximumZipArchiveBytes);
            return receipt with { FilePath = preview.FilePath };
        }
        return backups.WriteValidatedFile(preview.FilePath, preview.Document.Snapshot, preview.Bytes,
            bytes => Validate(preview.Document, edits, bytes));
    }

    public SaveWriteReceipt RestoreBackup(GameDataTableDocument current, SaveBackupInfo backup)
    {
        if (current.ZipArchivePath is { } zipPath && current.ZipEntryPath is { } entryPath
            && current.ArchiveSnapshot is { } archiveSnap)
        {
            RequireWritable(zipPath);
            _ = SaveBackupManager.VerifyFileSnapshot(zipPath, archiveSnap, GameDataTableParser.MaximumZipArchiveBytes);
            var source = backups.ReadVerifiedFileBackup(zipPath, backup, GameDataTableParser.MaximumZipArchiveBytes);
            byte[] restoredEntry = GameDataTableParser.ReadZipEntryBytes(source.Bytes, entryPath);
            var parsed = GameDataTableParser.Parse(current.FilePath, new(restoredEntry, source.LastWriteUtc, SaveFileSnapshot.Hash(restoredEntry)));
            if (parsed.Format != current.Format) throw new InvalidDataException("备份格式与当前数据表不匹配。");
            var receipt = backups.WriteValidatedFile(zipPath, archiveSnap, source.Bytes, bytes =>
            {
                if (SaveFileSnapshot.Hash(bytes) != source.Sha256) throw new InvalidDataException("恢复临时文件与备份不一致。");
            }, GameDataTableParser.MaximumZipArchiveBytes);
            return receipt with { FilePath = current.FilePath };
        }
        _ = SaveBackupManager.VerifyFileSnapshot(current.FilePath, current.Snapshot);
        var plainSource = backups.ReadVerifiedFileBackup(current.FilePath, backup);
        var plainParsed = GameDataTableParser.Parse(current.FilePath, plainSource);
        if (plainParsed.Format != current.Format) throw new InvalidDataException("备份格式与当前数据表不匹配。");
        return backups.WriteValidatedFile(current.FilePath, current.Snapshot, plainSource.Bytes, bytes =>
        {
            if (SaveFileSnapshot.Hash(bytes) != plainSource.Sha256) throw new InvalidDataException("恢复临时文件与备份不一致。");
        });
    }

    static void RequireWritable(string path)
    {
        SavePaths.CheckLinks(path);
        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            throw new InvalidDataException("这个压缩包是只读的，原文件没有改动。");
    }

    static byte[] RebuildZipReplacingEntry(byte[] originalZip, string targetEntryPath, byte[] replacementBytes)
    {
        using var inStream = new MemoryStream(originalZip, writable: false);
        using var inArchive = new ZipArchive(inStream, ZipArchiveMode.Read, leaveOpen: false);
        const int limit = GameDataTableParser.MaximumZipArchiveBytes;
        if (inArchive.Entries.Count > ArchiveEntryPolicy.MaximumEntries || !ArchiveEntryPolicy.SafeName(targetEntryPath))
            throw new InvalidDataException("压缩包内的文件过多或名称无效。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = replacementBytes.Length;
        foreach (var member in inArchive.Entries)
        {
            if (!ArchiveEntryPolicy.Readable(member, limit, true) ||
                !names.Add(member.FullName.TrimEnd('/').Normalize()) || (total += member.Length) > 2L*limit)
                throw new InvalidDataException("压缩包包含无法核对的文件或内容过大，请保留原件。");
        }
        using var outStream = new MemoryStream(originalZip.Length + Math.Max(4096, replacementBytes.Length));
        bool replaced = false;
        using (var outArchive = new ZipArchive(outStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            outArchive.Comment = inArchive.Comment;
            foreach (var entry in inArchive.Entries)
            {
                bool isTarget = entry.FullName.Equals(targetEntryPath, StringComparison.OrdinalIgnoreCase);
                var level = entry.CompressedLength == entry.Length && entry.Length > 0
                    ? CompressionLevel.NoCompression
                    : CompressionLevel.Optimal;
                var newEntry = outArchive.CreateEntry(entry.FullName, level);
                newEntry.LastWriteTime = entry.LastWriteTime;
                newEntry.ExternalAttributes = entry.ExternalAttributes;
                newEntry.Comment = entry.Comment;
                using var dst = newEntry.Open();
                if (isTarget)
                {
                    dst.Write(replacementBytes, 0, replacementBytes.Length);
                    replaced = true;
                }
                else
                {
                    dst.Write(ArchiveEntryPolicy.Read(entry,limit));
                }
            }
        }
        if (outStream.Length > limit) throw new InvalidDataException("修改后压缩包超过安全大小，请保留原件。");
        if (!replaced)
            throw new InvalidDataException($"ZIP 包中未找到目标数据表条目：{targetEntryPath}");
        return outStream.ToArray();
    }
}
