using System.Data.Common;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CheatL.Assistant;
using CheatL.Core;
using Microsoft.Win32;

namespace CheatL.Desktop;

internal sealed class FullAttributesWindow : TrainerWindow
{
    internal FullAttributesWindow(TrainerWindow quick, Action<TrainerAction> dispatch, Action<bool> setPaused, bool offline)
        : base(dispatch, setPaused, offline) => ConfigureFullAttributes(quick);
}

public partial class TrainerWindow
{
    const int FeaturedLimit = 42;
    const string FullAttributesTitle = "所有识别属性";
    FullAttributesWindow? fullWindow;
    TrainerWindow? quickWindow;
    Func<EngineSnapshot, EnginePlayer, TrainerRankSnapshot>? rankFields;
    Action<EngineSnapshot, EnginePlayer, EngineAttribute, EffectivenessVerdict>? toggleFeedback;
    Func<Stream, int>? exportFeedback;
    TrainerRankSnapshot? attributeRanks;
    AttributeView? currentAttributeView;
    readonly Dictionary<string, TrainerSection> ownerSections = new(StringComparer.Ordinal);
    readonly TrainerSection fullRecentSection = new("最近应用", -1);
    readonly TrainerSection allAttributesSection = new(FullAttributesTitle, 0);
    readonly HashSet<string> extraQuickPins = new(StringComparer.Ordinal);
    (int ProcessId, long StartTicks, string Player)? extraQuickPinOwner;

    sealed record AttributeView(EngineSnapshot? Snapshot, EnginePlayer? Player, bool Paused, bool Busy,
        string? PendingField, IReadOnlySet<string>? Historical, TrainerInlineSource? Source);

    bool IsFullAttributes => quickWindow != null;
    internal TrainerRankSnapshot? AttributeRanks => attributeRanks;
    internal FullAttributesWindow? FullWindow => fullWindow;

    internal void ConfigureAttributePresentation(Func<EngineSnapshot, EnginePlayer, TrainerRankSnapshot> rank,
        Action<EngineSnapshot, EnginePlayer, EngineAttribute, EffectivenessVerdict> feedback, Func<Stream, int> export)
    {
        rankFields = rank;
        toggleFeedback = feedback;
        exportFeedback = export;
    }

    string buildLabel = "";

    internal void SetBuildLabel(string label)
    {
        buildLabel = label;
        string key = IsFullAttributes ? "Trainer.FullTitle" : "Trainer.Title";
        if (label.Length == 0) PanelLanguage.Bind(this, TitleProperty, key);
        else PanelLanguage.Bind(this, TitleProperty, "Trainer.BuildTitle", new PanelLanguage.Fragment(key), label);
    }

    internal void ConfigureFullAttributes(TrainerWindow quick)
    {
        quickWindow = quick;
        SetBuildLabel(quick.buildLabel);
        PanelLanguage.Bind(PanelHeading, TextBlock.TextProperty, "Trainer.Full");
        Width = Math.Max(quick.Width, 730);
        Owner = quick;
        ManageButton.Visibility = BackObjectButton.Visibility = AttributesTab.Visibility = ItemsTab.Visibility = Visibility.Collapsed;
        OpenFullButton.Visibility = OpenFullFooterButton.Visibility = FeaturedSummary.Visibility = QuickThirdPartyActions.Visibility = ShowAllFields.Visibility = Visibility.Collapsed;
        ActionEntry.Visibility = Visibility.Collapsed;
        FullControls.Visibility = Visibility.Visible;
        ExportFeedbackButton.IsEnabled = quick.exportFeedback != null;
        PanelLanguage.Bind(Feedback, TextBlock.TextProperty, "Trainer.VerboseHint");
        PanelLanguage.Bind(FieldSearch, ToolTipProperty, "Trainer.SearchFullHint");
        FieldFilter.Items.Clear();
        foreach (string key in new[] { "Trainer.FullAll", "Trainer.Writable", "Trainer.Changed", "Trainer.Translated",
            "Trainer.Untranslated", "Trainer.Good", "Trainer.Bad", "Trainer.Overridden", "Trainer.Locked" })
        {
            var item = new ComboBoxItem { Tag = key, ContentTemplate = (DataTemplate)FindResource("FilterLabel") };
            PanelLanguage.Bind(item, ComboBoxItem.ContentProperty, key);
            FieldFilter.Items.Add(item);
        }
        FieldFilter.SelectedIndex = 0;
    }

