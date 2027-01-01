using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    const int TableHistoryLimit = 64;
    sealed record TableNotes(string Title, string Game, string Author);
    sealed record TableEditSnapshot(TableNotes Notes, CustomTableItem[] Items);

    readonly List<TableEditSnapshot> tableUndo = [];
    readonly List<TableEditSnapshot> tableRedo = [];
    TableNotes tableNotes = new("", "", "");
    bool writingTableNotes;

    CustomTableRow NewCustomTableRow(CustomTableEntry entry, CustomTableGameHint game)
        => new(entry, game, RecordTableEdit);

    TableNotes ReadTableNotes() => new(customTablePanel.TableTitle.Text,
        customTablePanel.TableGameNote.Text, customTablePanel.TableAuthorVersion.Text);

    CustomTableItem[] CaptureTableItems(bool ignoreObservations = false) => customTableRows
        .Select(row => new CustomTableItem(ignoreObservations ? row.Entry with { LastObserved = null } : row.Entry, row.Game))
        .ToArray();

    void InitializeTableHistory()
    {
        tableNotes = ReadTableNotes();
        customTablePanel.TableTitle.TextChanged += (_, _) => RecordNotesEdit();
        customTablePanel.TableGameNote.TextChanged += (_, _) => RecordNotesEdit();
        customTablePanel.TableAuthorVersion.TextChanged += (_, _) => RecordNotesEdit();
        UpdateHistoryButtons();
    }

    void RecordNotesEdit()
    {
        if (writingTableNotes) return;
        RecordTableEdit();
        tableNotes = ReadTableNotes();
    }

    void WriteTableNotes(TableNotes notes)
    {
        writingTableNotes = true;
        try
        {
            customTablePanel.TableTitle.Text = notes.Title;
            customTablePanel.TableGameNote.Text = notes.Game;
            customTablePanel.TableAuthorVersion.Text = notes.Author;
            tableNotes = notes;
        }
        finally { writingTableNotes = false; }
    }

    void RecordTableEdit()
    {
        AddTableHistory(tableUndo, new(tableNotes, CaptureTableItems()));
        tableRedo.Clear();
        UpdateHistoryButtons();
    }

    static void AddTableHistory(List<TableEditSnapshot> history, TableEditSnapshot snapshot)
    {
        if (history.Count == TableHistoryLimit) history.RemoveAt(0);
        history.Add(snapshot);
    }

    void UpdateHistoryButtons()
    {
        customTablePanel.CustomTableUndo.IsEnabled = tableUndo.Count != 0;
        customTablePanel.CustomTableRedo.IsEnabled = tableRedo.Count != 0;
    }

    void RestoreTableEdit(bool redo)
    {
        CommitCustomTableEdits();
        var source = redo ? tableRedo : tableUndo;
        if (source.Count == 0) return;
        if (!CanReplaceCustomTable)
            throw new InvalidOperationException("恢复表编辑前请先解除锁定，并等待当前操作完成。");

        var snapshot = source[^1];
        source.RemoveAt(source.Count - 1);
        AddTableHistory(redo ? tableUndo : tableRedo, new(tableNotes, CaptureTableItems()));
        var existing = customTableRows.ToDictionary(row => row.Entry.Id, StringComparer.Ordinal);
        var selected = customTablePanel.CustomTableGrid.SelectedItem as CustomTableRow;
        var engine = ReadTableEngine();
        var numeric = numericTrainer;
        var (ready, numbers) = numeric?.ReadConfirmedNumbers() ?? (false, Array.Empty<ConfirmedNumber>());
        var restored = snapshot.Items.Select(item =>
        {
            // A snapshot stores file metadata only. An absent row never regains its old session links.
            if (!existing.TryGetValue(item.Entry.Id, out var row) || row.Game != item.Game
                || row.Entry.BindingKind != item.Entry.BindingKind || row.Entry.EngineField != item.Entry.EngineField
                || row.Entry.ValueType != item.Entry.ValueType)
                return NewCustomTableRow(item.Entry, item.Game);
            if (row.EngineLink != null && ResolveTableEngine(row, engine) == null)
                row.EngineLink = null;
            if (row.NumericLink is { } link && (!ReferenceEquals(scanner, link.Scanner) || !link.Scanner.Memory.IsAlive
                || (ready && ReferenceEquals(numeric, link.Scanner) && !numbers.Any(number => MatchesTableNumber(row, link, number)))))
                row.NumericLink = null;
            row.RestoreEntry(item.Entry);
            return row;
        }).ToArray();
        customTableRows.Clear();
        foreach (var row in restored) customTableRows.Add(row);
        WriteTableNotes(snapshot.Notes);
        UpdateTableGroupOptions();
        if (selected != null && restored.Contains(selected)) customTablePanel.CustomTableGrid.SelectedItem = selected;
        UpdateHistoryButtons();
        RefreshCustomTable();
        TellTable(redo ? "已重做表编辑。" : "已撤销表编辑。");
    }
}
