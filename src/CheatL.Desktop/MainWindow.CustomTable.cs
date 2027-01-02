using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CheatL.Core;
using Microsoft.Win32;

namespace CheatL.Desktop;

public partial class MainWindow
{
    static string ExpiredTableAddress => PanelLanguage.Current["Ttc.OldLink"];
    readonly ObservableCollection<CustomTableRow> customTableRows = [];
    readonly CustomTablePanel customTablePanel = new();

    // These links only exist in this window. They are deliberately separate from the file model.
    sealed record NumericTableLink(Scanner Scanner, string Field, string? Storage);
    sealed record EngineTableLink(int Pid, long Ticks, string Owner, string Storage);
    sealed record EngineTableSample(EngineSnapshot Snapshot, EnginePlayer Player, CustomTableGameHint Game);
    sealed record TableReading(string Value, string State, bool CanWrite = false, bool CanLock = false,
        bool IsLocked = false, bool CanConfirmEffect = false, string LockHint = "");

    sealed class CustomTableRow(CustomTableEntry entry, CustomTableGameHint game, Action? beforeEdit = null) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
        internal CustomTableEntry Entry { get; set; } = entry;
        internal CustomTableGameHint Game { get; set; } = game;
        NumericTableLink? numericLink;
        internal NumericTableLink? NumericLink
        {
            get => numericLink;
            set
            {
                if (Equals(numericLink, value)) return;
                numericLink = value;
                Changed(nameof(AwaitingSessionBinding));
                Changed(nameof(CanEditTarget));
                Changed(nameof(Source));
                Changed(nameof(AddressText));
            }
        }
        public string AddressText
        {
            get
            {
                if (!Entry.SessionOnly)
                    return string.IsNullOrWhiteSpace(Entry.EngineField) ? "—" : Entry.EngineField;
                if (NumericLink is { } link && !string.IsNullOrWhiteSpace(link.Field))
                {
                    int sep = link.Field.IndexOf(':');
                    string hex = sep > 0 ? link.Field[..sep] : link.Field;
                    if (ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong addr)
                        && link.Scanner.Memory.IsAlive)
                        return MemoryContextInspector.FormatLocation(link.Scanner.Memory, addr);
                    return "0x" + hex;
                }
                return "—";
            }
        }
        public bool AwaitingSessionBinding => Entry.SessionOnly && NumericLink is null;
        internal EngineTableLink? EngineLink { get; set; }
        internal TableReading Reading { get; private set; } = new("—", "");
        bool isStarred;
        public bool IsStarred
        {
            get => isStarred;
            set
            {
                if (isStarred == value) return;
                isStarred = value;
                Changed();
                Changed(nameof(StarGlyph));
            }
        }
        public string StarGlyph => isStarred ? "★" : "☆";

        public string Label
        {
            get => Entry.Label;
            set
            {
                if (Entry.Label == value) return;
                beforeEdit?.Invoke();
                Entry = Entry with { Label = value };
                Changed();
            }
        }
        public string Group
        {
            get => Entry.Group;
            set
            {
                string group = value.Trim();
                if (Entry.Group == group) return;
                beforeEdit?.Invoke();
                Entry = Entry with { Group = group };
                Changed();
            }
        }
        public string Target
        {
            get => Entry.TargetValue;
            set
            {
                if (Entry.TargetValue == value) return;
                beforeEdit?.Invoke();
                Entry = Entry with { TargetValue = value };
                Changed();
                Changed(nameof(CanApply));
            }
        }
        public string Source => (AwaitingSessionBinding ? PanelLanguage.Current["Ttc.Draft"] : Entry.SessionOnly ? PanelLanguage.Current["Ttc.Session"] : PanelLanguage.Current["Ttc.Engine"]) + (Entry.Scaled ? "" : $" · {Entry.ValueType}");
        public string Current => Entry.Scaled ? EngineValueFormat.Display(Entry.AsField(Reading.Value),Reading.Value) : Reading.Value;
        public string? ScaleHint => Entry.Scaled ? PanelLanguage.Current["Scale.Hint"] : null;
        public string StoredTypeForDisplay => Entry.Scaled ? "" : Entry.ValueType;
        public string State => Reading.State;
        public bool CanEditTarget => !Entry.SessionOnly || NumericLink != null;
        public bool CanApply => Reading.CanWrite && !string.IsNullOrWhiteSpace(Target);
        public bool CanToggleLock => Reading.CanLock || Reading.IsLocked;
        public bool IsLocked => Reading.IsLocked;
        public string LockHint => Reading.LockHint;
        public bool NeedsEffectConfirmation => Reading.CanConfirmEffect;

        internal void RestoreEntry(CustomTableEntry value)
        {
            Entry = value with { LastObserved = Entry.LastObserved };
            Changed(null);
        }

        internal void Display(TableReading reading)
        {
            if (Reading == reading) return;
            Reading = reading;
            if (Entry.SessionOnly && reading.Value != "—")
                Entry = Entry with { LastObserved = reading.Value };
            Changed(null);
        }
    }

    void InitializeCustomTable()
    {
        CustomTableHost.Content = customTablePanel;
        var grid = customTablePanel.CustomTableGrid;
        grid.SelectionMode = DataGridSelectionMode.Extended;
        BindTableNumberColumn(CandidateGrid, nameof(CandidateView.Current), nameof(CandidateView.Types));
        BindTableNumberColumn(grid, nameof(CustomTableRow.Current), nameof(CustomTableRow.StoredTypeForDisplay));
        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(customTableRows);
        grid.ItemsSource = view;
        view.Filter = item => item is CustomTableRow row && MatchesTableSearch(row, customTablePanel.CustomTableSearch.Text.Trim())
            && (customTablePanel.CustomTableGroupFilter.SelectedItem is not TableGroupChoice { Name: { } group }
                || row.Group.Equals(group, StringComparison.OrdinalIgnoreCase));
        view.LiveFilteringProperties.Add(nameof(CustomTableRow.Label));
        view.LiveFilteringProperties.Add(nameof(CustomTableRow.Group));
        view.IsLiveFiltering = true;
        customTablePanel.SearchChanged += () =>
        {
            CommitCustomTableEdits();
            view.Refresh();
        };
        customTablePanel.TableMetadataPanel.Expanded += CustomTableMetadataLayoutChanged;
        customTablePanel.TableMetadataPanel.Collapsed += CustomTableMetadataLayoutChanged;
        customTablePanel.Command += CustomTableCommand;
        customTablePanel.CustomTableGroupFilter.DropDownOpened += (_, _) => UpdateTableGroupOptions();
        UpdateTableGroupOptions();
        InitializeTableHistory();
    }

    sealed record TableGroupChoice(string? Name, string Label);

    void UpdateTableGroupOptions()
    {
        var picker = customTablePanel.CustomTableGroupFilter;
        string? selected = (picker.SelectedItem as TableGroupChoice)?.Name;
        var choices = new List<TableGroupChoice> { new(null, PanelLanguage.Current["Table.AllGroups"]), new("", PanelLanguage.Current["Table.Ungrouped"]) };
        choices.AddRange(customTableRows.Select(row => row.Group).Where(group => group.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(group => group, StringComparer.CurrentCulture)
            .Select(group => new TableGroupChoice(group, group)));
        picker.ItemsSource = choices;
        picker.SelectedItem = choices.FirstOrDefault(choice => string.Equals(choice.Name, selected, StringComparison.OrdinalIgnoreCase))
            ?? choices[0];
    }

    void CustomTableMetadataLayoutChanged(object sender, RoutedEventArgs args)
    {
        CustomTableLayoutRow.MinHeight = customTablePanel.TableMetadataPanel.IsExpanded ? 392 : 328;
        UpdateWorkbenchExtent();
    }

    void CommitCustomTableEdits()
    {
        var grid = customTablePanel.CustomTableGrid;
        grid.CommitEdit(DataGridEditingUnit.Cell, true);
        grid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    static bool MatchesTableSearch(CustomTableRow row, string search)
        => row.Label.Contains(search, StringComparison.OrdinalIgnoreCase)
            || row.Group.Contains(search, StringComparison.OrdinalIgnoreCase)
            || row.Entry.EngineField?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;

    void BindTableNumberColumn(DataGrid grid, string bindingPath, string typeProperty)
    {
        var column = grid.Columns.OfType<DataGridTextColumn>().Single(item =>
            item.Binding is Binding b && string.Equals(b.Path?.Path, bindingPath, StringComparison.Ordinal));
        var binding = new MultiBinding { Mode = BindingMode.OneWay, Converter = TableNumberConverter.Instance };
        binding.Bindings.Add(new Binding(nameof(CustomTableRow.Current)));
        binding.Bindings.Add(new Binding(typeProperty));
        binding.Bindings.Add(new Binding(nameof(Selector.SelectedIndex)) { Source = TtcNumberDisplay });
        column.Binding = binding;
        column.MinWidth = Math.Max(column.MinWidth, 100);
    }

    static string FormatTableNumber(string raw, object? type, NumericDisplayMode mode)
    {
        string? storedType = type switch
        {
            string known => known,
            IReadOnlyList<CandidateType> { Count: 1 } interpretations => interpretations[0].Id[(interpretations[0].Id.LastIndexOf(':') + 1)..],
            _ => null
        };
        return NumericDisplay.Format(raw, storedType, mode);
    }

    sealed class TableNumberConverter : IMultiValueConverter
    {
        internal static TableNumberConverter Instance { get; } = new();

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values is [string raw, var type, int mode] ? FormatTableNumber(raw, type, (NumericDisplayMode)mode) : "";

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    enum TableBatchAction { Apply, Lock, Unlock }
    sealed record TableBatchItem(CustomTableRow Row, NumericTableLink? Link, ConfirmedNumber? Number,
        EngineTableLink? EngineLink, EngineLockEntry? EngineLock, string Target);

    static string BatchActionLabel(TableBatchAction action) => action switch
    {
        TableBatchAction.Apply => PanelLanguage.Current["Ttc.ApplyGroup"],
        TableBatchAction.Lock => PanelLanguage.Current["Ttc.LockGroup"],
        _ => PanelLanguage.Current["Ttc.ReleaseGroup"]
    };

    void TtcBatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<TableBatchAction>(tag, out var action))
            RunCustomTableAction(() => RunTtcBatch(action, prompt =>
                MessageBox.Show(this, prompt, BatchActionLabel(action), MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes));
    }

    void TtcSyncReadings_Click(object sender, RoutedEventArgs e) => RunCustomTableAction(SyncTtcReadings);

    void SyncTtcReadings()
    {
        RefreshCustomTable();
        int live = customTableRows.Count(row => row.Current != "—");
        TellTable(live > 0 ? PanelLanguage.Message("Ttc.Refreshed", live, customTableRows.Count - live)
            : PanelLanguage.Current["Ttc.NoReading"]);
    }

    void RunTtcBatch(TableBatchAction action, Func<string, bool> confirm)
    {
        CommitCustomTableEdits();
        if (busy || closing) throw new InvalidOperationException(PanelLanguage.Current["Ttc.Wait"]);
        var selected = customTablePanel.CustomTableGrid.SelectedItems.OfType<CustomTableRow>().ToHashSet();
        var rows = customTableRows.Where(selected.Contains).ToArray();
        if (rows.Length < 2) throw new InvalidOperationException(PanelLanguage.Current["Ttc.Multi"]);

        string target = TtcBatchTarget.Text.Trim();
        var plan = PlanTtcBatch(action, rows, target);
        string label = BatchActionLabel(action);
        string sample = string.Join("、", rows.Take(6).Select(row => row.Label));
        if (rows.Length > 6) sample += PanelLanguage.Current["Ttc.More"];
        string scopeMessage = action == TableBatchAction.Apply ? PanelLanguage.Message("Ttc.BatchTarget", target)
            : action == TableBatchAction.Lock ? PanelLanguage.Current["Ttc.BatchLock"]
            : PanelLanguage.Current["Ttc.BatchRelease"];
        if (!confirm(PanelLanguage.Message("Ttc.Confirm", label, rows.Length, sample, scopeMessage)))
        {
            TellTable(PanelLanguage.Message("Ttc.Cancel", label));
            return;
        }

        // Rechecking the entire plan rejects modal-time drift before dispatching any row.
        foreach (var item in plan) ValidateTtcBatchItem(item, action);

        int completed = 0, queuedStops = 0;
        bool batchEditRecorded = false;
        foreach (var item in plan)
        {
            try
            {
                ValidateTtcBatchItem(item, action);
                if (item.Link is { } link && item.Number is { } reading && link.Storage is { } storage)
                {
                    if (action == TableBatchAction.Apply)
                    {
                        link.Scanner.WriteValue(reading.Id, item.Target, reading.Value, storage);
                        if (!batchEditRecorded)
                        {
                            RecordTableEdit();
                            batchEditRecorded = true;
                        }
                        item.Row.RestoreEntry(item.Row.Entry with { TargetValue = item.Target });
                    }
                    else if (action == TableBatchAction.Lock)
                        link.Scanner.ToggleLock(reading.Id, item.Target, storage);
                    else
                        link.Scanner.Unlock(reading.Id, storage);
                    completed++;
                }
                else if (item.EngineLock is { } engineLock && action == TableBatchAction.Unlock)
                {
                    QueueEngineLockStop(new("disable", Identity: engineLock.Identity, Field: engineLock.Field));
                    queuedStops++;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException
                or FormatException or OverflowException)
            {
                TellTable(PanelLanguage.Message("Ttc.Stopped", label, completed, queuedStops, plan.Length - completed - queuedStops - 1, item.Row.Label, error.Message));
                RefreshCustomTable();
                RefreshTrainer();
                return;
            }
        }
        RefreshCustomTable();
        RefreshTrainer();
        TellTable(action == TableBatchAction.Apply
            ? PanelLanguage.Message("Ttc.Applied", completed)
            : action == TableBatchAction.Lock
                ? PanelLanguage.Message("Ttc.LockedCount", completed)
                : PanelLanguage.Message("Ttc.UnlockedCount", completed, queuedStops));
    }

    TableBatchItem[] PlanTtcBatch(TableBatchAction action, IReadOnlyList<CustomTableRow> rows, string target)
    {
        var plan = new List<TableBatchItem>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Entry.SessionOnly)
            {
                if (row.NumericLink is not { Storage: { Length: > 0 } } link
                    || ResolveTableNumber(row) is not { } reading || reading.Value != row.Current)
                    throw new InvalidOperationException(PanelLanguage.Message("Ttc.CheckReading", row.Label));
                string typedTarget = action == TableBatchAction.Apply ? target : row.Target;
                var item = new TableBatchItem(row, link, reading, null, null, typedTarget);
                ValidateTtcBatchItem(item, action);
                if (action != TableBatchAction.Unlock)
                    _ = Numbers.Encode(typedTarget, reading.Kind);
                plan.Add(item);
                continue;
            }

            if (action != TableBatchAction.Unlock)
                throw new InvalidOperationException(PanelLanguage.Current["Ttc.Single"]);
            if (row.EngineLink is not { } engineLink || FindTableEngineLock(row) is not { } engineLock)
                throw new InvalidOperationException(PanelLanguage.Message("Ttc.Unbound", row.Label));
            plan.Add(new(row, null, null, engineLink, engineLock, ""));
        }

        if (action != TableBatchAction.Unlock)
        {
            var first = plan[0];
            if (plan.Any(item => item.Number!.Kind != first.Number!.Kind || !ReferenceEquals(item.Link!.Scanner, first.Link!.Scanner)))
                throw new InvalidOperationException(PanelLanguage.Current["Ttc.SameSession"]);
            if (!HasDisjointTableStorage(plan, Numbers.Size(first.Number!.Kind)))
                throw new InvalidOperationException(PanelLanguage.Current["Ttc.Overlap"]);
        }
        else if (plan.Select(item => (NumericKey: item.Link, EngineKey: item.EngineLock is { } stop ? (stop.Identity, stop.Field) : default))
            .Distinct().Count() != plan.Count)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.Duplicate"]);

        return plan.ToArray();
    }

    static bool HasDisjointTableStorage(IReadOnlyList<TableBatchItem> items, int width)
    {
        var offsets = new List<ulong>(items.Count);
        foreach (var item in items)
        {
            var id = item.Number!.Id;
            int separator = id.IndexOf(':');
            if (separator <= 0 || !ulong.TryParse(id.AsSpan(0, separator), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out ulong offset)) return false;
            offsets.Add(offset);
        }
        offsets.Sort();
        for (int i = 1; i < offsets.Count; i++)
            if (offsets[i] - offsets[i - 1] < (ulong)width) return false;
        return true;
    }

    void ValidateTtcBatchItem(TableBatchItem item, TableBatchAction action)
    {
        if (busy || closing || !customTableRows.Contains(item.Row))
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.Changed"]);

        if (item.Link == null)
        {
            if (action != TableBatchAction.Unlock || item.Row.EngineLink != item.EngineLink
                || FindTableEngineLock(item.Row) != item.EngineLock)
                throw new InvalidOperationException(PanelLanguage.Message("Ttc.LockChanged", item.Row.Label));
            return;
        }
        if (item.Row.NumericLink != item.Link || ResolveTableNumber(item.Row) is not { } current
            || current.Kind != item.Number!.Kind || current.Value != item.Number.Value
            || current.LockedValue != item.Number.LockedValue)
            throw new InvalidOperationException(PanelLanguage.Message("Ttc.ReadingChanged", item.Row.Label));

        if (action == TableBatchAction.Unlock)
        {
            if (current.LockedValue == null) throw new InvalidOperationException(PanelLanguage.Message("Ttc.NotLocked", item.Row.Label));
        }
        else if (!current.CanApply || current.LockedValue != null
            || action == TableBatchAction.Lock && (!current.CanLock || item.Row.Target != item.Target
                || !Numbers.Encode(item.Target, current.Kind).AsSpan().SequenceEqual(Numbers.Encode(current.Value, current.Kind))))
            throw new InvalidOperationException(PanelLanguage.Message("Ttc.NotReady", item.Row.Label));
    }

    void MoveCustomTableRow(int direction)
    {
        CommitCustomTableEdits();
        var grid = customTablePanel.CustomTableGrid;
        if (grid.SelectedItem is not CustomTableRow row)
        {
            TellTable(PanelLanguage.Current["Ttc.SelectMove"]);
            return;
        }
        int next = grid.SelectedIndex + direction;
        if (next < 0 || next >= grid.Items.Count || grid.Items[next] is not CustomTableRow neighbor) return;
        RecordTableEdit();
        customTableRows.Move(customTableRows.IndexOf(row), customTableRows.IndexOf(neighbor));
        grid.SelectedItem = row;
        grid.ScrollIntoView(row);
    }

    void TellTable(string message) => customTablePanel.TableStatus.Text = message;

    void AddNumericToCustomTable_Click(object sender, RoutedEventArgs e) => RunCustomTableAction(AddNumericToCustomTable);

    void CandidateGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || CandidateRowFrom(e.OriginalSource) is not { } row
            || row.Id != pressedCandidate || !ReferenceEquals(pressedCandidateOwner, scanner)
            || !ReferenceEquals(row, CandidateGrid.SelectedItem) || CandidateGrid.SelectedItems.Count != 1) return;
        pressedCandidate = null;
        pressedCandidateOwner = null;
        RunCustomTableAction(AddNumericToCustomTable);
        e.Handled = true;
    }

    void AddNumericToCustomTable()
    {
        var connected = Connected();
        if (CandidateGrid.SelectedItem is not CandidateView shown)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.SelectAgain"]);
        // Automatically choose primary interpretation when double-clicking a multi-type candidate (CE style)
        string field = selectedId ?? shown.Id;
        if (shown.Id != field && shown.Types?.Any(t => t.Id == field) != true)
            field = shown.Id;
        if (selectedId == null) selectedId = field;
        var effectiveShown = shown.Id == field ? shown : shown with { Id = field };
        var replacement = customTablePanel.CustomTableGrid.SelectedItem as CustomTableRow;
        if (replacement?.Entry.SessionOnly != true || replacement.NumericLink != null
            || !field.EndsWith(":" + replacement.Entry.ValueType, StringComparison.Ordinal))
            replacement = null;

        var (entry, result) = RecordNumericCandidate(connected, effectiveShown, NameValue.Text, replacement);
        customTablePanel.CustomTableGrid.SelectedItem = entry;
        TellTable(result switch
        {
            NumericTableInsert.Updated => PanelLanguage.Current["Ttc.Relinked"],
            NumericTableInsert.Replaced => PanelLanguage.Current["Ttc.Replaced"],
            _ => PanelLanguage.Current["Ttc.Added"]
        });
    }

    void AddNumericBatch_Click(object sender, RoutedEventArgs e) => RunCustomTableAction(AddNumericBatchToCustomTable);

    void AddNumericBatchToCustomTable()
    {
        var connected = Connected();
        if (!ReferenceEquals(connected, numericTrainer) || !connected.ReadConfirmedNumbers().Ready)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.WaitRead"]);

        var views = CandidateGrid.SelectedItems.Cast<CandidateView>().DistinctBy(row => row.Id).ToArray();
        if (views.Length < 2) throw new InvalidOperationException(PanelLanguage.Current["Ttc.SelectTwo"]);

        int added = 0, updated = 0, ambiguous = 0, unavailable = 0, full = 0;
        foreach (var view in views)
        {
            bool explicitlyChosen = ReferenceEquals(view, CandidateGrid.SelectedItem) && chosenTypeId == view.Id;
            if (view.Types?.Count != 1 && !explicitlyChosen) { ambiguous++; continue; }

            if (customTableRows.Count >= CustomTablePack.MaximumEntries && FindNumericTableRow(connected, view.Id) == null)
            {
                full++;
                continue;
            }

            try
            {
                var (_, result) = RecordNumericCandidate(connected, view, explicitlyChosen ? NameValue.Text : view.Name);
                if (result == NumericTableInsert.Added) added++;
                else updated++;
            }
            catch (InvalidOperationException) { unavailable++; }
        }
        TellTable(PanelLanguage.Message("Ttc.AddedCount", added, updated, ambiguous, unavailable, full));
    }

    CustomTableRow? FindNumericTableRow(Scanner connected, string field) => customTableRows.FirstOrDefault(row =>
        row.NumericLink is { } link && ReferenceEquals(link.Scanner, connected) && link.Field == field);

    enum NumericTableInsert { Added, Updated, Replaced }

    (CustomTableRow Entry, NumericTableInsert Result) RecordNumericCandidate(Scanner connected, CandidateView shown,
        string requestedLabel, CustomTableRow? replacement = null)
    {
        if (!ReferenceEquals(connected, numericTrainer) || shown.Current.StartsWith('—') || !connected.ReadConfirmedNumbers().Ready)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.WaitType"]);

        string field = shown.Id;
        var duplicate = FindNumericTableRow(connected, field);
        if (duplicate == null && replacement == null && customTableRows.Count >= CustomTablePack.MaximumEntries)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.Full"]);

        connected.Confirm(field, duplicate?.Label ?? replacement?.Label ?? requestedLabel, shown.Current);
        var number = connected.ReadConfirmedNumbers().Fields.SingleOrDefault(number => number.Id == field);
        if (number is not { CanApply: true } || number.Value != shown.Current)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.NewReading"]);

        // Imported rows are eligible for replacement only through the single-item action.
        if (replacement?.Entry.ValueType != number.Kind.ToString()) replacement = null;
        var entry = duplicate ?? replacement ?? NewCustomTableRow(new(Guid.NewGuid().ToString("N"), number.Name,
            CustomTableBindingKind.SessionAddress, number.Kind.ToString(), number.Value, LastObserved: number.Value), new());
        entry.NumericLink = new(connected, field, number.StorageBinding);
        var result = duplicate != null ? NumericTableInsert.Updated
            : replacement != null ? NumericTableInsert.Replaced : NumericTableInsert.Added;
        if (result == NumericTableInsert.Added)
        {
            RecordTableEdit();
            customTableRows.Add(entry);
        }
        return (entry, result);
    }

    void AddEngineToCustomTable_Click(object sender, RoutedEventArgs e) => RunCustomTableAction(AddSelectedEngineFieldToTable);

    EngineTableSample? ReadTableEngine()
    {
        if (engineSnapshot is not { Complete: true, WatchOnly: false } snapshot
            || engineCancellation?.IsCancellationRequested != false || engineLoop?.IsCompleted != false
            || scanner?.Memory is not { IsAlive: true } memory
            || memory.ProcessId != snapshot.ProcessId || memory.StartTicks != snapshot.StartTicks)
            return null;
        if (snapshot.Players.Where(player => player.Identity == displayedIdentity).Take(2).ToArray() is not [var owner])
            return null;
        return new(snapshot, owner, new(Path.GetFileName(memory.ExecutablePath), TableFamily(snapshot.Engine))
            { VersionFingerprint=currentGameFingerprintId ?? "" });
    }

    static string TableFamily(string engine) =>
        engine.StartsWith("Godot 3",StringComparison.OrdinalIgnoreCase) ? "godot3" :
        engine.StartsWith("Godot 4",StringComparison.OrdinalIgnoreCase) ? "godot4" :
        engine.StartsWith("Unreal",StringComparison.OrdinalIgnoreCase) ? "unreal" : "generic";

    static EngineAttribute? FindTableEngineField(EngineTableSample? sample, string field, string type)
        => sample?.Player.Fields.Where(candidate => candidate.Name == field && candidate.Type == type)
            .Take(2).ToArray() is [{ StorageBinding.Length: > 0 } unique] && TrainerCatalog.HasScalarReading(unique) ? unique : null;

    void UpdateCustomTableEngineButton()
    {
        if (AddEngineToCustomTable is not { } button) return;
        button.IsEnabled = EngineFields.SelectedItem is EngineFieldRow row
            && FindTableEngineField(ReadTableEngine(), row.Name, row.Field.Type) is { } live
            && live.StorageBinding == row.Field.StorageBinding;
    }

    void AddSelectedEngineFieldToTable()
    {
        if (EngineFields.SelectedItem is not EngineFieldRow shown || ReadTableEngine() is not { } sample
            || FindTableEngineField(sample, shown.Name, shown.Field.Type) is not { } live
            || !TrainerRow.SameInputBinding(live,shown.Field) || !EngineValueFormat.SameReading(live,live.Value,shown.Field.Value))
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.ChooseField"]);
        var link = new EngineTableLink(sample.Snapshot.ProcessId, sample.Snapshot.StartTicks,
            sample.Player.Identity, live.StorageBinding!);
        var existing = customTableRows.FirstOrDefault(row => row.Entry.EngineField == live.Name
            && row.Entry.ValueType == live.Type && row.EngineLink == link);
        var selected = customTablePanel.CustomTableGrid.SelectedItem as CustomTableRow;
        if (existing == null && selected != null && selected.Entry.EngineField == live.Name
            && selected.Entry.ValueType == live.Type && selected.Game.AppliesTo(sample.Game))
            existing = selected;
        if (existing == null)
        {
            // A unique unattached description can be restored through this explicit action. If several
            // rows describe the same field, only an explicitly selected row may be rebound.
            var unresolved = customTableRows.Where(row => row.EngineLink == null && row.Entry.EngineField == live.Name
                && row.Entry.ValueType == live.Type && row.Game.AppliesTo(sample.Game)).Take(2).ToArray();
            if (unresolved is [var only]) existing = only;
        }
        if (existing == null && customTableRows.Count >= CustomTablePack.MaximumEntries)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.Full"]);
        var entry = existing ?? NewCustomTableRow(new(Guid.NewGuid().ToString("N"),
            TrainerCatalog.ChineseTitle(live), CustomTableBindingKind.EngineField,
            live.Type, live.Value, EngineField: live.Name), sample.Game);
        if (entry.EngineLink != null && entry.EngineLink != link
            && (FindTableEngineLock(entry) != null || engineLockBusy))
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.ReleaseFirst"]);
        CustomTableEntry converted;
        try { converted = entry.Entry.BindUnits(live); }
        catch (InvalidDataException) { TellTable(PanelLanguage.Current["Scale.Changed"]); return; }
        if (converted!=entry.Entry)
        {
            if (existing!=null) RecordTableEdit();
            entry.RestoreEntry(converted);
        }
        entry.EngineLink = link;
        entry.Game = sample.Game;
        if (existing == null)
        {
            RecordTableEdit();
            customTableRows.Add(entry);
        }
        customTablePanel.CustomTableGrid.SelectedItem = entry;
        ModeTabs.SelectedIndex = 1;
        TellTable(existing == null ? PanelLanguage.Current["Ttc.AddedField"] : PanelLanguage.Current["Ttc.Reconnected"]);
    }

    EngineAttribute? ResolveTableEngine(CustomTableRow row, EngineTableSample? sample)
    {
        if (row.EngineLink is not { } link || sample == null
            || link.Pid != sample.Snapshot.ProcessId || link.Ticks != sample.Snapshot.StartTicks
            || link.Owner != sample.Player.Identity || row.Entry.EngineField is not { } field)
            return null;
        var live = FindTableEngineField(sample, field, row.Entry.ValueType);
        return live!=null && live.StorageBinding == link.Storage && row.Entry.SameUnits(live) ? live : null;
    }

    bool CurrentTableScanner(NumericTableLink link)
        => ReferenceEquals(link.Scanner, scanner) && ReferenceEquals(link.Scanner, numericTrainer)
            && link.Scanner.Memory.IsAlive;

    ConfirmedNumber? ResolveTableNumber(CustomTableRow row)
    {
        if (row.NumericLink is not { } link || !CurrentTableScanner(link)) return null;
        var (ready, numbers) = link.Scanner.ReadConfirmedNumbers();
        return ready ? numbers.FirstOrDefault(number => MatchesTableNumber(row, link, number)) : null;
    }

    static bool MatchesTableNumber(CustomTableRow row, NumericTableLink link, ConfirmedNumber number)
        => number.Id == link.Field && number.Kind.ToString() == row.Entry.ValueType && number.StorageBinding == link.Storage;

    EngineLockEntry? FindTableEngineLock(CustomTableRow row)
    {
        if (row.EngineLink is not { } link || engineSnapshot?.ProcessId != link.Pid || engineSnapshot.StartTicks != link.Ticks)
            return null;
        return engineLocks.FirstOrDefault(entry => entry.Active && entry.Field == row.Entry.EngineField
            && (entry.StorageBinding == null ? entry.Identity == link.Owner
                : entry.StorageBinding == link.Storage && EngineIdentity.Player(entry.Identity) == EngineIdentity.Player(link.Owner)));
    }

    void RefreshCustomTable()
    {
        if (customTableRows.Count == 0) return;
        var engine = ReadTableEngine();
        var connected = numericTrainer;
        var (ready, numbers) = connected?.ReadConfirmedNumbers() ?? (false, Array.Empty<ConfirmedNumber>());
        foreach (var row in customTableRows)
        {
            if (row.Entry.SessionOnly)
            {
                if (row.NumericLink is not { } link || !ReferenceEquals(scanner, link.Scanner) || !link.Scanner.Memory.IsAlive)
                {
                    row.NumericLink = null;
                    row.Display(new("—", ExpiredTableAddress));
                    continue;
                }
                var reading = ready && CurrentTableScanner(link)
                    ? numbers.FirstOrDefault(number => MatchesTableNumber(row, link, number)) : null;
                if (reading == null || reading.Value == "—")
                {
                    if (ready && CurrentTableScanner(link) && reading == null)
                        row.NumericLink = null;
                    row.Display(new("—", row.NumericLink == null ? ExpiredTableAddress : PanelLanguage.Current["Ttc.Waiting"]));
                    continue;
                }
                bool locked = reading.LockedValue != null;
                row.Display(new(reading.Value, locked ? PanelLanguage.Current["Ttc.Locked"] : PanelLanguage.Current["Ttc.Read"],
                    !busy, !busy, locked,
                    !busy && reading.CanConfirmEffect, PanelLanguage.Current["Table.CtxToggleLock"]));
                continue;
            }
            var field = ResolveTableEngine(row, engine);
            var engineLock = FindTableEngineLock(row);
            bool engineBusy = busy || engineLockBusy || engineWriting;
            if (field == null || engine == null)
            {
                row.Display(new("—", PanelLanguage.Current["Ttc.SelectLink"], IsLocked: engineLock != null));
                continue;
            }
            var tablePolicy = TrainerCatalog.ResolveActionPolicy(engine.Snapshot, field);
            bool canApply = !engineBusy && tablePolicy is AttributeActionPolicy.ApplyAndLock or AttributeActionPolicy.ApplyOnly && engineLock == null;
            bool canLock = !engineBusy && tablePolicy is AttributeActionPolicy.ApplyAndLock or AttributeActionPolicy.LockOnly
                && engineLock == null
                && ((tablePolicy == AttributeActionPolicy.LockOnly && engine.Snapshot.WavePreset?.Armed != true && pendingWavePreset == null)
                    || (CanQueueVerifiedEngineLock(engine.Player.Identity, field)
                        && TableRawTarget(field,row.Target) is { } raw && lockVerifiedWrite!=null
                        && EngineValueFormat.SameReading(field,raw,lockVerifiedWrite.NewValue)));
            row.Display(new(field.Value, engineLock != null ? PanelLanguage.Current["Ttc.Locked"]
                : tablePolicy == AttributeActionPolicy.LockOnly ? PanelLanguage.Current["Ttc.LockOnly"]
                : canApply ? PanelLanguage.Current["Ttc.Checked"] : PanelLanguage.Current["Ttc.WaitApply"],
                canApply, canLock, engineLock != null,
                LockHint: tablePolicy == AttributeActionPolicy.LockOnly
                    ? PanelLanguage.Current["Ttc.HintLock"]
                    : PanelLanguage.Current["Ttc.HintApply"]));
        }
    }

    void RunCustomTableAction(Action action)
    {
        if (closing) return;
        try { action(); }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or FormatException or OverflowException)
        {
            TellTable(error.Message);
        }
        finally
        {
            RefreshCustomTable();
            UpdateCustomTableEngineButton();
        }
    }

    void CustomTableCommand(string command, object? context) => RunCustomTableAction(() =>
    {
        switch (command)
        {
            case "pack-export": TransferLightPack(true);return;
            case "pack-import": TransferLightPack(false);return;
            case "export": _ = RunTableTransferAsync(true); return;
            case "share": _ = RunTableTransferAsync(true,share:true); return;
            case "import": _ = RunTableTransferAsync(false); return;
            case "add_manual": OpenAddManualAddressDialog(); return;
            case "sync": SyncCustomTable(); return;
            case "export-standalone": OpenStandaloneExportFromCustomTable(); return;
            case "preview-targets":
                PreviewCandidateTableTargets(plan => new CustomTableTargetPreviewWindow(plan) { Owner = this }.ShowDialog() == true);
                return;
            case "up": MoveCustomTableRow(-1); return;
            case "down": MoveCustomTableRow(1); return;
            case "undo": RestoreTableEdit(redo: false); return;
            case "redo": RestoreTableEdit(redo: true); return;
            case "unlock-all":
                CancelTrainerLocks();
                TellTable(PanelLanguage.Current["Ttc.ReleaseAll"]);
                return;
        }
        if (context is not CustomTableRow row || !customTableRows.Contains(row)) return;
        switch (command)
        {
            case "remove":
                var removal = ReleaseCustomTableRow(row);
                if (removal is not (TableRelease.Released or TableRelease.Inactive))
                {
                    ShowReleaseResult(removal, removing: true);
                    return;
                }
                RecordTableEdit();
                customTableRows.Remove(row);
                TellTable(PanelLanguage.Current["Ttc.Removed"]);
                break;
            case "star":
                row.IsStarred = !row.IsStarred;
                TellTable(row.IsStarred
                    ? PanelLanguage.Message("Ttc.Star", row.Label)
                    : PanelLanguage.Message("Ttc.Unstar", row.Label));
                break;
            case "apply": ApplyCustomTableRow(row, "apply"); break;
            case "confirm": ApplyCustomTableRow(row, "confirm"); break;
            case "lock": ApplyCustomTableRow(row, row.IsLocked ? "unlock" : "lock"); break;
            case "copy-row":
                try
                {
                    Clipboard.SetText($"{row.Label}\t{row.AddressText}\t{row.Current}");
                    TellTable($"已复制：{row.Label} ({row.AddressText}) = {row.Current}");
                }
                catch (System.Runtime.InteropServices.ExternalException) { TellTable("剪贴板暂不可用。"); }
                break;
            case "mem-preview":
                if (row.NumericLink is { } memLink && memLink.Scanner.TryGetCandidateTarget(memLink.Field, out ulong memAddr, out _, out _))
                {
                    var win = new MemoryPreviewWindow(() => !closing && scanner is { } live && live.Memory.IsAlive ? live : null, memAddr, focusDisasm: false) { Owner = this };
                    win.Show();
                }
                else TellTable("当前条目暂无活动内存地址。");
                break;
            case "ptr-scan":
                if (row.NumericLink is { } ptrLink && ptrLink.Scanner.TryGetCandidateTarget(ptrLink.Field, out ulong ptrAddr, out NumberKind ptrKind, out _))
                    OpenPointerScanForTarget(ptrAddr, ptrKind, row.Label);
                else TellTable("当前条目暂无活动内存地址。");
                break;
            default:
                if (command.StartsWith("type:", StringComparison.Ordinal)
                    && Enum.TryParse<NumberKind>(command["type:".Length..], out var newKind)
                    && row.NumericLink is { } typeLink)
                {
                    string newId = typeLink.Scanner.ChangeCandidateKind(typeLink.Field, newKind);
                    var (_, nums) = typeLink.Scanner.ReadConfirmedNumbers();
                    var updated = nums.FirstOrDefault(n => n.Id == newId);
                    row.Entry = row.Entry with { ValueType = newKind.ToString() };
                    row.NumericLink = new(typeLink.Scanner, newId, updated?.StorageBinding ?? typeLink.Storage);
                    RefreshCustomTable();
                    TellTable($"已将「{row.Label}」切换为 {newKind}（当前读数 {updated?.Value ?? "—"}）。");
                }
                else if (command.StartsWith("lockmode:", StringComparison.Ordinal)
                    && Enum.TryParse<ScalarLockMode>(command["lockmode:".Length..], out var newMode)
                    && row.NumericLink is { } modeLink)
                {
                    modeLink.Scanner.SetLockMode(modeLink.Field, newMode);
                    TellTable($"已切换「{row.Label}」锁定模式为 {newMode}。");
                }
                break;
        }
    });

    enum TableRelease { Inactive, Released, Requested, Pending, Expired, Failed }

    void ShowReleaseResult(TableRelease result, bool removing = false) =>
        PanelLanguage.Bind(customTablePanel.TableStatus, TextBlock.TextProperty, result switch
        {
            TableRelease.Inactive => "Ttc.NotActive",
            TableRelease.Released => "Ttc.Released",
            TableRelease.Requested when removing => "Ttc.RemoveAfter",
            TableRelease.Requested => "Ttc.Requested",
            TableRelease.Pending => "Ttc.Pending",
            TableRelease.Expired => "Ttc.Expired",
            _ => "Ttc.ReleaseFailed"
        });

    partial void OnTableReleaseRequested();

    TableRelease ReleaseCustomTableRow(CustomTableRow row)
    {
        if (row.NumericLink is { } numeric)
        {
            if (!CurrentTableScanner(numeric) || string.IsNullOrWhiteSpace(numeric.Storage))
                return TableRelease.Expired;
            try
            {
                var current = ResolveTableNumber(row);
                if (current == null) return TableRelease.Expired;
                if (current.LockedValue == null) return TableRelease.Inactive;
                OnTableReleaseRequested();
                numeric.Scanner.Unlock(numeric.Field, numeric.Storage);
                return TableRelease.Released;
            }
            catch (InvalidOperationException)
            {
                // A stale association cannot authorize a second attempt by field name.
                return TableRelease.Failed;
            }
        }
        if (FindTableEngineLock(row) is { } armed)
        {
            var stop = new EngineLockRequest("disable", Identity: armed.Identity, Field: armed.Field);
            if (pendingEngineLock == stop || queuedEngineLockStops.Contains(stop)
                || pendingEngineLock is { Action: "disable" or "remove", Field.Length: 0 })
                return TableRelease.Pending;
            QueueEngineLockStop(stop);
            return TableRelease.Requested;
        }
        if (row.EngineLink != null && engineLockBusy) return TableRelease.Pending;
        return row.IsLocked ? TableRelease.Expired : TableRelease.Inactive;
    }

    static string? TableRawTarget(EngineAttribute field, string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        return EngineValueFormat.Raw(field, target);
    }

    void ApplyCustomTableRow(CustomTableRow row, string action)
    {
        if (!customTableRows.Contains(row)) return;
        if (action == "unlock")
        {
            ShowReleaseResult(ReleaseCustomTableRow(row));
            return;
        }
        if (busy) throw new InvalidOperationException(PanelLanguage.Current["Ttc.Prev"]);
        if (row.Entry.SessionOnly)
        {
            var numericLink = row.NumericLink
                ?? throw new InvalidOperationException(PanelLanguage.Current["Ttc.Invalid"]);
            var connected = numericLink.Scanner;
            if (!CurrentTableScanner(numericLink))
                throw new InvalidOperationException(PanelLanguage.Current["Ttc.OldLink"]);
            switch (action)
            {
                case "apply":
                    if (string.IsNullOrWhiteSpace(row.Target))
                        throw new InvalidOperationException("请先填写目标值。");
                    var res = connected.WriteManualDirect(numericLink.Field, row.Target);
                    TellTable(res.ReadbackMatched
                        ? $"已写入「{row.Label}」= {res.TargetValue}（原值 {res.PriorValue} → 回读一致）。"
                        : $"已写入「{row.Label}」= {res.TargetValue}，当前回读 {res.ReadbackValue}（游戏可能动态覆盖，可直接勾选锁定）。");
                    break;
                case "confirm":
                    connected.Verify(numericLink.Field);
                    TellTable(PanelLanguage.Current["Ttc.Verified"]);
                    break;
                case "lock":
                    string? lockTarget = string.IsNullOrWhiteSpace(row.Target) ? null : row.Target;
                    var mode = connected.GetLockMode(numericLink.Field);
                    connected.ToggleManualDirectLock(numericLink.Field, lockTarget, mode);
                    TellTable(PanelLanguage.Current["Ttc.LockedOne"]);
                    break;
            }
            RefreshTrainer();
            return;
        }
        var sample = ReadTableEngine();
        var live = ResolveTableEngine(row, sample);
        if (sample == null || live == null || !EngineValueFormat.SameReading(live,live.Value,row.Reading.Value))
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.VerifyField"]);
        bool isLockOnly = TrainerCatalog.ResolveActionPolicy(sample.Snapshot, live) == AttributeActionPolicy.LockOnly;
        string targetText = action == "lock" && isLockOnly && string.IsNullOrWhiteSpace(row.Target) ? EngineValueFormat.Input(live) : row.Target;
        string raw = TableRawTarget(live, targetText) ?? throw new FormatException(PanelLanguage.Current["Ttc.ValueType"]);
        if (action == "lock")
        {
            if (isLockOnly)
            {
                QueueEngineWrite(sample.Player.Identity, live, raw, prepareLock: true, alreadyRaw:true);
                TellTable(EngineWriteStatus.Text);
            }
            else
            {
                if (lockVerifiedWrite==null || !EngineValueFormat.SameReading(live,lockVerifiedWrite.NewValue,raw) || !QueueVerifiedEngineLock(sample.Player.Identity, live))
                    throw new InvalidOperationException(PanelLanguage.Current["Ttc.ApplyFirst"]);
                TellTable(EngineLockStateText.Text);
            }
        }
        else if (action == "apply")
        {
            QueueEngineWrite(sample.Player.Identity, live, raw, alreadyRaw:true);
            TellTable(EngineWriteStatus.Text);
        }
    }

    // Only consult the last accepted snapshot. Sharing never queries a process or issues a write.
    CustomTablePack ShareReadbacks(DateTimeOffset created)
    {
        if (engineSnapshot is not { Complete:true,WatchOnly:false } snapshot || busy || engineWriting ||
            engineLockBusy || pendingEngineWrite!=null || string.IsNullOrEmpty(displayedIdentity) ||
            snapshot.Players.Where(p=>p.Identity==displayedIdentity).Take(2).ToArray() is not [var owner])
            throw new InvalidOperationException(PanelLanguage.Current["Share.NeedProof"]);
        var values=trainer?.ShareableReadbacks(snapshot,owner).ToList() ?? [];
        // Also include the last independently confirmed table edit when the quick panel is closed.
        if (lockVerifiedWrite is { } saved && saved.StartTicks==snapshot.StartTicks && saved.Identity==owner.Identity)
        {
            foreach (var row in customTableRows)
            {
                if (row.EngineLink is not { } link || link.Pid!=snapshot.ProcessId || link.Ticks!=snapshot.StartTicks ||
                    link.Owner!=owner.Identity || row.Entry.SessionOnly || row.Entry.EngineField!=saved.Field ||
                    values.Any(v=>v.Field==saved.Field)) continue;
                if (owner.Fields.Where(f=>f.Name==saved.Field).Take(2).ToArray() is [var field] &&
                    saved.MatchesField(field) && field.StorageBinding==link.Storage && field.Type==row.Entry.ValueType &&
                    row.Entry.SameUnits(field) && EngineValueFormat.SameReading(field,field.Value,saved.NewValue)
                    && TableRawTarget(field,row.Target) is { } target && EngineValueFormat.SameReading(field,target,field.Value)
                    && TrainerCatalog.CanApply(snapshot,field))
                    values.Add(new(field.Name,field.Type,row.Label,saved.NewValue,field.Value){EditScale=field.EditScale,EditUnit=field.EditUnit});
            }
        }
        if (values.Count==0) throw new InvalidOperationException(PanelLanguage.Current["Share.NeedProof"]);
        var hint=new CustomTableGameHint("",TableFamily(snapshot.Engine)) { VersionFingerprint=currentGameFingerprintId ?? "" };
        return CustomTablePackTools.Share(values,hint,created);
    }

    CustomTablePack MakeCustomTablePack()
    {
        var games = customTableRows.Where(row => !row.Entry.SessionOnly).Select(row => row.Game).Distinct().ToArray();
        if (games.Length > 1)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.Separate"]);
        return new(customTablePanel.TableTitle.Text.Trim(), DateTimeOffset.UtcNow, games.SingleOrDefault() ?? new(),
            customTableRows.Select(row => row.Entry with { Label = row.Label.Trim(), TargetValue = row.Target.Trim(),
                LockPreferred = row.IsLocked || row.Entry.LockPreferred }).ToArray(),
            customTablePanel.TableGameNote.Text.Trim(), customTablePanel.TableAuthorVersion.Text.Trim());
    }

    bool CanReplaceCustomTable => !busy && !engineWriting && pendingEngineWrite == null
        && !engineLockActive && !engineLockRequested && !engineLockBusy && pendingEngineLock == null
        && queuedEngineLockStops.Count == 0 && trainerLockIntent == null && trainerAwaitingLock == null
        && !engineLocks.Any(entry => entry.Active || entry.Prepared) && (scanner?.Stats.Locks ?? 0) == 0;

    void ImportCustomTablePacks(IReadOnlyList<CustomTableImportSource> sources,
        Func<CustomTableImportPlan, (CustomTableImportSelection Selection, bool ReplaceTable)?> preview)
    {
        CommitCustomTableEdits();
        if (sources.Count == 0) return;
        var originalRows = customTableRows.ToArray();
        var original = CaptureTableItems(ignoreObservations: true);
        var notes = ReadTableNotes();
        var version=currentGameFingerprintId;
        var plan = CustomTableImportPlan.Create(original, sources);
        if (preview(plan) is not { } choice) return;
        if (currentGameFingerprintId!=version || sources.Any(src=>
                CustomTablePackTools.CompareVersion(src.Pack.GameHint,version)==TableVersionStatus.Mismatch))
            throw new InvalidOperationException(PanelLanguage.Current["Share.WrongVersion"]);
        var (selection, replaceTable) = choice;
        if (!customTableRows.SequenceEqual(originalRows) || !CaptureTableItems(ignoreObservations: true).SequenceEqual(original)
            || ReadTableNotes() != notes)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.Stale"]);
        if ((replaceTable || selection.Replaced.Count != 0) && !CanReplaceCustomTable)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.BeforeReplace"]);
        if (!selection.FitsTable)
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.Limit"]);

        if (replaceTable || selection.Added.Count != 0 || selection.Replaced.Count != 0)
        {
            RecordTableEdit();
            bool adoptNotes = replaceTable || customTableRows.Count == 0;
            if (replaceTable) customTableRows.Clear();
            foreach (var candidate in selection.Replaced)
            {
                int index = candidate.ReplacementIndex!.Value;
                var existing = customTableRows[index];
                customTableRows[index] = NewCustomTableRow(candidate.Item.Entry with { Id = existing.Entry.Id }, candidate.Item.Game);
            }
            foreach (var candidate in selection.Added)
                customTableRows.Add(NewCustomTableRow(candidate.Item.Entry, candidate.Item.Game));
            if (adoptNotes)
            {
                var first = sources[0].Pack;
                WriteTableNotes(new(first.PackName, first.GameNote, first.AuthorVersionNote));
            }
            UpdateTableGroupOptions();
            RefreshCustomTable();
        }
        PanelLanguage.Bind(customTablePanel.TableStatus, TextBlock.TextProperty, "Ttc.Imported",
            selection.Added.Count, selection.Replaced.Count, selection.Kept);
    }

    internal static void WriteCustomTablePackAtomically(CustomTablePack pack, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException(PanelLanguage.Current["Ttc.NoPath"], nameof(targetPath));
        string fullTarget = Path.GetFullPath(targetPath);
        string? directory = Path.GetDirectoryName(fullTarget);
        if (string.IsNullOrEmpty(directory))
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.NoDir"]);

        pack.WriteAtomic(targetPath);
    }

    CancellationTokenSource? tableTransfer;
    partial void TablePackPrepared(bool exporting);

    async Task RunTableTransferAsync(bool export, string[]? files = null,
        Func<CustomTableImportPlan, (CustomTableImportSelection Selection, bool ReplaceTable)?>? review = null, bool share=false)
    {
        if (tableTransfer != null || closing) return;
        using var operation = new CancellationTokenSource();
        tableTransfer = operation;
        void Cancel(object? sender, EventArgs e) => operation.Cancel();
        void Escape(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            operation.Cancel();
        }
        PreviewKeyDown += Escape;
        Closed += Cancel;
        try
        {
            CommitCustomTableEdits();
            bool interactiveExport = export && files == null;
            var verified=export && share ? ShareReadbacks(DateTimeOffset.UtcNow) : null;
            if (export && !share && customTableRows.Count == 0) { TellTable(PanelLanguage.Current["Ttc.NeedRow"]); return; }
            if (files == null)
            {
                if (export)
                {
                    var dialog = new SaveFileDialog { Filter = PanelLanguage.Current["Ttc.FilesLabel"] + " (*.ttc.json)|*.ttc.json",
                        AddExtension = true, DefaultExt = ".ttc.json", OverwritePrompt = true };
                    if (dialog.ShowDialog(this) != true) return;
                    files = [dialog.FileName];
                }
                else
                {
                    var dialog = new OpenFileDialog
                    {
                        Filter = PanelLanguage.Current["Ttc.AllFiles"] + " (*.ttc.json;*.clpack.json)|*.ttc.json;*.clpack.json|"
                            + PanelLanguage.Current["Ttc.FilesLabel"] + " (*.ttc.json)|*.ttc.json|"
                            + PanelLanguage.Current["Ttc.Legacy"] + " (*.clpack.json)|*.clpack.json",
                        Multiselect = true
                    };
                    if (dialog.ShowDialog(this) != true) return;
                    files = dialog.FileNames;
                }
            }
            if (files.Length == 0 || closing) return;
            var token = operation.Token;
            var before = CaptureTableItems(ignoreObservations: true);
            var notes = ReadTableNotes();
            bool Stale() => closing || !CaptureTableItems(ignoreObservations: true).SequenceEqual(before) || notes != ReadTableNotes();
            PanelLanguage.Bind(customTablePanel.TableStatus, TextBlock.TextProperty, "Ttc.Transfer");
            if (export)
            {
                string path = CustomTablePack.ValidateExportPath(files.Single());
                if (!path.EndsWith(".ttc.json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(PanelLanguage.Current["Ttc.Extension"]);
                var pack = verified ?? MakeCustomTablePack();
                if (interactiveExport)
                {
                    var summary = CustomTableImportWindow.ExportReview(pack,Path.GetFileName(path));
                    summary.Owner = this;
                    if (summary.ShowDialog() != true) { TellTable(PanelLanguage.Current["Main.Cancel"]); return; }
                    token.ThrowIfCancellationRequested();
                    if (Stale()) throw new InvalidOperationException(PanelLanguage.Current["Ttc.Stale"]);
                }
                string staged = Path.Combine(Path.GetDirectoryName(path)!, $".ttc-{Guid.NewGuid():N}.ttc.json");
                ExportManifest? manifest = null;
                try
                {
                    await Task.Run(() =>
                    {
                        manifest = pack.WriteAtomicWithManifest(staged);
                        TablePackPrepared(true);
                    }, token);
                    token.ThrowIfCancellationRequested();
                    if (Stale()) throw new InvalidOperationException(PanelLanguage.Current["Ttc.Stale"]);
                    if (verified!=null)
                    {
                        var latest=ShareReadbacks(verified.CreatedUtc);
                        if (latest.GameHint!=verified.GameHint || !latest.Entries.SequenceEqual(verified.Entries))
                            throw new InvalidOperationException(PanelLanguage.Current["Ttc.Stale"]);
                    }
                    if (manifest == null || !manifest.Matches(staged))
                        throw new InvalidDataException(PanelLanguage.Current["Ttc.Stale"]);
                    File.Move(staged, CustomTablePack.ValidateExportPath(path), overwrite: true);
                    TellTable(PanelLanguage.Message("Ttc.Exported", pack.Entries.Count));
                }
                finally { if (manifest != null && File.Exists(staged)) File.Delete(staged); }
                return;
            }
            if (files.Length > CustomTableImportPlan.MaximumFiles)
                throw new InvalidOperationException(PanelLanguage.Message("Ttc.Files", CustomTableImportPlan.MaximumFiles));
            var sources = await Task.Run(() =>
            {
                var results = new List<CustomTableImportSource>();
                foreach (string path in files.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    results.Add(new(Path.GetFileName(path), CustomTablePack.ReadLocal(path)));
                    TablePackPrepared(false);
                }
                return results;
            }, token);
            token.ThrowIfCancellationRequested();
            if (Stale()) throw new InvalidOperationException(PanelLanguage.Current["Ttc.Stale"]);
            ImportCustomTablePacks(sources, plan =>
            {
                var choice = review != null ? review(plan) : ReviewTablePack(sources, plan);
                token.ThrowIfCancellationRequested();
                if (choice == null) TellTable(PanelLanguage.Current["Ttc.TransferCancelled"]);
                return choice;
            });
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (!closing) TellTable(PanelLanguage.Current["Ttc.TransferCancelled"]);
        }
        catch (InvalidOperationException ex) { if (!closing) TellTable(ex.Message); }
        catch (Exception ex) when (IsTableLoadError(ex))
        {
            if (!closing) PanelLanguage.Bind(customTablePanel.TableStatus, TextBlock.TextProperty,
                export ? "Ttc.ExportFailed" : "Ttc.InvalidPack");
        }
        finally
        {
            PreviewKeyDown -= Escape;
            Closed -= Cancel;
            tableTransfer = null;
        }
    }

    (CustomTableImportSelection Selection, bool ReplaceTable)? ReviewTablePack(
        IReadOnlyList<CustomTableImportSource> sources, CustomTableImportPlan plan)
    {
        var window = new CustomTableImportWindow(sources, plan, CanReplaceCustomTable,currentGameFingerprintId) { Owner = this };
        return window.ShowDialog() == true ? (window.Selection, window.ReplaceTable) : null;
    }

    internal void PreviewAndImportCustomTablePacks(IReadOnlyList<CustomTableImportSource> sources) =>
        ImportCustomTablePacks(sources, plan => ReviewTablePack(sources, plan));

    void SyncCustomTable()
    {
        OpenTrainer();
        if (trainer == null) return;
        int synced;
        if (numericTrainer is { } connected)
        {
            var memory = connected.Memory;
            synced = trainer.SyncTablePins(memory.ProcessId, memory.StartTicks, NumericOwner(memory), customTableRows
                .Where(row => ResolveTableNumber(row) is { CanApply: true })
                .Select(row => (row.NumericLink!.Field, row.Entry.ValueType, row.NumericLink.Storage, row.Target)).ToArray());
        }
        else if (ReadTableEngine() is { } sample)
        {
            synced = trainer.SyncTablePins(sample.Snapshot.ProcessId, sample.Snapshot.StartTicks, sample.Player.Identity,
                customTableRows.Where(row => ResolveTableEngine(row, sample) != null)
                    .Select(row => (row.Entry.EngineField!, row.Entry.ValueType, (string?)row.EngineLink!.Storage, row.Target)).ToArray());
        }
        else synced = 0;
        TellTable(synced > 0 ? PanelLanguage.Message("Ttc.Sync", synced) : PanelLanguage.Current["Ttc.NoSync"]);
    }
}
