using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheatL.Core.SaveFiles;

public sealed record SaveFieldChange(string Path, string Before, string After);

public sealed record SaveBackupInfo(string FilePath, string BackupPath, string Sha256, DateTimeOffset CreatedUtc)
{
    public string? JournalHashes {get;init;}
}

public sealed record SaveWriteReceipt(string FilePath, string Sha256, SaveBackupInfo Backup)
{
    public string RetainedDisplacedPath { get; init; } = "";
}

public sealed class SavePreview
{
    internal SavePreview(SaveBackupManager owner, SaveDocument document, IReadOnlyList<SaveFieldChange> changes,
        byte[] replacement, string? recalculatedChecksumSummary = null)
    {
        Owner = owner;
        Document = document;
        Changes = changes;
        Replacement = replacement;
        RecalculatedChecksumSummary = recalculatedChecksumSummary;
    }

    public string FilePath => Document.FilePath;
    public IReadOnlyList<SaveFieldChange> Changes { get; }
    public string? RecalculatedChecksumSummary { get; }
    internal SaveBackupManager Owner { get; }
    internal SaveDocument Document { get; }
    internal byte[] Replacement { get; }
}

public sealed class SaveBackupManager
{
    const string ManifestExtension = ".manifest.json";
    const string Schema = "cheatl.save_backup/1";
    const int MaximumManifestBytes = 16 * 1024;
    static readonly object[] WriteGates = Enumerable.Range(0, 32).Select(_ => new object()).ToArray();
    static readonly StringComparer SavePathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    static readonly JsonSerializerOptions ManifestOptions = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    readonly string backupDirectory;

    sealed record BackupManifest(string Schema, string FilePath, string BackupFile, string Sha256, int Length, DateTimeOffset CreatedUtc)
    {
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
        public string? PagesSha {get;init;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
        public string? IndexSha {get;init;}
    }

    public SaveBackupManager(string backupDirectory)
    {
        this.backupDirectory = Path.TrimEndingDirectorySeparator(SavePaths.Normalize(backupDirectory));
        if (this.backupDirectory == Path.GetPathRoot(this.backupDirectory))
            throw new InvalidDataException("备份目录须为独立本地文件夹。");
    }

    public SavePreview Preview(SaveDocument document, IReadOnlyDictionary<string, string> edits)
    {
        CheckDestination(document.FilePath);
        _ = VerifySnapshot(document);
        if (document.Layout.Slots.Count == 0)
            throw new InvalidDataException(document.ReadOnlyReason);
        if (edits.Count > document.Layout.Slots.Count)
            throw new InvalidDataException("待改属性数量超过可编辑范围。");
        var replacements = new List<SaveEdit>();
        foreach (var edit in edits)
        {
            if (!document.Layout.Slots.TryGetValue(edit.Key, out var slot)
                || edit.Value == null || edit.Value.Length > SaveFormatDetector.MaximumTargetLength
                || edit.Value.Any(c => char.IsControl(c) && !(slot.Field.ValueType is "CsvText" or "PhpString"
                    && c is '\r' or '\n' or '\t')))
                throw new InvalidDataException("待改字段不在当前安全范围，或目标含控制符、超出长度上限。");
            string after;
            byte[] bytes;
            try { (after, bytes) = slot.Encode(edit.Value); }
            catch (ArgumentException error) { throw new InvalidDataException("待改目标编码无效。", error); }
            bool changed = document.Layout.Rewrite != null ? after != slot.Field.RawValue
                : !bytes.AsSpan().SequenceEqual(document.Layout.Payload.AsSpan(slot.Offset, slot.Length));
            if (changed)
                replacements.Add(new(edit.Key, slot.Offset, slot.Length, slot.Field.RawValue, after, bytes));
        }
        var changes = replacements.Select(edit => new SaveFieldChange(edit.Path, edit.Before, edit.After)).ToList().AsReadOnly();
        if (changes.Count == 0) return new(this, document, changes, document.Snapshot.Bytes);
        string? recalculatedChecksumSummary = null;
        byte[] replacement;
        if (document.Layout.Rewrite is { } rewrite)
        {
            replacement = rewrite(replacements);
        }
        else
        {
            replacement = ReplaceFields(document.Layout, document.Format, document.Snapshot.Bytes, replacements, out recalculatedChecksumSummary);
        }
        if (recalculatedChecksumSummary == null
            && document.Layout.Rewrite == null && document.Layout.UpdateLengths == null
            && ReferenceEquals(document.Layout.Payload, document.Snapshot.Bytes)
            && document.Format is SaveFormat.Unknown or SaveFormat.UnrealGvas or SaveFormat.UnrealGvasModern or SaveFormat.Ini or SaveFormat.Json or SaveFormat.Xml)
        {
            var editedSpans = replacements.Select(edit => (edit.Offset, edit.Length)).ToArray();
            if (SaveChecksumPatcher.TryRecalculateIfSafe(document.Snapshot.Bytes, replacement, editedSpans, out var recalculated)
                && recalculated != null)
            {
                recalculatedChecksumSummary = recalculated.Summary;
            }
        }
        VerifyChanges(document, changes, replacement, recalculatedChecksumSummary != null);
        return new(this, document, changes, replacement, recalculatedChecksumSummary);
    }

