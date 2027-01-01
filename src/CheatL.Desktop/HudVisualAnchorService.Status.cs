// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text.RegularExpressions;
using CheatL.Core;
using Windows.Media.Ocr;

namespace CheatL.Desktop;

public sealed record HudPanelDiagnostic(string WindowTitle, int CapturedWidth, int CapturedHeight,
    bool IsLikelyBlankOrBlack, IReadOnlyList<string> OcrLanguages, int RawLineCount,
    IReadOnlyList<string> RawLinePreview, int MatchedReadingCount, string Hint);

public sealed partial class HudVisualAnchorService
{
    HudPanelDiagnostic? lastPanelDiagnostic;
    public HudPanelDiagnostic? LastPanelDiagnostic => Volatile.Read(ref lastPanelDiagnostic);
    IReadOnlyList<long> lastStandaloneHighValues = [];
    internal IReadOnlyList<long> LastStandaloneHighValues => Volatile.Read(ref lastStandaloneHighValues);

    internal Task<IReadOnlyList<StatusPanelReading>> SampleStatusPanelAsync(int pid, long start, CancellationToken token) =>
        ReadStatusPanelDiagnosticAsync(pid, start, foreground, ScreenCapture.CaptureHudPanel, RecognizePanel, token,
            value => Volatile.Write(ref lastPanelDiagnostic, value), ScreenCapture.Languages, ScreenCapture.WindowTitle,
            values => Volatile.Write(ref lastStandaloneHighValues, values));

    internal static Task<IReadOnlyList<StatusPanelReading>> ReadStatusPanelAsync(int pid, long start,
        Func<int, long, ScreenTarget?> foreground, Func<ScreenTarget, BitmapSource> capture,
        Func<BitmapSource, CancellationToken, Task<IReadOnlyList<string>>> recognize, CancellationToken token) =>
        ReadStatusPanelDiagnosticAsync(pid, start, foreground, capture, async (image, cancellation) =>
        {
            var lines = await recognize(image, cancellation).ConfigureAwait(false);
            return new(lines, lines);
        }, token, null, null);

    internal sealed record PanelOcrResult(IReadOnlyList<string> RawLines, IReadOnlyList<string> MatchLines);

    internal static bool IsStandaloneHighValueCacheCleared => true;

    internal void ResetSession()
    {
        Volatile.Write(ref lastStandaloneHighValues, []);
        Volatile.Write(ref lastPanelDiagnostic, null);
        trackedWindow = null;
        windowGeneration++;
    }

