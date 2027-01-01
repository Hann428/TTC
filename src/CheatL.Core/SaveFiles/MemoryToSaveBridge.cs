// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;

namespace CheatL.Core.SaveFiles;

// A successful readback is a search hint, never a save edit or an ownership claim.
public sealed record AppliedScalar(string Name, string Role, string Chinese, string English,
    string Before, string Target, string Official = "", string DisplayBefore = "", string SaveKey = "");

public sealed record SaveBridgeInput(SaveFieldNode Node, string Label = "");
public sealed record SaveBridgeMatch(SaveFieldNode Node, int Score, bool Player, bool SameValue, bool SameRole,
    string ExplanationKey);

public static class MemoryToSaveBridge
{
    const int Limit = 5;
    static readonly string[] Noise =
        ["timestamp", "checksum", "sessionid", "guid", "pointer", "address", "framecount", "cooldownui",
         "playtime", "savetime", "version", "randomseed", "debug", "tooltip", "displaycache"];
    static readonly string[] Qualifiers = ["current", "cur", "remaining", "available", "maximum", "max", "base", "total"];
    static readonly string[] Suffixes = ["amount", "count", "quantity", "value", "points"];

    static bool Numeric(string value, out decimal result) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);

    static string Clean(string value)
    {
        if (value.Length is 0 or > 160) return "";
        if (value.StartsWith("推测：", StringComparison.Ordinal)) value = value[3..];
        return new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    static string Role(string token) =>
        token.StartsWith("max", StringComparison.Ordinal) || token.EndsWith("max", StringComparison.Ordinal)
            || token.EndsWith("capacity", StringComparison.Ordinal) ? "capacity" :
        token.StartsWith("base", StringComparison.Ordinal) ? "base" :
        token.StartsWith("total", StringComparison.Ordinal) ? "total" :
        token.StartsWith("bonus", StringComparison.Ordinal) ? "bonus" : "current";

    static string Stem(string key)
    {
        if (key == "hitpoints") return "health";
        foreach (var prefix in Qualifiers)
            if (key.Length > prefix.Length + 1 && key.StartsWith(prefix, StringComparison.Ordinal))
            { key = key[prefix.Length..]; break; }
        if (key == "hitpoints") return "health";
        foreach (var suffix in Suffixes)
            if (key.Length > suffix.Length + 1 && key.EndsWith(suffix, StringComparison.Ordinal))
            { key = key[..^suffix.Length]; break; }
        return key switch
        {
            "health" or "hp" or "hitpoints" or "生命" or "生命值" or "血量" => "health",
            "gold" or "coin" or "coins" or "money" or "cash" or "金钱" or "金币" => "money",
            "mana" or "mp" or "法力" or "魔法值" => "mana",
            "exp" or "xp" or "experience" or "经验" or "经验值" => "experience",
            "stamina" or "耐力" or "体力" => "stamina",
            "value" or "amount" or "count" or "quantity" or "key" or "number" or "points"
                or "current" or "max" or "unknown" or "待判断" or "待译" or "未识别" => "",
            _ => key.Length >= 2 ? key : ""
        };
    }

    static string Token(string key) => Clean(EngineFieldNames.StripMemberPrefixes(key));
    static bool NoiseKey(string key) => key is "id" or "index" or "flags" or "seed"
        || key.EndsWith("index", StringComparison.Ordinal) || Noise.Any(n => key.Contains(n, StringComparison.Ordinal));

    public static IReadOnlyList<SaveBridgeMatch> Match(AppliedScalar change, IEnumerable<SaveBridgeInput> fields,
        bool encrypted = false, IReadOnlyDictionary<string,string>? owners = null, CancellationToken cancellation = default)
    {
        if (encrypted || change.Name.Length is 0 or > 512 || !Numeric(change.Before, out decimal before)
            || !Numeric(change.Target, out decimal target) || before == target) return [];
        bool scaled = Numeric(change.DisplayBefore, out decimal display);
        string raw = Token(EngineFieldNames.SemanticKey(change.Name));
        if (NoiseKey(raw)) return [];
        string role = change.Role switch
        {
            "maximum" or "capacity" or "max" => "capacity",
            "base" or "total" or "bonus" => change.Role,
            "current" or "current_state" or "quantity" => "current",
            _ => Role(raw)
        };
        var keys = new HashSet<string>(StringComparer.Ordinal)
        {
            Stem(raw), Stem(Token(change.SaveKey.Split('.')[^1])), Stem(Token(change.English)), Stem(Clean(change.Chinese)), Stem(Clean(change.Official))
        };
        keys.Remove("");
        if (keys.Count == 0) return [];

        var best = new List<SaveBridgeMatch>(Limit + 1);
        foreach (var candidate in fields)
        {
            cancellation.ThrowIfCancellationRequested();
            var node = candidate.Node;
            if (node.Children.Count != 0 || node.Path.Length is 0 or > 1024 || node.ReadOnlyReason.Length != 0
                || !SaveFieldTranslator.EligibleScalar(node, owners, out bool player)
                || !Numeric(node.RawValue, out decimal number) || node.ValueType.Contains("bool",StringComparison.OrdinalIgnoreCase))
                continue;
            string key = Token(node.DisplayKey);
            if (NoiseKey(key) || Role(key) != role) continue;
            string lexical = Stem(key);
            bool direct = lexical != "" && keys.Contains(lexical);
            bool label = candidate.Label.Length != 0 && !SaveFieldTranslator.IsUnresolvedLabel(candidate.Label)
                && keys.Contains(Stem(Clean(candidate.Label)));
            if (!direct && !label) continue;
            bool same = number == before || (scaled && number == display);
            bool near = !same && (Close(number,before) || (scaled && Close(number,display)));
            // A coincidental number never qualifies. A stale value needs independent player and name evidence.
            if (!same && number == target) continue;
            if (!same && !near && !(player && direct && label)) continue;
            int score = (direct ? 49 : 42) + (label && direct ? 6 : 0) + 10 + (player ? 14 : 0)
                + (same ? 21 : near ? 12 : 0);
            if (score < 72) continue;
            var match = new SaveBridgeMatch(node,score,player,same,true,
                same ? "Bridge.Exact" : near ? "Bridge.Near" : "Bridge.Name");
            int duplicate = best.FindIndex(x => x.Node.Path == node.Path);
            if (duplicate >= 0)
            {
                if (best[duplicate].Score >= score) continue;
                best.RemoveAt(duplicate);
            }
            int at = best.FindIndex(x => x.Score < score ||
                x.Score == score && string.CompareOrdinal(x.Node.Path,node.Path) > 0);
            if (at < 0) at = best.Count;
            if (at >= Limit) continue;
            best.Insert(at,match);
            if (best.Count > Limit) best.RemoveAt(Limit);
        }
        return best;
    }

    static bool Close(decimal value, decimal before) =>
        before != 0 && Math.Sign(value) == Math.Sign(before) && Math.Abs(value - before) <= Math.Abs(before) / 20;
}
