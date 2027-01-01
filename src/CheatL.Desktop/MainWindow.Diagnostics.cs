using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using CheatL.Assistant;
using CheatL.Core;
using CheatL.Core.Diagnostics;
using Microsoft.Win32;

namespace CheatL.Desktop;
public partial class MainWindow
{
    readonly EngineDiagnostics engineDiagnostics = new();
    static readonly HashSet<string> DiagnosticAlertKinds = new(StringComparer.Ordinal)
    {
        "write_rejected", "write_unconfirmed", "readback_mismatch", "field_unavailable", "type_changed",
        "lock_stopped", "lock_waiting", "lock_verifying", "snapshot_incomplete", "item_rejected",
        "item_result_missing", "item_unconfirmed", "field_binding_changed"
    };
    sealed record DiagnosticRow(EngineDiagnosticEvent Event)
    {
        public string Time => Event.AtUtc.ToLocalTime().ToString("HH:mm:ss.fff");
        public string Field => Event.Field;
        public string Before => Event.Before ?? "—";
        public string Target => Event.Target ?? "—";
        public string Observed => Event.Observed ?? "—";
        public string Message => Event.Message;
        public string Verification => DiagnosticEvidence.ShortSummary(Event.Verification);
        public string Details => Event.Message+"\n"+DiagnosticEvidence.Summary(Event.Verification)+(Event.Meaning==null?"":"\n"+FeatureVocabulary.Details(Event.Meaning));
    }
    void DisplayDiagnostics()
    {
        DisplayDiagnosticRows();
        EngineDiagnosticSummary.Text = engineDiagnostics.Summary;
    }