    internal static async Task<IReadOnlyList<StatusPanelReading>> ReadStatusPanelDiagnosticAsync(int pid, long start,
        Func<int, long, ScreenTarget?> foreground, Func<ScreenTarget, BitmapSource> capture,
        Func<BitmapSource, CancellationToken, Task<PanelOcrResult>> recognize, CancellationToken token,
        Action<HudPanelDiagnostic>? publish, Func<IReadOnlyList<string>>? languageProvider,
        Func<ScreenTarget, string>? windowTitleProvider = null,
        Action<IReadOnlyList<long>>? publishStandaloneScalars = null)
    {
        publishStandaloneScalars?.Invoke([]);
        var state = new HudPanelDiagnostic("", 0, 0, false, Array.AsReadOnly(Array.Empty<string>()), 0,
            Array.AsReadOnly(Array.Empty<string>()), 0, "等待前台 HUD 采样。");
        void Report(string hint) { state = state with { Hint = hint }; publish?.Invoke(state); }
        if (pid <= 0 || start <= 0 || token.IsCancellationRequested) { Report("HUD 采样已取消或连接无效。"); return []; }
        string stage = "抓图";
        try
        {
            return await Task.Run<IReadOnlyList<StatusPanelReading>>(async () =>
            {
                var target = foreground(pid, start);
                if (target == null || target.ProcessId != pid || target.StartTicks != start) { Report("等待已连接的游戏窗口位于前台。"); return []; }
                state = state with { WindowTitle = DiagnosticPreview(windowTitleProvider?.Invoke(target) ?? target.Label) };
                var image = capture(target);
                state = state with { CapturedWidth = image.PixelWidth, CapturedHeight = image.PixelHeight, IsLikelyBlankOrBlack = LikelyBlank(image) };
                if (token.IsCancellationRequested || foreground(pid, start) != target) { Report("前台窗口已变化，本次截图已丢弃。"); return []; }
                stage = "语言包";
                var languages = PanelLanguages(languageProvider?.Invoke() ?? []).Where(tag => Regex.IsMatch(tag, "^[A-Za-z0-9-]{1,35}$")).ToArray();
                state = state with { OcrLanguages = Array.AsReadOnly(languages) };
                if (languageProvider != null && languages.Length == 0) { Report("未安装可用的 Windows OCR 语言包，请安装游戏文字对应的语言识别包。"); return []; }
                stage = "OCR";
                var lines = await recognize(image, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || foreground(pid, start) != target) { Report("前台窗口已变化，本次 OCR 读数已丢弃。"); return []; }
                var readings = VisualHudNumberExtractor.ParseStatusPanelPairs(lines.MatchLines);
                publishStandaloneScalars?.Invoke(VisualHudNumberExtractor.ParseStandaloneHighValueScalars(lines.RawLines));
                state = state with { RawLineCount = lines.RawLines.Count, RawLinePreview = Array.AsReadOnly(lines.RawLines.Take(3).Select(DiagnosticPreview).ToArray()), MatchedReadingCount = readings.Count };
                Report(state.IsLikelyBlankOrBlack
                    ? "截图疑似全黑或纯色（DirectDraw/硬件独占渲染常见），建议改用第 3 页游戏数据表或第 2 页联合扫描。"
                    : lines.RawLines.Count == 0 ? "已抓到画面，但 OCR 读到 0 行；请打开属性面板，检查文字大小、点阵字和对应语言包。"
                    : readings.Count == 0 ? $"OCR 读到 {lines.RawLines.Count} 行但未匹配到标准属性标签；前 3 行：{string.Join(" / ", state.RawLinePreview)}"
                    : $"HUD {image.PixelWidth}×{image.PixelHeight} · OCR {lines.RawLines.Count} 行 · 匹配 {readings.Count} 项属性。");
                return readings;
            }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            Report(token.IsCancellationRequested ? "HUD 采样已取消。" : stage == "抓图" ? "未抓到画面，请将游戏窗口置于前台；独占渲染可改用窗口模式。"
                : stage == "语言包" ? "无法读取 Windows OCR 语言包，请检查系统语言识别组件。" : "画面已抓取，OCR 识别失败；请检查语言包或改用数据表。" );
            return [];
        }
    }

    internal static string DiagnosticPreview(string text)
    {
        // Discard the whole line when it includes a local/UNC/POSIX path. Never expose raw OCR paths or exception text.
        if (Regex.IsMatch(text, @"[A-Za-z]:[\\/]|\\\\|file:|(?:^|[\s=""'(])/[A-Za-z._~][^\s]*", RegexOptions.IgnoreCase)) return "[路径已隐藏]";
        string safe = new(text.Where(c => !char.IsControl(c)).Take(96).ToArray());
        return safe.Length < text.Length ? safe + "…" : safe;
    }

    internal static bool LikelyBlank(BitmapSource image)
    {
        if (image.PixelWidth <= 0 || image.PixelHeight <= 0) return true;
        double scale = Math.Min(1, 48d / Math.Max(image.PixelWidth, image.PixelHeight));
        BitmapSource sample = scale < 1 ? new TransformedBitmap(image, new ScaleTransform(scale, scale)) : image;
        if (sample.Format != PixelFormats.Bgra32) sample = new FormatConvertedBitmap(sample, PixelFormats.Bgra32, null, 0);
        int stride = sample.PixelWidth * 4;
        byte[] bytes = new byte[stride * sample.PixelHeight]; sample.CopyPixels(bytes, stride, 0);
        int minB = 255, minG = 255, minR = 255, maxB = 0, maxG = 0, maxR = 0;
        for (int i = 0; i < bytes.Length; i += 4)
        {
            minB = Math.Min(minB, bytes[i]); maxB = Math.Max(maxB, bytes[i]);
            minG = Math.Min(minG, bytes[i + 1]); maxG = Math.Max(maxG, bytes[i + 1]);
            minR = Math.Min(minR, bytes[i + 2]); maxR = Math.Max(maxR, bytes[i + 2]);
        }
        return maxB - minB <= 7 && maxG - minG <= 7 && maxR - minR <= 7 || maxB <= 12 && maxG <= 12 && maxR <= 12;
    }

    internal static IReadOnlyList<string> PanelLanguages(IEnumerable<string> installed)
    {
        static string Family(string tag)
        {
            if (tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                return tag.Split('-').Any(s => s.Equals("Hant", StringComparison.OrdinalIgnoreCase)
                    || s.Equals("TW", StringComparison.OrdinalIgnoreCase) || s.Equals("HK", StringComparison.OrdinalIgnoreCase)
                    || s.Equals("MO", StringComparison.OrdinalIgnoreCase)) ? "zh-Hant" : "zh-Hans";
            return tag.Split('-')[0].ToLowerInvariant();
        }
        var tags = installed.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        var supported = tags.Where(s => Family(s) is "zh-Hans" or "zh-Hant" or "ja" or "en")
            .DistinctBy(Family).Take(4).ToArray();
        return supported.Length == 0 ? RecognitionLanguages(tags) : supported;
    }

    static async Task<PanelOcrResult> RecognizePanel(BitmapSource image, CancellationToken token)
    {
        double largest = Math.Min(2048, OcrEngine.MaxImageDimension);
        if (largest <= 0) return new([], []);
        double maxDim = Math.Max(image.PixelWidth, image.PixelHeight);
        double scale = largest / maxDim;
        if (scale < 1)
        {
            image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
            image.Freeze();
        }
        else if (maxDim > 0 && maxDim < 1280)
        {
            // Upscale low-res retro game windows (e.g. 640x480 bitmap fonts) 2x for Windows OCR legibility.
            double up = Math.Min(2.0, largest / maxDim);
            image = new TransformedBitmap(image, new ScaleTransform(up, up));
            image.Freeze();
        }
        var lines = new List<string>();
        var originals = new List<string>();
        foreach (string language in PanelLanguages(ScreenCapture.Languages()))
        {
            token.ThrowIfCancellationRequested();
            var result = await ScreenCapture.RecognizeWords(image, language, token).ConfigureAwait(false);
            var rawLines = result.Lines.Take(128).ToArray();
            originals.AddRange(rawLines.Select(line => line.Text));
            lines.AddRange(rawLines.Select(line => line.Text));
            lines.AddRange(MergeHorizontalRows(rawLines));
        }
        return new(originals.AsReadOnly(), lines.AsReadOnly());
    }

    static IEnumerable<string> MergeHorizontalRows(IReadOnlyList<OcrLine> ocrLines)
    {
        var positioned = new List<(string Text, double Left, double Top, double Bottom)>(ocrLines.Count);
        foreach (var line in ocrLines)
        {
            if (string.IsNullOrWhiteSpace(line.Text) || line.Words.Count == 0) continue;
            double left = double.MaxValue, top = double.MaxValue, bottom = double.MinValue;
            foreach (var word in line.Words)
            {
                var r = word.BoundingRect;
                if (r.X < left) left = r.X;
                if (r.Y < top) top = r.Y;
                if (r.Y + r.Height > bottom) bottom = r.Y + r.Height;
            }
            if (bottom > top) positioned.Add((line.Text.Trim(), left, top, bottom));
        }
        if (positioned.Count < 2) yield break;

        positioned.Sort((a, b) => a.Top.CompareTo(b.Top));
        var used = new bool[positioned.Count];
        for (int i = 0; i < positioned.Count; i++)
        {
            if (used[i]) continue;
            used[i] = true;
            var seed = positioned[i];
            double seedMid = (seed.Top + seed.Bottom) * 0.5;
            double seedH = Math.Max(8.0, seed.Bottom - seed.Top);
            var row = new List<(string Text, double Left)> { (seed.Text, seed.Left) };
            for (int j = i + 1; j < positioned.Count; j++)
            {
                if (used[j]) continue;
                var cand = positioned[j];
                double candMid = (cand.Top + cand.Bottom) * 0.5;
                double candH = Math.Max(8.0, cand.Bottom - cand.Top);
                if (Math.Abs(candMid - seedMid) <= Math.Max(seedH, candH) * 0.65)
                {
                    used[j] = true;
                    row.Add((cand.Text, cand.Left));
                }
            }
            if (row.Count >= 2)
            {
                row.Sort((a, b) => a.Left.CompareTo(b.Left));
                yield return string.Join(" ", row.Select(r => r.Text));
            }
        }
    }
}
