using System.Diagnostics;
using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    UpdateCheckResult? latestUpdateCheck;
    UpdateWindow? updateWindow;
    bool updateBannerDismissed;

    async Task CheckForUpdateSilentlyAsync()
    {
        if (closing || trainerOffline) return;
        try
        {
            await Task.Delay(1500);
            if (closing || trainerOffline) return;
            var result = await ReleaseUpdater.CheckForUpdatesAsync(ProductVersion);
            if (closing) return;
            await Dispatcher.InvokeAsync(() => ApplyMainUpdateStatus(result));
        }
        catch
        {
            // Silent background failure; manual check gives full status & fallback URL.
        }
    }

    internal void ApplyMainUpdateStatus(UpdateCheckResult result)
    {
        latestUpdateCheck = result;
        if (result.Status == UpdateCheckStatus.UpdateAvailable && result.LatestRelease is { } rel)
        {
            BtnCheckUpdate.Content = PanelLanguage.Message("Update.AvailableShort", rel.TagName);
            BtnCheckUpdate.SetResourceReference(BackgroundProperty, "ThemeAccentFill");
            BtnCheckUpdate.SetResourceReference(ForegroundProperty, "ThemeAccentOn");
            BtnCheckUpdate.BorderThickness = new Thickness(0);
            BtnCheckUpdate.FontWeight = FontWeights.SemiBold;

            UpdateBannerText.Text = PanelLanguage.Message("Update.BannerMessage", rel.TagName, BuildLabel.Text);
            if (!updateBannerDismissed)
                UpdateAvailableBanner.Visibility = Visibility.Visible;
        }
        else
        {
            BtnCheckUpdate.Content = PanelLanguage.Current["Update.CheckButton"];
            BtnCheckUpdate.ClearValue(BackgroundProperty);
            BtnCheckUpdate.ClearValue(ForegroundProperty);
            BtnCheckUpdate.ClearValue(BorderThicknessProperty);
            BtnCheckUpdate.FontWeight = FontWeights.Normal;
            UpdateAvailableBanner.Visibility = Visibility.Collapsed;
        }
    }

    void OpenUpdateDialog(UpdateCheckResult? preloaded = null)
    {
        if (updateWindow is { IsVisible: true })
        {
            if (preloaded != null) updateWindow.ApplyCheckResult(preloaded);
            updateWindow.Activate();
            return;
        }
        updateWindow = new UpdateWindow(ProductVersion, BuildLabel.Text, preloaded, offlineMode: trainerOffline)
        {
            Owner = this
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
    }

    void RefreshUpdateBannerLanguage()
    {
        if (latestUpdateCheck != null)
            ApplyMainUpdateStatus(latestUpdateCheck);
        else
            BtnCheckUpdate.Content = PanelLanguage.Current["Update.CheckButton"];
    }
}
