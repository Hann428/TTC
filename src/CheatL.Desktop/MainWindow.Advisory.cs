using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    internal static AssistantPriorContext PriorContext(string engine, string genre, params string[] names)
    {
        var name = engine.Trim().ToLowerInvariant();
        string family = name switch
        {
            _ when name.StartsWith("godot", StringComparison.Ordinal) => "godot",
            _ when name.StartsWith("unreal", StringComparison.Ordinal) => "unreal",
            _ when name.StartsWith("unity", StringComparison.Ordinal) && name.Contains("il2cpp", StringComparison.Ordinal) => "unity_il2cpp",
            _ when name.StartsWith("unity", StringComparison.Ordinal) && name.Contains("mono", StringComparison.Ordinal) => "unity_mono",
            _ when name.StartsWith("unity", StringComparison.Ordinal) => "unity",
            _ when name.StartsWith("cryengine", StringComparison.Ordinal) => "cryengine",
            _ when name.StartsWith("gamemaker", StringComparison.Ordinal) => "gamemaker",
            _ when name.StartsWith("rpg maker", StringComparison.Ordinal) || name.StartsWith("rpgmaker", StringComparison.Ordinal) => "rpgmaker",
            _ when name.StartsWith("goldsrc", StringComparison.Ordinal) => "goldsrc",
            _ when name.StartsWith("re engine", StringComparison.Ordinal) || name == "re_engine" => "re_engine",
            _ when name.Contains("monogame", StringComparison.Ordinal) || name.Contains("xna", StringComparison.Ordinal) => "monogame",
            _ when name.StartsWith("frostbite", StringComparison.Ordinal) => "frostbite",
            _ when name.StartsWith("creation", StringComparison.Ordinal) => "creation",
            _ when name.StartsWith("lua", StringComparison.Ordinal) => "lua",
            _ when name.StartsWith("source", StringComparison.Ordinal) => "source",
            _ when name.StartsWith("ren'py", StringComparison.Ordinal) || name.StartsWith("renpy", StringComparison.Ordinal) => "renpy",
            _ when name.StartsWith(".net", StringComparison.Ordinal) || name == "dotnet_clr" => "dotnet_clr",
            _ when name.StartsWith("原生 pe", StringComparison.Ordinal) || name.StartsWith("native pe", StringComparison.Ordinal) => "custom_native",
            "custom_native" => name,
            _ => "unknown"
        };
        string genreHint = genre.Trim().ToLowerInvariant() switch
        {
            "action" or "动作" => "action",
            "rpg" or "角色扮演" => "rpg",
            "shooter" or "射击" => "shooter",
            "strategy" or "策略" => "strategy",
            "adventure" or "冒险" => "adventure",
            "horror" or "恐怖" => "horror",
            "simulation" or "模拟" => "simulation",
            "survival" or "生存" or "驾驶生存" => "survival",
            "fps" or "第一人称射击" => "fps",
            "racing" or "竞速" => "racing",
            "sports" or "体育" => "sports",
            "sandbox" or "沙盒" => "sandbox",
            _ => "unknown"
        };
        var tokens = names.SelectMany(value => Regex.Matches(value, @"[A-Za-z][A-Za-z0-9_]{0,63}")
                .Select(match => match.Value.ToLowerInvariant()))
            .Distinct(StringComparer.Ordinal).Take(48).ToArray();
        return new(family, genreHint, tokens);
    }

    static AssistantAdvisoryContext? BuildAdvisoryContext(IReadOnlyList<ObservedNumberGroup> groups, bool coverageLimited)
    {
        // Preserve the existing bounded preview order and include its strongest paired evidence.
        var paired = groups.Select((group, index) => (group, index)).Where(row => row.group.Alternatives
            .Any(number => number.EvidenceRank >= 2 && !string.IsNullOrWhiteSpace(number.LastChange)))
            .Select(row => row.index).Take(2).ToArray();
        var included = Enumerable.Range(0, groups.Count).Where(index => !paired.Contains(index))
            .Take(5 - paired.Length).Concat(paired).Order().Select(index => groups[index]).ToArray();
        var candidates = new List<CandidateDisambiguationCandidate>(included.Length);
        var bindings = new List<object>(included.Length);
        foreach (var group in included)
        {
            string id = $"C{candidates.Count + 1}";
            var observations = group.Alternatives.Where(n => n.EvidenceRank > 0).Select(n => CandidateObservationText(id, n))
                .OfType<string>().Distinct(StringComparer.Ordinal).Take(8).ToArray();
            if (observations.Length == 0) continue;
            candidates.Add(new(id, $"匿名候选 {id}", observations));
            // The stamp stays local and binds labels to the displayed group, order and sample.
            bindings.Add(new
            {
                group.Id, group.TransitionMatches, group.PercentMatchCount, Observations = observations,
                Storage = group.Alternatives.Where(n => n.EvidenceRank > 0).Select(n => new { n.Id, n.Binding, n.Kind }).ToArray()
            });
        }
        return candidates.Count == 0 ? null : new(candidates.AsReadOnly(), JsonSerializer.Serialize(bindings),
            coverageLimited || included.Length != candidates.Count);
    }

    static string? CandidateObservationText(string id, ObservedNumber number)
    {
        static bool Numeric(string value) => value.Length is > 0 and <= 40 &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed);
        var pair = number.LastChange.Split('→', StringSplitOptions.TrimEntries);
        if (number.EvidenceRank >= 2 && pair is [var before, var after] && Numeric(before) && Numeric(after))
        {
            string text = $"候选 {id}（{number.Kind}）的原始采样由 {before} 变为 {after}。";
            if (number.PercentMatch is { } match)
                text += FormattableString.Invariant($"同次画面记录由 {match.Before}% 变为 {match.After}%；比例吻合仍需核对对象。");
            return text;
        }
        return Numeric(number.Value)
            ? $"候选 {id}（{number.Kind}）当前原始读数为 {number.Value}，缺可用于核对的成对采样。"
            : null;
    }
}
