using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class UpdateWindow : Window
{
    readonly string currentVersion;
    readonly string currentDisplayLabel;
    readonly bool offlineMode;
    readonly UpdatePreferencesStore? preferencesStore;
    readonly Action? onPreferencesChanged;
    UpdateCheckResult? latestCheck;
    string? downloadedFilePath;
    CancellationTokenSource? activeCts;
    bool isDownloading;
    bool isStalledOrFailed;
    bool loadingPrefs;

    internal UpdateWindow(
        string currentVersion,
        string currentDisplayLabel,
        UpdateCheckResult? initialCheck = null,
        bool offlineMode = false,
        UpdatePreferencesStore? preferencesStore = null,
        Action? onPreferencesChanged = null)
    {
        this.currentVersion = currentVersion;
        this.currentDisplayLabel = currentDisplayLabel;
        this.offlineMode = offlineMode;
        this.preferencesStore = preferencesStore;
        this.onPreferencesChanged = onPreferencesChanged;
        InitializeComponent();
        loadingPrefs = true;
        try
        {
            var prefs = preferencesStore?.Load() ?? new UpdatePreferences();
            AutoPushCheckBox.IsChecked = prefs.AutoPushEnabled;
        }
        finally { loadingPrefs = false; }

        PanelLanguage.Current.PropertyChanged += OnLanguagePropertyChanged;
        Closed += (_, _) =>
        {
            PanelLanguage.Current.PropertyChanged -= OnLanguagePropertyChanged;
            CancelActiveWork();
        };

        ReleaseUrlBox.Text = initialCheck?.FallbackReleaseUrl ?? ReleaseUpdater.LatestReleasePageUrl();
        if (initialCheck != null)
            ApplyCheckResult(initialCheck);
        else if (offlineMode)
            ApplyOfflinePreview();
        else
            Loaded += async (_, _) => await RunCheckAsync();
    }

    static string T(string key) => PanelLanguage.Current[key];
    static string Fmt(string key, params object[] args) => PanelLanguage.Message(key, args);

    void OnLanguagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PanelLanguage.Code)) return;
        if (latestCheck != null) ApplyCheckResult(latestCheck);
        else if (offlineMode) ApplyOfflinePreview();
    }

    void CancelActiveWork()
    {
        try { activeCts?.Cancel(); } catch { }
        activeCts?.Dispose();
        activeCts = null;
    }

    void ApplyOfflinePreview()
    {
        HeadlineText.Text = T("Update.OfflinePreview");
        VersionSummaryText.Text = Fmt("Update.VersionSummaryCurrent", currentDisplayLabel);
        ReleaseNotesText.Text = T("Update.FallbackHint");
        DownloadStageText.Text = T("Update.IdleReady");
        DownloadDetailText.Text = T("Update.OfflinePreview");
        StartDownloadButton.IsEnabled = false;
        SetFallbackHighlighted(false);
    }

    internal void ApplyCheckResult(UpdateCheckResult result)
    {
        latestCheck = result;
        string url = ReleaseUpdater.IsTrustedReleaseUrl(result.FallbackReleaseUrl)
            ? result.FallbackReleaseUrl
            : ReleaseUpdater.LatestReleasePageUrl();
        ReleaseUrlBox.Text = url;

        if (result.Status == UpdateCheckStatus.UpdateAvailable && result.LatestRelease is { } rel)
        {
            HeadlineText.Text = Fmt("Update.NewVersionFound", rel.TagName);
            string published = rel.PublishedAt is { } dt ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "—";
            string assetSummary = rel.PreferredAsset is { } asset
                ? $"{asset.Name} ({FormatBytes(asset.SizeBytes)})"
                : T("Update.NoAutoAsset");
            VersionSummaryText.Text = Fmt("Update.VersionSummaryDiff", currentDisplayLabel, rel.TagName, published, assetSummary);
            ReleaseNotesText.Text = string.IsNullOrWhiteSpace(rel.ReleaseNotes) ? T("Update.NoNotes") : rel.ReleaseNotes;
            StartDownloadButton.IsEnabled = rel.PreferredAsset != null && !isDownloading;
            DownloadStageText.Text = rel.PreferredAsset != null ? T("Update.ReadyToDownload") : T("Update.NoAutoAsset");
            DownloadDetailText.Text = rel.PreferredAsset != null
                ? Fmt("Update.AssetReadyDetail", rel.PreferredAsset.Name, FormatBytes(rel.PreferredAsset.SizeBytes))
                : T("Update.FallbackStallHint");
            Snooze24hButton.Visibility = Visibility.Visible;
            SkipVersionButton.Visibility = Visibility.Visible;
            SetFallbackHighlighted(rel.PreferredAsset == null);
            return;
        }

        StartDownloadButton.IsEnabled = false;
        Snooze24hButton.Visibility = Visibility.Collapsed;
        SkipVersionButton.Visibility = Visibility.Collapsed;
        if (result.Status == UpdateCheckStatus.UpToDate)
        {
            HeadlineText.Text = T("Update.AlreadyLatest");
            string latestTag = result.LatestRelease?.TagName ?? currentVersion;
            VersionSummaryText.Text = Fmt("Update.VersionSummaryLatest", currentDisplayLabel, latestTag);
            ReleaseNotesText.Text = string.IsNullOrWhiteSpace(result.LatestRelease?.ReleaseNotes)
                ? T("Update.AlreadyLatestDetail")
                : result.LatestRelease!.ReleaseNotes;
            DownloadStageText.Text = T("Update.AlreadyLatest");
            DownloadDetailText.Text = "";
            SetFallbackHighlighted(false);
        }
        else if (result.Status == UpdateCheckStatus.NotPublished)
        {
            HeadlineText.Text = T("Update.NotPublished");
            VersionSummaryText.Text = Fmt("Update.VersionSummaryCurrent", currentDisplayLabel);
            ReleaseNotesText.Text = T("Update.NotPublishedDetail");
            DownloadStageText.Text = T("Update.NotPublished");
            DownloadDetailText.Text = result.ErrorMessage ?? "";
            SetFallbackHighlighted(true);
        }
        else if (result.Status == UpdateCheckStatus.RateLimited)
        {
            HeadlineText.Text = T("Update.RateLimited");
            VersionSummaryText.Text = Fmt("Update.VersionSummaryCurrent", currentDisplayLabel);
            ReleaseNotesText.Text = T("Update.FallbackStallHint");
            DownloadStageText.Text = T("Update.RateLimited");
            DownloadDetailText.Text = result.ErrorMessage ?? "";
            SetFallbackHighlighted(true);
        }
        else
        {
            HeadlineText.Text = T("Update.CheckFailed");
            VersionSummaryText.Text = Fmt("Update.VersionSummaryCurrent", currentDisplayLabel);
            ReleaseNotesText.Text = T("Update.FallbackStallHint");
            DownloadStageText.Text = T("Update.CheckFailed");
            DownloadDetailText.Text = result.ErrorMessage ?? "";
            SetFallbackHighlighted(true);
        }
    }

    internal void SetFallbackHighlighted(bool highlight)
    {
        isStalledOrFailed = highlight;
        FallbackReleaseCard.SetResourceReference(Border.BackgroundProperty, highlight ? "ThemeWarnSurface" : "ThemeRaised");
        FallbackReleaseCard.SetResourceReference(Border.BorderBrushProperty, highlight ? "ThemeWarn" : "ThemeLine");
        FallbackNoticeText.Text = highlight ? T("Update.FallbackStallHint") : T("Update.FallbackHint");
        FallbackNoticeText.FontWeight = highlight ? FontWeights.SemiBold : FontWeights.Normal;
    }

    async Task RunCheckAsync()
    {
        if (offlineMode) { ApplyOfflinePreview(); return; }
        CancelActiveWork();
        activeCts = new CancellationTokenSource();
        RecheckButton.IsEnabled = false;
        StartDownloadButton.IsEnabled = false;
        HeadlineText.Text = T("Update.Checking");
        VersionSummaryText.Text = Fmt("Update.VersionSummaryCurrent", currentDisplayLabel);
        DownloadProgressBar.IsIndeterminate = true;
        DownloadPercentText.Text = "…";
        DownloadStageText.Text = T("Update.Checking");
        try
        {
            var result = await ReleaseUpdater.CheckForUpdatesAsync(
                currentVersion,
                ct: activeCts.Token,
                cachePath: offlineMode ? null : ReleaseUpdater.DefaultUpdateCachePath);
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 0;
            DownloadPercentText.Text = "0%";
            ApplyCheckResult(result);
        }
        catch (OperationCanceledException) { }
        finally
        {
            RecheckButton.IsEnabled = true;
            DownloadProgressBar.IsIndeterminate = false;
        }
    }

    async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        if (isDownloading) return;
        await RunCheckAsync();
    }

    async void StartDownload_Click(object sender, RoutedEventArgs e)
    {
        if (isDownloading || offlineMode) return;
        if (latestCheck?.LatestRelease is not { PreferredAsset: not null } release)
        {
            SetFallbackHighlighted(true);
            return;
        }

        CancelActiveWork();
        activeCts = new CancellationTokenSource();
        isDownloading = true;
        downloadedFilePath = null;
        StartDownloadButton.IsEnabled = false;
        RecheckButton.IsEnabled = false;
        CancelDownloadButton.Visibility = Visibility.Visible;
        LaunchInstallerButton.Visibility = Visibility.Collapsed;
        OpenFolderButton.Visibility = Visibility.Collapsed;
        DownloadProgressBar.IsIndeterminate = true;
        DownloadProgressBar.Value = 0;
        DownloadPercentText.Text = "0%";
        DownloadStageText.Text = T("Update.StageConnecting");
        DownloadDetailText.Text = release.PreferredAsset.Name;
        SetFallbackHighlighted(false);

        string updatesRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CheatL", "updates");

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (p.StageKey == "connecting" || p.Percent == null)
            {
                DownloadProgressBar.IsIndeterminate = true;
                DownloadPercentText.Text = "…";
            }
            else
            {
                DownloadProgressBar.IsIndeterminate = false;
                DownloadProgressBar.Value = p.Percent.Value;
                DownloadPercentText.Text = $"{p.Percent.Value:F1}%";
            }

            if (p.IsStalled)
            {
                DownloadStageText.Text = Fmt("Update.StageStalled", (int)Math.Max(1, p.StallDuration.TotalSeconds));
                SetFallbackHighlighted(true);
            }
            else if (p.StageKey == "verifying")
            {
                DownloadProgressBar.IsIndeterminate = true;
                DownloadStageText.Text = T("Update.StageVerifying");
            }
            else if (p.StageKey == "completed")
            {
                DownloadProgressBar.IsIndeterminate = false;
                DownloadProgressBar.Value = 100;
                DownloadPercentText.Text = "100%";
                DownloadStageText.Text = T("Update.StageCompleted");
            }
            else if (p.StageKey == "resuming")
            {
                DownloadStageText.Text = T("Update.StageResuming");
                if (isStalledOrFailed) SetFallbackHighlighted(false);
            }
            else if (p.StageKey == "downloading")
            {
                DownloadStageText.Text = T("Update.StageDownloading");
                if (isStalledOrFailed) SetFallbackHighlighted(false);
            }

            string totalText = p.TotalBytes is > 0 ? FormatBytes(p.TotalBytes.Value) : "?";
            string speedText = p.BytesPerSecond >= 1 ? $"{FormatBytes((long)p.BytesPerSecond)}/s" : "0 B/s";
            DownloadDetailText.Text = Fmt("Update.ProgressDetail", FormatBytes(p.BytesReceived), totalText, speedText);
        });

        try
        {
            var result = await ReleaseUpdater.DownloadReleaseAsync(release, updatesRoot, progress, ct: activeCts.Token);
            DownloadProgressBar.IsIndeterminate = false;
            if (result.Succeeded && !string.IsNullOrWhiteSpace(result.LocalFilePath))
            {
                downloadedFilePath = result.LocalFilePath;
                DownloadProgressBar.Value = 100;
                DownloadPercentText.Text = "100%";
                DownloadStageText.Text = result.VerifiedSha256
                    ? T("Update.CompletedVerified")
                    : T("Update.CompletedUnverified");
                DownloadDetailText.Text = result.LocalFilePath;
                bool isExe = result.LocalFilePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                LaunchInstallerButton.Content = isExe ? T("Update.LaunchAndClose") : T("Update.LaunchInstaller");
                LaunchInstallerButton.Visibility = Visibility.Visible;
                OpenFolderButton.Visibility = Visibility.Visible;
                SetFallbackHighlighted(false);
            }
            else if (result.Cancelled)
            {
                DownloadStageText.Text = T("Update.Cancelled");
                DownloadDetailText.Text = "";
                StartDownloadButton.IsEnabled = true;
            }
            else
            {
                DownloadStageText.Text = result.WasStalled ? T("Update.DownloadStalled") : T("Update.DownloadFailed");
                DownloadDetailText.Text = result.ErrorMessage ?? "";
                StartDownloadButton.IsEnabled = true;
                SetFallbackHighlighted(true);
            }
        }
        finally
        {
            isDownloading = false;
            RecheckButton.IsEnabled = true;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
        }
    }

    void CancelDownload_Click(object sender, RoutedEventArgs e)
    {
        CancelActiveWork();
    }

    void LaunchInstaller_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(downloadedFilePath) || !File.Exists(downloadedFilePath)) return;
        try
        {
            if (downloadedFilePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string args = ReleaseUpdater.BuildSilentInstallerArguments();
                Process.Start(new ProcessStartInfo(downloadedFilePath, args) { UseShellExecute = true });
                if (!offlineMode)
                    Application.Current?.Shutdown();
            }
            else if (downloadedFilePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && ReleaseUpdater.IsPortableInstallation())
            {
                var plan = ReleaseUpdater.PreparePortableUpdateStaging(
                    downloadedFilePath,
                    AppContext.BaseDirectory,
                    latestCheck?.LatestRelease?.Version.ToString() ?? "next",
                    Environment.ProcessId);
                if (!plan.Succeeded)
                {
                    DownloadDetailText.Text = plan.ErrorMessage ?? "";
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{downloadedFilePath}\"") { UseShellExecute = true });
                    return;
                }
                if (!offlineMode)
                {
                    Process.Start(new ProcessStartInfo("powershell.exe",
                        $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{plan.SwapScriptPath}\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    Application.Current?.Shutdown();
                }
            }
            else
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{downloadedFilePath}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            DownloadDetailText.Text = ex.Message;
            SetFallbackHighlighted(true);
        }
    }

    void AutoPushCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingPrefs || offlineMode || preferencesStore == null) return;
        try
        {
            var prefs = preferencesStore.Load();
            preferencesStore.Save(prefs with { AutoPushEnabled = AutoPushCheckBox.IsChecked == true });
            onPreferencesChanged?.Invoke();
        }
        catch { }
    }

    void Snooze24h_Click(object sender, RoutedEventArgs e)
    {
        if (!offlineMode && preferencesStore != null)
        {
            try
            {
                var prefs = preferencesStore.Load();
                preferencesStore.Save(prefs with { SnoozeUntilUtc = DateTimeOffset.UtcNow.AddHours(24) });
                onPreferencesChanged?.Invoke();
            }
            catch { }
        }
        Close();
    }

    void SkipVersion_Click(object sender, RoutedEventArgs e)
    {
        if (!offlineMode && preferencesStore != null && latestCheck?.LatestRelease is { } rel)
        {
            try
            {
                var prefs = preferencesStore.Load();
                preferencesStore.Save(prefs with { SkippedTag = rel.TagName, SnoozeUntilUtc = null });
                onPreferencesChanged?.Invoke();
            }
            catch { }
        }
        Close();
    }

    void BaiduMirror_Click(object sender, RoutedEventArgs e) => OpenNetdiskMirror(LocalModelImporter.BaiduNetdiskUrl, LocalModelImporter.BaiduNetdiskCode);

    void QuarkMirror_Click(object sender, RoutedEventArgs e) => OpenNetdiskMirror(LocalModelImporter.QuarkNetdiskUrl, LocalModelImporter.QuarkNetdiskCode);

    void OpenNetdiskMirror(string url, string extractCode)
    {
        try { Clipboard.SetText(extractCode); } catch { }
        DownloadDetailText.Text = Fmt("Update.MirrorCodeCopied", extractCode);
        if (offlineMode) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { DownloadDetailText.Text = ex.Message; }
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(downloadedFilePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(downloadedFilePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{downloadedFilePath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    void OpenReleasePage_Click(object sender, RoutedEventArgs e)
    {
        string url = ReleaseUrlBox.Text.Trim();
        if (!ReleaseUpdater.IsTrustedReleaseUrl(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { DownloadDetailText.Text = ex.Message; }
    }

    void CopyReleaseUrl_Click(object sender, RoutedEventArgs e)
    {
        string url = ReleaseUrlBox.Text.Trim();
        if (string.IsNullOrEmpty(url)) return;
        try
        {
            Clipboard.SetText(url);
            CopyReleaseUrlButton.Content = T("Update.CopiedUrl");
        }
        catch { }
    }

    void Close_Click(object sender, RoutedEventArgs e)
    {
        CancelActiveWork();
        Close();
    }

    static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
