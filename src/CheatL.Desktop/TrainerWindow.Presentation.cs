using System.Collections;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using CheatL.Core;

namespace CheatL.Desktop;

// Display state only. No address, saved target, lock intent or writer lives here.
public sealed class TrainerSection(string title, int rank, bool expanded = true) : INotifyPropertyChanged
{
    public string Title { get; } = title;
    public int Rank { get; } = rank;
    public bool IsModifiedGroup => Title == "最近应用";
    bool expanded = expanded;
    public bool Expanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            PropertyChanged?.Invoke(this, new(nameof(Expanded)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class TrainerWindow
{
    ListCollectionView? fieldView;
    readonly List<TrainerRow> presentedRows = [];
    HashSet<TrainerRow> featuredRows = [];
    (TrainerRow Row, TrainerSection? Section)[] presentedOrder = [];
    TrainerRow[] evaluatedRows = [];
    string orderSignature = "";
    (int ProcessId, long StartTicks)? fieldFilterProcess;
    bool resettingFieldFilters;
    bool updatingGroupExpansion;
    bool? tentativeExpansionChoice;
    bool scrollToTopPending;
    (ButtonBase Button, TrainerRow Row, EngineAttribute Field, string Scene, bool? Complete, string ActionLabel)? rowCapture;
    bool refreshAfterRowCapture;
    IReadOnlyList<EngineAttribute>? rankedFields;
    readonly FieldOrder presentationOrder = new();
    readonly Dictionary<string, TrainerSection> sections = new()
    {
        ["常用"] = new("常用", 0), ["最近应用"] = new("最近应用", 1),
        ["已验有效"] = new("已验有效", 2),
        ["当前选中对象"] = new("当前选中对象", 3),
        [TrainerRow.ThirdPartyCategory] = new(TrainerRow.ThirdPartyCategory, 4),
        ["核心状态"] = new("核心状态", 5),
        ["主要"] = new("主要", 6), ["次要"] = new("次要", 7),
        ["其它已识别"] = new("其它已识别", 8), ["公会奖励价格"] = new("公会奖励价格", 9),
        ["怪物配置"] = new("怪物配置", 10, false),
        [TrainerRow.TentativeApplyCategory] = new(TrainerRow.TentativeApplyCategory, 11),
        ["待判断"] = new("待判断", 12, false)
    };
    TrainerGameplay gameplay;
    string gameplaySource="玩法未确认或混合，采用通用核心状态顺序。";
    internal void SetGameplay(TrainerGameplay value,string source)
    {
        gameplay=value;gameplaySource=source;
    }
    internal ScrollViewer FeatureScroll => Descendants(Features).OfType<ScrollViewer>().First();
    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
    void InitializePresentation()
    {
        // The view is refreshed explicitly, so source moves cannot destroy the
        // focused editor before we have captured its semantic identity.
        fieldView = new ListCollectionView(presentedRows);
        fieldView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(TrainerRow.Section)));
        fieldView.CustomSort = presentationOrder;
        fieldView.Filter = item => item is TrainerRow row && MatchesPresentation(row);
        Features.ItemsSource = fieldView;
        Features.AddHandler(Mouse.GotMouseCaptureEvent, new MouseEventHandler(RowMouseCaptureGained), true);
        Features.AddHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(RowMouseCaptureLost), true);
        Closed += (_, _) => { rowCapture = null; refreshAfterRowCapture = false; };
    }

    void RowMouseCaptureGained(object sender, MouseEventArgs e)
    {
        if (e.OriginalSource is ButtonBase { DataContext: TrainerRow row } button)
            rowCapture = (button, row, row.Mode.Field, sceneIdentity, snapshot?.Complete, RowActionLabel(button, row));
    }

    static string RowActionLabel(ButtonBase button, TrainerRow row) => button.Name switch
    {
        "FieldApplyButton" => row.ApplyButtonText,
        "FeatureSwitchButton" => row.FeatureSwitchText,
        "BooleanLockButton" => row.BooleanLockText,
        "LockSwitch" => row.On ? "解除锁定" : "锁定",
        _ => ""
    };