    internal static byte[] ReplaceFields(
        SaveLayout layout,
        SaveFormat format,
        byte[] originalSnapshotBytes,
        List<SaveEdit> changes,
        out string? innerChecksumSummary)
    {
        innerChecksumSummary = null;
        bool isWrapped = !ReferenceEquals(layout.Payload, originalSnapshotBytes);
        int maxPayloadBytes = isWrapped ? 64 * 1024 * 1024 : SaveFormatDetector.MaximumBytes;
        long length = (long)layout.Payload.Length + changes.Sum(change => (long)change.Replacement.Length - change.Length);
        if (length < 0 || length > maxPayloadBytes)
            throw new InvalidDataException(isWrapped
                ? "修改后内层解压存档超过 64 MiB 上限。"
                : $"修改后存档超过 {SaveFormatDetector.MaximumBytes / (1024 * 1024)} MiB 上限。");
        var result = new byte[(int)length];
        int read = 0, written = 0;
        foreach (var change in changes.OrderBy(change => change.Offset))
        {
            if (change.Offset < read) throw new InvalidDataException("待改字段的字节范围重叠。");
            int unchanged = change.Offset - read;
            layout.Payload.AsSpan(read, unchanged).CopyTo(result.AsSpan(written));
            written += unchanged;
            change.Replacement.CopyTo(result.AsSpan(written));
            written += change.Replacement.Length;
            read = change.Offset + change.Length;
        }
        layout.Payload.AsSpan(read).CopyTo(result.AsSpan(written));
        layout.UpdateLengths?.Invoke(result, changes);
        if (layout.VerifiedGvasTail)
        {
            var spans = changes.Select(e => (e.Offset, e.Length)).ToArray();
            if (!SaveChecksumPatcher.TryRecalculateIfSafe(layout.Payload, result, spans, true, out var checksum)
                || checksum == null)
                throw new InvalidDataException("GVAS 尾部校验未能安全重算。");
            innerChecksumSummary = (isWrapped ? "内层 " : "") + checksum.Summary;
        }
        // Wrappers need any validated inner checksum before recompression.
        else if (layout.UpdateLengths == null && !ReferenceEquals(layout.Payload, originalSnapshotBytes)
            && format is SaveFormat.Compressed or SaveFormat.Unknown or SaveFormat.UnrealGvas or SaveFormat.UnrealGvasModern or SaveFormat.Ini or SaveFormat.Json or SaveFormat.Xml)
        {
            var editedSpans = changes.Select(edit => (edit.Offset, edit.Length)).ToArray();
            if (SaveChecksumPatcher.TryRecalculateIfSafe(layout.Payload, result, editedSpans, out var innerCs)
                && innerCs != null)
            {
                innerChecksumSummary = "内层 " + innerCs.Summary;
            }
        }
        byte[] wrapped = layout.Wrap(result);
        if (wrapped.Length > SaveFormatDetector.MaximumBytes)
            throw new InvalidDataException("修改后存档超过 8 MiB 上限。");
        return wrapped;
    }