    internal FullAttributesWindow? OpenFullAttributes()
    {
        if (!IsLoaded || IsFullAttributes || ShowingNumericCandidates
            || currentAttributeView?.Snapshot?.Engine == "通用数值") return null;
        if (fullWindow != null)
        {
            if (!string.IsNullOrWhiteSpace(FieldSearch.Text)) fullWindow.FieldSearch.Text = FieldSearch.Text;
            if (fullWindow.WindowState == WindowState.Minimized) fullWindow.WindowState = WindowState.Normal;
            fullWindow.Activate();
            return fullWindow;
        }

        var window = new FullAttributesWindow(this, dispatch, setPaused, offline);
        fullWindow = window;
        window.Closed += (_, _) => { if (ReferenceEquals(fullWindow, window)) fullWindow = null; };
        window.FieldSearch.Text = FieldSearch.Text;
        window.SetContinuousScan(ContinuousScanToggle?.IsChecked == true);
        window.SetCompactRowsMode(CompactRowsMode, persist: false);
        if (currentAttributeView != null) PresentFullWindow(currentAttributeView);
        window.Show();
        return window;
    }

    void FullAttributes_Click(object sender, RoutedEventArgs e) => OpenFullAttributes();

    internal void Refresh(EngineSnapshot? value, EnginePlayer? player, bool paused, bool busy, string? pendingField,
        IReadOnlySet<string>? historicalFields = null, TrainerInlineSource? inlineSource = null)
    {
        var view = new AttributeView(value, player, paused, busy, pendingField, historicalFields, inlineSource);
        currentAttributeView = view;
        if (value is { Complete: true } && player != null)
        {
            var owner = (value.ProcessId, value.StartTicks,
                EngineIdentity.Player(inlineSource?.OverviewIdentity ?? player.Identity));
            if (extraQuickPinOwner != owner)
            {
                extraQuickPins.Clear();
                extraQuickPinOwner = owner;
            }
            attributeRanks = rankFields?.Invoke(value, player);
        }
        else attributeRanks = null;
        RefreshFromAttributeView(view);
        PresentFullWindow(view);
    }

    void RefreshFromAttributeView(AttributeView view) => RefreshCore(view.Snapshot, view.Player, view.Paused,
        view.Busy, view.PendingField, view.Historical, view.Source);

    void PresentFullWindow(AttributeView view)
    {
        if (fullWindow is not TrainerWindow window) return;
        if (ShowingNumericCandidates || view.Snapshot?.Engine == "通用数值")
        {
            fullWindow = null;
            window.Close();
            return;
        }
        window.SetGameplay(gameplay, gameplaySource);
        window.attributeRanks = attributeRanks;
        window.RefreshFromAttributeView(view);
        UpdateFullPins();
    }

    internal void ApplyAttributeRank(TrainerRow row)
    {
        var root = quickWindow ?? this;
        row.SetPresentation(attributeRanks?.Fields,
            root.toggleFeedback != null && row.CurrentlyDiscovered && snapshot is { Complete: true, Engine: not "通用数值" },
            IsFullAttributes);
        if (!IsFullAttributes && row.Modes.Any(mode => extraQuickPins.Contains(mode.Field.Name))) row.Pinned = true;
    }

    void UpdateFullPins()
    {
        if (fullWindow is not TrainerWindow window) return;
        var pinnedFields = rows.Where(row => row.Pinned).SelectMany(row => row.Modes.Select(mode => mode.Field.Name))
            .ToHashSet(StringComparer.Ordinal);
        pinnedFields.UnionWith(extraQuickPins);
        foreach (var row in window.rows) row.Pinned = pinnedFields.Contains(row.FieldIdentifier);
    }

    void PinFromFull(TrainerRow row)
    {
        if (quickWindow is not TrainerWindow quick || !TrainerCatalog.IsScalarField(row.Mode.Field)) return;
        var existing = quick.rows.FirstOrDefault(candidate => candidate.Modes.Any(mode => mode.Field.Name == row.FieldIdentifier));
        if (existing != null)
        {
            quick.PinRow(existing);
            return;
        }
        if (quick.currentAttributeView is not { } view || !row.CurrentlyDiscovered) return;
        quick.extraQuickPins.Add(row.FieldIdentifier);
        quick.RefreshFromAttributeView(view);
        quick.RememberLayout();
        quick.UpdateFullPins();
        quick.Say("已加入快捷窗常用。");
    }

