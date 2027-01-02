// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CheatL.Core.RemoteControl;

namespace CheatL.Desktop;

public partial class RemoteControlWindow : Window
{
    readonly LanRemoteControlServer server;
    readonly bool offlineMode;

    internal RemoteControlWindow(LanRemoteControlServer server, bool offlineMode = false)
    {
        this.server = server;
        this.offlineMode = offlineMode;
        InitializeComponent();

        var ips = LanRemoteControlServer.DetectLocalLanIpv4Addresses();
        var choices = ips.Count > 0 ? ips.ToList() : ["127.0.0.1"];
        LanIpSelector.ItemsSource = choices;
        LanIpSelector.SelectedIndex = 0;

        server.StateChanged += OnServerStateChanged;
        Closed += (_, _) => server.StateChanged -= OnServerStateChanged;
        RefreshView();
    }

    static string T(string key) => PanelLanguage.Current[key];
    static string Fmt(string key, params object[] args) => PanelLanguage.Message(key, args);

    void OnServerStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(RefreshView);
            return;
        }
        RefreshView();
    }

    internal void RefreshView()
    {
        if (server.IsRunning)
        {
            string host = (LanIpSelector.SelectedItem as string) ?? "127.0.0.1";
            var (code, _) = server.GetPairingCodeInfo();
            string url = $"http://{host}:{server.Port}/pair?code={code}";
            RemoteStatusText.Text = Fmt("Remote.StatusRunning", server.Port, server.ConnectedClientCount);
            PairCodeText.Text = code;
            RemoteUrlBox.Text = url;
            QrCodeImage.Source = RenderQrBitmap(url);
            ToggleServerButton.Content = T("Remote.StopButton");
            RotateCodeButton.IsEnabled = true;
            DisconnectAllButton.IsEnabled = server.ConnectedClientCount > 0;
        }
        else
        {
            RemoteStatusText.Text = T("Remote.StatusStopped");
            PairCodeText.Text = "—";
            RemoteUrlBox.Text = "";
            QrCodeImage.Source = null;
            ToggleServerButton.Content = T("Remote.StartButton");
            RotateCodeButton.IsEnabled = false;
            DisconnectAllButton.IsEnabled = false;
        }
    }

    static BitmapSource RenderQrBitmap(string url)
    {
        bool[,] matrix = MinimalQrMatrix.Encode(url);
        int n = matrix.GetLength(0);
        int quiet = 4;
        int total = n + quiet * 2;
        int scale = 4;
        int px = total * scale;
        byte[] pixels = new byte[px * px];
        Array.Fill(pixels, (byte)255);
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                if (!matrix[y, x]) continue;
                int py0 = (y + quiet) * scale;
                int px0 = (x + quiet) * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int row = (py0 + dy) * px + px0;
                    for (int dx = 0; dx < scale; dx++)
                        pixels[row + dx] = 0;
                }
            }
        }
        var bmp = BitmapSource.Create(px, px, 96, 96, PixelFormats.Gray8, null, pixels, px);
        bmp.Freeze();
        return bmp;
    }

    void ToggleServer_Click(object sender, RoutedEventArgs e)
    {
        if (offlineMode) return;
        try
        {
            if (server.IsRunning) server.Stop();
            else server.Start(preferredPort: 0);
            RefreshView();
        }
        catch (Exception ex)
        {
            RemoteStatusText.Text = ex.Message;
        }
    }

    void LanIpSelector_Changed(object sender, SelectionChangedEventArgs e) => RefreshView();

    void RotateCode_Click(object sender, RoutedEventArgs e)
    {
        if (!server.IsRunning) return;
        server.RotatePairingCode();
        RefreshView();
    }

    void DisconnectAll_Click(object sender, RoutedEventArgs e)
    {
        server.DisconnectAllClients();
        RefreshView();
    }

    void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        string url = RemoteUrlBox.Text.Trim();
        if (string.IsNullOrEmpty(url)) return;
        try
        {
            Clipboard.SetText(url);
            CopyUrlButton.Content = T("Remote.CopiedUrl");
        }
        catch { }
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
