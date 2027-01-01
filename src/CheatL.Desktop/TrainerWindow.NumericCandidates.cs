using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CheatL.Core;

namespace CheatL.Desktop;

internal sealed class ObservedNumberChoice(ObservedNumber number) : INotifyPropertyChanged
{
    internal ObservedNumber Number { get; private set; } = number;
    public string Id => Number.Id;
    public NumberKind Kind => Number.Kind;
    public string Value => Number.Value;
    public string Caption => $"{Kind} · {Value}";
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(ObservedNumber latest)
    {
        bool captionChanged = Kind != latest.Kind || Value != latest.Value;
        Number = latest;
        if (captionChanged) PropertyChanged?.Invoke(this, new(nameof(Caption)));
    }
}

internal sealed class ObservedNumericRow : INotifyPropertyChanged
{
    ObservedNumberGroup currentGroup;
    ObservedNumberChoice? selectedChoice;
    bool explicitlySelected;
    bool updatingAlternatives;
    string target;
    bool targetEdited;
    bool available = true;
    bool selectingType;
    public string Id { get; }
    internal int EvidenceRank { get; private set; }
    internal int HudPriority => currentGroup.HudPriority;
    internal int PercentMatchCount => currentGroup.PercentMatchCount;
    internal bool UnusualTransition { get; private set; }
    internal bool RepeatedTransition { get; private set; }
    public string Reason { get; private set; }
    public IReadOnlyList<ObservedNumberChoice> Alternatives { get; private set; }
    public ObservedNumberChoice? SelectedChoice
    {
        get => selectedChoice;
        set
        {
            if (updatingAlternatives || selectedChoice == value || value != null && !Alternatives.Contains(value)) return;
            var before = Number;
            selectedChoice = value;
            explicitlySelected = value != null;
            SelectionChanged(before, true);
        }
    }
    internal ObservedNumber? Number => selectedChoice?.Number;
    internal ObservedNumberGroup? AvailableEvidence => available && !selectingType ? currentGroup : null;
    public NumberKind? Kind => Number?.Kind;
    public string Current => available ? Number?.Value ?? "—" : "—";
    public string ReadPreview => SharedUnchosenRead() is { } value ? $"{value}（同值）" : Current;
    string appliedReading = "";
    public string EditorReadout => Number != null && available ? $"实读 {Current}"
        : appliedReading.Length > 0 ? appliedReading + (available ? "\n请先选类型" : "")
        : !available ? "实读 —" : SharedUnchosenRead() is { } shared ? $"实读 {shared} · 请先选类型" : "请先选类型";

