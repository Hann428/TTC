// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows;
using System.Windows.Media.Imaging;
using CheatL.Core;

namespace CheatL.Desktop;

public sealed partial class HudVisualAnchorService
{
    const int Border = 8;
    internal sealed record HudHit(VisualHudAnchor Anchor, string Semantic, string Format, Rect Box);

    static async Task<IReadOnlyList<VisualHudAnchor>> ReadRegion(BitmapSource image, string region, IReadOnlyList<string> languages,
        int ocrLimit, CancellationToken token)
    {
        int width = image.PixelWidth, height = image.PixelHeight;
        var hits = new List<HudHit>();
        int fullHitCount = 0;
        await Read(image, 0, 1, 0).ConfigureAwait(false);
        fullHitCount = hits.Count;
        int doubleHeight = height * 2 + Border * 2;
        int allowedWidth = Math.Min(ocrLimit, 2_500_000 / doubleHeight);
        int maxCrop = (allowedWidth - Border * 2) / 2;
        int edgeWidth = Math.Min((width + 3) / 4, maxCrop);
        if (edgeWidth > 0 && doubleHeight <= ocrLimit)
        {
            foreach (int left in new[] { 0, width - edgeWidth }.Distinct())
            {
                token.ThrowIfCancellationRequested();
                if (height > 64 && hits.Any(hit => hit.Anchor.ConfidenceWeight >= 80
                    && hit.Box.Left >= left && hit.Box.Right <= left + edgeWidth)) continue;
                await Read(DoublePixels(image, new(left, 0, edgeWidth, height)), left, 2, Border).ConfigureAwait(false);
            }
            if (hits.Count == 0 && width <= maxCrop)
                await Read(DoublePixels(image, new(0, 0, width, height)), 0, 2, Border).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        return MergeHits(hits, region, width, height);

        async Task Read(BitmapSource pixels, int cropX, int scale, int border)
        {
            token.ThrowIfCancellationRequested();
            int first = hits.Count;
            var result = await ScreenCapture.RecognizeWords(pixels, languages[0], token).ConfigureAwait(false);
            int cropWidth = (pixels.PixelWidth - 2 * border) / scale;
            bool monetaryText = AddWords(result, cropX, cropWidth, scale, border);
            if (languages.Count > 1 && monetaryText && !hits.Skip(first).Any(h => h.Anchor.SuggestedCategory == "货币"))
            {
                token.ThrowIfCancellationRequested();
                var alternate = await ScreenCapture.RecognizeWords(pixels, languages[1], token).ConfigureAwait(false);
                AddWords(alternate, cropX, cropWidth, scale, border);
            }
        }

        bool AddWords(Windows.Media.Ocr.OcrResult result, int cropX, int cropWidth, int scale, int border)
        {
            if (result.Lines.Count > 128) return false;
            bool monetaryText = false;
            foreach (var line in result.Lines)
            {
                if (line.Words.Count > 256) continue;
                string text = string.Join(" ", line.Words.Select(word => word.Text));
                monetaryText |= text.IndexOfAny([',', '，', '£', '$', '€', '¥', '￥']) >= 0;
                var matches = VisualHudNumberExtractor.Locate(text, region);
                foreach (var match in matches)
                {
                    int offset = 0;
                    Rect box = Rect.Empty;
                    foreach (var word in line.Words)
                    {
                        if (offset >= match.Start + match.Length) break;
                        if (offset + word.Text.Length > match.Start)
                        {
                            var b = word.BoundingRect;
                            box.Union(new Rect(cropX + (b.X - border) / scale, (b.Y - border) / scale,
                                b.Width / scale, b.Height / scale));
                        }
                        offset += word.Text.Length + 1;
                    }
                    box.Intersect(new Rect(0, 0, width, height));
                    if (box.IsEmpty || box.Width <= 0 || box.Height <= 0) continue;
                    if (cropWidth < width && IsIncompleteEdgeToken(box, cropX, cropWidth, width, hits.Take(fullHitCount))) continue;
                    hits.Add(new(match.Anchor, match.SemanticKey, match.FormatKey, box));
                }
            }
            return monetaryText;
        }
    }

    internal static BitmapSource DoublePixels(BitmapSource image, Int32Rect crop)
    {
        // Integer replication preserves individual glyph pixels; the local background leaves room for edge glyphs.
        int w = crop.Width, h = crop.Height, outWidth = 2 * w + 2 * Border, outHeight = 2 * h + 2 * Border;
        var source = new int[checked(w * h)];
        image.CopyPixels(crop, source, w * 4, 0);
        var enlarged = new int[checked(outWidth * outHeight)];
        Array.Fill(enlarged, source[h / 2 * w + Math.Min(1, w - 1)]);
        for (int y = 0; y < h; y++)
        {
            int row = (Border + y * 2) * outWidth + Border;
            for (int x = 0; x < w; x++)
            {
                int color = source[y * w + x];
                enlarged[row + x * 2] = color;
                enlarged[row + x * 2 + 1] = color;
            }
            Array.Copy(enlarged, row, enlarged, row + outWidth, 2 * w);
        }
        var result = BitmapSource.Create(outWidth, outHeight, 96, 96, image.Format, null, enlarged, outWidth * 4);
        result.Freeze();
        return result;
    }

    internal static bool IsIncompleteEdgeToken(Rect hit, int left, int cropWidth, int width, IEnumerable<HudHit> fullReadings)
    {
        int right = left + cropWidth;
        if (left > 0 && hit.Left <= left + 1 || right < width && hit.Right >= right - 1) return true;
        // A crop ending between a comma and its next digit can return a plausible, shorter amount.
        return fullReadings.Any(full => (left > 0 && full.Box.Left < left || right < width && full.Box.Right > right)
            && SameTextArea(hit, full.Box));
    }

    static bool SameTextArea(Rect a, Rect b)
    {
        var intersection = Rect.Intersect(a, b);
        return !intersection.IsEmpty && intersection.Width * intersection.Height >= .55 * Math.Min(a.Width * a.Height, b.Width * b.Height);
    }

    internal static IReadOnlyList<VisualHudAnchor> MergeHits(IReadOnlyList<HudHit> hits, string region, int width, int height)
    {
        var groups = new List<List<HudHit>>();
        foreach (var hit in hits)
        {
            var previous = groups.FirstOrDefault(group => group.Any(other => SameTextArea(hit.Box, other.Box)));
            if (previous != null) previous.Add(hit);
            else groups.Add([hit]);
        }
        var anchors = new List<VisualHudAnchor>();
        foreach (var group in groups)
        {
            var best = group.MaxBy(hit => hit.Anchor.ConfidenceWeight)!;
            if (group.Any(hit => hit.Anchor.NumericValue != best.Anchor.NumericValue)
                || group.Where(hit => hit.Anchor.SuggestedCategory != "计数").Select(hit => hit.Format).Distinct().Count() > 1)
                continue;
            // Use strip-relative coordinates, including the crop's offset. The outer edge moves least for aligned balances.
            double x = best.Box.Left + best.Box.Width / 2 < width / 2d ? best.Box.Left : best.Box.Right;
            int slotX = (int)Math.Round(16 * x / width), slotY = (int)Math.Round(8 * (best.Box.Top + best.Box.Height / 2) / height);
            anchors.Add(best.Anchor with { TrackKey = $"{region}|{best.Semantic}|{slotX},{slotY}" });
        }
        var repeated = anchors.GroupBy(anchor => anchor.TrackKey).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        return anchors.Select(anchor => repeated.Contains(anchor.TrackKey) ? anchor with { ConfidenceWeight = 65 } : anchor).ToArray();
    }
}
