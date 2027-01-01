using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using CheatL.Core;
using CheatL.Core.DataTables;
using CheatL.Core.SaveFiles;
using Microsoft.Win32;

namespace CheatL.Desktop;

public partial class MainWindow
{
    GameDataTableDocument? dataTableDocument;
    GameDataTablePreview? dataTablePreview;
    GameDataTableWriter? dataTableWriter;
    List<DataTableEditRow> dataTableRows = [];
    ICollectionView? dataTableView;
    bool dataTableBusy;
    int dataTableDiscoveryGeneration, dataTableDraftRevision;
    string? connectedTableDirectory;

    sealed class DataTableEditRow(GameDataTableRecord record, GameDataTableField definition, string label, int smartRank) : INotifyPropertyChanged
    {
        string target = definition.OriginalValue;
        public int RecordIndex => record.RecordIndex;
        public int LineNumber => definition.LineNumber;
        public int SourceColumn => definition.ColumnIndex;
        public int SmartRank { get; } = smartRank;
        public double NumericSortValue { get; } = double.TryParse(definition.OriginalValue,
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double num) ? num : double.MinValue;
        public string RecordTitle => record.DisplayKey;
        public string RecordId => record.StableId;
        public string Label { get; } = label;
        public string FieldName => definition.Name;
        public string ValueType => definition.ValueType;
        public string OriginalValue => definition.OriginalValue;
        public string SlotId => definition.SlotId;
        public bool IsNumeric => definition.IsNumeric;
        public bool IsEdited => target != definition.OriginalValue;
        public string Location => definition.LineNumber > 0 ? PanelLanguage.Message("Data.Line", definition.LineNumber) : record.StableId;
        public string Target
        {
            get => target;
            set { if (target == value) return; target = value; PropertyChanged?.Invoke(this, new(nameof(Target))); PropertyChanged?.Invoke(this, new(nameof(IsEdited))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    GameDataTableWriter DataTableWriter => dataTableWriter ??= new(Path.Combine(LocalSaveBackupPath(), "data-tables"));

    bool suppressingDataTableCandidateSelection, resettingTableDrafts;

    readonly Dictionary<DataTableEditRow,string> tableDrafts = new();
    readonly DraftHistory<DataTableEditRow> tableHistory = new();
    readonly OpeningBackup tableOpening = new();
    bool HasUnsavedDataTableDraft => tableDrafts.Count > 0;

    bool HasPendingSaveEditorDraft => HasSaveWritePreview || saveDrafts.Count > 0;

    static bool SameDataTablePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    void SyncDataTableCandidateSelectionToCurrentDocument()
    {
        suppressingDataTableCandidateSelection = true;
        try
        {
            if (dataTableDocument == null || SaveEditor.DataTableCandidates.ItemsSource is not IEnumerable<GameDataTableCandidate> items)
            {
                SaveEditor.DataTableCandidates.SelectedIndex = -1;
                return;
            }
            var match = items.FirstOrDefault(c => SameDataTablePath(c.FilePath, dataTableDocument.FilePath));
            SaveEditor.DataTableCandidates.SelectedItem = match;
            if (match == null) SaveEditor.DataTableCandidates.SelectedIndex = -1;
        }
        finally
        {
            suppressingDataTableCandidateSelection = false;
        }
    }

    void InitializeDataTableEditor()
    {
        SaveEditor.Command += command => { if (command.StartsWith("table-", StringComparison.Ordinal)) _ = RunDataTableCommand(command); };
        SaveEditor.TableFilterChanged += RefreshDataTableFilter;
        SaveEditor.TableSortChanged += ApplyDataTableSort;
        SaveEditor.TableRowSelected += RefreshDataTableActions;
        SaveEditor.TableBackupSelected += RefreshDataTableActions;
        SaveEditor.TableCandidateSelected += () =>
        {
            if (suppressingDataTableCandidateSelection || closing) return;
            if (dataTableBusy || saveEditorBusy)
            {
                SyncDataTableCandidateSelectionToCurrentDocument();
                return;
            }
            if (SaveEditor.DataTableCandidates.SelectedItem is not GameDataTableCandidate picked) return;
            if (dataTableDocument != null && SameDataTablePath(dataTableDocument.FilePath, picked.FilePath)) return;
            if (HasUnsavedDataTableDraft || dataTablePreview != null)
            {
                SyncDataTableCandidateSelectionToCurrentDocument();
                TableStatus("Data.Pending");
                return;
            }
            _ = RunDataTableCommand("table-open", picked.FilePath);
        };
    }

    async Task RunDataTableCommand(string command, string? selectedPath = null, Func<string, bool>? confirmInventory = null)
    {
        if (dataTableBusy || saveEditorBusy || closing) return;
        if (command is "table-undo" or "table-redo")
        {
            CommitDataTableGridEdits();
            resettingTableDrafts = true;
            try
            {
                if (!tableHistory.Replay(command == "table-redo", (row, state) => row.Target = state.Value)) return;
            }
            finally { resettingTableDrafts = false; }
            FinishTableHistoryChange();
            return;
        }
        if (command is "table-reset-one" or "table-reset-all")
        {
            ResetTableDrafts(command == "table-reset-all");
            return;
        }
        if (command is ("table-restore" or "table-restore-original") && HasUnsavedDataTableDraft)
        {
            TableStatus("Draft.BeforeRestore");
            return;
        }
        if (command == "table-open" && (HasUnsavedDataTableDraft || dataTablePreview is { Changes.Count: > 0 }))
        {
            SyncDataTableCandidateSelectionToCurrentDocument();
            TableStatus("Data.Pending");
            return;
        }
        if (command == "table-open") dataTableDiscoveryGeneration++;
        bool holdsSaveLock = command == "table-add-to-save";
        dataTableBusy = true;
        SaveEditor.DataTableSurface.IsEnabled = false;
        SaveEditor.HistoryBar.IsEnabled = false;
        if (holdsSaveLock)
        {
            saveOpenEpoch++;
            automaticSaveLookup?.Cancel();
            saveEditorBusy = true;
            SaveEditor.IsEnabled = false;
        }
        try
        {
            switch (command)
            {
                case "table-folder":
                    if (selectedPath == null)
                    {
                        var picker = new OpenFolderDialog { Title = PanelLanguage.Current["Data.Folder"] };
                        if (picker.ShowDialog(this) != true) return;
                        selectedPath = picker.FolderName;
                    }
                    SaveEditor.DataTableDirectory.Text = selectedPath;
                    await DiscoverDataTables(selectedPath);
                    break;
                case "table-discover":
                    await DiscoverDataTables(selectedPath ?? SaveEditor.DataTableDirectory.Text.Trim());
                    break;
                case "table-open":
                    string? path = selectedPath ?? (SaveEditor.DataTableCandidates.SelectedItem as GameDataTableCandidate)?.FilePath;
                    if (path == null) { TableStatus("Data.Choose"); return; }
                    int openingRevision = dataTableDraftRevision;
                    var opened = await PrepareTableViewAsync(path);
                    if (openingRevision != dataTableDraftRevision)
                    {
                        SyncDataTableCandidateSelectionToCurrentDocument();
                        TableStatus("Data.Pending");
                        return;
                    }
                    if (closing) return;
                    BindDataTable(opened);
                    SyncDataTableCandidateSelectionToCurrentDocument();
                    TableStatus("Data.Opened");
                    break;
                case "table-preview" when dataTableDocument is { } document:
                    CommitDataTableGridEdits();
                    InvalidateDataTablePreview();
                    int revision = dataTableDraftRevision;
                    var edits = tableDrafts.ToDictionary(p => p.Key.SlotId, p => p.Value, StringComparer.Ordinal);
                    var preview = await Task.Run(() => DataTableWriter.Preview(document, edits));
                    if (closing || !ReferenceEquals(dataTableDocument, document) || revision != dataTableDraftRevision) return;
                    dataTablePreview = preview;
                    SaveEditor.DataTableDiff.ItemsSource = preview.Changes;
                    SaveEditor.DataTableViews.SelectedIndex = 1;
                    if (preview.Changes.Count == 0) TableStatus("Data.NoChanges");
                    else TableStatus("Data.Preview", preview.Changes.Count);
                    break;
                case "table-write" when dataTablePreview is { } approved:
                    if (dataTableDocument == null || !SameDataTablePath(approved.FilePath, dataTableDocument.FilePath))
                    {
                        InvalidateDataTablePreview();
                        SyncDataTableCandidateSelectionToCurrentDocument();
                        TableStatus("Data.Mismatch");
                        return;
                    }
                    if (SaveEditor.DataTableCandidates.SelectedItem is GameDataTableCandidate selectedForWrite
                        && !SameDataTablePath(selectedForWrite.FilePath, dataTableDocument.FilePath))
                    {
                        InvalidateDataTablePreview();
                        SyncDataTableCandidateSelectionToCurrentDocument();
                        TableStatus("Data.MismatchWrite");
                        return;
                    }
                    InvalidateDataTablePreview();
                    var receipt = await Task.Run(() => DataTableWriter.Write(approved));
                    await RefreshCommittedTableAsync(receipt, "Data.Written");
                    break;
                case "table-restore-original":
                case "table-restore":
                    var backup = command == "table-restore-original" ? tableOpening.Original
                        : (SaveEditor.DataTableBackups.SelectedItem as SaveBackupChoice)?.Backup;
                    if (dataTableDocument is not { } current || backup == null) break;
                    if (SaveEditor.DataTableCandidates.SelectedItem is GameDataTableCandidate selectedForRestore
                        && !SameDataTablePath(selectedForRestore.FilePath, current.FilePath))
                    {
                        SyncDataTableCandidateSelectionToCurrentDocument();
                        TableStatus("Data.MismatchRestore");
                        return;
                    }
                    InvalidateDataTablePreview();
                    var restored = await Task.Run(() => DataTableWriter.RestoreBackup(current, backup));
                    await RefreshCommittedTableAsync(restored, "Data.Restored");
                    break;
                case "table-add-to-save":
                    await AddSelectedDataTableItemToSaveAsync(confirmInventory);
                    break;
            }
        }
        catch (Exception ex) when (IsTableLoadError(ex))
        {
            InvalidateDataTablePreview();
            SyncDataTableCandidateSelectionToCurrentDocument();
            if (command == "table-preview" && ex is (InvalidDataException or FormatException or OverflowException)
                && dataTableRows.Any(row => row.IsNumeric && row.IsEdited &&
                    (!double.TryParse(row.Target, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                        out double value) || !double.IsFinite(value)
                        || row.ValueType == "Integer" && (row.Target.Contains('.') || row.Target.Contains('e', StringComparison.OrdinalIgnoreCase)))))
                TableStatus("Data.BadNumber");
            else if (ex is UnauthorizedAccessException) TableStatus("Data.Denied");
            else TableStatus("Data.Failed", ex.Message);
        }
        finally
        {
            dataTableBusy = false;
            SaveEditor.DataTableSurface.IsEnabled = true;
            SaveEditor.HistoryBar.IsEnabled = true;
            if (holdsSaveLock)
            {
                saveEditorBusy = false;
                SaveEditor.IsEnabled = true;
                RefreshSaveActions();
            }
            RefreshDataTableActions();
        }
    }

    async Task<bool> DiscoverDataTables(string directory, bool backgroundDiscovery = false)
    {
        if (backgroundDiscovery && dataTableBusy) return false;
        int generation = ++dataTableDiscoveryGeneration;
        if (!backgroundDiscovery)
        {
            SaveEditor.ShowNoTables(false);
            TableStatus("Data.Discovering");
        }
        var result = await Task.Run(() => GameDataTableDiscovery.Discover(directory));
        if (closing || generation != dataTableDiscoveryGeneration || (backgroundDiscovery && dataTableBusy)) return false;

        bool preserveCurrentDocument = dataTableDocument != null
            && (backgroundDiscovery || HasUnsavedDataTableDraft || dataTablePreview != null);

        suppressingDataTableCandidateSelection = true;
        try
        {
            SaveEditor.DataTableCandidates.ItemsSource = result.Candidates;
            SaveEditor.DataTableCandidates.SelectedIndex = !preserveCurrentDocument && result.Candidates.Count > 0 ? 0 : -1;
        }
        finally
        {
            suppressingDataTableCandidateSelection = false;
        }

        if (result.Candidates.Count > 0 && !preserveCurrentDocument && (!backgroundDiscovery || !dataTableBusy))
        {
            try
            {
                int revision = dataTableDraftRevision;
                var topDoc = await PrepareTableViewAsync(result.Candidates[0].FilePath);
                if (!closing && revision == dataTableDraftRevision && generation == dataTableDiscoveryGeneration && (!backgroundDiscovery || !dataTableBusy))
                    BindDataTable(topDoc);
            }
            catch (Exception ex) when (IsTableLoadError(ex)) { }
        }

        if (closing || generation != dataTableDiscoveryGeneration || (backgroundDiscovery && dataTableBusy)) return false;
        SyncDataTableCandidateSelectionToCurrentDocument();
        RefreshDataTableActions();

        bool empty = !result.LimitReached && result.Candidates.Count == 0 && dataTableDocument == null;
        SaveEditor.ShowNoTables(empty);
        PanelLanguage.Fragment openSummary;
        if (result.LimitReached) openSummary = new("Data.Limit");
        else if (result.Candidates.Count == 0)
        {
            openSummary = dataTableDocument == null ? new("Data.Empty")
                : new("Data.EmptyKeep", Path.GetFileName(dataTableDocument.FilePath));
            if (dataTableDocument == null)
                PanelLanguage.Bind(SaveEditor.DataTableDocumentInfo, TextBlock.TextProperty, "Data.Empty");
        }
        else if (dataTableDocument == null) openSummary = new("Data.NoOpen");
        else if (SameDataTablePath(dataTableDocument.FilePath, result.Candidates[0].FilePath))
            openSummary = new("Data.OpenedFirst");
        else openSummary = new(HasUnsavedDataTableDraft || dataTablePreview != null
            ? "Data.KeepDraft" : "Data.Keep", Path.GetFileName(dataTableDocument.FilePath));

        if (empty)
        {
            TableStatus("Data.Empty");
            return true;
        }
        TableStatus(HasUnsavedDataTableDraft ? "Data.FoundDraft" : "Data.Found",
            result.Candidates.Count, result.Elapsed.TotalMilliseconds, openSummary);
        return true;
    }

    async Task DiscoverConnectedDataTables(string executablePath)
    {
        if (dataTableBusy || string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathRooted(executablePath)) return;
        string? targetDir = null;
        try
        {
            string directory = CheatL.Core.GamePacks.GamePackIndexer.ResolveGameRootFromExecutable(executablePath)
                ?? Path.GetDirectoryName(executablePath)!;
            if (string.Equals(connectedTableDirectory, directory, StringComparison.OrdinalIgnoreCase)) return;
            targetDir = directory;
            connectedTableDirectory = directory;
            SaveEditor.DataTableDirectory.Text = directory;
            bool completed = await DiscoverDataTables(directory, backgroundDiscovery: true);
            if (!completed && !closing && string.Equals(connectedTableDirectory, targetDir, StringComparison.OrdinalIgnoreCase))
                connectedTableDirectory = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (!closing && targetDir != null && string.Equals(connectedTableDirectory, targetDir, StringComparison.OrdinalIgnoreCase))
            {
                TableStatus("Data.FolderError");
                connectedTableDirectory = null;
            }
        }
    }

    string ResolveDataTableFieldLabel(string fieldName, string sampleValue, string valueType)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return "—";
        if (TrainerCatalog.TableTerm(fieldName,PanelLanguage.Current.Code) is { } exact) return exact;
        if (fieldName.Any(c => c is >= '\u3400' and <= '\u9fff')) return fieldName;
        try
        {
            string? l0 = NativeStructMatcher().ResolveFieldZhLabel(fieldName);
            if (!string.IsNullOrWhiteSpace(l0) && l0.Any(c => c is >= '\u3400' and <= '\u9fff'))
                return l0;
        }
        catch { }
        string title = TrainerCatalog.ChineseTitle(new CheatL.Core.EngineAttribute(fieldName, sampleValue, valueType));
        if (!string.IsNullOrWhiteSpace(title)
            && !title.Equals(fieldName, StringComparison.OrdinalIgnoreCase)
            && !title.EndsWith("待译", StringComparison.Ordinal)
            && title.Any(c => c is >= '\u3400' and <= '\u9fff'))
            return title;
        return "—";
    }


    static int ComputeDataTableSmartRank(GameDataTableRecord record, GameDataTableField field)
    {
        int headerPenalty = record.DisplayKey.StartsWith("[", StringComparison.Ordinal) ? 1000 : 0;
        string low = field.Name.ToLowerInvariant();
        int fieldRank = low switch
        {
            _ when low.Contains("attack", StringComparison.Ordinal) || low is "atk" or "damage" or "dmg" => 1,
            _ when low.Contains("defense", StringComparison.Ordinal) || low.Contains("defence", StringComparison.Ordinal) || low is "def" or "armor" => 2,
            _ when low.Contains("hp", StringComparison.Ordinal) || low.Contains("health", StringComparison.Ordinal) => 3,
            _ when low.Contains("mp", StringComparison.Ordinal) || low.Contains("mana", StringComparison.Ordinal) => 4,
            _ when low.Contains("speed", StringComparison.Ordinal) || low.Contains("move", StringComparison.Ordinal) || low is "spd" or "mov" => 5,
            _ when low.Contains("crit", StringComparison.Ordinal) || low.Contains("hit", StringComparison.Ordinal) || low.Contains("evade", StringComparison.Ordinal) => 6,
            _ when low.Contains("str", StringComparison.Ordinal) || low.Contains("dex", StringComparison.Ordinal) || low.Contains("con", StringComparison.Ordinal)
                || low.Contains("mind", StringComparison.Ordinal) || low.Contains("int", StringComparison.Ordinal) || low.Contains("vit", StringComparison.Ordinal) => 7,
            _ when low is "cost" or "price" or "sell" or "gold" or "money" => 8,
            _ when low is "use_level" or "level" or "max_num" or "max_stack" => 9,
            _ when low is "name" or "id" or "index" || low.EndsWith("_id", StringComparison.Ordinal)
                || low.Contains("pic", StringComparison.Ordinal) || low.Contains("icon", StringComparison.Ordinal)
                || low.Contains("sound", StringComparison.Ordinal) || low.Contains("sprite", StringComparison.Ordinal)
                || low.Contains("flag", StringComparison.Ordinal) => 80,
            _ => field.IsNumeric ? 20 : 60
        };
        return headerPenalty + fieldRank;
    }

    void CommitDataTableGridEdits()
    {
        SaveEditor.DataTableFields.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Cell, true);
        SaveEditor.DataTableFields.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
    }

    bool numericFilter,editedFilter;
    string? recordFilter;
    string tableQuery="";
    HashSet<int>? matchedRecords;

    void ReadTableFilter()
    {
        numericFilter=SaveEditor.DataTableNumericOnly.IsChecked==true;
        editedFilter=SaveEditor.DataTableEditedOnly.IsChecked==true;
        recordFilter=SaveEditor.DataTableRecordFilter.SelectedIndex>0 ? SaveEditor.DataTableRecordFilter.SelectedItem as string : null;
        tableQuery=SaveEditor.DataTableSearch.Text.Trim();
        matchedRecords=tableQuery.Length is >0 and <=256 &&
            tableQuery.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Length<=16 &&
            dataTableDocument is {Format:GameDataTableFormat.Csv or GameDataTableFormat.Tsv} table
            ? table.FindRows(tableQuery).ToHashSet() : null;
    }

    void RefreshDataTableFilter()
    {
        CommitDataTableGridEdits();
        ReadTableFilter();
        dataTableView?.Refresh();
    }

    // Sort immutable projections, not property paths. Property descriptors box every comparison
    // and live shaping would subscribe to every cell on each filter change.
    sealed class TableOrder(int mode, System.Globalization.CultureInfo culture) : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            var left = (DataTableEditRow)x!;
            var right = (DataTableEditRow)y!;
            int primary = mode switch
            {
                1 => right.NumericSortValue.CompareTo(left.NumericSortValue),
                2 => string.Compare(left.RecordTitle, right.RecordTitle, false, culture),
                3 => left.LineNumber.CompareTo(right.LineNumber),
                _ => left.SmartRank.CompareTo(right.SmartRank)
            };
            if (primary != 0) return primary;
            if (mode == 2)
            {
                int rank = left.SmartRank.CompareTo(right.SmartRank);
                if (rank != 0) return rank;
            }
            int record = left.RecordIndex.CompareTo(right.RecordIndex);
            if (record != 0) return record;
            int line = left.LineNumber.CompareTo(right.LineNumber);
            return line != 0 ? line : left.SourceColumn.CompareTo(right.SourceColumn);
        }
    }

