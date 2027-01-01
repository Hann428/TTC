using System.ComponentModel;
using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class CustomTableImportWindow : Window
{
    readonly IReadOnlyList<CustomTableImportSource> sources;
    readonly CustomTableImportPlan appendPlan;
    CustomTableImportPlan plan;
    PreviewRow[] rows = [];
    readonly string? version;

    internal CustomTableImportWindow(IReadOnlyList<CustomTableImportSource> sources,
        CustomTableImportPlan appendPlan, bool canReplace,string? currentVersion=null)
    {
        this.sources = sources;
        version=currentVersion;
        this.appendPlan = plan = appendPlan;
        InitializeComponent();
        ReplaceTableBox.Visibility = sources.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        ReplaceTableBox.IsEnabled = canReplace;
        ReplaceConflictsButton.IsEnabled = canReplace;
        if (!canReplace)
        {
            ReplaceTableBox.ToolTip = ReplaceConflictsButton.ToolTip = PanelLanguage.Current["Share.Wait"];
        }
        var packs = sources.Select(source => source.Pack).ToArray();
        var games = packs.Select(p => p.GameHint.ProcessName.Trim())
            .Select(name => name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) ? name[..^4] : name)
            .Select(name => name.Length == 0
            ? PanelLanguage.Current["Share.Unspecified"] : name).Distinct(StringComparer.OrdinalIgnoreCase);
        var origin = string.Join(" · ",games);
        PackOverview.Text = PanelLanguage.Message("Share.Overview",packs.Sum(p => p.Entries.Count),origin);
        PackOverview.ToolTip = PackOverview.Text;
        PackCaution.Text = PanelLanguage.Current[packs.Any(p => p.Entries.Any(e => e.LockPreferred))
            ? "Share.LockCaution" : "Share.WriteCaution"];
        PopulatePreview();
    }

    internal static CustomTableImportWindow ExportReview(CustomTablePack pack, string fileName)
    {
        CustomTableImportSource[] input = [new(fileName,pack)];
        var review = new CustomTableImportWindow(input,CustomTableImportPlan.Create([],input),false);
        review.Title = PanelLanguage.Current["Share.ExportCheck"];
        review.ImportSummary.Text = fileName;
        review.ImportSummary.TextTrimming = TextTrimming.CharacterEllipsis;
        review.ImportSummary.TextWrapping = TextWrapping.NoWrap;
        review.ImportButton.Content = review.Title;
        review.ImportButton.IsDefault = false;
        review.ConflictChoices.Visibility = review.ShareSafety.Visibility = review.VersionStatus.Visibility =
            review.PreviewGrid.Visibility = Visibility.Collapsed;
        review.AddedNames.Text = string.Join(" · ",pack.Entries.Take(5).Select(PlayerName));
        review.AddedNames.ToolTip = string.Join("\n",pack.Entries.Select(PlayerName));
        review.Width = review.MinWidth;
        review.MinHeight = 0;
        review.ResizeMode = ResizeMode.NoResize;
        review.SizeToContent = SizeToContent.Height;
        return review;
    }

    internal bool ReplaceTable => ReplaceTableBox.IsChecked == true;
    internal CustomTableImportSelection Selection { get; private set; } = new([], [], 0, 0);

    void PopulatePreview()
    {
        rows = plan.Candidates.Select(candidate => new PreviewRow(candidate,
            ReplaceConflictsButton.IsEnabled && candidate.CanReplace, UpdateSummary)).ToArray();
        PreviewGrid.ItemsSource = rows;
        UpdateSummary();
    }

    void UpdateSummary()
    {
        var selected = rows.Select((row, i) => (row, i)).Where(pair => pair.row.Replace).Select(pair => pair.i).ToHashSet();
        Selection = plan.Resolve(selected);
        string prefix = ReplaceTable ? PanelLanguage.Current["Import.ReplaceAll"] + " · " : "";
        ImportSummary.Text = prefix + PanelLanguage.Message("Import.Summary", Selection.Added.Count,
            Selection.Replaced.Count, Selection.Kept, Selection.Total, CustomTablePack.MaximumEntries);
        var changes=Selection.Added.Concat(Selection.Replaced).ToArray();
        var titles=changes.Select(c=>PlayerName(c.Item.Entry)).ToArray();
        AddedNames.Text=titles.Length==0 ? PanelLanguage.Current["Share.None"] :
            PanelLanguage.Message("Share.New",string.Join(" · ",titles.Take(4))+(titles.Length>4?" …":""));
        AddedNames.ToolTip=string.Join("\n",titles.Take(CustomTablePack.MaximumEntries));
        var versions=sources.Select(s=>s.Pack.GameHint).ToArray();
        var states=versions.Select(h=>CustomTablePackTools.CompareVersion(h,version)).ToArray();
        bool mismatch=states.Contains(TableVersionStatus.Mismatch);
        var label=mismatch?"Share.WrongVersion":states.Length>0 && states.All(v=>v==TableVersionStatus.Match)?"Share.Match":"Share.Unknown";
        VersionStatus.Text=PanelLanguage.Current[label];
        VersionStatus.ToolTip=string.Join("\n",sources.Select(s=>s.FileName+" · "+s.Pack.GameHint.VersionFingerprint));
        ImportButton.IsEnabled = Selection.FitsTable && !mismatch;
    }

    internal static string PlayerName(CustomTableEntry entry)
    {
        if (PanelLanguage.Current.Code!="zh-CN" || entry.Label.Any(c=>c is >= '\u3400' and <= '\u9fff'))
            return entry.Label;
        string title=TrainerCatalog.ChineseTitle(new(entry.Label,"",entry.ValueType));
        return title.StartsWith("推测：",StringComparison.Ordinal) && !title.Contains("待译",StringComparison.Ordinal)
            ? title+" ("+entry.Label+")" : entry.Label;
    }

    void Keep_Click(object sender, RoutedEventArgs e) => SetConflictChoices(false);
    void ReplaceConflicts_Click(object sender, RoutedEventArgs e) => SetConflictChoices(true);

    internal void SetConflictChoices(bool replace)
    {
        foreach (var row in rows) row.SelectReplace(replace, notifySummary: false);
        UpdateSummary();
    }

    void ReplaceTable_Changed(object sender, RoutedEventArgs e)
    {
        plan = ReplaceTable ? CustomTableImportPlan.Create([], sources) : appendPlan;
        PopulatePreview();
    }

    void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (ImportButton.IsEnabled) DialogResult=true;
    }

    internal sealed class PreviewRow(CustomTableImportCandidate candidate, bool canReplace, Action changed) : INotifyPropertyChanged
    {
        bool replace;
        public event PropertyChangedEventHandler? PropertyChanged;
        public string Source => candidate.FileName;
        public string Name => PlayerName(candidate.Item.Entry);
        public string Id => candidate.Item.Entry.Id;
        public string Binding => candidate.Item.Entry.HotkeyHint.Length>0
            ? PanelLanguage.Message("Share.Key",candidate.Item.Entry.HotkeyHint)
            : candidate.Item.Entry.EngineField is null ? PanelLanguage.Current["Ttc.Waiting"]
            : PlayerCopy.TypeName(candidate.Item.Entry.ValueType);
        public string SourceDetail => candidate.Item.Entry.EngineField ?? "";
        public bool HasConflict => candidate.Conflicts != CustomTableConflict.None;
        public bool CanReplace => canReplace;
        public string Outcome
        {
            get
            {
                var words=PanelLanguage.Current;
                if (!HasConflict) return words["Share.Add"];
                var reasons = new List<string>(3);
                if (candidate.Conflicts.HasFlag(CustomTableConflict.Id)) reasons.Add(words["Share.Id"]);
                if (candidate.Conflicts.HasFlag(CustomTableConflict.Name)) reasons.Add(words["Share.Label"]);
                if (candidate.Conflicts.HasFlag(CustomTableConflict.Binding)) reasons.Add(words["Share.Link"]);
                string resolution = words[Replace ? "Import.ColOverwrite" : candidate.InBatch ? "Share.Batch" : "Share.Keep"];
                return PanelLanguage.Message("Share.Conflict",string.Join(" / ",reasons),resolution);
            }
        }
        public bool Replace
        {
            get => replace;
            set => SelectReplace(value, notifySummary: true);
        }

        internal void SelectReplace(bool value, bool notifySummary)
        {
            value &= CanReplace;
            if (replace == value) return;
            replace = value;
            PropertyChanged?.Invoke(this, new(nameof(Replace)));
            PropertyChanged?.Invoke(this, new(nameof(Outcome)));
            if (notifySummary) changed();
        }
    }
}