    void RowMouseCaptureLost(object sender, MouseEventArgs e)
    {
        if (rowCapture is not { } press || !ReferenceEquals(e.OriginalSource, press.Button)) return;
        rowCapture = null;
        if (!refreshAfterRowCapture) return;
        // ButtonBase releases capture before it raises Click. Finish after that handler runs.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (refreshAfterRowCapture) RefreshPresentation();
        }));
    }

    internal EngineDiagnosticTrainerView? ReadTrainerViewport(long qpc)
    {
        if (snapshot is not { Complete: true, WatchOnly: false, Players: [var owner] }
            || !Features.IsVisible || Features.Items.Count == 0 || !IsLoaded || WindowState == WindowState.Minimized)
            return null;
        var scroll = Descendants(Features).OfType<ScrollViewer>().FirstOrDefault();
        var viewport = scroll == null ? null : Descendants(scroll).OfType<ScrollContentPresenter>().FirstOrDefault();
        if (viewport == null || !viewport.IsMeasureValid || !viewport.IsArrangeValid
            || viewport.ActualWidth <= 0 || viewport.ActualHeight <= 0)
            return null;

        var area = new Rect(viewport.RenderSize);
        Rect Bounds(FrameworkElement element) =>
            element.TransformToAncestor(viewport).TransformBounds(new Rect(element.RenderSize));
        var onscreen = Descendants(viewport).OfType<ListBoxItem>()
            .Where(element => element.IsVisible && element.DataContext is TrainerRow)
            .Select(element => (Element: element, Row: (TrainerRow)element.DataContext, Bounds: Bounds(element)))
            .Where(item => item.Bounds.Width > 0 && item.Bounds.Height > 0
                && item.Bounds.Bottom > 0 && item.Bounds.Top < area.Height
                && item.Bounds.Right > 0 && item.Bounds.Left < area.Width)
            .OrderBy(item => item.Bounds.Top).Take(EngineDiagnostics.TrainerViewCapacity).ToArray();
        if (onscreen.Length == 0) return null;

        bool defaultView = string.IsNullOrWhiteSpace(FieldSearch.Text) && FieldFilter.SelectedIndex == 0
            && HideZero.IsChecked != true && scroll!.VerticalOffset <= 1 && ReferenceEquals(Features.Items[0], onscreen[0].Row)
            && !rows.Any(row => row.Pinned || row.ManuallyPlaced || row.WasApplied);
        var fields = onscreen.Select(item =>
        {
            var buttons = Descendants(item.Element).OfType<ButtonBase>()
                .Where(button => button.IsVisible && button.IsEnabled && button.ActualWidth > 0 && button.ActualHeight > 0
                    && area.Contains(Bounds(button))).Select(button => button.Name).ToHashSet(StringComparer.Ordinal);
            var field = item.Row.Mode.Field;
            bool featureSwitch = !item.Row.Pending && !item.Row.FeatureReleaseOnly && buttons.Contains("FeatureSwitchButton");
            string title = item.Row.HasProjectedPlayerGroup ? item.Row.DisplayTitle : item.Row.Title;
            return new EngineDiagnosticTrainerRow(field.Name, title, field.Type, field.StorageBinding,
                featureSwitch || buttons.Contains("FieldApplyButton"),
                featureSwitch && item.Row.ShowLock || buttons.Contains("LockSwitch") || buttons.Contains("BooleanLockButton"));
        }).ToArray();
        return new(qpc, owner.Identity, defaultView, fields);
    }

    sealed class FieldOrder : IComparer, IComparer<TrainerRow>
    {
        readonly record struct Evidence(int Rank, int InitialOrder, int? NextRank = null);
        readonly Dictionary<TrainerRow, Evidence> evidence = [];
        public HashSet<string> ManualSections { get; set; } = [];
        public bool HasProjectedPlayerGroups { get; set; }
        public bool FullView { get; set; }
        public bool FieldNameOrder { get; set; }
        public bool UseRankDetails { get; set; }
        public int SectionPriority(TrainerSection? section) => section?.Title switch
        {
            "常用" => 0,
            "最近应用" => 1,
            TrainerRow.ThirdPartyCategory or "当前选中对象" => 2,
            { } title when ManualSections.Contains(title) => 2,
            _ => 3
        };

        public bool UsesAutomaticOrder(TrainerSection? section) =>
            section != null && section.Title != TrainerRow.ThirdPartyCategory
            && (UseRankDetails && section.Title is not ("常用" or "最近应用")
                || section.Title is "核心状态" or "其它已识别" or "待判断" or TrainerRow.TentativeApplyCategory
                || HasProjectedPlayerGroups && section.Title == "主要")
            && !ManualSections.Contains(section.Title);
        public void Observe(IReadOnlyList<TrainerRow> rows, HashSet<TrainerRow> retained)
        {
            foreach (var row in evidence.Keys.Where(row => !retained.Contains(row)).ToArray())
                evidence.Remove(row);
            foreach (var row in rows)
            {
                int rank = row.PresentationScore;
                if (!evidence.TryGetValue(row, out var previous))
                    evidence[row] = new(rank, row.EvidenceOrder);
                else if (previous.Rank == rank)
                    evidence[row] = previous with { NextRank = null };
                else
                    // Live values and current ordinal may change every tick. Only
                    // a rank seen in two successive samples can displace a row.
                    evidence[row] = previous.NextRank == rank
                        ? new(rank, previous.InitialOrder)
                        : previous with { NextRank = rank };
            }
        }
        public void ClearPending()
        {
            foreach (var row in evidence.Where(entry=>entry.Value.NextRank.HasValue).Select(entry=>entry.Key).ToArray())
                evidence[row] = evidence[row] with { NextRank = null };
        }
        public int Rank(TrainerRow row) => evidence.TryGetValue(row, out var sample) ? sample.Rank : row.PresentationScore;
        public int SourceOrder(TrainerRow row) => evidence.TryGetValue(row, out var sample) ? sample.InitialOrder : row.EvidenceOrder;
        public int Compare(object? x, object? y) => Compare(x as TrainerRow, y as TrainerRow);
        public int Compare(TrainerRow? a, TrainerRow? b)
        {
            if (a == null || b == null) return 0;
            if (FullView)
            {
                int sectionRank = (a.Section?.Rank ?? 0).CompareTo(b.Section?.Rank ?? 0);
                if (sectionRank != 0) return sectionRank;
                if (a.Section?.Title == "最近应用" && b.Section?.Title == "最近应用")
                {
                    int recent = b.RecentOrder.CompareTo(a.RecentOrder);
                    if (recent != 0) return recent;
                }
                int owner = string.CompareOrdinal(a.Section?.Title, b.Section?.Title);
                if (owner != 0) return owner;
                if (!FieldNameOrder)
                {
                    int covered = a.IsSuperseded.CompareTo(b.IsSuperseded);
                    if (covered != 0) return covered;
                    int score = Rank(b).CompareTo(Rank(a));
                    if (score != 0) return score;
                }
                return string.CompareOrdinal(a.FieldIdentifier, b.FieldIdentifier);
            }
            int priorityGroup = SectionPriority(a.Section).CompareTo(SectionPriority(b.Section));
            if (priorityGroup != 0) return priorityGroup;
            int section = (a.Section?.Rank ?? 11).CompareTo(b.Section?.Rank ?? 11);
            if(section!=0)return section;
            if (a.Section?.Title == "最近应用" && !ManualSections.Contains("最近应用"))
            {
                int recent = b.RecentOrder.CompareTo(a.RecentOrder);
                if (recent != 0) return recent;
            }
            if (UsesAutomaticOrder(a.Section))
            {
                if (a.Section?.Title == "其它已识别")
                {
                    int switchLast = TrainerCatalog.IsTentativeGameSwitch(a.Mode.Field)
                        .CompareTo(TrainerCatalog.IsTentativeGameSwitch(b.Mode.Field));
                    if (switchLast != 0) return switchLast;
                }
                if (IsInventoryTopology(a.Mode.Field) && IsInventoryTopology(b.Mode.Field))
                {
                    int invContainer = InventoryContainerPriority(a.Mode.Field).CompareTo(InventoryContainerPriority(b.Mode.Field));
                    if (invContainer != 0) return invContainer;
                }
                if (UseRankDetails && !HasProjectedPlayerGroups && a.Section?.Title == "核心状态")
                {
                    // This only orders rows already admitted to the automatic core section.
                    // Keep independently confirmed core states alongside bound current readings.
                    int currentFirst = b.PrioritizeCoreReading.CompareTo(a.PrioritizeCoreReading);
                    if (currentFirst != 0) return currentFirst;
                }
                int verified = b.ActionWeight.CompareTo(a.ActionWeight);
                if (verified != 0) return verified;
                int difference = Rank(b).CompareTo(Rank(a));
                if (UseRankDetails && difference != 0) return difference;
                if (a.Section?.Title == "核心状态" && HasProjectedPlayerGroups)
                {
                    int priority = a.ProjectedHealthPriority.CompareTo(b.ProjectedHealthPriority);
                    if (priority != 0) return priority;
                }
                else if (a.Section?.Title == "核心状态" && (a.Gameplay != TrainerGameplay.General || difference == 0))
                {
                    int priority = a.CoreStatePriority.CompareTo(b.CoreStatePriority);
                    if (priority != 0) return priority;
                }
                if (difference != 0) return difference;
                if (a.Section?.Title == TrainerRow.TentativeApplyCategory)
                {
                    int translatedFirst = a.IsAwaitingTranslation.CompareTo(b.IsAwaitingTranslation);
                    if (translatedFirst != 0) return translatedFirst;
                }
                int source = SourceOrder(a).CompareTo(SourceOrder(b));
                if (source != 0) return source;
            }
            return a.DisplayOrder.CompareTo(b.DisplayOrder);
        }
    }
    bool UseFeaturedRows => !IsFullAttributes && !SearchingFields && ShowAllFields?.IsChecked != true;
    internal bool MatchesPresentation(TrainerRow row) => MatchesFieldFilter(row) && (!UseFeaturedRows || featuredRows.Contains(row));

    internal IEnumerable<EngineAttribute> FeaturedTranslationFields() => UseFeaturedRows && !ShowingNumericCandidates
        && WindowState != WindowState.Minimized && snapshot is { Complete: true, WatchOnly: false }
        ? presentedOrder.Where(item => featuredRows.Contains(item.Row) && item.Row.CurrentlyDiscovered && item.Row.IsAwaitingTranslation)
            .Take(FeaturedLimit).Select(item => item.Row.Mode.Field)
        : Enumerable.Empty<EngineAttribute>();

    internal IEnumerable<EngineAttribute> FeaturedAdvisorFields() => UseFeaturedRows && !ShowingNumericCandidates
        && WindowState != WindowState.Minimized && snapshot is { Complete: true, WatchOnly: false }
        ? presentedOrder.Where(item => featuredRows.Contains(item.Row) && item.Row.CurrentlyDiscovered)
            .Take(FeaturedLimit).Select(item => item.Row.Mode.Field)
        : Enumerable.Empty<EngineAttribute>();

    bool StrongFilterSelected => (FieldFilter.SelectedItem as ComboBoxItem)?.Tag as string == "Evidence.Filter";

    bool MatchesFieldFilter(TrainerRow row)
    {
        if (row.PanelHidden && string.IsNullOrWhiteSpace(FieldSearch.Text) && !row.On && !row.Pending && !row.HasDraft && !row.HasModifiedQueueState) return false;
        if (!string.IsNullOrWhiteSpace(FieldSearch.Text))
        {
            var haystacks = new List<string?>(6 + row.Modes.Count * 4)
            {
                row.PanelAlias,
                row.Title,
                row.DisplayTitle,
                row.OwnerClassLabel,
                row.Current,
                row.Section?.Title
            };
            foreach (var m in row.Modes)
            {
                haystacks.Add(m.Field.Name);
                haystacks.Add(m.Field.SourceName);
                haystacks.Add(m.DisplayTitle);
                haystacks.Add(m.Field.Value);
                if (m.Field.EditScale != 1)
                    haystacks.Add(EngineValueFormat.Display(m.Field, m.Field.Value));
            }
            if (!TrainerCatalog.MatchesSearchQuery(FieldSearch.Text, [.. haystacks])) return false;
        }
        string filter = (FieldFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "Trainer.All";
        if (filter == "Evidence.Filter" && !QuickFieldEvidence.Strong(row.Evidence)) return false;
        if (filter == "Trainer.Favorites" && !row.Pinned || filter == "Trainer.New" && !row.NewlyDiscovered
            || filter == "Trainer.Edited" && !row.WasApplied || filter == "Trainer.Locked" && !row.On
            || filter == "Trainer.Live" && !row.ShowApply) return false;
        if (!IsFullAttributes && (filter == "Trainer.PinnedRecent" && !row.Pinned && !row.HasModifiedQueueState
            || filter == "Trainer.ReadingsWarnings" && !row.HasCurrentReadingOrWarning)) return false;
        if (IsFullAttributes && filter switch
        {
            "Trainer.Writable" => !row.ShowApply,
            "Trainer.Changed" => !row.HasChanged,
            "Trainer.Translated" => row.IsAwaitingTranslation,
            "Trainer.Untranslated" => !row.IsAwaitingTranslation,
            "Trainer.Good" => !row.IsEffective,
            "Trainer.Bad" => !row.IsIneffective,
            "Trainer.Overridden" => !row.IsSuperseded,
            _ => false
        }) return false;
        return HideZero.IsChecked != true || row.HasDraft || row.HasModifiedQueueState || FocusIsInValueEditor && row == focusedValueRow
            || !double.TryParse(row.Mode.Field.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double n) || n != 0
            || row.Current == "—";
    }
    internal void RefreshPresentation(bool force = false, IReadOnlyList<EngineAttribute>? sampledFields = null)
    {
        if (fieldView == null) return;
        foreach (var row in rows)
        {
            ApplyAttributeRank(row);
            row.ActionWeight = row.CurrentlyDiscovered && !row.IsIneffective ? actionEvidence.Weight(row.Mode.Field) : 0;
        }
        // A rewrapped engine snapshot can still contain the last field sample.
        bool freshSample = sampledFields != null && !ReferenceEquals(rankedFields, sampledFields);
        bool editing = !force && FocusIsInValueEditor && focusedValueRow is { } editingRow
            && (editingRow.Editable || editingRow.ShowInlineSourceControls) && rows.Contains(editingRow);
        var activeRows = freshSample ? rows.ToHashSet() : null;
        if (freshSample)
        {
            activeRows!.UnionWith(unavailableRows.Values);
            presentationOrder.Observe(rows, activeRows);
            rankedFields = sampledFields;
        }
        if (rowCapture is { } press)
        {
            if (ReferenceEquals(Mouse.Captured, press.Button))
            {
                if (ReferenceEquals(press.Button.DataContext, press.Row) && rows.Contains(press.Row)
                    && press.Scene == sceneIdentity && press.Complete == snapshot?.Complete
                    && TrainerRow.SameInputBinding(press.Field, press.Row.Mode.Field)
                    && press.ActionLabel == RowActionLabel(press.Button, press.Row))
                {
                    refreshAfterRowCapture = true;
                    return;
                }
                // The original press must not activate a replacement field or object.
                press.Button.ReleaseMouseCapture();
            }
            rowCapture = null;
        }
        refreshAfterRowCapture = false;
        if (editing)
        {
            // Polling can remove other rows without recreating the editor under the user's pointer.
            var currentRows = rows.ToHashSet();
            var removed = presentedOrder.Where(item => !currentRows.Contains(item.Row)).ToArray();
            if (removed.Length > 0)
            {
                foreach (var item in removed) fieldView.Remove(item.Row);
                presentedOrder = presentedOrder.Where(item => currentRows.Contains(item.Row)).ToArray();
                UpdateFieldCount(presentedOrder.Length);
            }
            return;
        }
        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            row.Gameplay=gameplay;
            row.DisplayOrder = index;
            if (!row.HasModifiedQueueState)
            {
                row.RecentOrder = 0;
                recentTouches.Remove(row.Key);
            }
            string targetSectionKey = row.Pinned ? "常用"
                : row.InRecentModifiedLane ? "最近应用"
                : row.ManuallyPlaced && row.ManualSection.Length > 0
                    && !(row.ManualSection == "最近应用" && !row.HasModifiedQueueState)
                    && !(row.ManualSection == "已验有效" && !row.IsEffective)
                    ? row.ManualSection
                : row.IsEffective ? "已验有效"
                : row.ActionVerified && row.Category is "待判断" or TrainerRow.TentativeApplyCategory ? "其它已识别" : row.Category;
            row.Section = IsFullAttributes ? FullSection(row)
                : sections.GetValueOrDefault(targetSectionKey) ?? sections["其它已识别"];
        }

        presentationOrder.ManualSections = rows.Where(row => row.ManuallyPlaced)
            .Select(row => row.Section!.Title).ToHashSet(StringComparer.Ordinal);
        if (UseFeaturedRows)
        {
            var eligible = rows.Where(row => !row.IsSuperseded && !row.IsIneffective && MatchesFieldFilter(row)).ToList();
            var anchorSystems = CollectAnchorOwnerSystems(eligible);
            var orderedEligible = eligible
                .OrderBy(row => presentationOrder.SectionPriority(row.Section))
                .ThenByDescending(row => row.HasModifiedQueueState)
                // Select the same manual prefix that Compare will display, before applying the 42-row cap.
                .ThenBy(row => presentationOrder.ManualSections.Contains(row.Section!.Title) ? row.DisplayOrder : 0)
                .ThenByDescending(row => row.ShowApply || row.ShowLock &&
                    (row.HasProjectedPlayerGroup || row.Section?.Title == "核心状态"))
                .ThenByDescending(row => row.IsEffective)
                // Keep unconfirmed built-in game switches below live numeric stats/resources in Quick Panel curation.
                .ThenBy(row => TrainerCatalog.IsTentativeGameSwitch(row.Mode.Field))
                .ThenByDescending(row => row.ActionWeight)
                .ThenByDescending(row => anchorSystems.Count > 0 && anchorSystems.Contains(ExtractOwnerSystem(row.Mode.Field.Name)))
                .ThenBy(row => InventoryContainerPriority(row.Mode.Field))
                .ThenByDescending(presentationOrder.Rank).ThenBy(row => row.Section!.Rank)
                .ThenBy(row => row.CoreStatePriority).ThenBy(presentationOrder.SourceOrder)
                .ThenBy(row => row.Key, StringComparer.Ordinal)
                .ToList();

            featuredRows = SelectCoherentFeaturedRows(orderedEligible, FeaturedLimit);
            // Imported third-party entries and active/modified/pinned rows are never truncated or dropped by auto-curation.
            foreach (var row in rows)
                if ((row.Section?.Title == TrainerRow.ThirdPartyCategory
                    || row.HasDraft || row.Pinned || row.HasModifiedQueueState)
                    && MatchesFieldFilter(row))
                    featuredRows.Add(row);
        }
        presentationOrder.FullView = IsFullAttributes;
        presentationOrder.FieldNameOrder = IsFullAttributes && FullSort.SelectedIndex == 1;
        presentationOrder.UseRankDetails = attributeRanks != null;
        presentationOrder.HasProjectedPlayerGroups = rows.Any(row => row.HasProjectedPlayerGroup);
        // Evidence can change without moving any visible row. Avoid recycling the
        // realized editors and scroll position unless the visible shape changes.
        string signature = $"{presentationOrder.FieldNameOrder}:{presentationOrder.UseRankDetails}|" + string.Join("|", rows.Select(row =>
            $"{row.Key}:{row.Section!.Title}:{row.RecentOrder}:{row.ActionWeight}:{row.CoreStatePriority}:{row.HasBoundCurrentResource}:{row.HasProjectedPlayerGroup}:{row.ProjectedHealthPriority}:{presentationOrder.Rank(row)}:{row.DisplayOrder}:{row.ManuallyPlaced}:{row.IsSuperseded}:{row.ShowApply}:{row.ShowLock}:{MatchesPresentation(row)}"));
        var nextOrder = presentedOrder;
        if (force || signature != orderSignature || !evaluatedRows.SequenceEqual(rows))
        {
            nextOrder = rows.Where(MatchesPresentation).OrderBy(row => row, presentationOrder)
                .Select(row => (Row: row, Section: row.Section)).ToArray();
            orderSignature = signature;
            evaluatedRows = rows.ToArray();
        }
        if (Godot4Presentation)
        {
            bool hasKnownGroup = nextOrder.Any(item => item.Section?.Title is "核心状态" or "主要");
            if (nextOrder.Any(item => item.Section?.Title == "核心状态")
                && !presentedOrder.Any(item => item.Section?.Title == "核心状态"))
                scrollToTopPending = true;
            UpdateGroupExpansion(() =>
                sections[TrainerRow.TentativeApplyCategory].Expanded = tentativeExpansionChoice ?? !hasKnownGroup);
        }

        if (!presentedOrder.SequenceEqual(nextOrder))
        {
            var focused = System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
            var focusedRow = focused?.DataContext as TrainerRow;
            var focusedField = focusedRow?.Mode.Field;
            var editor = focused as TextBox;
            string? text = editor?.Text;
            int selectionStart = editor?.SelectionStart ?? 0, selectionLength = editor?.SelectionLength ?? 0;
            var focusedType = focused?.GetType();
            var focusedContent = (focused as ContentControl)?.Content?.ToString();
            presentedOrder = nextOrder;
            presentedRows.Clear(); presentedRows.AddRange(rows);
            UpdateGroupExpansion(fieldView.Refresh);
            if (focusedRow != null && rows.Contains(focusedRow) && MatchesPresentation(focusedRow))
            {
                Features.ScrollIntoView(focusedRow); Features.UpdateLayout();
                var restored = Descendants(Features).OfType<FrameworkElement>().FirstOrDefault(e => e.IsVisible && e.Focusable
                    && e.DataContext == focusedRow && e.GetType() == focusedType
                    && (focused is not Button || (e as ContentControl)?.Content?.ToString() == focusedContent));
                if (restored != null)
                {
                    System.Windows.Input.Keyboard.Focus(restored);
                    if (restored is TextBox restoredEditor && text == restoredEditor.Text && focusedField != null
                        && TrainerRow.SameInputBinding(focusedField, focusedRow.Mode.Field))
                        restoredEditor.Select(selectionStart, selectionLength);
                }
            }
        }
        // Search/filter reveals collapsed matches without changing the user's
        // remembered expansion preference outside that search.
        UpdateGroupExpansion(() =>
        {
            foreach (var expander in Descendants(Features).OfType<Expander>())
                ApplyGroupExpansion(expander);
        });
        if (scrollToTopPending && !FocusIsInValueEditor && Features.IsVisible
            && Descendants(Features).OfType<ScrollViewer>().FirstOrDefault() is { } scroll)
        {
            scrollToTopPending = false;
            scroll.ScrollToTop();
        }
        UpdateFieldCount(nextOrder.Length);
    }
    bool SearchingFields => !string.IsNullOrWhiteSpace(FieldSearch.Text) || FieldFilter.SelectedIndex > 0;
    bool Godot4Presentation => !IsFullAttributes && IsGodot4Engine(snapshot?.Engine);
    static bool IsGodot4Engine(string? engine)
        => engine == "Godot 4" || engine?.StartsWith("Godot 4.", StringComparison.Ordinal) == true;

    void UpdateGroupExpansion(Action update)
    {
        bool wasUpdating = updatingGroupExpansion;
        updatingGroupExpansion = true;
        try { update(); }
        finally { updatingGroupExpansion = wasUpdating; }
    }

    void ApplyGroupExpansion(Expander expander)
    {
        if (expander.DataContext is CollectionViewGroup group && group.Name is TrainerSection section)
            expander.SetCurrentValue(Expander.IsExpandedProperty, SearchingFields || section.Expanded);
    }
    void UpdateFieldCount(int visible)
    {
        int discovered = snapshot is { Complete: true, Players: [var player] } ? player.Fields.Count : 0;
        string genre = attributeRanks?.GenreLabel ?? TrainerCatalog.GameplayLabel(gameplay);
        PanelLanguage.Bind(FieldCount, TextBlock.TextProperty, "Trainer.Matched", visible, IsFullAttributes ? discovered : rows.Count, genre);
        if (!IsFullAttributes)
        {
            if (ShowAllFields != null)
            {
                bool hasHiddenByCuration = rows.Count > featuredRows.Count;
                ShowAllFields.Visibility = hasHiddenByCuration || ShowAllFields.IsChecked == true
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            PanelLanguage.Bind(OpenFullButton, Button.ContentProperty, "Trainer.FullCount", discovered);
            PanelLanguage.Bind(OpenFullFooterButton, ToolTipProperty, "Trainer.FullCount", discovered);
            if (UseFeaturedRows)
                PanelLanguage.Bind(FeaturedSummary, TextBlock.TextProperty, "Trainer.FeaturedCount", visible, discovered, Math.Max(0, discovered - visible));
            else
                PanelLanguage.Bind(FeaturedSummary, TextBlock.TextProperty, "Trainer.FoundCount", discovered);
            if (attributeRanks != null)
            {
                int aiTranslated = attributeRanks.Fields.Values.Count(static r => r.LocalModelTranslated);
                int aiAdvised = attributeRanks.Fields.Values.Count(static r => r.PolicyAdviceNote is { Length: > 0 } n
                    && (n.StartsWith("3B", StringComparison.Ordinal) || n.StartsWith("7B", StringComparison.Ordinal)));
                if (!string.IsNullOrEmpty(guidedDiscoverySummary))
                    FeaturedSummary.Text = $"{FeaturedSummary.Text} · {guidedDiscoverySummary}";
                if (aiTranslated > 0 || aiAdvised > 0)
                    FeaturedSummary.Text += " · " + PanelLanguage.Message("Health.Advice", aiTranslated, aiAdvised);
            }
        }
        string coreOrder = presentationOrder.HasProjectedPlayerGroups || rows.Any(row => row.HasTentativeCoreGroup)
            ? "核心状态优先展示当前生命和最大生命。先验分组和推测含义需核对。"
            : "核心状态按已知语义或本机先验分组。";
        FieldCount.ToolTip = gameplaySource + "\n" + coreOrder + "常用、最近应用和手动排序优先。只调整展示。";
        EmptyFields.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePriorAdvice(visible);
    }
    void ResetFieldFiltersForNewProcess(EngineSnapshot sample)
    {
        var current = (sample.ProcessId, sample.StartTicks);
        bool changed = fieldFilterProcess is { } previous && previous != current;
        fieldFilterProcess = current;
        if (changed) SetFieldLookup("");
    }

    void SetFieldLookup(string query)
    {
        resettingFieldFilters = true;
        try
        {
            FieldSearch.Text = query;
            FieldFilter.SelectedIndex = 0;
            HideZero.IsChecked = false;
            if (ShowAllFields != null) ShowAllFields.IsChecked = false;
        }
        finally { resettingFieldFilters = false; }
    }

    void Presentation_Changed(object sender, RoutedEventArgs e)
    {
        if (!resettingFieldFilters) RefreshPresentation(true);
    }
    void Group_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Expander expander)
            UpdateGroupExpansion(() => ApplyGroupExpansion(expander));
    }
    void Group_Toggled(object sender, RoutedEventArgs e)
    {
        if (!updatingGroupExpansion && !SearchingFields && sender is Expander { IsLoaded: true } expander
            && ReferenceEquals(e.OriginalSource, expander)
            && expander.DataContext is CollectionViewGroup group && group.Name is TrainerSection section)
        {
            if (Godot4Presentation && section.Title == TrainerRow.TentativeApplyCategory)
                tentativeExpansionChoice = expander.IsExpanded;
            section.Expanded = expander.IsExpanded;
        }
    }
    internal void PinRow(TrainerRow row)
    {
        if (!rows.Contains(row)) return;
        if (IsFullAttributes) { PinFromFull(row); return; }
        row.Pinned = !row.Pinned;
        RememberLayout();
        bool hadExtraPin = false;
        if (!row.Pinned)
        {
            foreach (var mode in row.Modes)
                hadExtraPin |= extraQuickPins.Remove(mode.Field.Name);
        }
        if (hadExtraPin && currentAttributeView is { } view) RefreshFromAttributeView(view);
        else RefreshPresentation(true);
        UpdateFullPins();
        Say(row.Pinned ? "已加入常用；只调整显示，没有修改游戏。" : "已取消常用；修改标记与锁定状态保留。");
    }
    void Pin_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is TrainerRow row) PinRow(row); }
    void MoveUp_Click(object sender, RoutedEventArgs e) => MoveWithinSection(sender, -1);
    void MoveDown_Click(object sender, RoutedEventArgs e) => MoveWithinSection(sender, 1);
    void MoveWithinSection(object sender, int direction)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrainerRow row) return;
        var peers = rows.Where(r => r.Section == row.Section)
            .OrderBy(r=>r,Comparer<TrainerRow>.Create((a,b)=>presentationOrder.Compare(a,b))).ToArray();
        int at = Array.IndexOf(peers, row) + direction;
        if (at >= 0 && at < peers.Length) MoveRow(row, peers[at], direction > 0);
    }
    void Common_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DragFormat) is TrainerRow row && rows.Contains(row))
        { row.Pinned = true; RememberLayout(); RefreshPresentation(true); UpdateFullPins(); Say("已拖入常用；没有修改游戏数值。"); }
        e.Handled = true;
    }
    void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in rows) row.ClearAppliedHistory();
        foreach (var row in unavailableRows.Values) row.ClearAppliedHistory();
        recentPending.Clear(); RefreshPresentation(true);
        Say("已清除本窗口的应用标记；数值、草稿、常用与锁定均未改动。");
    }

    internal static string ExtractOwnerSystem(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return "";
        string path = fieldName.Trim();
        foreach (string prefix in new[] { "lua.", "mono.", "il2cpp.", "native.", "gm.", "ue." })
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[prefix.Length..];
                break;
            }
        }
        int sep = path.IndexOfAny(['.', ':', '/', '\\']);
        string head = sep > 0 ? path[..sep] : path;
        return head.Trim().ToLowerInvariant();
    }

    static HashSet<string> CollectAnchorOwnerSystems(IReadOnlyList<TrainerRow> eligible)
    {
        var anchors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in eligible)
        {
            if (row.HasBoundCurrentResource || row.IsEffective
                || TrainerCatalog.BoundResource(row.Mode.Field) is { IsCapacity: false })
            {
                string sys = ExtractOwnerSystem(row.Mode.Field.Name);
                if (sys.Length > 0) anchors.Add(sys);
            }
        }
        return anchors;
    }

    internal static string NormalizeFeaturedTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        string s = title.Trim();
        foreach (string p in new[] { "推测：", "待判断：", "Estimated: ", "Pending: ", "推測：", "추정: ", "Оценка: ", "Estimado: " })
        {
            if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            {
                s = s[p.Length..].Trim();
                break;
            }
        }
        if (s.Length == 0
            || s.Contains("待译", StringComparison.Ordinal)
            || s.Contains("待判断", StringComparison.Ordinal)
            || s.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || s.Equals("Pending", StringComparison.OrdinalIgnoreCase))
            return "";
        return s;
    }

    internal static HashSet<TrainerRow> SelectCoherentFeaturedRows(IReadOnlyList<TrainerRow> orderedEligible, int limit)
    {
        var selected = new HashSet<TrainerRow>();
        bool foldDuplicateTitles = orderedEligible.Count > 8;
        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in orderedEligible)
        {
            if (selected.Count >= limit) break;
            bool alwaysKeep = row.Pinned || row.HasModifiedQueueState || row.HasDraft
                || row.ManuallyPlaced || row.IsEffective || row.Section?.Title == TrainerRow.ThirdPartyCategory;
            string normTitle = NormalizeFeaturedTitle(row.DisplayTitle);
            if (foldDuplicateTitles && !alwaysKeep && normTitle.Length > 0 && seenTitles.Contains(normTitle))
                continue;
            selected.Add(row);
            if (normTitle.Length > 0)
                seenTitles.Add(normTitle);
        }
        return selected;
    }
}
