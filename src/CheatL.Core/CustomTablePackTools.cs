using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheatL.Core;

public enum TableVersionStatus { Unknown, Match, Mismatch }
public sealed record TableReadback(string Field,string Kind,string Label,string Applied,string Observed,string Hotkey="")
{
    public double EditScale { get; init; } = 1;
    public string EditUnit { get; init; } = "";
}

public enum TableMergePolicy { KeepLocal, OverwriteConflicts, AppendOnly }

public sealed record TablePackDiff(IReadOnlyList<CustomTableEntry> Added,
    IReadOnlyList<CustomTableEntry> Removed, IReadOnlyList<CustomTableImportCandidate> Changed,
    int Identical, bool MetadataChanged, bool OrderChanged);

/// <summary>Offline only. The optional localized manifest is separate from the interoperable v1 table.</summary>
public static class CustomTablePackTools
{
    // Only the caller's in-memory readback evidence enters this method. Never infer
    // verification from a table label, hotkey, target or a file-supplied flag.
    public static CustomTablePack Share(IReadOnlyList<TableReadback> verified, CustomTableGameHint game,
        DateTimeOffset createdUtc)
    {
        if (verified.Count is <1 or >CustomTablePack.MaximumEntries)
            throw new InvalidDataException("分享需要 1 到 256 个有回读的数值。");
        var entries=new List<CustomTableEntry>();
        foreach (var value in verified.OrderBy(x=>x.Field,StringComparer.Ordinal))
        {
            var field=new EngineAttribute(value.Field,value.Applied,value.Kind,EditScale:value.EditScale,EditUnit:value.EditUnit);
            if (!EngineValueFormat.SameReading(field,value.Applied,value.Observed) || string.IsNullOrWhiteSpace(value.Applied) ||
                string.IsNullOrWhiteSpace(value.Field) || string.IsNullOrWhiteSpace(value.Label) ||
                value.Label.IndexOfAny(['\\','/'])>=0 || value.Label.Contains("://",StringComparison.Ordinal)
                || value.Field.Contains("0x",StringComparison.OrdinalIgnoreCase) || value.Field.Length>512)
                throw new InvalidDataException("条目的读数或分享名称无效。");
            string id=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value.Field+"|"+value.Kind)))[..32];
            entries.Add(new CustomTableEntry(id,value.Label,CustomTableBindingKind.EngineField,value.Kind,
                value.Applied,EngineField:value.Field) {HotkeyHint=value.Hotkey}.BindUnits(field));
        }
        var result=new CustomTablePack("",createdUtc,game,entries.AsReadOnly()) {Shared=true};
        Check(result);
        result.Write(Stream.Null);
        return result;
    }

    public static TableVersionStatus CompareVersion(CustomTableGameHint game,string? local)
    {
        if (game.VersionFingerprint.Length==0 || string.IsNullOrEmpty(local)) return TableVersionStatus.Unknown;
        return local.Length==64 && local.All(char.IsAsciiHexDigit) &&
            string.Equals(game.VersionFingerprint,local,StringComparison.OrdinalIgnoreCase)
            ? TableVersionStatus.Match : TableVersionStatus.Mismatch;
    }

    public static CustomTablePack Migrate(Stream input, string? expectedSha256 = null)
    {
        var pack = expectedSha256 is null ? CustomTablePack.Read(input) : CustomTablePack.ReadVerified(input, expectedSha256);
        // A legacy title may not be representable under the current metadata rules. Never silently strip it.
        Check(pack);
        pack.Write(Stream.Null); // A compact legacy input can grow beyond the byte limit during migration.
        return pack;
    }

    static void Check(CustomTablePack pack)
    {
        pack.Validate();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in pack.Entries)
            if (!labels.Add(CustomTablePack.NameKey(item.Label)) || item.EngineField is { } key && !fields.Add(key))
                throw new InvalidDataException("TTC 表包含重复名称或重复绑定。");
    }

    static CustomTableImportPlan Compare(CustomTablePack local, CustomTablePack incoming)
    {
        Check(local);
        Check(incoming);
        if (!CustomTableImportPlan.SameScope(local.GameHint, incoming.GameHint))
            throw new InvalidDataException("TTC 表的适用范围不同。");
        return CustomTableImportPlan.Create(local.Entries.Select(x => new CustomTableItem(x, local.GameHint)).ToArray(),
            [new("", incoming)]);
    }

    public static TablePackDiff Diff(CustomTablePack local, CustomTablePack incoming)
    {
        var candidates = Compare(local, incoming).Candidates;
        var added = candidates.Where(c => c.Conflicts == CustomTableConflict.None).Select(c => c.Item.Entry).ToArray();
        var removed = Compare(incoming, local).Candidates.Where(c => c.Conflicts == CustomTableConflict.None)
            .Select(c => c.Item.Entry).ToArray();
        var changed = candidates.Where(c => c.Conflicts != CustomTableConflict.None &&
            (c.ReplacementIndex is not int index || local.Entries[index] != c.Item.Entry)).ToArray();
        var order = candidates.Where(c => c.CanReplace).Select(c => c.ReplacementIndex!.Value).ToArray();
        return new(added, removed, changed, candidates.Count - added.Length - changed.Length,
            local != (incoming with { Entries = local.Entries }), !order.SequenceEqual(order.Order()));
    }

    public static CustomTablePack Merge(CustomTablePack local, CustomTablePack incoming, TableMergePolicy policy)
    {
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        var plan = Compare(local, incoming);
        var replace = new HashSet<int>();
        if (policy == TableMergePolicy.OverwriteConflicts)
            for (int i = 0; i < plan.Candidates.Count; i++)
                if (plan.Candidates[i].Conflicts != CustomTableConflict.None) replace.Add(i);
        var selection = plan.Resolve(replace);
        if (!selection.FitsTable) throw new InvalidDataException("合并后的 TTC 表超过 256 项。");
        var entries = local.Entries.ToList();
        foreach (var candidate in selection.Replaced)
            entries[candidate.ReplacementIndex!.Value] = candidate.Item.Entry;
        entries.AddRange(selection.Added.Select(c => c.Item.Entry));

        string Combine(string a, string b) => policy switch
        {
            TableMergePolicy.KeepLocal when a.Length == 0 => b,
            TableMergePolicy.OverwriteConflicts when b.Length > 0 => b,
            _ => a
        };
        var result = local with
        {
            PackName = Combine(local.PackName, incoming.PackName),
            GameNote = Combine(local.GameNote, incoming.GameNote),
            AuthorVersionNote = Combine(local.AuthorVersionNote, incoming.AuthorVersionNote),
            Entries = entries.AsReadOnly()
        };
        Check(result);
        result.Write(Stream.Null); // Also enforce the serialized byte budget.
        return result;
    }

    public static ExportManifest Manifest(CustomTablePack pack, IReadOnlyList<ExportLocale>? translations = null)
    {
        Check(pack);
        using var buffer = new MemoryStream();
        pack.Write(buffer);
        string digest = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        var labels = ExportManifest.Describe(false, pack.PackName, pack.GameNote);
        if (translations != null)
        {
            if (translations.Count != labels.Count) throw InvalidManifest();
            var normalized = new List<ExportLocale>();
            foreach (var expected in labels)
            {
                var value = translations.FirstOrDefault(x => x?.Locale == expected.Locale);
                if (value is null || value.FormatName != expected.FormatName ||
                    !CustomTablePack.ValidText(value.Title, CustomTablePack.MaximumTitleLength, true) ||
                    !CustomTablePack.ValidText(value.Note, CustomTablePack.MaximumNoteLength, true) ||
                    (value.Title.Length != 0 || pack.PackName.Length != 0) && string.IsNullOrWhiteSpace(value.Title) ||
                    (value.Note.Length != 0 || pack.GameNote.Length != 0) && string.IsNullOrWhiteSpace(value.Note))
                    throw InvalidManifest();
                normalized.Add(value);
            }
            labels = normalized.AsReadOnly();
        }
        return new(CustomTablePack.Schema, pack.Entries.Count, buffer.Length, digest, digest, labels);
    }

    // Hashes authenticate bytes only relative to the caller's independently trusted expected digest.
    public static CustomTablePack ReadVerified(Stream input, ReadOnlySpan<byte> manifest, string manifestSha256)
    {
        if (manifest.Length > 65536 || !Convert.ToHexString(SHA256.HashData(manifest))
            .Equals(manifestSha256, StringComparison.OrdinalIgnoreCase)) throw InvalidManifest();
        try
        {
            var info = JsonSerializer.Deserialize<ExportManifest>(manifest, new JsonSerializerOptions
            {
                AllowDuplicateProperties = false, MaxDepth = 5, RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            });
            if (info?.Metadata == null) throw InvalidManifest();
            var pack = Migrate(input, info.Sha256 ?? "");
            var canonical = Manifest(pack, info.Metadata);
            if (canonical != (info with { Metadata = canonical.Metadata })) throw InvalidManifest();
            return pack;
        }
        catch (JsonException ex) { throw new InvalidDataException("TTC 清单不是有效 JSON。", ex); }
    }

    static InvalidDataException InvalidManifest() => new("TTC 清单的摘要、版本、数量或七语描述不匹配。");
}
