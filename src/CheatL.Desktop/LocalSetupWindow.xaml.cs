// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.IO;
using System.Windows;
using CheatL.Assistant;
using CheatL.Core;
using Microsoft.Win32;

namespace CheatL.Desktop;

public partial class LocalSetupWindow : Window
{
    readonly Func<Task> onStateChanged;
    readonly Func<Task<bool>> ensureOllamaRunning;
    readonly Func<LocalTierPresentation> getCurrentTiers;
    CancellationTokenSource? importCts;
    IReadOnlyList<DiscoveredLocalGguf> detectedModels = [];
    string? detectedPriorsPath;
    bool busy;
    bool closed;

    internal LocalSetupWindow(
        Func<LocalTierPresentation> getCurrentTiers,
        Func<Task<bool>> ensureOllamaRunning,
        Func<Task> onStateChanged)
    {
        this.getCurrentTiers = getCurrentTiers;
        this.ensureOllamaRunning = ensureOllamaRunning;
        this.onStateChanged = onStateChanged;
        InitializeComponent();
        var text = PanelLanguage.Current;
        TierCombo.Items.Add(text["Tier.Small"]);
        TierCombo.Items.Add(text["Tier.Large"]);
        TierCombo.SelectedIndex = 0;
        RefreshStatus();
        Loaded += async (_, _) => await ScanLocalDownloadsAsync(userInitiated: false);
        Closed += (_, _) =>
        {
            closed = true;
            importCts?.Cancel();
        };
    }

    internal void RefreshStatus()
    {
        var text = PanelLanguage.Current;
        string? ollamaExe = LocalModelImporter.FindLocalOllamaExecutable();
        OllamaStatusText.Text = string.IsNullOrEmpty(ollamaExe)
            ? text["Setup.OllamaMissing"]
            : PanelLanguage.Message("Setup.OllamaFound", ollamaExe);

        var tiers = getCurrentTiers();
        ModelStatusText.Text = PanelLanguage.Message(
            "Setup.ModelStatus",
            text[tiers.Status(LocalAiTier.Light3B)],
            text[tiers.Status(LocalAiTier.Enhanced7B)]);

        var priors = OptionalPriorsPackInstaller.InspectInstalled();
        PriorsStatusText.Text = priors.InstalledCatalogCount > 0
            ? PanelLanguage.Message("Setup.PriorsInstalled", priors.InstalledCatalogCount, priors.FieldRuleCount, priors.ActiveDirectory)
            : text["Setup.PriorsClean"];
        RemovePriorsButton.IsEnabled = !busy && priors.InstalledCatalogCount > 0;
        UpdateDetectedBanners();
    }

    void UpdateDetectedBanners()
    {
        var text = PanelLanguage.Current;
        if (detectedModels.Count > 0)
        {
            string summary = string.Join(" · ", detectedModels.Select(m =>
            {
                string tierLabel = m.Tier == LocalAiTier.Enhanced7B ? "7B" : "3B";
                string folder = Path.GetFileName(Path.GetDirectoryName(m.FullPath) ?? "") ?? "";
                return string.IsNullOrEmpty(folder) ? $"{tierLabel}: {m.FileName}" : $"{tierLabel}: {m.FileName} ({folder})";
            }));
            DetectedModelsText.Text = PanelLanguage.Message("Setup.DetectedModelsFound", summary);
            DetectedModelsBanner.Visibility = Visibility.Visible;
            ImportDetectedModelsButton.IsEnabled = !busy;
        }
        else
        {
            DetectedModelsBanner.Visibility = Visibility.Collapsed;
        }

        var priors = OptionalPriorsPackInstaller.InspectInstalled();
        if (!string.IsNullOrEmpty(detectedPriorsPath) && priors.InstalledCatalogCount == 0)
        {
            DetectedPriorsText.Text = PanelLanguage.Message("Setup.DetectedPriorsFound", Path.GetFileName(detectedPriorsPath));
            DetectedPriorsBanner.Visibility = Visibility.Visible;
            ImportDetectedPriorsButton.IsEnabled = !busy;
        }
        else
        {
            DetectedPriorsBanner.Visibility = Visibility.Collapsed;
        }
    }

    void SetBusy(bool value)
    {
        busy = value;
        ImportGgufButton.IsEnabled = !value;
        ScanLocalModelsButton.IsEnabled = !value;
        ImportDetectedModelsButton.IsEnabled = !value && detectedModels.Count > 0;
        ImportPriorsButton.IsEnabled = !value;
        ImportDetectedPriorsButton.IsEnabled = !value && !string.IsNullOrEmpty(detectedPriorsPath);
        TierCombo.IsEnabled = !value;
        RemovePriorsButton.IsEnabled = !value && OptionalPriorsPackInstaller.InspectInstalled().InstalledCatalogCount > 0;
    }