    void DiagnosticFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (EngineDiagnosticRows != null) DisplayDiagnosticRows();
    }

    void DisplayDiagnosticRows()
    {
        string keyword = DiagnosticKeyword.Text.Trim();
        bool alertsOnly = DiagnosticKind.SelectedIndex == 1;
        EngineDiagnosticRows.ItemsSource = engineDiagnostics.Events.Reverse()
            .Where(entry => !alertsOnly || IsExportAlert(entry)
                || entry.Kind is "later_sample_changed" or "write_result_missing" or "lock_pulse_skipped")
            .Select(entry => new DiagnosticRow(entry))
            .Where(row => keyword.Length == 0 || row.Field.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || row.Message.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || row.Verification.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || row.Event.Kind.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    static bool IsExportAlert(EngineDiagnosticEvent entry) => DiagnosticAlertKinds.Contains(entry.Kind)
        || (entry.Kind is "lock_enabled" or "lock_resumed" && entry.Message.Contains("硬件", StringComparison.Ordinal));

    AntiCheatEvidenceLevel supportProtection = AntiCheatEvidenceLevel.Unavailable;

    OfflineSupportChecks OfflineSupport()
    {
        // Fixtures never inspect the host installation or call a service.
        if (trainerOffline) return new(false, 0, false, null, AntiCheatEvidenceLevel.Unavailable);
        PriorsPackStatus? pack = null;
        bool? ollama = null;
        try { pack = OptionalPriorsPackInstaller.InspectInstalled(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        try { ollama = LocalModelImporter.FindLocalOllamaExecutable() != null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new(File.Exists(Path.Combine(AppContext.BaseDirectory, "engine", "CheatL.GodotProbe.exe")),
            pack?.InstalledCatalogCount, pack?.IsCompleteFourDb == true, ollama, supportProtection);
    }

    internal static string SupportSummary(OfflineSupportChecks checks) =>
        string.Join(Environment.NewLine, checks.Results.Select((finding, i) =>
            $"{i + 1}. {PanelLanguage.Current["Support." + finding]}"));

    // A short copy never includes logs, labels, process names or arbitrary user text.
    // The full diagnostic archive still requires review of its exact bytes.
    internal string CopySupportSummary(Action<string> copy)
    {
        string summary = SupportSummary(OfflineSupport());
        string status;
        try { copy(summary); status = "Support.Copied"; }
        catch (ExternalException) { status = "Support.Manual"; }
        return PanelLanguage.Current[status] + Environment.NewLine + summary;
    }

    void SupportSummary_Click(object sender, RoutedEventArgs e)
    {
        SupportResult.Text = CopySupportSummary(Clipboard.SetText);
        SupportResult.Visibility = Visibility.Visible;
        SupportResult.ScrollToHome();
    }

    void InitializeDiagnosticSharing()
    {
        HelpGuide.CopyRequested += (_, _) => CopyDiagnosticSummary();
        HelpGuide.ExportRequested += (_, _) => ExportDiagnosticBundle();
    }

    (DiagnosticBundleExporter Exporter, DiagnosticBundleInput Input) PublicDiagnosticInput()
    {
        var assembly = typeof(MainWindow).Assembly;
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString() ?? "未知";
        var report = engineDiagnostics.Export(version, applicationBuildId);
        var codes = report.Events.ToDictionary(entry => entry.Sequence, entry => entry.Code);
        // Feed the unmodified message to the public redactor so a partial legacy substitution
        // cannot hide a sensitive key while leaving the rest of its value behind.
        var alerts = engineDiagnostics.Events.Where(IsExportAlert)
            .TakeLast(15).Select(entry => new
            {
                kind = entry.Kind, code = codes.GetValueOrDefault(entry.Sequence, ""), message = entry.Message
            }).ToArray();
        string? build = report.ApplicationBuildId;
        string product = build is { Length: >= 8 } ? $"{version} · {build[..8]}" : version;
        string engine = string.IsNullOrWhiteSpace(report.Engine) ? "尚无引擎观察" : report.Engine;
        string priorStatus = trainerRankingPriors switch
        {
            null => "未读取",
            { Status: L0PriorStatus.Available } => "可用",
            _ => "不可用"
        };
        var context = report.Context;
        var installation = CurrentStaticEngine;
        string probe = JsonSerializer.Serialize(new
        {
            schema = report.SchemaVersion,
            vocabulary_version = report.VocabularyVersion,
            engine,
            snapshot_complete = context?.Complete,
            watch_only = context?.WatchOnly,
            dropped_events = report.DroppedEvents,
            static_engine = installation == null ? null : new
            {
                kind = installation.Kind.ToString(),
                metadata_version = installation.MetadataVersion,
                types = installation.TypeCount,
                candidates = installation.CandidateCount,
                major = installation.Major,
                minor = installation.Minor,
                patch = installation.Patch,
                io_store = installation.UsesIoStore,
                version_conflict = installation.VersionConflict
            },
            alerts
        });
        var privacy = new PrivacyContext(Environment.UserName, Environment.MachineName,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var support = OfflineSupport();
        return (new(new(privacy)), new(product, Environment.OSVersion.VersionString, engine,
            trainerRankingPriors?.CatalogVersion ?? "未知", priorStatus,
            alerts.Select(entry => $"{entry.code} · {entry.message}").ToArray(), probe) { Support = support, SupportGuidance = SupportSummary(support) });
    }

    void CopyDiagnostics_Click(object sender, RoutedEventArgs e) => CopyDiagnosticSummary();
    void ExportDiagnostics_Click(object sender, RoutedEventArgs e) => ExportDiagnosticBundle();

    void CopyDiagnosticSummary() => ShareDiagnostics(export: false);
    void ExportDiagnosticBundle() => ShareDiagnostics(export: true);

    void ShareDiagnostics(bool export) => ShareDiagnostics(export,
        preview => new DiagnosticPreviewWindow(preview, export) { Owner = this }.ShowDialog() == true,
        Clipboard.SetText, SaveDiagnosticZip);

    void ShareDiagnostics(bool export, Func<DiagnosticBundlePreview, bool> review, Action<string> copy, Func<byte[], bool> save)
    {
        try
        {
            var (exporter, input) = PublicDiagnosticInput();
            var preview = exporter.CreatePreview(input);
            if (!review(preview)) return;
            if (export)
            {
                if (save(exporter.ExportPreviewZip(preview))) SetDiagnosticFeedback(PanelLanguage.Current["Support.Saved"]);
            }
            else
            {
                copy(preview.Summary);
                SetDiagnosticFeedback(PanelLanguage.Current["Support.Copied"]);
            }
        }
        catch (ExternalException) { SetDiagnosticFeedback(PanelLanguage.Current["Support.Retry"]); }
        catch (InvalidDataException error) { SetDiagnosticFeedback(error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { SetDiagnosticFeedback(PanelLanguage.Current["Support.NoWrite"]); }
    }

    bool SaveDiagnosticZip(byte[] bundle)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "脱敏诊断包 (*.zip)|*.zip",
            DefaultExt = ".zip",
            FileName = "TTC-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip"
        };
        if (dialog.ShowDialog(this) != true) return false;
        File.WriteAllBytes(dialog.FileName, bundle);
        return true;
    }

    void SetDiagnosticFeedback(string message)
    {
        HelpGuide.SetDiagnosticStatus(message);
        EngineDiagnosticSummary.Text = message;
    }
}
