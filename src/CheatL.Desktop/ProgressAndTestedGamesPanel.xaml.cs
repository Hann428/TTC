using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class ProgressAndTestedGamesPanel : UserControl
{
    sealed record CapabilityStatusRow(
        string Title,
        string SampleScope,
        string HeadlineResult,
        string Headroom,
        bool HasBars,
        string Bar1Caption,
        double Bar1Percent,
        string Bar2Caption,
        double Bar2Percent)
    {
        public Visibility BarsVisibility => HasBars ? Visibility.Visible : Visibility.Collapsed;
        public Visibility TextOnlyVisibility => HasBars ? Visibility.Collapsed : Visibility.Visible;
    }

    internal sealed record TestedGameRow(
        string Id,
        string DisplayName,
        string Engine,
        string Genre,
        string Status,
        string Build,
        string Details,
        string FullTooltip,
        string? ReleaseUrl,
        string? DirectDownloadUrl)
    {
        public Visibility DownloadVisibility =>
            ReleaseUpdater.IsTrustedReleaseUrl(ReleaseUrl) ? Visibility.Visible : Visibility.Collapsed;
    }

    bool suppressFilters;

    public ProgressAndTestedGamesPanel()
    {
        InitializeComponent();
        RebuildLocalizedContent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    void OnLoaded(object sender, RoutedEventArgs e)
    {
        PanelLanguage.Current.PropertyChanged -= OnLanguagePropertyChanged;
        PanelLanguage.Current.PropertyChanged += OnLanguagePropertyChanged;
        RebuildLocalizedContent();
    }

    void OnUnloaded(object sender, RoutedEventArgs e)
    {
        PanelLanguage.Current.PropertyChanged -= OnLanguagePropertyChanged;
    }

    void OnLanguagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PanelLanguage.Code))
            RebuildLocalizedContent();
    }

    static string T(string key) => PanelLanguage.Current[key];
    static string Fmt(string key, params object[] args) => PanelLanguage.Message(key, args);

    void RebuildLocalizedContent()
    {
        string selectedEngine = (EngineFilterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        string selectedStatus = (StatusFilterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

        CapabilityList.ItemsSource = BuildCapabilities();
        RefreshRealPassRateBanner();

        suppressFilters = true;
        try
        {
            EngineFilterBox.Items.Clear();
            (string Key, string LabelKey)[] engines =
            [
                ("all", "Progress.EngineAll"),
                ("unity-il2cpp", "Progress.EngineUnityIl2Cpp"),
                ("unity-mono", "Progress.EngineUnityMono"),
                ("godot", "Progress.EngineGodot"),
                ("luajit", "Progress.EngineLuaJit"),
                ("gamemaker", "Progress.EngineGameMaker"),
                ("v8", "Progress.EngineChromiumV8"),
                ("unreal", "Progress.EngineUnreal"),
                ("native", "Progress.EngineNative")
            ];
            int engIdx = 0;
            for (int i = 0; i < engines.Length; i++)
            {
                EngineFilterBox.Items.Add(new ComboBoxItem { Content = T(engines[i].LabelKey), Tag = engines[i].Key });
                if (engines[i].Key == selectedEngine) engIdx = i;
            }
            EngineFilterBox.SelectedIndex = engIdx;

            StatusFilterBox.Items.Clear();
            (string Key, string LabelKey)[] statuses =
            [
                ("all", "Progress.StatusAll"),
                ("passed", "Progress.StatusPassed"),
                ("partial", "Progress.StatusPartial"),
                ("failed", "Progress.StatusFailed"),
                ("standalone", "Progress.StatusStandalone")
            ];
            int stIdx = 0;
            for (int i = 0; i < statuses.Length; i++)
            {
                StatusFilterBox.Items.Add(new ComboBoxItem { Content = T(statuses[i].LabelKey), Tag = statuses[i].Key });
                if (statuses[i].Key == selectedStatus) stIdx = i;
            }
            StatusFilterBox.SelectedIndex = stIdx;
        }
        finally
        {
            suppressFilters = false;
        }

        RefreshStandaloneCards();
        RefreshGamesGrid();
    }

    void RefreshRealPassRateBanner()
    {
        var stats = TestedGamesCatalog.ComputeStats();
        RealPassRateBar.Value = stats.AdaptivePassRatePercent;
        RealPassRateHeadline.Text = Fmt("Progress.PassRateHeadline",
            $"{stats.AdaptivePassRatePercent:F1}%",
            stats.Passed,
            stats.AdaptiveTotal,
            stats.Partial,
            stats.Failed,
            stats.Standalone,
            stats.Total);
        RealPassRateDetail.Text = Fmt("Progress.PassRateDetail",
            $"{stats.AdaptiveCoveragePercent:F1}%",
            stats.Passed + stats.Partial,
            stats.AdaptiveTotal);
    }

    static CapabilityStatusRow[] BuildCapabilities() =>
    [
        new(T("Progress.RowRankTitle"), T("Progress.RowRankScope"),
            T("Progress.RowRankResult"), T("Progress.RowRankHeadroom"),
            true, T("Progress.BarTop1"), 88.33, T("Progress.BarTop5"), 100.0),
        new(T("Progress.RowGuideTitle"), T("Progress.RowGuideScope"),
            T("Progress.RowGuideResult"), T("Progress.RowGuideHeadroom"),
            true, "3B (58.6%)", 58.6, "7B (50.0%)", 50.0),
        new(T("Progress.RowJudgeTitle"), T("Progress.RowJudgeScope"),
            T("Progress.RowJudgeResult"), T("Progress.RowJudgeHeadroom"),
            true, T("Progress.BarRow"), 86.5, T("Progress.BarPage"), 60.0),
        new(T("Progress.RowDictTitle"), T("Progress.RowDictScope"),
            T("Progress.RowDictResult"), T("Progress.RowDictHeadroom"),
            false, "", 0, "", 0),
        new(T("Progress.RowLocateTitle"), T("Progress.RowLocateScope"),
            T("Progress.RowLocateResult"), T("Progress.RowLocateHeadroom"),
            false, "", 0, "", 0),
        new(T("Progress.RowSaveTitle"), T("Progress.RowSaveScope"),
            T("Progress.RowSaveResult"), T("Progress.RowSaveHeadroom"),
            false, "", 0, "", 0),
        new(T("Progress.RowEngTitle"), T("Progress.RowEngScope"),
            T("Progress.RowEngResult"), T("Progress.RowEngHeadroom"),
            false, "", 0, "", 0)
    ];

    static TestedGameRow ToRow(TestedGameEntry entry, bool preferZh)
    {
        string name = entry.NameZh.Equals(entry.NameEn, StringComparison.OrdinalIgnoreCase)
            ? entry.NameEn
            : (preferZh ? $"{entry.NameZh} / {entry.NameEn}" : $"{entry.NameEn} ({entry.NameZh})");
        string genre = T("Progress.Genre." + entry.GenreKey);
        string status = entry.StatusKey switch
        {
            "passed" => T("Progress.StatusPassed"),
            "partial" => T("Progress.StatusPartial"),
            "failed" => T("Progress.StatusFailed"),
            "standalone" => T("Progress.StatusStandalone"),
            _ => T("Progress.StatusPartial")
        };
        string details = preferZh ? entry.SummaryZh : entry.SummaryEn;
        string linkLine = !string.IsNullOrWhiteSpace(entry.ReleaseUrl) ? $"\nGitHub: {entry.ReleaseUrl}" : "";
        string tip = $"{name}\n{entry.EngineDisplay} · {genre} · {status} ({entry.BuildTag})\n{details}{linkLine}";
        return new TestedGameRow(entry.Id, name, entry.EngineDisplay, genre, status, entry.BuildTag, details, tip,
            entry.ReleaseUrl, entry.DirectDownloadUrl);
    }

    void RefreshStandaloneCards()
    {
        bool preferZh = PanelLanguage.Current.Code.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        StandaloneTrainersList.ItemsSource = TestedGamesCatalog.StandaloneTrainers
            .Select(e => ToRow(e, preferZh))
            .ToArray();
    }

    internal void RefreshGamesGrid()
    {
        bool preferZh = PanelLanguage.Current.Code.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        string query = GameSearchBox.Text ?? "";
        string engineKey = (EngineFilterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        string statusKey = (StatusFilterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

        var rows = new List<TestedGameRow>();
        foreach (var entry in TestedGamesCatalog.All)
        {
            if (!TestedGamesCatalog.Matches(entry, query, engineKey, statusKey)) continue;
            rows.Add(ToRow(entry, preferZh));
        }

        TestedGamesGrid.ItemsSource = rows;
        GameMatchSummary.Text = Fmt("Progress.MatchSummary", rows.Count, TestedGamesCatalog.All.Count);
        TestedGamesEmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void OpenTrustedLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url } || !ReleaseUpdater.IsTrustedReleaseUrl(url))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    void GameSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!suppressFilters) RefreshGamesGrid();
    }

    void GameFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!suppressFilters) RefreshGamesGrid();
    }

    void ClearGameFilter_Click(object sender, RoutedEventArgs e)
    {
        suppressFilters = true;
        try
        {
            GameSearchBox.Text = "";
            if (EngineFilterBox.Items.Count > 0) EngineFilterBox.SelectedIndex = 0;
            if (StatusFilterBox.Items.Count > 0) StatusFilterBox.SelectedIndex = 0;
        }
        finally
        {
            suppressFilters = false;
        }
        RefreshGamesGrid();
    }
}
