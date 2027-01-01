namespace CheatL.Core.SaveFiles;

/// <summary>One tokenization per query. Values and labels stay live while a draft is edited.</summary>
public sealed class SaveFieldQuery
{
    static readonly char[] Separators = [' ', '\t', ',', '，', ';', '；'];
    readonly string[] terms;
    public string Text { get; }

    public SaveFieldQuery(string text)
    {
        Text = text.Trim();
        terms = Text.Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public bool Matches(SaveFieldNode node, string label, string target)
    {
        foreach (string term in terms)
        {
            if (node.ValueType.Equals(term, StringComparison.OrdinalIgnoreCase)
                || node.Path.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (!ReferenceEquals(label,node.DisplayKey) && label.Contains(term, StringComparison.OrdinalIgnoreCase))
                || node.DisplayKey.Contains(term, StringComparison.OrdinalIgnoreCase)
                || node.RawValue.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (!ReferenceEquals(target,node.RawValue) && target.Contains(term, StringComparison.OrdinalIgnoreCase))
                || node.ValueType.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return true;
    }
}

/// <summary>Draft and selection are distinct. Clear the set whenever its document is replaced.</summary>
public sealed class SaveDraftSet<TRow> where TRow : class
{
    readonly Dictionary<string,(TRow Row, string Target, bool Included)> drafts = new(StringComparer.Ordinal);
    public int Count => drafts.Count;
    public int SelectedCount { get; private set; }
    public TRow this[string path] => drafts[path].Row;

    public DraftHistory<TRow>.State Previous(SaveFieldNode node) =>
        drafts.TryGetValue(node.Path, out var old)
            ? new(old.Target, old.Included) : new(node.RawValue, false);

    public void Update(TRow row, SaveFieldNode node, string target, bool included)
    {
        if (drafts.TryGetValue(node.Path, out var previous))
        {
            if (!ReferenceEquals(row, previous.Row))
                throw new InvalidDataException("不同存档字段不能共用修改路径。");
            if (previous.Included) SelectedCount--;
        }
        if (!node.CanEdit || target == node.RawValue)
        {
            drafts.Remove(node.Path);
            return;
        }
        drafts[node.Path] = (row, target, included);
        if (included) SelectedCount++;
    }

    public Dictionary<string,string> Snapshot()
    {
        var edits = new Dictionary<string,string>(SelectedCount, StringComparer.Ordinal);
        foreach (var (path, entry) in drafts)
            if (entry.Included) edits.Add(path, entry.Target);
        return edits;
    }

    public TRow[] DraftRows() => drafts.Values.Select(entry => entry.Row).ToArray();
}
