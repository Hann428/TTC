namespace CheatL.Core;

[Flags]
public enum CustomTableConflict { None = 0, Id = 1, Name = 2, Binding = 4 }

public sealed record CustomTableItem(CustomTableEntry Entry, CustomTableGameHint Game);

public sealed record CustomTableImportSource(string FileName, CustomTablePack Pack);

public sealed record CustomTableImportCandidate(string FileName, CustomTableItem Item,
    CustomTableConflict Conflicts, int? ReplacementIndex, bool InBatch)
{
    public bool CanReplace => ReplacementIndex.HasValue;
}

public sealed record CustomTableImportSelection(IReadOnlyList<CustomTableImportCandidate> Added,
    IReadOnlyList<CustomTableImportCandidate> Replaced, int Kept, int Total)
{
    public bool FitsTable => Total <= CustomTablePack.MaximumEntries;
}

public sealed class CustomTableImportPlan
{
    public const int MaximumFiles = 8;
    public IReadOnlyList<CustomTableImportCandidate> Candidates { get; }
    readonly int existingCount;

    CustomTableImportPlan(CustomTableImportCandidate[] candidates, int existingCount)
    {
        Candidates = Array.AsReadOnly(candidates);
        this.existingCount = existingCount;
    }

    public static CustomTableImportPlan Create(IReadOnlyList<CustomTableItem> current,
        IReadOnlyList<CustomTableImportSource> sources)
    {
        if (sources.Count > MaximumFiles)
            throw new InvalidDataException($"每次最多导入 {MaximumFiles} 个 TTC 文件。");
        if (current.Count > CustomTablePack.MaximumEntries) throw new InvalidDataException("当前表超过容量。");
        foreach (var source in sources)
            source.Pack.Validate();
        var seen = new List<CustomTableItem>();
        var candidates = new List<CustomTableImportCandidate>();
        var replacementSlots = new HashSet<int>();
        foreach (var source in sources)
        foreach (var entry in source.Pack.Entries)
        {
            var item = new CustomTableItem(entry, source.Pack.GameHint);
            var conflicts = CustomTableConflict.None;
            var matching = new List<int>();
            for (int i = 0; i < current.Count; i++)
            {
                var reason = Compare(item, current[i]);
                if (reason == CustomTableConflict.None) continue;
                conflicts |= reason;
                matching.Add(i);
            }

            var batchConflict = CustomTableConflict.None;
            foreach (var earlier in seen)
                batchConflict |= Compare(item, earlier);
            conflicts |= batchConflict;
            // Conflicts spanning several rows or earlier inputs cannot safely identify one replacement.
            int? replace = batchConflict == CustomTableConflict.None && matching is [int index]
                && SameScope(item.Game, current[index].Game) && replacementSlots.Add(index) ? index : null;
            candidates.Add(new(source.FileName, item, conflicts, replace, batchConflict != CustomTableConflict.None));
            seen.Add(item);
        }
        return new(candidates.ToArray(), current.Count);
    }

    public CustomTableImportSelection Resolve(IReadOnlySet<int> replace)
    {
        foreach (int index in replace)
            if (index < 0 || index >= Candidates.Count || !Candidates[index].CanReplace)
                throw new InvalidDataException("导入预览包含无法唯一定位的替换项。");
        var added = Candidates.Where(row => row.Conflicts == CustomTableConflict.None).ToArray();
        var replaced = Candidates.Where((_, index) => replace.Contains(index)).ToArray();
        return new(added, replaced, Candidates.Count - added.Length - replaced.Length, existingCount + added.Length);
    }

    static CustomTableConflict Compare(CustomTableItem incoming, CustomTableItem existing)
    {
        var left = incoming.Entry;
        var right = existing.Entry;
        var conflicts = left.Id.Equals(right.Id, StringComparison.Ordinal)
            ? CustomTableConflict.Id : CustomTableConflict.None;
        if (!SameScope(incoming.Game, existing.Game)) return conflicts;
        if (CustomTablePack.NameKey(left.Label).Equals(CustomTablePack.NameKey(right.Label), StringComparison.OrdinalIgnoreCase))
            conflicts |= CustomTableConflict.Name;
        if (!left.SessionOnly && !right.SessionOnly
            && string.Equals(left.EngineField, right.EngineField, StringComparison.Ordinal))
            conflicts |= CustomTableConflict.Binding;
        return conflicts;
    }

    internal static bool SameScope(CustomTableGameHint left, CustomTableGameHint right)
        => left.EngineFamily == right.EngineFamily
            && string.Equals(left.VersionFingerprint,right.VersionFingerprint,StringComparison.OrdinalIgnoreCase)
            && left.ProcessName.Equals(right.ProcessName, StringComparison.OrdinalIgnoreCase);
}
