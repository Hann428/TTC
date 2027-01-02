using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    readonly UpdatePreferencesStore updatePrefsStore = new();
    UpdateCheckResult? latestUpdateCheck;
    UpdateWindow? updateWindow;
    DispatcherTimer? periodicUpdateTimer;
    bool updateBannerDismissed;

    async Task CheckForUpdateSilentlyAsync()
    {
        if (closing || trainerOffline) return;
        EnsurePeriodicUpdateTimer();
        try
        {
            await Task.Delay(1500);
            await RunBackgroundUpdateCheckAsync();
        }
        catch
        {
            // Silent background failure; manual check gives full status & fallback URL.
        }
    }

    void EnsurePeriodicUpdateTimer()
    {
        if (periodicUpdateTimer != null || trainerOffline) return;
        periodicUpdateTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromHours(6)
        };
        periodicUpdateTimer.Tick += async (_, _) =>
        {
            if (closing || trainerOffline) { periodicUpdateTimer?.Stop(); return; }
            await RunBackgroundUpdateCheckAsync();
        };
        periodicUpdateTimer.Start();
    }

    async Task RunBackgroundUpdateCheckAsync()
    {
        if (closing || trainerOffline) return;
        var prefs = updatePrefsStore.Load();
        if (!prefs.AutoPushEnabled) return;
        try
        {
            var result = await ReleaseUpdater.CheckForUpdatesAsync(
                ProductVersion,
                cachePath: ReleaseUpdater.DefaultUpdateCachePath);
            if (closing) return;
            await Dispatcher.InvokeAsync(() => ApplyMainUpdateStatus(result, allowAutoPush: true));
        }
        catch
        {
            // Background failure stays silent; manual check exposes full details & mirror fallback.
        }
    }

    internal void ApplyMainUpdateStatus(UpdateCheckResult result, bool allowAutoPush = false)
    {
        latestUpdateCheck = result;
        var prefs = trainerOffline ? new UpdatePreferences() : updatePrefsStore.Load();
        var nowUtc = DateTimeOffset.UtcNow;

        if (result.Status == UpdateCheckStatus.UpdateAvailable && result.LatestRelease is { } rel)
        {
            BtnCheckUpdate.Content = PanelLanguage.Message("Update.AvailableShort", rel.TagName);
            BtnCheckUpdate.SetResourceReference(BackgroundProperty, "ThemeAccentFill");
            BtnCheckUpdate.SetResourceReference(ForegroundProperty, "ThemeAccentOn");
            BtnCheckUpdate.BorderThickness = new Thickness(0);
            BtnCheckUpdate.FontWeight = FontWeights.SemiBold;

            UpdateBannerText.Text = PanelLanguage.Message("Update.BannerMessage", rel.TagName, BuildLabel.Text);
            bool showBanner = trainerOffline || UpdatePreferencesStore.ShouldShowBanner(result, prefs, nowUtc);
            UpdateAvailableBanner.Visibility = (!updateBannerDismissed && showBanner) ? Visibility.Visible : Visibility.Collapsed;
            trainer?.SetUpdateAvailableBadge(showBanner ? rel.TagName : null);

            if (allowAutoPush && !trainerOffline && UpdatePreferencesStore.ShouldAutoPushDialog(result, prefs, nowUtc))
            {
                try { updatePrefsStore.Save(prefs with { LastAutoPromptedTag = rel.TagName }); } catch { }
                OpenUpdateDialog(result, showActivated: false);
            }
        }
        else
        {
            BtnCheckUpdate.Content = PanelLanguage.Current["Update.CheckButton"];
            BtnCheckUpdate.ClearValue(BackgroundProperty);
            BtnCheckUpdate.ClearValue(ForegroundProperty);
            BtnCheckUpdate.ClearValue(BorderThicknessProperty);
            BtnCheckUpdate.FontWeight = FontWeights.Normal;
            UpdateAvailableBanner.Visibility = Visibility.Collapsed;
            trainer?.SetUpdateAvailableBadge(null);
        }
    }

    void OpenUpdateDialog(UpdateCheckResult? preloaded = null, bool showActivated = true)
    {
        if (updateWindow is { IsVisible: true })
        {
            if (preloaded != null) updateWindow.ApplyCheckResult(preloaded);
            if (showActivated) updateWindow.Activate();
            return;
        }
        updateWindow = new UpdateWindow(
            ProductVersion,
            BuildLabel.Text,
            preloaded,
            offlineMode: trainerOffline,
            preferencesStore: trainerOffline ? null : updatePrefsStore,
            onPreferencesChanged: () =>
            {
                if (latestUpdateCheck != null)
                    ApplyMainUpdateStatus(latestUpdateCheck, allowAutoPush: false);
            })
        {
            Owner = this,
            ShowActivated = showActivated
        };
        updateWindow.Closed += (_, _) => updateWindow = null;
        updateWindow.Show();
    }

    void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        OpenUpdateDialog(latestUpdateCheck?.Status == UpdateCheckStatus.UpdateAvailable ? latestUpdateCheck : null);
    }

    void UpdateBannerNow_Click(object sender, RoutedEventArgs e)
    {
        OpenUpdateDialog(latestUpdateCheck);
    }

    void UpdateBannerOpenRelease_Click(object sender, RoutedEventArgs e)
    {
        string url = latestUpdateCheck?.FallbackReleaseUrl ?? ReleaseUpdater.LatestReleasePageUrl();
        if (!ReleaseUpdater.IsTrustedReleaseUrl(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    void UpdateBannerDismiss_Click(object sender, RoutedEventArgs e)
    {
        updateBannerDismissed = true;
        UpdateAvailableBanner.Visibility = Visibility.Collapsed;
        trainer?.SetUpdateAvailableBadge(null);
        if (!trainerOffline)
        {
            try
            {
                var prefs = updatePrefsStore.Load();
                updatePrefsStore.Save(prefs with { SnoozeUntilUtc = DateTimeOffset.UtcNow.AddHours(24) });
            }
            catch { }
        }
    }

    void RefreshUpdateBannerLanguage()
    {
        if (latestUpdateCheck != null)
            ApplyMainUpdateStatus(latestUpdateCheck);
        else
            BtnCheckUpdate.Content = PanelLanguage.Current["Update.CheckButton"];
    }
}