    internal bool PinNumericResult(int pid, long ticks, string owner, ConfirmedNumber item)
    {
        if (currentAttributeView?.Snapshot is not { WatchOnly:false } || !item.CanApply ||
            string.IsNullOrEmpty(item.StorageBinding) ||
            SyncTablePins(pid,ticks,owner,[(item.Id,item.Kind.ToString(),item.StorageBinding,"")]) != 1) return false;
        var row = rows.FirstOrDefault(r=>r.FieldIdentifier == item.Id && r.Mode.Field.StorageBinding == item.StorageBinding);
        if (row == null || row.PanelHidden) return false;
        if (MainList.Visibility != Visibility.Visible) SelectOrdinaryTrainerTab(false);
        FieldFilter.SelectedIndex = 0;
        FieldSearch.Clear();
        HideZero.IsChecked = false;
        row.Pinned = true;
        RefreshPresentation(true);
        if (row.Section != null) row.Section.Expanded = true;
        Features.ScrollIntoView(row);
        return MatchesPresentation(row);
    }

    internal int SyncTablePins(int pid, long startTicks, string identity,
        IReadOnlyList<(string Field, string Type, string? Storage, string Target)> requested)
    {
        if (currentAttributeView is not { Snapshot: { Complete: true } live, Player: { } player, Historical: null, Source: null } view
            || live.ProcessId != pid || live.StartTicks != startTicks || player.Identity != identity)
            return 0;
        var matched = requested.Where(entry => player.Fields.Where(field => field.Name == entry.Field).Take(2).ToArray()
            is [var field] && field.Type == entry.Type && field.StorageBinding == entry.Storage && TrainerCatalog.HasScalarReading(field))
            .DistinctBy(entry => entry.Field).ToArray();
        extraQuickPins.UnionWith(matched.Select(entry => entry.Field));
        RefreshFromAttributeView(view);
        foreach (var entry in matched)
        {
            var row = rows.FirstOrDefault(row => row.Modes.Any(mode => mode.Field.Name == entry.Field));
            if (row == null || row.On || row.Pending || row.Mode.Field.Name != entry.Field
                || row.Mode.Field.Type != entry.Type || row.Mode.Field.StorageBinding != entry.Storage
                || string.IsNullOrWhiteSpace(entry.Target)) continue;
            string draft = EngineValueFormat.Input(row.Mode.Field with { Value = entry.Target });
            if (EngineValueFormat.Raw(row.Mode.Field, draft) == entry.Target)
                row.EditorTarget = draft;
        }
        UpdateFullPins();
        return matched.Length;
    }

    internal void SetRowFeedback(TrainerRow row, EffectivenessVerdict verdict)
    {
        var root = quickWindow ?? this;
        if (root.toggleFeedback == null || !rows.Contains(row) || !row.CurrentlyDiscovered
            || snapshot is not { Complete: true, Engine: not "通用数值", Players: [var player] } sample
            || player.Fields.FirstOrDefault(field => field.Name == row.FieldIdentifier) is not { } field
            || !TrainerRow.SameInputBinding(field, row.Mode.Field)) return;

        try
        {
            root.toggleFeedback(sample, player, field, verdict);
            if (root.currentAttributeView is { } view)
                root.Refresh(view.Snapshot, view.Player, view.Paused, view.Busy, view.PendingField, view.Historical, view.Source);
            root.RefreshPresentation(true);
            root.fullWindow?.RefreshPresentation(true);
            root.Say(row.FeedbackLabel.Length > 0 ? "已记录本机实效反馈。" : "已撤销本机实效标记。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or DbException)
        {
            root.Say("实效反馈保存失败：" + ex.Message);
        }
    }

    void Effective_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrainerRow row) SetRowFeedback(row, EffectivenessVerdict.Effective);
    }

    void Ineffective_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrainerRow row) SetRowFeedback(row, EffectivenessVerdict.Ineffective);
    }

    void ExportFeedback_Click(object sender, RoutedEventArgs e)
    {
        if ((quickWindow ?? this).exportFeedback is not { } export) return;
        var dialog = new SaveFileDialog { FileName = "CheatL-effectiveness-feedback.jsonl", Filter = "JSONL 文件|*.jsonl", DefaultExt = ".jsonl" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using var buffer = new MemoryStream();
            int count = export(buffer);
            using var output = File.Create(dialog.FileName);
            buffer.WriteTo(output);
            Say($"已导出 {count} 条脱敏实效反馈。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or DbException)
        {
            Say("实效反馈导出失败：" + ex.Message);
        }
    }

    TrainerSection FullSection(TrainerRow row)
    {
        if (row.InRecentModifiedLane) return fullRecentSection;
        if (FullGroup.IsChecked != true) return allAttributesSection;
        string owner = row.OwnerClassLabel;
        if (!ownerSections.TryGetValue(owner, out var section)) ownerSections[owner] = section = new(owner, 0);
        return section;
    }
}
