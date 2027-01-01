// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CheatL.Core;
using Windows.Media.Ocr;

namespace CheatL.Desktop;

public sealed partial class HudVisualAnchorService
{
    readonly Func<int, long, ScreenTarget?> foreground;
    readonly Func<ScreenTarget, bool, BitmapSource> capture;
    readonly Func<BitmapSource, string, CancellationToken, Task<IReadOnlyList<VisualHudAnchor>>> recognize;
    readonly Func<long> milliseconds;
    long? lastSample;
    ScreenTarget? trackedWindow;
    long windowGeneration;
    int busy;

    public HudVisualAnchorService() : this(ScreenCapture.ConnectedForeground, ScreenCapture.CaptureHudBand,
        RecognizeInstalled, () => Environment.TickCount64) { }

    internal HudVisualAnchorService(Func<int, long, ScreenTarget?> foreground, Func<ScreenTarget, bool, BitmapSource> capture,
        Func<BitmapSource, string, CancellationToken, Task<IReadOnlyList<VisualHudAnchor>>> recognize, Func<long> milliseconds)
        => (this.foreground, this.capture, this.recognize, this.milliseconds) = (foreground, capture, recognize, milliseconds);

    public static bool IsForegroundTarget(int processId, long startTicks) => ScreenCapture.ConnectedForeground(processId, startTicks) != null;

    public async Task<IReadOnlyList<VisualHudAnchor>> SampleAsync(int processId, long startTicks, CancellationToken token)
    {
        if (processId <= 0 || startTicks <= 0 || token.IsCancellationRequested || Interlocked.Exchange(ref busy, 1) != 0) return [];
        try
        {
            long now = milliseconds();
            if (lastSample is long previous && now - previous < 2500) return [];
            lastSample = now;
            return await Task.Run<IReadOnlyList<VisualHudAnchor>>(async () =>
            {
                var target = foreground(processId, startTicks);
                if (target == null || target.ProcessId != processId || target.StartTicks != startTicks)
                {
                    trackedWindow = null;
                    return [];
                }
                if (trackedWindow != target) { trackedWindow = target; windowGeneration++; }
                bool StillCurrent()
                {
                    if (!token.IsCancellationRequested && foreground(processId, startTicks) == target) return true;
                    trackedWindow = null;
                    return false;
                }
                var anchors = new List<VisualHudAnchor>();
                foreach (string region in new[] { "TopBar", "BottomBar" })
                {
                    if (!StillCurrent()) return [];
                    var image = capture(target, region == "BottomBar");
                    if (!StillCurrent()) return [];
                    var observed = await recognize(image, region, token).ConfigureAwait(false);
                    if (!StillCurrent()) return [];
                    anchors.AddRange(observed.Select(anchor => anchor with { TrackKey = $"{windowGeneration}/{anchor.TrackKey}" }));
                }
                return anchors;
            }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Unavailable(ex)) { return []; }
        finally { Volatile.Write(ref busy, 0); }
    }

    internal static string[] RecognitionLanguages(IEnumerable<string> installed)
    {
        string preferred = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        return installed.Where(tag => !string.IsNullOrWhiteSpace(tag))
            .OrderBy(tag => tag.StartsWith(preferred, StringComparison.OrdinalIgnoreCase) ? 0
                : tag.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1
                : tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? 2 : 3)
            .DistinctBy(tag => tag.Split('-')[0], StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
    }

    internal static Task<IReadOnlyList<VisualHudAnchor>> RecognizeInstalled(BitmapSource image, string region, CancellationToken token)
        => RecognizeRegionAsync(image, region, RecognitionLanguages(ScreenCapture.Languages()), token);

    public static Task<IReadOnlyList<VisualHudAnchor>> RecognizeRegionAsync(BitmapSource image, string region, string language,
        CancellationToken token) => RecognizeRegionAsync(image, region, string.IsNullOrWhiteSpace(language) ? [] : new[] { language }, token);

    static async Task<IReadOnlyList<VisualHudAnchor>> RecognizeRegionAsync(BitmapSource image, string region, IReadOnlyList<string> languages,
        CancellationToken token)
    {
        if (token.IsCancellationRequested || languages.Count == 0 || string.IsNullOrWhiteSpace(region)) return [];
        try
        {
            double limit = OcrEngine.MaxImageDimension;
            if (limit <= 0 || image.PixelWidth < 1 || image.PixelHeight < 1) return [];
            double scale = limit / Math.Max(image.PixelWidth, image.PixelHeight);
            if (scale < 1) image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
            if (image.Format != PixelFormats.Bgr32 && image.Format != PixelFormats.Bgra32 && image.Format != PixelFormats.Pbgra32)
                image = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            if (!image.IsFrozen)
            {
                image = image.CloneCurrentValue();
                image.Freeze();
            }
            return await ReadRegion(image, region, languages, (int)limit, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Unavailable(ex)) { return []; }
    }

    static bool Unavailable(Exception error) => error is OperationCanceledException or InvalidOperationException
        or ArgumentException or ExternalException or UnauthorizedAccessException or NotSupportedException;
}
