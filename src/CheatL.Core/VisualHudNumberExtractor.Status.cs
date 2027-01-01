// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CheatL.Core;

public sealed record StatusPanelReading(string Label, decimal Current, decimal? Maximum)
{
    public string Display => Maximum.HasValue
        ? FormattableString.Invariant($"{Label} {Current:G29}/{Maximum.Value:G29}")
        : FormattableString.Invariant($"{Label} {Current:G29}");
}

public static partial class VisualHudNumberExtractor
{
    static readonly string[] StatusLabels = ("生命力|生命值|生命值上限|生命上限|生命|血量上限|血量|体力值|体力|體力值|體力|魔法力|魔力上限|魔力|魔法值|法力|氣力|气力|怒氣|怒气|" +
        "力量|精神|體質|体质|攻撃力|攻击力|攻擊力|攻击|攻擊|防御力|防禦力|防御|防禦|魔擊力|魔击力|魔攻|魔防|智力|敏捷度|敏捷|耐力|反應|反应|反応|速度|移動力|移动力|行動力|行动力|命中|閃避|闪避|幸運|幸运|士氣|士气|兵力|糧草|粮草|彈藥|弹药|護盾|护盾|" +
        "金錢|金钱|金币|金幣|所持金|資金|资金|经验值|經驗值|経験値|经验|經驗|等級|等级|" +
        "HP|MP|SP|AP|LV|Level|ATK|DEF|STR|AGI|DEX|INT|VIT|CON|LUK|MOV|Ammo|health|mana|stamina|strength|agility|defense|defence|attack|energy|shield|gold|money|coins|experience|XP|score").Split('|');

    const string StatusNumber = @"[+-]?(?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)(?:\.[0-9]+)?";
    static readonly Regex StatusPairs = new(@"(?<![\p{L}\d_])(?<key>" +
        string.Join("|", StatusLabels.OrderByDescending(s => s.Length).Select(Regex.Escape)) +
        @")[ \t]*[:=]?[ \t]*(?<val>" + StatusNumber + @")(?:[ \t]*/[ \t]*(?<max>" + StatusNumber +
        @")|[ \t]*\+[ \t]*[0-9]+)?(?![ \t]*[/:\-%]|[ \t]+[0-9]|[\p{L}\d_,.])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    static readonly Regex CjkSpace = new(@"(?<=[\u3040-\u30ff\u3400-\u9fff])[ \t]+(?=[\u3040-\u30ff\u3400-\u9fff])",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    static readonly Regex PanelNoise = new(@"\b(?:FPS|version|build|clock|date|time)\b|版本|日期|時刻|帧率|幀率|フレーム|[0-9]\s*[:：]\s*[0-9]{2}|[0-9]{4}[-/年][0-9]{1,2}[-/月]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static IReadOnlyList<StatusPanelReading> ParseStatusPanelPairs(IEnumerable<string> lines)
    {
        var seen = new Dictionary<string, StatusPanelReading>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string original in lines.Take(256))
        {
            if (string.IsNullOrWhiteSpace(original) || original.Length > 512) continue;
            string line;
            try { line = CjkSpace.Replace(original.Normalize(NormalizationForm.FormKC), ""); }
            catch (ArgumentException) { continue; }
            if (PanelNoise.IsMatch(line)) continue;
            foreach (Match match in StatusPairs.Matches(line))
            {
                string key = match.Groups["key"].Value;
                if (!TryPanelNumber(match.Groups["val"].Value, out var current)) continue;
                decimal? maximum = null;
                if (match.Groups["max"].Success)
                {
                    if (!TryPanelNumber(match.Groups["max"].Value, out var max) || max < 0 || current > max) continue;
                    maximum = max;
                }
                var item = new StatusPanelReading(key, current, maximum);
                if (seen.TryGetValue(key, out var prior) && (prior.Current != current || prior.Maximum != maximum))
                    conflicts.Add(key);
                else seen.TryAdd(key, item);
            }
        }
        return seen.Where(p => !conflicts.Contains(p.Key)).Select(p => p.Value).Take(32).ToArray();
    }

    static readonly Regex StandaloneLargeInteger = new(@"(?<![\p{L}\d/.\-+:,])(?<val>[1-9][0-9]{4,8}|[1-9][0-9]{1,2}(?:,[0-9]{3}){1,2})(?![\p{L}\d/.\-%])",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// Extracts standalone high-salience integers (10,000..999,999,999, e.g. party gold/score like 89355299)
    /// from raw HUD OCR lines when retro/bitmap fonts prevent reading the adjacent CJK/Latin label.
    /// Excludes dates, timestamps, version lines, and fractional/percentage readings.
    /// </summary>
    public static IReadOnlyList<long> ParseStandaloneHighValueScalars(IEnumerable<string> lines)
    {
        var seen = new HashSet<long>();
        var list = new List<long>();
        foreach (string original in lines.Take(256))
        {
            if (string.IsNullOrWhiteSpace(original) || original.Length > 512) continue;
            string line;
            try { line = original.Normalize(NormalizationForm.FormKC); }
            catch (ArgumentException) { continue; }
            if (PanelNoise.IsMatch(line)) continue;
            foreach (Match m in StandaloneLargeInteger.Matches(line))
            {
                string raw = m.Groups["val"].Value.Replace(",", "", StringComparison.Ordinal);
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v)
                    && v is >= 10_000 and <= 999_999_999
                    && v % 65536 != 0
                    && seen.Add(v))
                {
                    list.Add(v);
                }
            }
        }
        return list.OrderByDescending(v => v).Take(4).ToArray();
    }

    static bool TryPanelNumber(string text, out decimal result) => decimal.TryParse(text,
        NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands | NumberStyles.AllowLeadingSign,
        CultureInfo.InvariantCulture, out result);
}
