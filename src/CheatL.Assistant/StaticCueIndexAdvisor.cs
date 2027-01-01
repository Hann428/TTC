using System.Reflection;
using System.Text.Json;

namespace CheatL.Assistant;

public sealed record StaticCueAdvice(
    string Route,
    string Check,
    string Risk,
    string Basis,
    bool RuntimeVerified,
    int SupportGames);

/// <summary>
/// Deterministic, zero-VRAM R-04 static cue lookup table (18 cross-game rules, 78/120 blind hits, 0 wrong answers).
/// Mirrors the strict R-04 safety contract: accepts only structured static script observations and known clues,
/// rejects author text / constructed scenarios / unknown clues, and returns null on any unseen combination.
/// </summary>
public sealed class StaticCueIndexAdvisor
{
    const string ResourceName = "CheatL.Assistant.r04-cue-index.json";

    static readonly HashSet<string> AllowedEntries = new(StringComparer.Ordinal)
    {
        "模块扫描", "方法区域扫描", "通用扫描", "扩展扫描", "定义与断言"
    };

    static readonly HashSet<string> AllowedClues = new(StringComparer.Ordinal)
    {
        "乘法", "大小边界", "写入", "比较与分支", "阵营语义词",
        "宽寄存器写入", "返回", "空操作", "恢复片段有减法"
    };

    static readonly Lazy<StaticCueIndexAdvisor> DefaultInstance = new(LoadEmbedded);
    public static StaticCueIndexAdvisor Default => DefaultInstance.Value;

    readonly Dictionary<string, StaticCueAdvice> rules;

    StaticCueIndexAdvisor(Dictionary<string, StaticCueAdvice> rules)
    {
        this.rules = rules;
    }

    public int RuleCount => rules.Count;

    static StaticCueIndexAdvisor LoadEmbedded()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(ResourceName);
        if (stream == null)
            return new StaticCueIndexAdvisor(new Dictionary<string, StaticCueAdvice>(StringComparer.Ordinal));
        using var reader = new StreamReader(stream);
        return ParseJson(reader.ReadToEnd());
    }

    public static StaticCueIndexAdvisor ParseJson(string json)
    {
        var map = new Dictionary<string, StaticCueAdvice>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return new StaticCueIndexAdvisor(map);

        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            if (!row.TryGetProperty("games", out var gamesEl) || gamesEl.ValueKind != JsonValueKind.Number) continue;
            int games = gamesEl.GetInt32();
            if (games < 3) continue;

            if (!row.TryGetProperty("clues", out var cluesEl) || cluesEl.ValueKind != JsonValueKind.Array) continue;
            var clueList = new List<string>();
            bool validClues = true;
            foreach (var c in cluesEl.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.String || c.GetString() is not { Length: > 0 } s || !AllowedClues.Contains(s))
                {
                    validClues = false;
                    break;
                }
                clueList.Add(s);
            }
            if (!validClues || clueList.Count == 0 || clueList.Distinct(StringComparer.Ordinal).Count() != clueList.Count)
                continue;

            if (!row.TryGetProperty("answer", out var ans) || ans.ValueKind != JsonValueKind.Object) continue;
            if (!ans.TryGetProperty("runtime_verified", out var rv) || rv.ValueKind != JsonValueKind.False) continue;
            string? basis = GetString(ans, "basis");
            string? route = GetString(ans, "route");
            string? check = GetString(ans, "check");
            string? risk = GetString(ans, "risk");
            if (basis != "同符号静态定义" || string.IsNullOrWhiteSpace(route)
                || string.IsNullOrWhiteSpace(check) || string.IsNullOrWhiteSpace(risk))
                continue;

            clueList.Sort(StringComparer.Ordinal);
            string key = string.Join("\u001f", clueList);
            if (!map.ContainsKey(key))
                map[key] = new StaticCueAdvice(route, check, risk, basis, false, games);
        }
        return new StaticCueIndexAdvisor(map);
    }

    public StaticCueAdvice? Query(string entry, IReadOnlyList<string> clues)
    {
        if (string.IsNullOrWhiteSpace(entry) || !AllowedEntries.Contains(entry))
            return null;
        if (clues == null || clues.Count == 0)
            return null;

        var list = new List<string>(clues.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string c in clues)
        {
            if (string.IsNullOrWhiteSpace(c) || !AllowedClues.Contains(c) || !seen.Add(c))
                return null;
            list.Add(c);
        }
        list.Sort(StringComparer.Ordinal);
        return rules.TryGetValue(string.Join("\u001f", list), out var hit) ? hit : null;
    }

    /// <summary>
    /// Extracts normalized R-04 static clues from a disassembled x64/x86 instruction summary or patch snippet.
    /// Returns only verified R-04 vocabulary tokens.
    /// </summary>
    public static IReadOnlyList<string> ExtractCluesFromDisassembly(
        string? instructionSummary,
        bool isNopPatch = false,
        bool hasComparisonNearby = false,
        bool hasFactionHint = false)
    {
        var clues = new HashSet<string>(StringComparer.Ordinal);
        string text = (instructionSummary ?? "").Trim().ToLowerInvariant();
        if (text.Length > 0)
        {
            string mnemonic = text.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            bool hasMemDest = text.Contains('[', StringComparison.Ordinal);

            if (mnemonic.Contains("mul", StringComparison.Ordinal))
                clues.Add("乘法");
            if (mnemonic is "ret" or "retn")
                clues.Add("返回");
            if (mnemonic is "nop" or "fnop")
                clues.Add("空操作");
            if (mnemonic is "cmp" or "test" or "ucomiss" or "ucomisd" or "comiss" or "comisd"
                || mnemonic.StartsWith("j", StringComparison.Ordinal) && mnemonic != "jmp"
                || mnemonic.StartsWith("cmov", StringComparison.Ordinal))
                clues.Add("比较与分支");

            bool isDecrement = mnemonic is "sub" or "dec" or "sbb" or "subss" or "subsd" or "vsubss" or "vsubsd" or "fsub" or "fsubp";
            if (isNopPatch && isDecrement)
            {
                clues.Add("恢复片段有减法");
                clues.Add("空操作");
            }
            else if (hasMemDest && (mnemonic.StartsWith("mov", StringComparison.Ordinal)
                || mnemonic.StartsWith("vmov", StringComparison.Ordinal)
                || mnemonic is "add" or "sub" or "inc" or "dec" or "addss" or "subss" or "addsd" or "subsd" or "fstp" or "fistp" or "xadd"))
            {
                clues.Add("写入");
                if (text.Contains("qword", StringComparison.Ordinal)
                    || text.Contains("rax", StringComparison.Ordinal) || text.Contains("rbx", StringComparison.Ordinal)
                    || text.Contains("rcx", StringComparison.Ordinal) || text.Contains("rdx", StringComparison.Ordinal)
                    || text.Contains("rsi", StringComparison.Ordinal) || text.Contains("rdi", StringComparison.Ordinal)
                    || text.Contains("r8", StringComparison.Ordinal) || text.Contains("r9", StringComparison.Ordinal))
                {
                    if (mnemonic is "mov" or "movq" or "xchg")
                        clues.Add("宽寄存器写入");
                }
            }
        }

        if (isNopPatch && !clues.Contains("空操作"))
            clues.Add("空操作");
        if (hasComparisonNearby)
            clues.Add("比较与分支");
        if (hasFactionHint)
            clues.Add("阵营语义词");

        var sorted = clues.ToList();
        sorted.Sort(StringComparer.Ordinal);
        return sorted;
    }

    static string? GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