    async Task ScanLocalDownloadsAsync(bool userInitiated)
    {
        if (closed) return;
        try
        {
            var (bestModels, bestPriors) = await Task.Run(() =>
            {
                var allModels = LocalModelImporter.ScanLocalGgufCandidates();
                var selected = LocalModelImporter.SelectBestPerTier(allModels);
                var priors = LocalModelImporter.ScanLocalPriorsCandidates();
                return (selected, priors.FirstOrDefault());
            });
            if (closed) return;
            detectedModels = bestModels;
            detectedPriorsPath = bestPriors;
            UpdateDetectedBanners();
            if (userInitiated)
            {
                FeedbackText.Text = detectedModels.Count > 0
                    ? DetectedModelsText.Text
                    : PanelLanguage.Current["Setup.DetectedModelsNone"];
            }
        }
        catch
        {
            if (userInitiated && !closed)
                FeedbackText.Text = PanelLanguage.Current["Setup.DetectedModelsNone"];
        }
    }

    void CopyWinget_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(LocalModelImporter.WingetInstallCommand);
            FeedbackText.Text = PanelLanguage.Message("Setup.CopiedWinget", LocalModelImporter.WingetInstallCommand);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            FeedbackText.Text = LocalModelImporter.WingetInstallCommand;
        }
    }

    void OpenDownload_Click(object sender, RoutedEventArgs e) =>
        OpenExternalUrl(LocalModelImporter.OfficialDownloadUrl, "Setup.OpenedDownload");

    LocalAiTier SelectedModelTier() => TierCombo.SelectedIndex == 1 ? LocalAiTier.Enhanced7B : LocalAiTier.Light3B;

    void OpenExternalUrl(string url, string messageKey)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            FeedbackText.Text = PanelLanguage.Message(messageKey, url);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            FeedbackText.Text = url;
        }
    }

    void OpenModelScope_Click(object sender, RoutedEventArgs e) =>
        OpenExternalUrl(LocalModelImporter.OfficialModelHubUrl(SelectedModelTier(), preferModelScope: true), "Setup.OpenedModelHub");

    void OpenHuggingFace_Click(object sender, RoutedEventArgs e) =>
        OpenExternalUrl(LocalModelImporter.OfficialModelHubUrl(SelectedModelTier(), preferModelScope: false), "Setup.OpenedModelHub");

    void OpenBaiduNetdisk_Click(object sender, RoutedEventArgs e) =>
        OpenExternalUrl(LocalModelImporter.BaiduNetdiskUrl, "Setup.OpenedModelHub");

    void OpenQuarkNetdisk_Click(object sender, RoutedEventArgs e) =>
        OpenExternalUrl(LocalModelImporter.QuarkNetdiskUrl, "Setup.OpenedModelHub");

    void OpenPriorsRelease_Click(object sender, RoutedEventArgs e)
    {
        string url = ReleaseUpdater.LatestReleasePageUrl();
        if (!ReleaseUpdater.IsTrustedReleaseUrl(url)) return;
        OpenExternalUrl(url, "Setup.OpenedDownload");
    }

    async void ScanLocalModels_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        await ScanLocalDownloadsAsync(userInitiated: true);
    }

    async void ImportDetectedModels_Click(object sender, RoutedEventArgs e)
    {
        if (busy || detectedModels.Count == 0) return;
        await ImportGgufFilesAsync(detectedModels.Select(m => m.FullPath).ToArray(), honorComboWhenAmbiguous: false);
    }

    async void ImportGguf_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var text = PanelLanguage.Current;
        var picker = new OpenFileDialog
        {
            Filter = "GGUF Model (*.gguf)|*.gguf",
            CheckFileExists = true,
            Multiselect = true,
            Title = text["Setup.ImportGguf"]
        };
        if (picker.ShowDialog(this) != true || picker.FileNames.Length == 0) return;
        await ImportGgufFilesAsync(picker.FileNames, honorComboWhenAmbiguous: picker.FileNames.Length == 1);
    }

    async Task ImportGgufFilesAsync(string[] filePaths, bool honorComboWhenAmbiguous)
    {
        if (busy || filePaths.Length == 0) return;
        var text = PanelLanguage.Current;
        var plans = new List<(string FilePath, LocalAiTier Tier, string Tag)>();
        var seenTiers = new HashSet<LocalAiTier>();

        foreach (string path in filePaths)
        {
            var inspect = LocalModelImporter.InspectGguf(path);
            if (!inspect.IsValid)
            {
                FeedbackText.Text = PanelLanguage.Message("Setup.ImportFailed", $"{Path.GetFileName(path)}: {inspect.Detail}");
                return;
            }
            var requested = honorComboWhenAmbiguous ? SelectedModelTier() : inspect.InferredTier;
            var (effectiveTier, adjusted) = LocalModelImporter.ResolveImportTier(inspect, requested);
            if (adjusted && filePaths.Length == 1)
                TierCombo.SelectedIndex = effectiveTier == LocalAiTier.Enhanced7B ? 1 : 0;
            if (seenTiers.Add(effectiveTier))
                plans.Add((inspect.FullPath, effectiveTier, LocalModelImporter.CanonicalTagForTier(effectiveTier)));
        }

        if (plans.Count == 0) return;

        SetBusy(true);
        importCts?.Dispose();
        importCts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        try
        {
            bool running = await ensureOllamaRunning();
            if (!running)
            {
                FeedbackText.Text = text["Setup.OllamaMissing"];
                return;
            }

            var importedTags = new List<string>(plans.Count);
            for (int i = 0; i < plans.Count; i++)
            {
                var (filePath, tier, tag) = plans[i];
                FeedbackText.Text = plans.Count > 1
                    ? PanelLanguage.Message("Setup.ImportingBatch", i + 1, plans.Count, tag)
                    : PanelLanguage.Message("Setup.ImportingModel", tag);

                var result = await LocalModelImporter.ImportGgufAsync(
                    filePath,
                    tier,
                    onProgress: line => Dispatcher.BeginInvoke(() => FeedbackText.Text = line),
                    cancellationToken: importCts.Token);

                if (!result.Succeeded)
                {
                    FeedbackText.Text = PanelLanguage.Message("Setup.ImportFailed", result.Detail);
                    return;
                }
                importedTags.Add(result.ModelTag);
            }

            await onStateChanged();
            RefreshStatus();
            FeedbackText.Text = importedTags.Count > 1
                ? PanelLanguage.Message("Setup.ImportBatchDone", string.Join(" / ", importedTags))
                : PanelLanguage.Message("Setup.ImportDone", importedTags[0]);
        }
        finally
        {
            SetBusy(false);
        }
    }

    async void ImportDetectedPriors_Click(object sender, RoutedEventArgs e)
    {
        if (busy || string.IsNullOrEmpty(detectedPriorsPath)) return;
        await InstallPriorsFileAsync(detectedPriorsPath);
    }

    async void ImportPriors_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var text = PanelLanguage.Current;
        var picker = new OpenFileDialog
        {
            Filter = "TTC Optional Priors Pack (*.zip)|*.zip",
            CheckFileExists = true,
            Multiselect = false,
            Title = text["Setup.ImportPriors"]
        };
        if (picker.ShowDialog(this) != true) return;
        await InstallPriorsFileAsync(picker.FileName);
    }

    async Task InstallPriorsFileAsync(string zipPath)
    {
        if (busy) return;
        SetBusy(true);
        FeedbackText.Text = PanelLanguage.Current["Setup.ImportingPriors"];
        try
        {
            var result = await Task.Run(() => OptionalPriorsPackInstaller.InstallFromZip(zipPath));
            if (result.Succeeded)
            {
                await onStateChanged();
                RefreshStatus();
                FeedbackText.Text = PanelLanguage.Message("Setup.PriorsDone", result.CatalogCount, result.TotalFieldRules);
            }
            else
            {
                FeedbackText.Text = PanelLanguage.Message("Setup.ImportFailed", result.Detail);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    async void RemovePriors_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        SetBusy(true);
        try
        {
            var result = await Task.Run(() => OptionalPriorsPackInstaller.RemoveInstalledPriors());
            await onStateChanged();
            RefreshStatus();
            FeedbackText.Text = result.Succeeded
                ? PanelLanguage.Current["Setup.PriorsRemoved"]
                : PanelLanguage.Message("Setup.ImportFailed", result.Detail);
        }
        finally
        {
            SetBusy(false);
        }
    }

    void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!busy && e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] files
            && files.Any(f => f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }
    }

    async void Window_Drop(object sender, DragEventArgs e)
    {
        if (busy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0) return;

        string[] ggufs = dropped.Where(f => f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (ggufs.Length > 0)
        {
            await ImportGgufFilesAsync(ggufs, honorComboWhenAmbiguous: ggufs.Length == 1);
            return;
        }
        string? zip = dropped.FirstOrDefault(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(zip))
            await InstallPriorsFileAsync(zip);
    }
}
