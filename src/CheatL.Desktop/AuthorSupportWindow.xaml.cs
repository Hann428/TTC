// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Windows;

namespace CheatL.Desktop;

public partial class AuthorSupportWindow : Window
{
    public const string OfficialGitHubRepoUrl = "https://github.com/Hann428/TTC";
    public const string CreatorBilibiliUrl = "https://www.bilibili.com/video/BV1zR2SzrE7E/";
    public const string CreatorYouTubeUrl = "https://www.youtube.com/watch?v=OoN877mhuUo";
    public const string CreatorXUrl = "https://x.com/DanMo35626/status/2138678157716894048";

    public AuthorSupportWindow()
    {
        InitializeComponent();
        GithubUrlBox.Text = OfficialGitHubRepoUrl;
        VideoUrlBox.Text = CreatorBilibiliUrl;
        YouTubeUrlBox.Text = CreatorYouTubeUrl;
        XUrlBox.Text = CreatorXUrl;
    }

    void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            FeedbackText.Text = PanelLanguage.Message("AuthorSupport.Opened", url);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            FeedbackText.Text = url;
        }
    }

    void CopyUrl(string url)
    {
        try
        {
            Clipboard.SetText(url);
            FeedbackText.Text = PanelLanguage.Message("AuthorSupport.Copied", url);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            FeedbackText.Text = url;
        }
    }

    void OpenGithub_Click(object sender, RoutedEventArgs e) => OpenUrl(OfficialGitHubRepoUrl);
    void CopyGithub_Click(object sender, RoutedEventArgs e) => CopyUrl(OfficialGitHubRepoUrl);
    void OpenVideo_Click(object sender, RoutedEventArgs e) => OpenUrl(CreatorBilibiliUrl);
    void CopyVideo_Click(object sender, RoutedEventArgs e) => CopyUrl(CreatorBilibiliUrl);
    void OpenYouTube_Click(object sender, RoutedEventArgs e) => OpenUrl(CreatorYouTubeUrl);
    void CopyYouTube_Click(object sender, RoutedEventArgs e) => CopyUrl(CreatorYouTubeUrl);
    void OpenX_Click(object sender, RoutedEventArgs e) => OpenUrl(CreatorXUrl);
    void CopyX_Click(object sender, RoutedEventArgs e) => CopyUrl(CreatorXUrl);
    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
