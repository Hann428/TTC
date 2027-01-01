using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CheatL.Assistant;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace CheatL.Desktop;

public partial class ExperienceManagerWindow : Window
{
    const int PageSize = 200;
    readonly LocalExperienceStore store;
    readonly DecisionIndexStore decisionIndex;
    readonly DecisionLayerTelemetry? telemetry;
    readonly Func<(string? FingerprintId, string EngineFamily)>? currentGameProvider;
    readonly Func<string?> pickExport;
    int offset;
    bool ready;

    sealed record Row(ExperienceReviewRow Data, string Locator, string State)
    {
        public string Fingerprint => Data.FingerprintSummary;
        public string Field => string.IsNullOrEmpty(Data.Label) ? Data.Concept : Data.Label;
        public string Counts => $"{Data.SuccessCount} / {Data.FailureCount}";
    }

    internal ExperienceManagerWindow(
        LocalExperienceStore store,
        Func<string?>? pickExport = null,
        DecisionIndexStore? decisionIndex = null,
        DecisionLayerTelemetry? telemetry = null,
        Func<(string? FingerprintId, string EngineFamily)>? currentGameProvider = null)
    {
        this.store = store;
        this.pickExport = pickExport ?? PickExport;
        this.decisionIndex = decisionIndex ?? new DecisionIndexStore();
        this.telemetry = telemetry;
        this.currentGameProvider = currentGameProvider;
        InitializeComponent();
        ready = true;
        Reload();
        RefreshDiagnostics();
        PopulateProbeSelectors();
        PanelLanguage.Current.PropertyChanged += LanguageChanged;
        Closed += (_, _) =>
        {
            ready = false;
            PanelLanguage.Current.PropertyChanged -= LanguageChanged;
            lastExpDiag = null;
            lastIndexDiag = null;
            Records.ItemsSource = null;
        };
    }

    static string T(string key) => PanelLanguage.Current["Experience." + key];
    static string D(string key) => PanelLanguage.Current["Diag." + key];

    static Row Present(ExperienceReviewRow entry)
    {
        string kindKey = "Experience.Kind." + entry.LocatorKind;
        var catalog = PanelLanguage.Current.Catalog(PanelLanguage.Current.Code);
        string state = entry.HasSideEffect ? "SideEffect" : entry.VersionStatus switch
        {
            "exact_match" => "Active", "stale_version" => "Stale", "needs_reverify" => "Reverify", _ => "Outcome"
        };
        return new(entry, catalog.TryGetValue(kindKey, out var kind) ? kind : entry.LocatorKind, T(state));
    }

    string? CurrentFingerprintId() => currentGameProvider?.Invoke().FingerprintId;

    bool updatingOnlyCurrentGame;

    void Reload()
    {
        if (!ready) return;
        try
        {
            string? curFp = CurrentFingerprintId();
            bool hasCurrent = !string.IsNullOrWhiteSpace(curFp);
            OnlyCurrentGameCheck.IsEnabled = hasCurrent;
            if (!hasCurrent && OnlyCurrentGameCheck.IsChecked == true)
            {
                updatingOnlyCurrentGame = true;
                try { OnlyCurrentGameCheck.IsChecked = false; }
                finally { updatingOnlyCurrentGame = false; }
            }

            long? selected = (Records.SelectedItem as Row)?.Data.Id;
            string filter = (string)((ComboBoxItem)Filters.SelectedItem).Tag;
            string kw = RecordSearchBox.Text.Trim();
            string? fpFilter = OnlyCurrentGameCheck.IsChecked == true ? curFp : null;
            var rows = store.ListAllExperiences(filter, PageSize + 1, offset, kw, fpFilter);
            while (offset > 0 && rows.Count == 0)
            {
                offset = Math.Max(0, offset - PageSize);
                rows = store.ListAllExperiences(filter, PageSize + 1, offset, kw, fpFilter);
            }
            var page = rows.Take(PageSize).Select(Present).ToArray();
            Records.ItemsSource = page;
            Records.SelectedItem = page.FirstOrDefault(r => r.Data.Id == selected);
            Previous.IsEnabled = offset > 0;
            Next.IsEnabled = rows.Count > PageSize;
            ShowStatus(page.Length == 0 ? "Empty" : "Range", offset + 1, offset + page.Length);
            UpdateDetails();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            Records.ItemsSource = Array.Empty<Row>();
            Previous.IsEnabled = Next.IsEnabled = false;
            UpdateDetails();
            ShowStatus("Error", ex.Message);
        }
    }

    static bool IsStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or SqliteException or ArgumentException;
    void ShowStatus(string key, params object?[] values) => PanelLanguage.Bind(Status, TextBlock.TextProperty, "Experience." + key, values);

    void UpdateDetails()
    {
        var row = Records.SelectedItem as Row;
        Delete.IsEnabled = row != null;
        if (row == null) { Details.Text = ""; return; }
        var culture = CultureInfo.GetCultureInfo(PanelLanguage.Current.Code);
        string updated = DateTimeOffset.TryParse(row.Data.UpdatedUtc, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var date) ? date.ToLocalTime().ToString("g", culture) : row.Data.UpdatedUtc;
        Details.Text = string.Format(culture, T("Details"), row.Data.Concept, row.Data.Confidence, updated);
    }

    void SelectionChanged(object sender, SelectionChangedEventArgs e) { if (ready) UpdateDetails(); }
    void FilterChanged(object sender, SelectionChangedEventArgs e) { offset = 0; Reload(); }
    void RecordSearch_Changed(object sender, TextChangedEventArgs e) { if (!ready) return; offset = 0; Reload(); }
    void OnlyCurrentGame_Changed(object sender, RoutedEventArgs e) { if (!ready || updatingOnlyCurrentGame) return; offset = 0; Reload(); }
    void PreviousClick(object sender, RoutedEventArgs e) { offset = Math.Max(0, offset - PageSize); Reload(); }
    void NextClick(object sender, RoutedEventArgs e) { offset += PageSize; Reload(); }
    void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PanelLanguage.Code)) return;
        Reload();
        RefreshDiagnostics();
    }

    void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (Records.SelectedItem is not Row row) return;
        try { var removed = store.DeleteExperienceById(row.Data.Id); Reload(); RefreshDiagnostics(); ShowStatus(removed ? "Deleted" : "Gone"); }
        catch (Exception ex) when (IsStorageError(ex)) { ShowStatus("Error", ex.Message); }
    }

    void PurgeClick(object sender, RoutedEventArgs e)
    {
        try { int removed = store.PurgeStaleExperiences(); Reload(); RefreshDiagnostics(); ShowStatus("Purged", removed); }
        catch (Exception ex) when (IsStorageError(ex)) { ShowStatus("Error", ex.Message); }
    }

    string? PickExport()
    {
        var dialog = new SaveFileDialog { Title = T("Export"), Filter = "JSONL (*.jsonl)|*.jsonl",
            DefaultExt = ".jsonl", AddExtension = true, FileName = "experience-feedback.jsonl", OverwritePrompt = true };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    void ExportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (pickExport() is string path) ShowStatus("Exported", store.ExportDesensitizedJsonl(path));
        }
        catch (Exception ex) when (IsStorageError(ex)) { ShowStatus("Error", ex.Message); }
    }
}