    static void VerifyChanges(SaveDocument original, IReadOnlyList<SaveFieldChange> changes, byte[] replacement, bool checksumUpdated)
    {
        var result = original.Layout.Reparse != null
            ? original.Layout.Reparse(replacement)
            : SaveFormatDetector.Parse(original.FilePath, replacement);
        if (result.Format != original.Format || result.ClassName != original.ClassName
            || result.Slots.Count != original.Layout.Slots.Count || changes.Any(change =>
                !result.Slots.TryGetValue(change.Path, out var slot) || change.After != slot.Field.RawValue
                || slot.Field.ValueType != original.Layout.Slots[change.Path].Field.ValueType))
            throw new InvalidDataException("修改内容重新解析后与原格式、类型或预览目标不一致。");
        if (original.Format is SaveFormat.Sjson or SaveFormat.GodotResource or SaveFormat.Nrbf
            or SaveFormat.Nbt or SaveFormat.MessagePack or SaveFormat.OdinBinary or SaveFormat.Cbor or SaveFormat.Bson or SaveFormat.Plist
            or SaveFormat.UnityYaml or SaveFormat.Protobuf or SaveFormat.KeyValues or SaveFormat.Clausewitz
            or SaveFormat.EasySave3 or SaveFormat.Sol or SaveFormat.JsonLines or SaveFormat.Xml
            or SaveFormat.Sqlite or SaveFormat.Ini or SaveFormat.Json or SaveFormat.Base64Json
            or SaveFormat.Pickle or SaveFormat.Properties or SaveFormat.Csv or SaveFormat.Tsv or SaveFormat.PhpSerialized or SaveFormat.GodotText
            or SaveFormat.UnrealGvas or SaveFormat.UnrealGvasModern or SaveFormat.Compressed)
        {
            var edited = changes.Select(c=>c.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var (path, prior) in original.Layout.Slots)
            {
                if (edited.Contains(path)) continue;
                if (!result.Slots.TryGetValue(path,out var current) || prior.Field.ValueType != current.Field.ValueType ||
                    prior.Field.RawValue != current.Field.RawValue && !(checksumUpdated && VerifiedDigest(prior,current)))
                    throw new InvalidDataException("回读发现未选字段变化，已停止写入。");
            }

            // Only the exact digest slot may have changed automatically. Verify
            // both byte ranges independently, since an earlier edit may move it.
            bool VerifiedDigest(SaveSlot oldSlot, SaveSlot newSlot) =>
                SaveChecksumPatcher.TryDetectUnambiguous(original.Layout.Payload, out var before)
                && SaveChecksumPatcher.TryDetectUnambiguous(result.Payload, out var after)
                && before is { IsAsciiHex:true } && after is { IsAsciiHex:true }
                && before.Algorithm == after.Algorithm && before.Position == after.Position
                && before.ChecksumOffset == oldSlot.Offset && before.ChecksumLength == oldSlot.Length
                && after.ChecksumOffset == newSlot.Offset && after.ChecksumLength == newSlot.Length;
        }
    }

    public SaveWriteReceipt Write(SavePreview preview)
    {
        if (!ReferenceEquals(this, preview.Owner) || preview.Changes.Count == 0)
            throw new InvalidDataException("请先在本窗口生成包含实际更改的预览。");
        return Replace(preview.Document, preview.Replacement,
            data => VerifyChanges(preview.Document, preview.Changes, data, preview.RecalculatedChecksumSummary != null));
    }

    public IReadOnlyList<SaveBackupInfo> ListBackups(string filePath) => ListBackups(filePath, SaveFormatDetector.MaximumBytes);