    internal void SetAppliedReading(string reading)
    {
        if (appliedReading == reading) return;
        appliedReading = reading;
        Notify(nameof(EditorReadout));
    }
    public string LastChange => available ? Number?.LastChange ?? "" : "";
    public string Evidence => available ? DescribeSelection(Number) : "";
    public bool CanApply => available && !selectingType && Number != null;
    public bool HasDraft => CanApply && targetEdited && target != Current;
    internal bool HasStalePreview => CanApply && !targetEdited && target != Current;
    public string Target
    {
        get => target;
        set
        {
            if (value != target) SetTarget(value, edited: true);
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal ObservedNumericRow(ObservedNumberGroup group)
    {
        currentGroup = group;
        Id = group.Id;
        EvidenceRank = group.EvidenceRank;
        UnusualTransition = group.UnusualTransition;
        RepeatedTransition = group.RepeatedTransition;
        Reason = Describe(group);
        Alternatives = group.Alternatives.Select(number => new ObservedNumberChoice(number)).ToArray();
        selectedChoice = Alternatives.Count == 1 ? Alternatives[0] : null;
        target = Number?.Value ?? "";
    }

    internal void Update(ObservedNumberGroup group, bool preservePreview)
    {
        string? previousSharedRead = SharedUnchosenRead();
        currentGroup = group;
        bool wasUnavailable = !available;
        available = true;
        EvidenceRank = group.EvidenceRank;
        UnusualTransition = group.UnusualTransition;
        RepeatedTransition = group.RepeatedTransition;
        string reason = Describe(group);
        if (Reason != reason)
        {
            Reason = reason;
            Notify(nameof(Reason));
        }

        var before = Number;
        var previousChoice = selectedChoice;
        var next = RefreshAlternatives(group.Alternatives);
        bool optionsChanged = !ReferenceEquals(next, Alternatives);
        if (previousChoice != null && before != null && ((optionsChanged && !next.Contains(previousChoice))
            || before.Binding != previousChoice.Number.Binding || before.Kind != previousChoice.Kind
            || !explicitlySelected && next.Count > 1))
        {
            selectedChoice = null;
            explicitlySelected = false;
        }

        if (optionsChanged)
        {
            Alternatives = next;
            // Refreshes can momentarily clear a ComboBox selection while restoring its ItemsSource.
            updatingAlternatives = true;
            try { Notify(nameof(Alternatives)); }
            finally { updatingAlternatives = false; }
        }
        SelectionChanged(before, optionsChanged || previousChoice != selectedChoice, preservePreview);
        if (wasUnavailable) NotifyAvailability();
        else if (before == null && Number == null && previousSharedRead != SharedUnchosenRead())
            Notify(nameof(ReadPreview));
    }

    string? SharedUnchosenRead()
    {
        if (!available || selectingType || selectedChoice != null || Alternatives.Count < 2) return null;
        string value = Alternatives[0].Value;
        for (int index = 1; index < Alternatives.Count; index++)
            if (Alternatives[index].Value != value) return null;
        return value.Length > 0 ? value : null;
    }

    IReadOnlyList<ObservedNumberChoice> RefreshAlternatives(IReadOnlyList<ObservedNumber> numbers)
    {
        var choices = Alternatives;
        if (numbers.Count == choices.Count)
        {
            int matching = 0;
            while (matching < numbers.Count && numbers[matching].Id == choices[matching].Id) matching++;
            if (matching == numbers.Count)
            {
                for (int index = 0; index < numbers.Count; index++)
                    choices[index].Update(numbers[index]);
                return choices;
            }
        }

        var previous = choices.ToDictionary(choice => choice.Id, StringComparer.Ordinal);
        return numbers.Select(number =>
        {
            if (!previous.TryGetValue(number.Id, out var choice)) return new ObservedNumberChoice(number);
            choice.Update(number);
            return choice;
        }).ToArray();
    }

    internal void SetUnavailable()
    {
        if (!available) return;
        available = false;
        Reason = "当前没有实读，等待读数恢复";
        Notify(nameof(Reason));
        NotifyAvailability();
    }

    internal void SetSelectingType(bool selecting)
    {
        string? previousSharedRead = SharedUnchosenRead();
        selectingType = selecting;
        Notify(nameof(CanApply));
        Notify(nameof(HasDraft));
        if (previousSharedRead != SharedUnchosenRead()) Notify(nameof(ReadPreview));
    }

    void NotifyAvailability()
    {
        Notify(nameof(CanApply));
        Notify(nameof(Current));
        Notify(nameof(ReadPreview));
        Notify(nameof(LastChange));
        Notify(nameof(Evidence));
        Notify(nameof(HasDraft));
    }

    static string Describe(ObservedNumberGroup group)
    {
        string reason = group.PercentMatchCount > 1
            ? $"{group.Reason} · 同一候选 {group.PercentMatchCount} 次独立变化吻合"
            : group.Reason;
        if (group.TransitionMatches <= 1) return reason;
        var match = group.Alternatives.FirstOrDefault()?.PercentMatch;
        string matches = match?.Capacities != null ? "处吻合同一换算前后值"
            : match != null ? "处吻合同一画面百分比" : "处同样变化";
        return $"{reason} · {group.TransitionMatches} {matches}";
    }

    static string DescribeSelection(ObservedNumber? number)
    {
        if (number?.PercentMatch is not { } match) return number?.Evidence ?? "";
        string before = match.Before.ToString("G29", CultureInfo.InvariantCulture);
        string after = match.After.ToString("G29", CultureInfo.InvariantCulture);
        string rounded = match.Rounded ? "（向上取整）" : "";
        string representation = match.Capacities is { } capacities
            ? $"按输入容量 {capacities.Before.ToString("G29", CultureInfo.InvariantCulture)} → {capacities.After.ToString("G29", CultureInfo.InvariantCulture)} 换算原值"
            : (match.Direct, match.Ratio) switch
        {
            (true, true) => "按 0–100 与 0–1 均吻合",
            (true, false) => "按百分数（0–100）吻合",
            _ => "按比值（0–1）吻合"
        };
        string history = match.MatchedPairs > 1 ? $" · {match.MatchedPairs} 次独立变化吻合" : "";
        return $"画面 {before}% → {after}%{rounded} · {representation}{history} · 归属待核对";
    }

    void SelectionChanged(ObservedNumber? before, bool notifySelection, bool preservePreview = false)
    {
        var after = Number;
        bool storageChanged = before?.Id != after?.Id || before?.Kind != after?.Kind || before?.Binding != after?.Binding;
        bool valueChanged = before?.Value != after?.Value;
        if (storageChanged || !targetEdited && !preservePreview) ResetTarget();
        if (storageChanged || valueChanged) Notify(nameof(HasDraft));
        if (notifySelection) Notify(nameof(SelectedChoice));
        if ((before == null) != (after == null)) Notify(nameof(CanApply));
        if (valueChanged)
        {
            Notify(nameof(Current));
            Notify(nameof(ReadPreview));
        }
        if (before?.Kind != after?.Kind) Notify(nameof(Kind));
        if (before?.Evidence != after?.Evidence || before?.PercentMatch != after?.PercentMatch)
            Notify(nameof(Evidence));
        if (before?.LastChange != after?.LastChange) Notify(nameof(LastChange));
    }

    internal void ResetTarget() => SetTarget(Number?.Value ?? "", edited: false);

    void SetTarget(string value, bool edited)
    {
        bool changed = value != target;
        if (!changed && targetEdited == edited) return;
        target = value;
        targetEdited = edited;
        if (changed) Notify(nameof(Target));
        Notify(nameof(HasDraft));
    }

    void Notify(string property)
    {
        PropertyChanged?.Invoke(this, new(property));
        if (property is nameof(ReadPreview) or nameof(SelectedChoice))
            PropertyChanged?.Invoke(this, new(nameof(EditorReadout)));
    }
}

public partial class TrainerWindow
{
    const int ObservedNumbersPerPage = 64;
    string observedNumberOwner = "";
    (string Group, EngineWriteRequest Write)? lastNumericApplication;
    Func<string, VisualHudAnchor?>? readRecentHud;
    readonly ObservableCollection<ObservedNumericRow> observedNumberRows = [];
    EngineFieldNameHint[] numericFieldHints = [];
    bool consideredNumericCandidateDefault;
    ComboBox? observedTypeDropdown;
    ObservedNumericRow? observedTypeRow;
    ObservedNumberGroup? deferredTypeGroup;
    int observedNumberPage;
    int observedNumberPageCount;
    int? requestedObservedNumberPage;
    internal int NumericCandidatePage => requestedObservedNumberPage ?? observedNumberPage;
    internal int NumericCandidatePageFor(string owner) => owner == observedNumberOwner ? NumericCandidatePage : 0;
    internal bool ShowingNumericCandidates => NumericCandidatesView.Visibility == Visibility.Visible;
    internal bool EditingNumericCandidate => ShowingNumericCandidates && (HoldingObservedRows
        || NumericCandidateFilterValue.IsKeyboardFocusWithin || !string.IsNullOrWhiteSpace(NumericCandidateFilterValue.Text)
        || observedNumberRows.Any(row => row.HasDraft));
    bool HoldingObservedRows => requestedObservedNumberPage == null && NumericCandidateRows.IsVisible && observedNumberRows.Count > 0
        && (NumericCandidateRows.IsMouseOver || NumericCandidateRows.IsKeyboardFocusWithin || observedTypeDropdown?.IsDropDownOpen == true);

    internal string[]? HeldNumericCandidateIds(string owner) => owner == observedNumberOwner && HoldingObservedRows
        ? observedNumberRows.SelectMany(row => row.Alternatives.Select(choice => choice.Id)).ToArray() : null;

    internal IReadOnlyList<ObservedNumberGroup> VisibleNumericCandidateEvidence(string owner) =>
        owner == observedNumberOwner && ShowingNumericCandidates && TrainerContent.Visibility == Visibility.Visible
            ? observedNumberRows.Select(row => row.AvailableEvidence).OfType<ObservedNumberGroup>().ToArray()
            : [];

    internal void ShowObservedNumbers(string owner, ObservedNumberPage page, bool showByDefault,
        bool observationReady = true, bool exactMode = false, Func<string, VisualHudAnchor?>? recentHud = null)
    {
        bool pageRequested = requestedObservedNumberPage != null;
        bool resetPage = pageRequested
            && (requestedObservedNumberPage != observedNumberPage || page.Page != observedNumberPage);
        if (observedNumberOwner != owner)
        {
            lastNumericApplication = null;
            observedNumberOwner = owner;
            consideredNumericCandidateDefault = false;
            NumericCandidateFilterValue.Clear();
            NumericCandidateRoundUp.IsChecked = false;
            resetPage = true;
        }
        readRecentHud = recentHud;
        ShowHudAmount(recentHud?.Invoke(owner));
        if (resetPage) ResetObservedNumberRows();
        else if (pageRequested && observedTypeDropdown is { } typePicker)
        {
            typePicker.IsDropDownOpen = false;
            ReconcileObservedTypeSelection();
        }

        bool held = HoldingObservedRows && (observationReady || observedTypeRow != null);
        // An explicit same-page request follows the fresh order, but recurring rows still
        // reconcile their exact type and storage binding via UpdateObservedPage.
        bool pageChanged = !held && (pageRequested || observedNumberPage != page.Page || observedNumberRows.Count == 0);
        if (!held) observedNumberPage = page.Page;
        observedNumberPageCount = page.PageCount;
        var focused = (Keyboard.FocusedElement as TextBox)?.DataContext as ObservedNumericRow;
        if (held)
        {
            var live = observationReady ? page.Groups.ToDictionary(group => group.Id, StringComparer.Ordinal) : null;
            foreach (var row in observedNumberRows)
            {
                var group = live?.GetValueOrDefault(row.Id);
                if (ReferenceEquals(observedTypeRow, row))
                {
                    deferredTypeGroup = group;
                    if (group == null || row.Number is { } selected && !group.Alternatives.Any(number =>
                        number.Id == selected.Id && number.Kind == selected.Kind && number.Binding == selected.Binding))
                        row.SetUnavailable();
                }
                else if (group == null) row.SetUnavailable();
                else
                    row.Update(group, preservePreview: ReferenceEquals(focused, row));
            }
        }
        else
        {
            deferredTypeGroup = null;
            UpdateObservedPage(page, pageChanged);
        }

        NumericCandidatesTab.Visibility = Visibility.Visible;
        RefreshNumericApplication(observationReady);
        NumericCandidateRows.IsEnabled = !operationBusy;
        // A busy read must not evict the filter editor's keyboard focus or caret.
        // Keep the input editable and gate only actions which consume this sample.
        bool evidenceReady = observationReady && !operationBusy;
        ApplyNumericCandidateFilter.IsEnabled = NumericCandidateRoundUp.IsEnabled = evidenceReady;
        bool locked = Rows.Any(row => row.Locked);
        SearchNumericCandidateValue.IsEnabled = evidenceReady && !locked;
        PanelLanguage.Bind(SearchNumericCandidateValue, ToolTipProperty, locked ? "Trainer.UnlockBeforeSearch" : "Trainer.SearchKnown");
        MarkNumericIncrease.IsEnabled = MarkNumericDecrease.IsEnabled = evidenceReady && !exactMode;
        NumericCandidatesEmpty.Visibility = observedNumberRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var pageSummary = held ? new PanelLanguage.Fragment("Trainer.SelectingRows", observedNumberRows.Count)
            : page.PageCount > 0 ? new PanelLanguage.Fragment("Trainer.PageCounts", page.Page + 1, page.PageCount, page.Count, page.TypeCount)
            : new PanelLanguage.Fragment("Trainer.NoGroups");
        pageSummary.BindTo(NumericCandidatesPageText, TextBlock.TextProperty);
        if (PreviousNumericCandidatePage.Parent is StackPanel pagingControls)
            pagingControls.IsEnabled = observationReady && !operationBusy && observedNumberPageCount > 0;
        PreviousNumericCandidatePage.IsEnabled = IsObservedPageInRange(observedNumberPage - 1);
        NextNumericCandidatePage.IsEnabled = IsObservedPageInRange(observedNumberPage + 1);

        if (!consideredNumericCandidateDefault && page.Count > 0)
        {
            consideredNumericCandidateDefault = true;
            if (showByDefault && !itemView && !Managing)
            {
                SelectNumericCandidatePane();
                if (observedNumberRows.Count == 0) RequestNumericCandidatePage(NumericCandidatePage);
            }
        }
        if (pageChanged && ShowingNumericCandidates && observedNumberRows.Count > 0)
            NumericCandidateRows.ScrollIntoView(observedNumberRows[0]);
    }

    void UpdateObservedPage(ObservedNumberPage page, bool pageChanged)
    {
        var previous = observedNumberRows.Select((row, index) => (Row: row, Index: index))
            .ToDictionary(item => item.Row.Id, StringComparer.Ordinal);
        var next = page.Groups.Take(ObservedNumbersPerPage).Select(group =>
        {
            if (!previous.TryGetValue(group.Id, out var match)) return new ObservedNumericRow(group);
            match.Row.Update(group, preservePreview: false);
            return match.Row;
        }).ToArray();
        if (!pageChanged)
            next = next.OrderByDescending(row => row.HudPriority).ThenByDescending(row => row.EvidenceRank)
                .ThenBy(row => row.UnusualTransition).ThenByDescending(row => row.PercentMatchCount)
                .ThenBy(row => row.RepeatedTransition)
                .ThenBy(row => previous.TryGetValue(row.Id, out var match) ? match.Index : int.MaxValue).ToArray();
        NumericCandidateRows.ItemsSource ??= observedNumberRows;
        UpdateObservedNumberRows(next);
    }

    void ShowHudAmount(VisualHudAnchor? amount)
    {
        FillHudValue.Tag = amount;
        HudValuePreview.Text = amount == null ? "" : $"近期画面 · {amount.DisplayToken} · {amount.SuggestedCategory}";
        HudValuePanel.Visibility = amount == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void FillHudValue_Click(object sender, RoutedEventArgs e)
    {
        var fresh = readRecentHud?.Invoke(observedNumberOwner);
        if (fresh == null || !Equals(FillHudValue.Tag, fresh))
        {
            ShowHudAmount(fresh);
            return;
        }
        NumericCandidateFilterValue.Text = fresh.NumericValue.ToString("G29", CultureInfo.InvariantCulture);
    }

    internal void HideObservedNumbers()
    {
        lastNumericApplication = null;
        NumericApplicationReview.Visibility = Visibility.Collapsed;
        readRecentHud = null;
        ShowHudAmount(null);
        ShowNumericFieldHints([]);
        if (NumericCandidatesTab.Visibility == Visibility.Collapsed) return;
        observedNumberOwner = "";
        consideredNumericCandidateDefault = false;
        observedNumberPage = observedNumberPageCount = 0;
        ResetObservedNumberRows();
        NumericCandidatesTab.Visibility = Visibility.Collapsed;
        if (ShowingNumericCandidates) ShowItems(false);
    }

    internal void RecordNumericApplication(EngineWriteRequest receipt, string previousBinding)
    {
        if (receipt.Identity != observedNumberOwner) return;
        var source = observedNumberRows.FirstOrDefault(row => row.Alternatives.Any(choice =>
            choice.Id == receipt.Field && choice.Number.Binding == previousBinding));
        lastNumericApplication = (source?.Id ?? "", receipt);
    }

    void RefreshNumericApplication(bool ready)
    {
        // The confirmed width leaves the candidate list. Follow its new binding on
        // the Attributes page; a remaining sibling is a separate interpretation.
        var application = lastNumericApplication;
        var field = ready && application is { Write: var write } && write.Identity == observedNumberOwner
            && snapshot?.StartTicks == write.StartTicks
            ? snapshot.Players.FirstOrDefault(p => p.Identity == write.Identity)?.Fields.FirstOrDefault(write.MatchesField)
            : null;
        string reading = field != null ? $"{field.Type} · 实读 {field.Value}" : "";
        foreach (var row in observedNumberRows)
            row.SetAppliedReading(row.Id == application?.Group ? reading : "");
        NumericApplicationReview.Visibility = field == null ? Visibility.Collapsed : Visibility.Visible;
        NumericApplicationReading.Text = reading;
    }

    internal event Action<string>? InspectNumericNeighborhoodRequested;

    void InspectNumericNeighborhood_Click(object sender, RoutedEventArgs e)
    {
        if (lastNumericApplication is not { Write: var write } || write.Identity != observedNumberOwner) return;
        InspectNumericNeighborhoodRequested?.Invoke(write.Field);
    }

    void ReviewNumericApplication_Click(object sender, RoutedEventArgs e)
    {
        if (NumericApplicationReview.Visibility != Visibility.Visible || lastNumericApplication is not { Write: var write }
            || write.Identity != observedNumberOwner || !HasDisplayedWrite(write)) return;
        SelectOrdinaryTrainerTab(false);
        var row = Rows.FirstOrDefault(item => write.MatchesField(item.Mode.Field));
        if (row != null && !Features.Items.Contains(row))
        {
            SetFieldLookup(row.FieldIdentifier);
            RefreshPresentation(true);
        }
        if (row == null || !Features.Items.Contains(row)) { Say("当前列表中已找不到这项回读。"); return; }
        if (row.Section != null) row.Section.Expanded = true;
        Features.SelectedItem = row;
        Features.ScrollIntoView(row);
        Say("请核对游戏中的实际效果，确认后可在此锁定。");
    }

    internal void ShowNumericFieldHints(IReadOnlyList<EngineFieldNameHint> hints)
    {
        if (hints.SequenceEqual(numericFieldHints)) return;
        numericFieldHints = hints.ToArray();
        NumericFieldHints.Header = numericFieldHints.Length == 0 ? "字段名线索（未实读）"
            : $"字段名线索（未实读） · 当前 {numericFieldHints.Length} 项";
        NumericFieldHintItems.ItemsSource = numericFieldHints;
        NumericFieldHints.Visibility = numericFieldHints.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void UpdateObservedNumberRows(IReadOnlyList<ObservedNumericRow> next)
    {
        if (next.SequenceEqual(observedNumberRows)) return;
        var live = next.ToHashSet();
        for (int index = observedNumberRows.Count - 1; index >= 0; index--)
            if (!live.Contains(observedNumberRows[index])) observedNumberRows.RemoveAt(index);
        for (int index = 0; index < next.Count; index++)
        {
            var row = next[index];
            int currentIndex = observedNumberRows.IndexOf(row);
            if (currentIndex < 0) observedNumberRows.Insert(index, row);
            else if (currentIndex != index) observedNumberRows.Move(currentIndex, index);
        }
    }

    void ResetObservedNumberRows()
    {
        observedTypeDropdown = null;
        observedTypeRow = null;
        deferredTypeGroup = null;
        observedNumberRows.Clear();
    }

    void NumericCandidateTypeOpened(object sender, EventArgs e)
    {
        if (sender is not ComboBox { DataContext: ObservedNumericRow row } combo
            || !observedNumberRows.Contains(row)) return;
        ReconcileObservedTypeSelection();
        observedTypeDropdown = combo;
        observedTypeRow = row;
        deferredTypeGroup = null;
        row.SetSelectingType(true);
    }

    void NumericCandidateTypeClosed(object sender, EventArgs e)
    {
        if (ReferenceEquals(observedTypeDropdown, sender)) ReconcileObservedTypeSelection();
    }

    void ReconcileObservedTypeSelection()
    {
        var row = observedTypeRow;
        var group = deferredTypeGroup;
        observedTypeDropdown = null;
        observedTypeRow = null;
        deferredTypeGroup = null;
        if (row == null || !observedNumberRows.Contains(row)) return;
        // Reconcile the live selection before the editor and Apply can be used again.
        if (group != null) row.Update(group, preservePreview: false);
        row.SetSelectingType(false);
    }

    void SelectNumericCandidatePane()
    {
        if (itemView) ShowItems(false);
        ManageView.Visibility = MainList.Visibility = Visibility.Collapsed;
        NumericCandidatesView.Visibility = Visibility.Visible;
        SyncCrossObjectVisibility();
        ManageButton.IsEnabled = false;
        PanelLanguage.Bind(ManageButton,Button.ContentProperty,"Trainer.Manage");
        StyleTrainerTabs(NumericCandidatesTab);
    }

    void NumericCandidates_Click(object sender, RoutedEventArgs e)
    {
        if (ShowingNumericCandidates || NumericCandidatesTab.Visibility != Visibility.Visible) return;
        SelectNumericCandidatePane();
        RequestNumericCandidatePage(NumericCandidatePage);
    }

    void RefreshNumericCandidatePage_Click(object sender, RoutedEventArgs e) =>
        RequestNumericCandidatePage(Math.Min(NumericCandidatePage, observedNumberPageCount - 1));

    void PreviousNumericCandidatePage_Click(object sender, RoutedEventArgs e) =>
        RequestNumericCandidatePage(NumericCandidatePage - 1);

    void NextNumericCandidatePage_Click(object sender, RoutedEventArgs e) =>
        RequestNumericCandidatePage(NumericCandidatePage + 1);

    void ApplyNumericCandidateFilter_Click(object sender, RoutedEventArgs e) => ApplyObservedFilter();

    void SearchNumericCandidateValue_Click(object sender, RoutedEventArgs e)
    {
        if (SearchNumericCandidateValue.IsEnabled) ApplyObservedFilter(search: true);
    }

    void NumericCandidateFilterValue_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplyObservedFilter();
    }

    void ApplyObservedFilter(bool search = false)
    {
        if (string.IsNullOrWhiteSpace(NumericCandidateFilterValue.Text))
        {
            Say(search ? "请填写一个已知当前值，例如 64 或 48%/25。"
                : "请填写当前值或前后值，例如 64、64→57 或 80%→65%。");
            return;
        }
        DispatchObservedEvidence(search ? "numeric-candidate-search" : "numeric-candidate-filter", NumericCandidateFilterValue.Text);
    }

    void MarkNumericIncrease_Click(object sender, RoutedEventArgs e) =>
        DispatchObservedEvidence("numeric-candidate-increase");

    void MarkNumericDecrease_Click(object sender, RoutedEventArgs e) =>
        DispatchObservedEvidence("numeric-candidate-decrease");

    void DispatchObservedEvidence(string action, string value = "")
    {
        if (operationBusy || !ShowingNumericCandidates || !ApplyNumericCandidateFilter.IsEnabled || observedNumberOwner.Length == 0)
            return;
        dispatch(new("", value, action, OwnerIdentity: observedNumberOwner)
        { RoundUp = NumericCandidateRoundUp.IsChecked == true });
    }

    internal void ResetNumericCandidatePage()
    {
        observedNumberPage = 0;
        ResetObservedNumberRows();
    }

    bool IsObservedPageInRange(int page) => page >= 0 && page < observedNumberPageCount;

    void RequestNumericCandidatePage(int page)
    {
        if (operationBusy || !ShowingNumericCandidates || !ApplyNumericCandidateFilter.IsEnabled || observedNumberOwner.Length == 0
            || requestedObservedNumberPage != null || !IsObservedPageInRange(page)) return;
        // A synchronously accepted request is projected by ShowObservedNumbers. A refused request keeps the visible page.
        requestedObservedNumberPage = page;
        try { dispatch(new("", page.ToString(CultureInfo.InvariantCulture), "numeric-candidate-page", OwnerIdentity: observedNumberOwner)); }
        finally { requestedObservedNumberPage = null; }
    }

    void NumericCandidateApply_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ObservedNumericRow row }) ApplyObservedNumber(row);
    }

    void NumericCandidateValue_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ObservedNumericRow row }) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ApplyObservedNumber(row);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            row.ResetTarget();
        }
    }

    void ApplyObservedNumber(ObservedNumericRow row)
    {
        if (operationBusy || !ShowingNumericCandidates || observedNumberOwner.Length == 0
            || !observedNumberRows.Contains(row) || !row.CanApply || row.Number is not {} number) return;
        if (row.HasStalePreview)
        {
            Say("实读值已变化，请输入目标值后再应用。");
            return;
        }
        dispatch(new(number.Id, row.Target, "numeric-candidate-apply",
            OwnerIdentity: observedNumberOwner, DisplayedValue: number.Value) { StorageBinding = number.Binding });
    }
}
