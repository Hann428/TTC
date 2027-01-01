// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text.RegularExpressions;

namespace CheatL.Core;

public sealed record VisualHudAnchor(string DisplayToken, decimal NumericValue, string SuggestedCategory,
    int ConfidenceWeight, string Region, string TrackKey, string UnitNote = "");

public sealed record VisualHudTextMatch(VisualHudAnchor Anchor, string SemanticKey, string FormatKey, int LineIndex, int Start, int Length);

public static partial class VisualHudNumberExtractor
{
    // Windows OCR may split a printed thousands comma into its own word. Keep the span in source coordinates.
    const string Number = @"[+-]?[0-9]+(?:[.,'’][0-9]+|(?:[ \t]+,[ \t]*|,[ \t]+)[0-9]{3}(?![0-9]))*";
    const string Currency = @"[$£€¥]";

    // Source-generated regex file-local type names vary with the publish directory.
    static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(150);
    static readonly Regex Token = new(@"(?<![A-Za-z0-9_.,])(?:(?<sign>[+-])?(?<currency>" + Currency + @")[ \t]*(?<n>" + Number +
        @")|(?<n>" + Number + @")(?:(?:[ \t]*/[ \t]*(?<max>" + Number +
        @"))|(?:[ \t]*(?<percent>%))|(?:[ \t]*(?<currency>" + Currency + @")(?![ \t]*[0-9])))?)(?![A-Za-z0-9_]|[.,][0-9])",
        RegexOptions.CultureInvariant, MatchTimeout);

    static readonly Regex Noise = new(@"[0-9]{2,4}\s*年(?:\s*[0-9]{1,2}\s*月(?:\s*[0-9]{1,2}\s*[日号]?)?)?|" +
        @"[0-9]{1,2}\s*月\s*[0-9]{1,2}\s*[日号]?|(?<![0-9])[0-9]{1,4}\s*[-/.]\s*[0-9]{1,2}\s*[-/.]\s*[0-9]{1,4}(?![0-9])|" +
        @"(?<![0-9])[0-9]{1,2}\s*:\s*[0-9]{2}(?:\s*:\s*[0-9]{2})?(?:[.,][0-9]+)?|" +
        @"(?:\b(?:fps|frame\s*rate|build|version|ver\.?|v)\s*[:=]?\s*|(?:版本|帧率)\s*[:=]?\s*)[0-9]+(?:[.,-][0-9]+)*|" +
        @"[0-9]+(?:[.,][0-9]+)*\s*(?:fps\b|hz\b|ms\b|帧(?:/秒)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    static readonly Regex Label = new(@"(?<label>\b(?:cash|coins?|gold|money|balance|funds|credits?|hp|health|energy|fuel|shield|score)\b|金币|金钱|资金|余额|生命|血量|能量|燃油|护盾|得分)\s*[:=]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    static readonly Regex DotDecimal = new(@"^[+-]?(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+|[0-9]{1,3}(?:’[0-9]{3})+)(?:\.[0-9]{1,2})?$",
        RegexOptions.CultureInvariant, MatchTimeout);

    static readonly Regex CommaDecimal = new(@"^[+-]?(?:[0-9]+|[0-9]{1,3}(?:\.[0-9]{3})+|[0-9]{1,3}(?:’[0-9]{3})+),[0-9]{1,2}$",
        RegexOptions.CultureInvariant, MatchTimeout);

    public static IReadOnlyList<VisualHudAnchor> Extract(string? ocrText, string region)
        => Locate(ocrText, region).Select(hit => hit.Anchor).ToArray();

    public static IReadOnlyList<VisualHudTextMatch> Locate(string? ocrText, string region)
    {
        if (string.IsNullOrWhiteSpace(ocrText) || ocrText.Length > 8192 || string.IsNullOrWhiteSpace(region)) return [];
        try { return LocateLines(ocrText, region); }
        catch (RegexMatchTimeoutException) { return []; }
    }

    static IReadOnlyList<VisualHudTextMatch> LocateLines(string ocrText, string region)
    {
        var candidates = new List<VisualHudTextMatch>();
        int row = 0;
        using var lines = new StringReader(ocrText);
        while (lines.ReadLine() is { } original)
        {
            // OCR may emit narrow no-break spaces as digit separators. Plain spaces can separate two HUD counters.
            string line = new(original.Select(c => c switch
            {
                >= '！' and <= '～' => (char)(c - 0xfee0),
                '￥' => '¥', '−' => '-', '\u202f' or '\u00a0' => '’', _ => c
            }).ToArray());
            string filtered = Noise.Replace(line, match => new string(' ', match.Length));
            int previousEnd = 0, column = 0;
            foreach (Match match in Token.Matches(filtered))
            {
                string label = Label.Match(filtered[previousEnd..match.Index]).Groups["label"].Value.ToLowerInvariant();
                previousEnd = match.Index + match.Length;
                string symbol = match.Groups["currency"].Value;
                string raw = match.Groups["n"].Value;
                if (!TryValue(match.Groups["sign"].Value + raw, out decimal value)) continue;
                string category, format, note;
                int weight;
                if (symbol.Length > 0)
                {
                    category = "货币"; format = symbol; weight = 96;
                    note = "按画面币值记录。游戏可能换算显示货币，内部单位待核对。";
                }
                else if (match.Groups["max"].Success)
                {
                    if (!TryValue(match.Groups["max"].Value, out var maximum) || maximum <= 0 || value < 0 || value > maximum) continue;
                    if (label.Length == 0 && value is >= 1 and <= 12 && maximum <= 31) continue;
                    category = "比例"; format = "/"; weight = 89; note = "读取分子，分母为画面所示上限。";
                }
                else if (match.Groups["percent"].Success)
                {
                    category = "百分比"; format = "%"; weight = 86; note = "按画面百分数记录，80% 对应 80。";
                }
                else
                {
                    bool grouped = raw.Contains(',') || raw.Contains('’') || raw.Contains('\'');
                    if (raw.Contains('.') || CommaDecimal.IsMatch(raw) || (!grouped && label.Length == 0)) continue;
                    category = "计数"; format = "整数"; weight = label.Length > 0 ? 85 : 81; note = "画面整数，单位待核对。";
                }

                string semantic = $"{category}|{format}|{label}";
                string track = $"{region}|{semantic}|{row}|{column++}";
                var anchor = new VisualHudAnchor(original.Substring(match.Index, match.Length).Trim(), value, category, weight, region, track, note);
                candidates.Add(new(anchor, semantic, format, row, match.Index, match.Length));
            }
            row++;
        }
        // A disappearing row must not make its neighbour look like the same changing counter.
        var ambiguous = candidates.GroupBy(item => item.SemanticKey, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        return candidates.Select(item => ambiguous.Contains(item.SemanticKey)
            ? item with { Anchor = item.Anchor with { ConfidenceWeight = 65 } } : item).ToArray();
    }

    static bool TryValue(string raw, out decimal value)
    {
        value = 0;
        string number = raw.Replace(" ", "").Replace("\t", "").Replace('\'', '’');
        if (CommaDecimal.IsMatch(number)) number = number.Replace(".", "").Replace(',', '.');
        else if (DotDecimal.IsMatch(number)) number = number.Replace(",", "");
        else return false;
        return decimal.TryParse(number.Replace("’", ""), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out value);
    }
}