    internal IReadOnlyList<SaveBackupInfo> ListBackups(string filePath, int maxBytes)
    {
        string path = SavePaths.Normalize(filePath);
        SavePaths.CheckLinks(backupDirectory);
        if (!Directory.Exists(backupDirectory)) return [];
        var found = new List<SaveBackupInfo>();
        foreach (string manifest in Directory.EnumerateFiles(backupDirectory, "*" + ManifestExtension))
        {
            try
            {
                var (info, length) = ReadManifest(manifest, maxBytes);
                if (info.FilePath.Equals(path, SavePaths.Comparison))
                {
                    SavePaths.CheckLinks(info.BackupPath);
                    if (new FileInfo(info.BackupPath).Length == length) found.Add(info);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException or ArgumentException) { }
        }
        return found.OrderByDescending(info => info.CreatedUtc).ThenBy(info => info.BackupPath, SavePathComparer)
            .Take(2048).ToArray();
    }

    public SaveWriteReceipt RestoreBackup(SaveDocument current, SaveBackupInfo backup)
    {
        CheckDestination(current.FilePath);
        if (current.Layout.Slots.Count == 0)
            throw new InvalidDataException("当前存档格式或结构为只读，未恢复。");
        var (snapshot, layout) = ReadVerifiedBackup(current, backup);
        if (layout.Slots.Count == 0)
            throw new InvalidDataException("备份结构为只读，未恢复。");
        return Replace(current, snapshot.Bytes, data =>
        {
            if (SaveFileSnapshot.Hash(data) != snapshot.Sha256)
                throw new InvalidDataException("恢复临时文件与备份内容不一致。");
        },snapshot.Journal);
    }

    /// <summary>
    /// Verifies a historical backup independently of whether the current save file is parseable, damaged, empty, or missing.
    /// </summary>
    public string VerifyBackupForRescueSha256(string targetFilePath, SaveBackupInfo backup)
        => VerifyBackupForRescue(targetFilePath, backup).Sha256;

    internal SaveFileSnapshot VerifyBackupForRescue(string targetFilePath, SaveBackupInfo backup)
    {
        string normalizedTarget = SavePaths.Normalize(targetFilePath);
        CheckDestination(normalizedTarget);
        string path = SavePaths.Normalize(backup.BackupPath);
        if (!string.Equals(Path.GetDirectoryName(path), backupDirectory, SavePaths.Comparison))
            throw new InvalidDataException("备份不在当前独立备份目录内。");
        var (actual, length) = ReadManifest(path + ManifestExtension, SaveFormatDetector.MaximumBytes);
        if (actual != backup || !actual.FilePath.Equals(normalizedTarget, SavePaths.Comparison))
            throw new InvalidDataException("备份清单未与目标路径和所选备份匹配。");
        var snapshot = SaveFormatDetector.ReadSnapshot(path, SaveFormatDetector.MaximumBytes);
        if (snapshot.Bytes.Length != length || snapshot.Sha256 != actual.Sha256)
            throw new InvalidDataException("备份文件长度或 SHA-256 核验失败，可能已损坏。");
        if (actual.JournalHashes != null)
        {
            var journal = new SqliteJournal(
                SaveFormatDetector.ReadSnapshot(path + SqliteJournal.LogCopy, SaveFormatDetector.MaximumBytes),
                SaveFormatDetector.ReadSnapshot(path + SqliteJournal.IndexCopy, SaveFormatDetector.MaximumBytes));
            if (journal.Wal.Sha256 + journal.Shm.Sha256 != actual.JournalHashes)
                throw SqliteJournal.Bad();
            snapshot = snapshot with { Journal = journal };
        }
        return snapshot;
    }

    /// <summary>
    /// Exports a SHA-256 verified backup to a separate user-selected safe file path without touching the current save file.
    /// </summary>
    public string ExportVerifiedBackupCopy(string targetFilePath, SaveBackupInfo backup, string destinationPath)
    {
        string dest = SavePaths.Normalize(destinationPath);
        CheckDestination(dest);
        var snapshot = VerifyBackupForRescue(targetFilePath, backup);
        string? dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        DurableWrite(dest, snapshot.Bytes);
        var written = SaveFormatDetector.ReadSnapshot(dest, SaveFormatDetector.MaximumBytes);
        if (written.Sha256 != snapshot.Sha256)
            throw new IOException("另存备份副本后 SHA-256 核对失败。");
        return dest;
    }

    /// <summary>
    /// Controlled corrupt-save rescue: restores a SHA-256 verified backup over a damaged, empty, missing, or read-only-parsed save file.
    /// Always preserves any existing file into the backup directory before atomic replacement.
    /// </summary>
    public SaveWriteReceipt RescueBackup(string targetFilePath, SaveBackupInfo backup)
    {
        string path = SavePaths.Normalize(targetFilePath);
        CheckDestination(path);
        var verified = VerifyBackupForRescue(path, backup);
        int gateIndex = (int)((uint)SavePathComparer.GetHashCode(path) % (uint)WriteGates.Length);
        lock (WriteGates[gateIndex])
        {
            string folder = Path.GetDirectoryName(path) ?? throw new InvalidDataException("无效的目标路径。");
            Directory.CreateDirectory(folder);
            if (!File.Exists(path))
            {
                string tmpNew = Path.Combine(folder, $".cheatl-rescue-{Guid.NewGuid():N}.tmp");
                try
                {
                    DurableWrite(tmpNew, verified.Bytes);
                    if (SaveFormatDetector.ReadSnapshot(tmpNew, SaveFormatDetector.MaximumBytes).Sha256 != verified.Sha256)
                        throw new IOException("救援临时文件 SHA-256 核对失败。");
                    File.Move(tmpNew, path, overwrite: false);
                    if (SaveFormatDetector.ReadSnapshot(path, SaveFormatDetector.MaximumBytes).Sha256 != verified.Sha256)
                        throw new IOException("救援恢复后文件 SHA-256 核对失败。");
                    return new SaveWriteReceipt(path, verified.Sha256, backup);
                }
                finally { _ = DeleteIfPossible(tmpNew); }
            }

            if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                throw new InvalidDataException("目标文件已设为系统只读，请先取消只读属性或改用「另存安全副本」。");
            var existingSnapshot = SaveFormatDetector.ReadSnapshot(path, SaveFormatDetector.MaximumBytes);
            var preRescueBackup = CreateBackup(path, existingSnapshot);
            string temporary = Path.Combine(folder, $".cheatl-rescue-{Guid.NewGuid():N}.tmp");
            string displaced = Path.Combine(folder, $".cheatl-displaced-{Guid.NewGuid():N}.bak");
            try
            {
                DurableWrite(temporary, verified.Bytes);
                if (SaveFormatDetector.ReadSnapshot(temporary, SaveFormatDetector.MaximumBytes).Sha256 != verified.Sha256)
                    throw new IOException("救援临时文件 SHA-256 核对失败，原文件未动。");
                File.Replace(temporary, path, displaced, ignoreMetadataErrors: false);
                if (SaveFormatDetector.ReadSnapshot(path, SaveFormatDetector.MaximumBytes).Sha256 != verified.Sha256)
                    throw new IOException($"救援替换后 SHA-256 核对失败；已保留原文件备份：{preRescueBackup.BackupPath}");
                var receipt = new SaveWriteReceipt(path, verified.Sha256, preRescueBackup);
                return DeleteIfPossible(displaced) ? receipt : receipt with { RetainedDisplacedPath = displaced };
            }
            finally { _ = DeleteIfPossible(temporary); }
        }
    }

    internal SaveLayout ReadBackupForReview(SaveDocument current, SaveBackupInfo backup)
    {
        CheckDestination(current.FilePath);
        if (current.Layout.Payload.Length == 0)
            throw new InvalidDataException("当前存档没有可对照的结构。");
        _ = VerifySnapshot(current);
        return ReadVerifiedBackup(current, backup).Layout;
    }

    (SaveFileSnapshot Snapshot, SaveLayout Layout) ReadVerifiedBackup(SaveDocument current, SaveBackupInfo backup)
    {
        string path = SavePaths.Normalize(backup.BackupPath);
        if (!string.Equals(Path.GetDirectoryName(path), backupDirectory, SavePaths.Comparison))
            throw new InvalidDataException("备份不在当前独立备份目录内。");
        var (actual, length) = ReadManifest(path + ManifestExtension);
        if (actual != backup || !actual.FilePath.Equals(current.FilePath, SavePaths.Comparison))
            throw new InvalidDataException("备份清单未与当前存档和所选备份匹配。");

        var original = SaveFormatDetector.ReadSnapshot(path);
        if (length != original.Bytes.Length || original.Sha256 != actual.Sha256)
            throw new InvalidDataException("备份长度或 SHA-256 不匹配。");
        if (actual.JournalHashes!=null)
        {
            var journal=new SqliteJournal(SaveFormatDetector.ReadSnapshot(path+SqliteJournal.LogCopy),
                SaveFormatDetector.ReadSnapshot(path+SqliteJournal.IndexCopy));
            if (journal.Wal.Sha256+journal.Shm.Sha256!=actual.JournalHashes) throw SqliteJournal.Bad();
            original=original with {Journal=journal};
        }
        // Use the original destination's extension (or active binary schema) to select the format rules.
        var backedUp = original.Journal is { } pages ? SqliteSaveReader.Read(pages.Committed(original.Bytes)) : current.Layout.Reparse != null
            ? current.Layout.Reparse(original.Bytes)
            : SaveFormatDetector.Parse(current.FilePath, original.Bytes);
        if (backedUp.Format != current.Format || backedUp.ClassName != current.ClassName || backedUp.Payload.Length == 0)
            throw new InvalidDataException("备份没有与当前存档匹配的格式、结构或存档类。");
        return (original, backedUp);
    }

    void CheckDestination(string path)
    {
        string relative = Path.GetRelativePath(backupDirectory, path);
        if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            throw new InvalidDataException("不能通过存档编辑器修改备份目录内的文件。");
        SavePaths.CheckLinks(path);
    }

    static SaveFileSnapshot VerifySnapshot(SaveDocument document)
    {
        if (document.Snapshot.Journal is { } journal)
        {
            journal.Verify(document.FilePath);
            var main=VerifyFileSnapshot(document.FilePath,document.Snapshot);
            journal.Verify(document.FilePath);
            return main with {Journal=journal};
        }
        if (document.Format == SaveFormat.Sqlite && SqliteSaveReader.HasSidecar(document.FilePath))
            throw new InvalidDataException("SQLite 日志或 WAL 已出现，请关闭使用该存档的程序并重新打开。");
        var actual = SaveFormatDetector.ReadSnapshot(document.FilePath);
        if (!actual.Matches(document.Snapshot))
            throw new InvalidDataException("存档修改时间或 SHA-256 已变化，请重新打开并核对。");
        if (document.Format == SaveFormat.Sqlite && SqliteSaveReader.HasSidecar(document.FilePath))
            throw new InvalidDataException("核对期间出现 SQLite 日志或 WAL，存档未替换。");
        return actual;
    }

    // Data tables share this transaction without adopting save-format dispatch or its parser.
    internal static SaveFileSnapshot VerifyFileSnapshot(string path, SaveFileSnapshot expected, int maxBytes = SaveFormatDetector.MaximumBytes)
    {
        var actual = SaveFormatDetector.ReadSnapshot(path, maxBytes);
        if (actual.Bytes.Length != expected.Bytes.Length || !actual.Matches(expected))
            throw new InvalidDataException("文件长度、修改时间或 SHA-256 已变化，请重新打开并核对。");
        return actual;
    }

    internal SaveFileSnapshot ReadVerifiedFileBackup(string filePath, SaveBackupInfo backup, int maxBytes = SaveFormatDetector.MaximumBytes)
    {
        CheckDestination(filePath);
        string path = SavePaths.Normalize(backup.BackupPath);
        if (!string.Equals(Path.GetDirectoryName(path), backupDirectory, SavePaths.Comparison))
            throw new InvalidDataException("备份不在当前独立备份目录内。");
        var (actual, length) = ReadManifest(path + ManifestExtension, maxBytes);
        if (actual != backup || !actual.FilePath.Equals(filePath, SavePaths.Comparison))
            throw new InvalidDataException("备份清单与当前文件不匹配。");
        var snapshot = SaveFormatDetector.ReadSnapshot(path, maxBytes);
        if (snapshot.Bytes.Length != length || snapshot.Sha256 != actual.Sha256)
            throw new InvalidDataException("备份长度或 SHA-256 不匹配。");
        return snapshot;
    }

    internal SaveWriteReceipt WriteValidatedFile(string path, SaveFileSnapshot snapshot, byte[] replacement, Action<byte[]> validate,
        int maxBytes = SaveFormatDetector.MaximumBytes)
    {
        path = SavePaths.Normalize(path);
        int gateIndex = (int)((uint)SavePathComparer.GetHashCode(path) % (uint)WriteGates.Length);
        lock (WriteGates[gateIndex])
            return ReplaceFileUnderGate(path, replacement, validate, () => VerifyFileSnapshot(path, snapshot, maxBytes));
    }

    SaveWriteReceipt Replace(SaveDocument current, byte[] replacement, Action<byte[]> validate,SqliteJournal? incoming=null)
    {
        int gateIndex = (int)((uint)SavePathComparer.GetHashCode(current.FilePath) % (uint)WriteGates.Length);
        lock (WriteGates[gateIndex])
        {
            if (current.Snapshot.Journal!=null || incoming!=null) return PublishJournalSet(current,replacement,validate,incoming);
            return ReplaceUnderGate(current, replacement, validate);
        }
    }

    SaveWriteReceipt ReplaceUnderGate(SaveDocument current, byte[] replacement, Action<byte[]> validate)
        => ReplaceFileUnderGate(current.FilePath, replacement, validate, () => VerifySnapshot(current));

    SaveWriteReceipt ReplaceFileUnderGate(string path, byte[] replacement, Action<byte[]> validate, Func<SaveFileSnapshot> verify)
    {
        CheckDestination(path);
        using var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var original = verify();
        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            throw new InvalidDataException("目标文件已设为只读，未创建备份或替换文件。");
        string folder = Path.GetDirectoryName(path)!;
        string temporary = Path.Combine(folder, $".cheatl-save-{Guid.NewGuid():N}.tmp");
        string displaced = Path.Combine(folder, $".cheatl-displaced-{Guid.NewGuid():N}.bak");
        try
        {
            DurableWrite(temporary, replacement);
            var proposed = SaveFormatDetector.ReadSnapshot(temporary);
            string expectedSha = SaveFileSnapshot.Hash(replacement);
            if (proposed.Sha256 != expectedSha)
                throw new IOException("临时文件 SHA-256 核对失败，原存档未替换。");
            validate(proposed.Bytes);
            _ = verify();
            var backup = CreateBackup(path, original);
            try
            {
                _ = verify();
                File.Replace(temporary, path, displaced, ignoreMetadataErrors: false);
            }
            catch
            {
                // A failed replace can leave a displaced file. Keep every recovery copy in that case.
                if (!File.Exists(displaced) && File.Exists(path) && SaveFormatDetector.ReadSnapshot(path).Sha256 == original.Sha256)
                {
                    DeleteIfPossible(backup.BackupPath + ManifestExtension);
                    DeleteIfPossible(backup.BackupPath);
                }
                throw;
            }
            if (SaveFormatDetector.ReadSnapshot(displaced).Sha256 != original.Sha256)
                throw new IOException($"替换时发现路径被其他程序改动。已完整保留换出的文件，请核对后再继续：{displaced}");
            if (SaveFormatDetector.ReadSnapshot(path).Sha256 != expectedSha)
                throw new IOException($"替换后存档 SHA-256 核对失败。已保留备份：{backup.BackupPath}");
            var receipt = new SaveWriteReceipt(path, expectedSha, backup);
            return DeleteIfPossible(displaced) ? receipt : receipt with { RetainedDisplacedPath = displaced };
        }
        finally
        {
            _ = DeleteIfPossible(temporary);
        }
    }

    // Three filesystem entries have no shared rename operation. Keep the original set until
    // all output hashes match. A failed operation can also be recovered from the manifest.
    SaveWriteReceipt PublishJournalSet(SaveDocument doc,byte[] main,Action<byte[]> validate,SqliteJournal? incoming)
    {
        string path=doc.FilePath;
        var old=doc.Snapshot.Journal;
        CheckDestination(path);
        string temp=Path.Combine(Path.GetDirectoryName(path)!, ".cheatl-"+Guid.NewGuid().ToString("N"));
        using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        using var wal=old==null?null:new FileStream(path+"-wal",FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        using var shm=old==null?null:new FileStream(path+"-shm",FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        var original=VerifySnapshot(doc);
        var parts=new List<(string Suffix,byte[] Bytes)>{("",main)};
        if (incoming!=null)
        {
            _=incoming.Committed(main);
            parts.Add(("-wal",incoming.Wal.Bytes));parts.Add(("-shm",incoming.Shm.Bytes));
        }
        string[] live=old==null ? [""] : ["","-wal","-shm"];
        if (live.Any(s=>File.GetAttributes(path+s).HasFlag(FileAttributes.ReadOnly))) throw SqliteJournal.Bad();
        var parked=new List<string>();
        var published=new List<string>();
        try
        {
            foreach(var (suffix,bytes) in parts)
            {
                DurableWrite(temp+suffix,bytes);
                if (SaveFormatDetector.ReadSnapshot(temp+suffix).Sha256!=SaveFileSnapshot.Hash(bytes)) throw SqliteJournal.Bad();
            }
            validate(main);
            var backup=CreateBackup(path,original);
            _=VerifySnapshot(doc);
            try
            {
                // Remove the name of the main file first. Publish it last, with all dependencies ready.
                foreach(var suffix in live)
                {
                    File.Move(path+suffix,temp+".old"+suffix);
                    parked.Add(suffix);
                }
                foreach(var (suffix,_) in parts.AsEnumerable().Reverse())
                {
                    if (suffix=="" && (incoming==null ? SqliteSaveReader.HasSidecar(path) :
                        File.Exists(path+"-journal") || !File.Exists(path+"-wal") || !File.Exists(path+"-shm")))
                        throw SqliteJournal.Bad();
                    File.Move(temp+suffix,path+suffix);
                    published.Add(suffix);
                }
                foreach(var (suffix,bytes) in parts)
                    if (SaveFormatDetector.ReadSnapshot(path+suffix).Sha256!=SaveFileSnapshot.Hash(bytes)) throw SqliteJournal.Bad();
            }
            catch
            {
                foreach(var suffix in published.AsEnumerable().Reverse())
                    File.Move(path+suffix,temp+suffix);
                foreach(var suffix in parked.AsEnumerable().Reverse())
                    File.Move(temp+".old"+suffix,path+suffix);
                throw;
            }
            foreach(var suffix in parked) DeleteIfPossible(temp+".old"+suffix);
            return new(path,SaveFileSnapshot.Hash(main),backup);
        }
        finally {foreach(var (suffix,_) in parts) DeleteIfPossible(temp+suffix);}
    }

    SaveBackupInfo CreateBackup(string path, SaveFileSnapshot original)
    {
        SavePaths.CheckLinks(backupDirectory);
        Directory.CreateDirectory(backupDirectory);
        SavePaths.CheckLinks(backupDirectory);
        var created = DateTimeOffset.UtcNow;
        string leaf = Path.GetFileName(path);
        if (leaf.Length > 140)
        {
            int cut = char.IsHighSurrogate(leaf[139]) ? 139 : 140;
            leaf = leaf[..cut].TrimEnd('.', ' ');
        }
        if (string.IsNullOrEmpty(leaf)) leaf = "save";
        string nonce = Guid.NewGuid().ToString("N")[..8];
        string name = FormattableString.Invariant($"{created:yyyyMMddTHHmmssfffffffZ}-{original.Sha256[..8]}-{nonce}-{leaf}");
        string full = Path.Combine(backupDirectory, name);
        var manifest = new BackupManifest(Schema, path, name, original.Sha256, original.Bytes.Length, created)
        { PagesSha=original.Journal?.Wal.Sha256, IndexSha=original.Journal?.Shm.Sha256 };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        if (bytes.Length > MaximumManifestBytes)
            throw new InvalidDataException("存档路径超过备份清单上限。");
        DurableWrite(full, original.Bytes);
        bool manifestWritten = false;
        try
        {
            int backupLimit = Math.Max(SaveFormatDetector.MaximumBytes, original.Bytes.Length);
            if (SaveFormatDetector.ReadSnapshot(full, backupLimit).Sha256 != original.Sha256)
                throw new IOException("强制备份未匹配原件，原存档未替换。");
            if (original.Journal is { } journal)
            {
                DurableWrite(full+SqliteJournal.LogCopy,journal.Wal.Bytes);
                DurableWrite(full+SqliteJournal.IndexCopy,journal.Shm.Bytes);
                if (SaveFormatDetector.ReadSnapshot(full+SqliteJournal.LogCopy).Sha256!=journal.Wal.Sha256 ||
                    SaveFormatDetector.ReadSnapshot(full+SqliteJournal.IndexCopy).Sha256!=journal.Shm.Sha256) throw SqliteJournal.Bad();
            }
            DurableWrite(full + ManifestExtension, bytes);
            manifestWritten = true;
            return ReadManifest(full + ManifestExtension, backupLimit).Info;
        }
        catch
        {
            if (manifestWritten) DeleteIfPossible(full + ManifestExtension);
            if (original.Journal!=null)
            {
                DeleteIfPossible(full+SqliteJournal.LogCopy);
                DeleteIfPossible(full+SqliteJournal.IndexCopy);
            }
            DeleteIfPossible(full);
            throw;
        }
    }

    (SaveBackupInfo Info, int Length) ReadManifest(string path, int maxBytes = SaveFormatDetector.MaximumBytes)
    {
        SavePaths.CheckLinks(path);
        if (new FileInfo(path).Length > MaximumManifestBytes)
            throw new InvalidDataException("备份清单超过读取上限。");
        var snapshot = SaveFormatDetector.ReadSnapshot(path);
        if (snapshot.Bytes.Length > MaximumManifestBytes)
            throw new InvalidDataException("备份清单超过读取上限。");
        BackupManifest? data;
        try { data = JsonSerializer.Deserialize<BackupManifest>(snapshot.Bytes, ManifestOptions); }
        catch (JsonException error) { throw new InvalidDataException("备份清单结构无效。", error); }
        if (data == null || data.Schema != Schema || data.FilePath is not { Length: > 0 }
            || data.Length < 0 || data.Length > maxBytes || data.Sha256 is not { Length: 64 }
            || !data.Sha256.All(Uri.IsHexDigit) || data.CreatedUtc.Offset != TimeSpan.Zero
            || data.BackupFile != Path.GetFileName(path)[..^ManifestExtension.Length])
            throw new InvalidDataException("备份清单结构无效。");
        string backupPath = SavePaths.Normalize(Path.Combine(backupDirectory, data.BackupFile));
        var info=new SaveBackupInfo(SavePaths.Normalize(data.FilePath),backupPath,data.Sha256,data.CreatedUtc);
        if (data.PagesSha!=null || data.IndexSha!=null)
        {
            if (data.PagesSha?.Length!=64 || data.IndexSha?.Length!=64) throw SqliteJournal.Bad();
            info=info with {JournalHashes=data.PagesSha+data.IndexSha};
        }
        else if (File.Exists(backupPath+SqliteJournal.LogCopy) || File.Exists(backupPath+SqliteJournal.IndexCopy)) throw SqliteJournal.Bad();
        return (info,data.Length);
    }

    static void DurableWrite(string path, byte[] bytes)
    {
        SavePaths.CheckLinks(path);
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        try
        {
            using (file) { file.Write(bytes); file.Flush(true); }
        }
        catch { DeleteIfPossible(path); throw; }
    }

    static bool DeleteIfPossible(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