    void ApplyDataTableSort()
    {
        if (dataTableView is not ListCollectionView list) return;
        CommitDataTableGridEdits();
        list.CustomSort = new TableOrder(SaveEditor.DataTableSortMode.SelectedIndex, list.Culture);
    }

    bool largeTableRefreshQueued;
    void QueueLargeTableRefresh()
    {
        if (!editedFilter || dataTableRows.Count <= SaveEditorPanel.LargeThreshold || largeTableRefreshQueued) return;
        var view = dataTableView;
        largeTableRefreshQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            largeTableRefreshQueued = false;
            if (view != null && dataTableView == view && editedFilter)
                RefreshDataTableFilter();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    SaveEditRow? FindMatchingSaveInventoryRow(DataTableEditRow? selected)
    {
        if (selected == null || dataTableDocument == null || !dataTableRows.Contains(selected)
            || saveDocument == null || saveRows.Count == 0) return null;
        if (selected.RecordTitle.StartsWith("[", StringComparison.Ordinal)) return null;
        // Try 1-based record index (RecordIndex when header block is #0, or RecordIndex + 1 when no header block)
        int candidateId = dataTableDocument?.Records.FirstOrDefault()?.DisplayKey.StartsWith("[", StringComparison.Ordinal) == true
            ? selected.RecordIndex
            : selected.RecordIndex + 1;
        if (candidateId <= 0) return null;
        string slotPath = $"/inventory/slot_{candidateId}";
        return saveRows.FirstOrDefault(r => r.CanEdit && string.Equals(r.Path, slotPath, StringComparison.Ordinal));
    }

    internal const long MaxQuickAddInventoryCount = 99;

    internal static bool TryComputeQuickAddInventoryCount(string? rawValue, out long before, out long after, out string rejectReason)
    {
        before = 0;
        after = 0;
        rejectReason = "";
        if (!long.TryParse(rawValue?.Trim(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out before) || before < 0)
        {
            rejectReason = PanelLanguage.Current["Data.InvalidCount"];
            return false;
        }
        if (before >= MaxQuickAddInventoryCount)
        {
            rejectReason = PanelLanguage.Message("Data.AtLimit", before, MaxQuickAddInventoryCount);
            return false;
        }
        after = checked(before + 1);
        return true;
    }

    bool ConfirmInventoryChange(string details) =>
        MessageBox.Show(this, details, PanelLanguage.Current["Data.ConfirmTitle"],
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    async Task AddSelectedDataTableItemToSaveAsync(Func<string, bool>? confirm = null)
    {
        if (!SaveEditor.SaveFields.CommitEdit(DataGridEditingUnit.Cell, true)
            || !SaveEditor.SaveFields.CommitEdit(DataGridEditingUnit.Row, true) || HasPendingSaveEditorDraft)
        {
            TableStatus("Data.PendingSave");
            return;
        }
        var selected = SaveEditor.DataTableFields.SelectedItem as DataTableEditRow;
        var invRow = FindMatchingSaveInventoryRow(selected);
        if (selected == null || invRow == null || saveDocument is not { } currentSave || dataTableDocument is not { } table)
        {
            TableStatus("Data.NoSlot");
            return;
        }
        if (!TryComputeQuickAddInventoryCount(invRow.RawValue, out long before, out long after, out string rejectReason))
        {
            TableStatus("Data.RejectCount", selected.RecordTitle, rejectReason);
            return;
        }
        // Row order is a suggestion, never a proof of item identity.
        bool StillCurrent() => !closing && ReferenceEquals(table, dataTableDocument)
            && ReferenceEquals(currentSave, saveDocument) && !HasPendingSaveEditorDraft
            && ReferenceEquals(SaveEditor.DataTableFields.SelectedItem, selected)
            && ReferenceEquals(FindMatchingSaveInventoryRow(selected), invRow)
            && (SaveEditor.DataTableCandidates.SelectedItem is not GameDataTableCandidate choice
                || SameDataTablePath(choice.FilePath, table.FilePath));
        var edits = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [invRow.Path] = after.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var manager = SaveBackups;
        var preview = await Task.Run(() => manager.Preview(currentSave, edits));
        if (closing) return;
        if (!StillCurrent() || preview.Changes is not [var delta] || delta.Path != invRow.Path
            || delta.Before != invRow.RawValue || delta.After != edits[invRow.Path])
        {
            TableStatus("Data.Stale");
            return;
        }
        string details = PanelLanguage.Message("Data.ConfirmSlot", table.FilePath, selected.RecordTitle,
            selected.RecordId, currentSave.FilePath, invRow.Path, before, after);
        if (!(confirm ?? ConfirmInventoryChange)(details))
        {
            TableStatus("Data.Cancelled");
            return;
        }
        var currentHash = await Task.Run(() => GameDataTableParser.Open(table.FilePath).Sha256);
        if (closing) return;
        if (currentHash != table.Sha256 || !StillCurrent())
        {
            TableStatus("Data.Stale");
            return;
        }
        var receipt = await Task.Run(() => manager.Write(preview));
        if (closing) return;
        try
        {
            await OpenSaveDocument(receipt.FilePath, afterWrite:true, commit:receipt);
            if (closing) return;
            PanelLanguage.Bind(SaveEditor.SaveStatus, TextBlock.TextProperty, "Data.Added",
                selected.RecordTitle, before, after, receipt.Backup.BackupPath);
            TableStatus("Data.Added", selected.RecordTitle, before, after, receipt.Backup.BackupPath);
        }
        catch (Exception ex) when (IsTableLoadError(ex))
        {
            if (closing) return;
            ClearSaveDocument();
            PanelLanguage.Bind(SaveEditor.SaveStatus, TextBlock.TextProperty, "Data.RefreshFailed",
                receipt.FilePath, receipt.Backup.BackupPath, ex.Message);
            TableStatus("Data.RefreshFailed", receipt.FilePath, receipt.Backup.BackupPath, ex.Message);
        }
    }

    void TableStatus(string key, params object?[] values) =>
        PanelLanguage.Bind(SaveEditor.DataTableStatus, TextBlock.TextProperty, key, values);

    static bool IsTableLoadError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or InvalidOperationException or FormatException
        or OverflowException or System.Text.Json.JsonException or NotSupportedException or System.Security.SecurityException;

    sealed record TableViewData(GameDataTableDocument Document, IReadOnlyList<SaveBackupInfo> Backups);

    partial void OnTableViewRead(string path, bool listingBackups);

    Task<TableViewData> PrepareTableViewAsync(string path)
    {
        var writer = DataTableWriter;
        return Task.Run(() =>
        {
            OnTableViewRead(path, false);
            var document = GameDataTableParser.Open(path);
            OnTableViewRead(path, true);
            return new TableViewData(document, writer.ListBackups(document.FilePath));
        });
    }

    async Task RefreshCommittedTableAsync(SaveWriteReceipt receipt, string successKey)
    {
        if (closing) return;
        try
        {
            var next = await PrepareTableViewAsync(receipt.FilePath);
            if (closing) return;
            BindDataTable(next, receipt);
            SyncDataTableCandidateSelectionToCurrentDocument();
            TableStatus(successKey);
        }
        catch (Exception ex) when (IsTableLoadError(ex))
        {
            if (closing) return;
            // The transaction has committed. Retire the entire old view, including its restore target.
            InvalidateDataTablePreview();
            foreach (var old in dataTableRows) old.PropertyChanged -= DataTableEditChanged;
            tableOpening.Rebind(null,null,null);
            tableDrafts.Clear();
            tableHistory.Clear();
            dataTableDocument = null;
            dataTableRows = [];
            dataTableView = null;
            SaveEditor.DataTableFields.ItemsSource = null;
            SaveEditor.DataTableRecordFilter.ItemsSource = null;
            SaveEditor.DataTableBackups.ItemsSource = null;
            SaveEditor.DataTableDocumentInfo.Text = receipt.FilePath;
            SaveEditor.DataTableViews.SelectedIndex = 0;
            TableStatus("Data.RefreshFailed", receipt.FilePath, receipt.Backup.BackupPath, ex.Message);
        }
    }

    void BindDataTable(TableViewData next, SaveWriteReceipt? commit = null)
    {
        var document = next.Document;
        var labelCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<DataTableEditRow>(document.FieldCount);
        foreach (var record in document.Records)
        foreach (var field in record.Fields)
        {
            if (!labelCache.TryGetValue(field.Name, out string? zh))
            {
                zh = ResolveDataTableFieldLabel(field.Name, field.OriginalValue, field.ValueType);
                labelCache[field.Name] = zh;
            }
            rows.Add(new DataTableEditRow(record, field, zh, ComputeDataTableSmartRank(record, field)));
        }
        var backups = next.Backups.Select(b => new SaveBackupChoice(b)).ToArray();
        InvalidateDataTablePreview();
        foreach (var old in dataTableRows) old.PropertyChanged -= DataTableEditChanged;
        tableOpening.Rebind(dataTableDocument?.FileSha256, commit, document.FileSha256);
        tableDrafts.Clear();
        tableHistory.Clear();
        dataTableDocument = document;
        dataTableView = null;
        dataTableRows = rows;
        foreach (var row in dataTableRows) row.PropertyChanged += DataTableEditChanged;

        var recordChoices = new List<string> { PanelLanguage.Message("Data.All", document.Records.Count) };
        foreach (string title in document.Records.Select(r => r.DisplayKey).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.Ordinal))
            recordChoices.Add(title);
        SaveEditor.DataTableRecordFilter.ItemsSource = recordChoices;
        SaveEditor.DataTableRecordFilter.SelectedIndex = 0;

        ReadTableFilter();
        dataTableView = CollectionViewSource.GetDefaultView(dataTableRows);
        using (dataTableView.DeferRefresh())
        {
            dataTableView.Filter = item => item is DataTableEditRow row && MatchesDataTableFilter(row);
            if (rows.Count <= SaveEditorPanel.LargeThreshold &&
                dataTableView is ICollectionViewLiveShaping { CanChangeLiveFiltering:true } live)
            {
                live.LiveFilteringProperties.Add(nameof(DataTableEditRow.IsEdited));
                live.IsLiveFiltering = true;
            }
            ApplyDataTableSort();
        }
        SaveEditor.ShowNoTables(false);
        SaveEditor.DataTableFields.ItemsSource = dataTableView;
        PanelLanguage.Bind(SaveEditor.DataTableDocumentInfo, TextBlock.TextProperty, "Data.Doc",
            Path.GetFileName(document.FilePath), TableCandidateCaptionExtension.FormatName(document.Format), document.EncodingName, document.Records.Count, document.FieldCount);
        SaveEditor.DataTableBackups.ItemsSource = backups;
        SaveEditor.DataTableBackups.SelectedIndex = -1;
        SaveEditor.DataTableViews.SelectedIndex = 0;
        SaveEditor.DataTableDirExpander.IsExpanded = false;
        RefreshDataTableActions();
    }

    bool MatchesDataTableFilter(DataTableEditRow row)
    {
        if (numericFilter && !row.IsNumeric || editedFilter && !row.IsEdited) return false;
        if (recordFilter!=null && !string.Equals(row.RecordTitle,recordFilter,StringComparison.Ordinal)) return false;
        string filter=tableQuery;
        return filter.Length==0 || matchedRecords?.Contains(row.RecordIndex)==true || row.RecordTitle.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || row.FieldName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || row.Label.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    void ResetTableDrafts(bool all)
    {
        CommitDataTableGridEdits();
        var selected = SaveEditor.DataTableFields.SelectedItem as DataTableEditRow;
        if (!all && (selected == null || !dataTableRows.Contains(selected))) return;
        DataTableEditRow[] affected = all ? tableDrafts.Keys.ToArray() : selected is { IsEdited:true } ? [selected] : [];
        tableHistory.RecordBatch(affected.Select(row => new DraftHistory<DataTableEditRow>.Change(
            row, new(row.Target), new(row.OriginalValue))));
        resettingTableDrafts = true;
        try
        {
            foreach (var row in affected) row.Target = row.OriginalValue;
        }
        finally { resettingTableDrafts = false; }
        FinishTableHistoryChange();
    }

    void FinishTableHistoryChange()
    {
        dataTableDraftRevision++;
        InvalidateDataTablePreview();
        RefreshDataTableFilter();
        TableStatus(HasUnsavedDataTableDraft ? "Data.Draft" : "Data.NoChanges");
        RefreshDataTableActions();
    }

    void DataTableEditChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not DataTableEditRow row || e.PropertyName != nameof(DataTableEditRow.Target)) return;
        string previous = tableDrafts.GetValueOrDefault(row, row.OriginalValue);
        if (row.IsEdited) tableDrafts[row] = row.Target;
        else tableDrafts.Remove(row);
        if (resettingTableDrafts) return;
        tableHistory.Record(row, new(previous), new(row.Target));
        if (previous == row.OriginalValue || !row.IsEdited) QueueLargeTableRefresh();
        dataTableDraftRevision++;
        InvalidateDataTablePreview();
        TableStatus(HasUnsavedDataTableDraft ? "Data.Draft" : "Data.NoChanges");
        RefreshDataTableActions();
    }

    void InvalidateDataTablePreview()
    {
        dataTablePreview = null; SaveEditor.DataTableDiff.ItemsSource = null;
        SaveEditor.DataTableWriteButton.IsEnabled = false;
    }

    void RefreshDataTableActions()
    {
        bool previewMatchesDoc = dataTableDocument != null
            && dataTablePreview is { Changes.Count: > 0 }
            && SameDataTablePath(dataTablePreview.FilePath, dataTableDocument.FilePath);
        int pending = tableDrafts.Count;
        SaveEditor.SetHistory(true, pending, tableHistory.CanUndo, tableHistory.CanRedo,
            pending==0 && dataTableDocument != null && tableOpening.Original is { } backup &&
            backup.Sha256 != dataTableDocument.FileSha256, dataTableBusy);
        SaveEditor.DataTablePending.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelLanguage.Bind(SaveEditor.DataTablePending, TextBlock.TextProperty, "Data.PendingCount", pending);
        SaveEditor.DataTablePreviewButton.IsEnabled = !dataTableBusy && pending != 0;
        SaveEditor.DataTableWriteButton.IsEnabled = !dataTableBusy && previewMatchesDoc;
        SaveEditor.DataTableAddToSaveButton.IsEnabled = !dataTableBusy && !saveEditorBusy && !HasPendingSaveEditorDraft
            && FindMatchingSaveInventoryRow(SaveEditor.DataTableFields.SelectedItem as DataTableEditRow) != null;
        SaveEditor.DataTableRestoreButton.IsEnabled = !dataTableBusy && pending == 0 && dataTableDocument != null
            && SaveEditor.DataTableBackups.SelectedItem is SaveBackupChoice;
    }
}
