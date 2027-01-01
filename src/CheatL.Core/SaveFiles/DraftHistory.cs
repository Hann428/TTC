namespace CheatL.Core.SaveFiles;

/// <summary>A bounded, document-local history of draft changes. It never writes a file.</summary>
public sealed class DraftHistory<TRow> where TRow : class
{
    public readonly record struct State(string Value, bool Included = true);
    public readonly record struct Change(TRow Row, State Before, State After);
    const int MaxSteps = 128;
    const int MaxChanges = 150_000;
    readonly List<Change[]> steps = [];
    int cursor, retained;

    public bool CanUndo => cursor > 0;
    public bool CanRedo => cursor < steps.Count;

    public void Clear()
    {
        steps.Clear();
        cursor = retained = 0;
    }

    public void Record(TRow row, State before, State after)
    {
        if (before != after) Append([new(row, before, after)]);
    }

    public void RecordBatch(IEnumerable<Change> changes) =>
        Append(changes.Where(c => c.Before != c.After).Take(MaxChanges + 1).ToArray());

    void Append(Change[] changes)
    {
        if (changes.Length == 0) return;
        if (changes.Length > MaxChanges) { Clear(); return; }
        while (steps.Count > cursor)
        {
            retained -= steps[^1].Length;
            steps.RemoveAt(steps.Count - 1);
        }
        while (steps.Count >= MaxSteps || retained + changes.Length > MaxChanges)
        {
            retained -= steps[0].Length;
            steps.RemoveAt(0);
        }
        steps.Add(changes);
        retained += changes.Length;
        cursor = steps.Count;
    }

    public bool Replay(bool redo, Action<TRow,State> apply)
    {
        if (redo ? !CanRedo : !CanUndo) return false;
        var step = steps[redo ? cursor : cursor-1];
        for (int i=0; i<step.Length; i++)
        {
            var change = redo ? step[i] : step[^(i+1)];
            apply(change.Row, redo ? change.After : change.Before);
        }
        cursor += redo ? 1 : -1;
        return true;
    }
}

/// <summary>Pin the first verified pre-write copy, never the newest file in the backup list.</summary>
public sealed class OpeningBackup
{
    public SaveBackupInfo? Original { get; private set; }

    // A manual open starts a new session. An unexpected reload must not inherit the old target.
    public void Rebind(string? previousSha, SaveWriteReceipt? commit, string? reopenedSha)
    {
        if (commit == null || commit.Backup.Sha256 != previousSha || commit.Sha256 != reopenedSha)
        {
            Original = null;
            return;
        }
        if (Original?.FilePath != commit.Backup.FilePath) Original = commit.Backup;
    }
}
