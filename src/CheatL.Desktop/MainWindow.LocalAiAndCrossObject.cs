using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.Desktop;

internal sealed record CrossObjectHighlight(
    string Identity,
    string ObjectLabel,
    string FieldName,
    string DisplayTitle,
    string Value,
    int Score,
    bool CanApply);

internal sealed record ObjectSwitcherPill(
    string Identity,
    string Label,
    bool IsSelected,
    int FieldCount);

internal sealed record SnapbackSourceHint(
    string TargetIdentity,
    string TargetObjectLabel,
    string TargetFieldName,
    string TargetFieldLabel,
    string TargetFieldValue);

internal sealed record BuiltinSwitchHighlight(string Identity, EngineAttribute Field, string TargetValue,
    bool IsBooleanSwitch, bool CanApply)
{
    public string FieldName => Field.Name;
    public string CurrentValue => Field.Value;
    public string? StorageBinding => Field.StorageBinding;
    public string DisplayTitle => TrainerFieldLocalization.LocalizedTitle(Field, PanelLanguage.Current.Code);
    public string KindLabel => PanelLanguage.Current[IsBooleanSwitch ? "Quick.BuiltinToggle" : "Quick.BuiltinMultiplier"];
    public bool IsSwitchOn => IsBooleanSwitch && TargetValue == "false";
    public string ValueText => IsBooleanSwitch
        ? PanelLanguage.Current[TargetValue == "false" ? "Quick.Enabled" : "Quick.Disabled"]
        : $"{double.Parse(CurrentValue, System.Globalization.CultureInfo.InvariantCulture):G4}×";
    public string PillText => IsBooleanSwitch
        ? $"{DisplayTitle} · {ValueText}"
        : $"{DisplayTitle} {ValueText}→{TargetValue}×";
    public string ActionText => IsBooleanSwitch
        ? PanelLanguage.Current[TargetValue == "true" ? "Trainer.Enable" : "Trainer.Disable"]
        : TargetValue == "1" ? PanelLanguage.Current["Quick.ResetMultiplier"]
        : new PanelLanguage.Fragment("Quick.SetMultiplier", TargetValue).Render();
}

public partial class MainWindow
{
    readonly LocalModelEndpoint localModelEndpoint = new();
    LocalModelStatus localModelStatus = LocalModelStatus.Offline;
    LocalAiTier selectedAiTier = LocalAiTier.ZeroModelT0;
    bool localAiAutoAdapt = true;
    HardwareTierRecommendation? hardwareAiRecommendation;
    LocalAiInventory? lastAiInventory;
    Process? managedOllamaProcess;
    PanelLanguage.Fragment? localModelLastError;
    bool localModelStarting;
    bool localModelStopping;
    bool localModelAutoWarmAttempted;

    internal string ActiveAiShortName() => selectedAiTier == LocalAiTier.ZeroModelT0
        ? "T0"
        : LocalAiModels.ForTier(selectedAiTier).ShortName + (LocalOllamaRuntime.ForcePureCpu ? "·CPU" : "");

    HardwareTierRecommendation GetHardwareAiRecommendation() =>
        hardwareAiRecommendation ??= LocalHardwareAdvisor.Recommend();

    internal static bool IsDedicatedInventoryPlayer(EnginePlayer player) =>
        string.Equals(player.Identity, "native:rtti-inventory", StringComparison.Ordinal)
        || player.Identity.EndsWith(":inventory", StringComparison.Ordinal);

    internal static IReadOnlyList<EnginePlayer> OrderGenericPlayers(EngineSnapshot snapshot,
        Func<EngineSnapshot, EnginePlayer, TrainerRankSnapshot> ranker)
    {
        if (!snapshot.GenericReadOnly || snapshot.Players.Count <= 1)
            return snapshot.Players;

        return snapshot.Players
            .Select((player, index) => (Player: player, Index: index, IsInventory: IsDedicatedInventoryPlayer(player), Score: ScoreGenericPlayer(snapshot, player, ranker)))
            .OrderByDescending(item => item.Score.Writable > 0 ? 1 : 0)
            .ThenByDescending(item => item.Score.Readable > 0 ? 1 : 0)
            .ThenBy(item => item.IsInventory ? 1 : 0)
            .ThenByDescending(item => item.Score.TotalScore)
            .ThenByDescending(item => item.Score.Readable)
            .ThenBy(item => item.Index)
            .Select(item => item.Player)
            .ToArray();
    }

    internal static IReadOnlyList<EngineAttribute> CandidateAttributesForPlayer(EnginePlayer player)
    {
        if (player.Fields.Count > 0) return player.Fields;
        if (player.CandidatePreview is not { Count: > 0 } preview) return [];
        return preview.Select(item => new EngineAttribute(item.Name, item.Value, item.Type)).ToArray();
    }

    static (int Writable, int Readable, int TotalScore) ScoreGenericPlayer(EngineSnapshot snapshot, EnginePlayer player,
        Func<EngineSnapshot, EnginePlayer, TrainerRankSnapshot> ranker)
    {
        var attrs = CandidateAttributesForPlayer(player);
        int writable = player.Fields.Count(field => TrainerCatalog.CanShowInQuickPanel(snapshot, field)
            && !TrainerRow.IsDerivedCacheAttribute(field));
        int readable = attrs.Count(TrainerCatalog.HasScalarReading);
        var ranks = ranker(snapshot, player);
        var fieldScores = attrs
            .Where(TrainerCatalog.IsScalarField)
            .Select(field => ranks.Fields.TryGetValue(field.Name, out var detail) ? detail.Score : 0)
            .OrderDescending()
            .ToArray();
        int topScore = fieldScores.Length == 0 ? 0
            : fieldScores[0] > 0 ? fieldScores.Where(score => score > 0).Take(4).Sum()
            : fieldScores[0];
        int translated = attrs.Count(field => TrainerCatalog.IsScalarField(field)
            && TrainerCatalog.HasScalarReading(field)
            && ranks.Fields.TryGetValue(field.Name, out var detail)
            && IsTrainerLabel(detail.Label));
        int hint = ScriptRoleHint(player.DisplayName, player.Identity);
        int evidenceBonus = player.Fields.Count == 0 ? 0 : Math.Max(0, player.Fields.Max(field => field.EvidenceRank)) * 4;
        return (writable, readable, topScore + writable * 6 + translated * 4 + hint + evidenceBonus);
    }

    static int ScriptRoleHint(string displayName, string identity)
    {
        string text = (displayName + " " + identity).ToLowerInvariant();
        if (text.Contains("player", StringComparison.Ordinal) || text.Contains("character", StringComparison.Ordinal)
            || text.Contains("hero", StringComparison.Ordinal) || text.Contains("actor", StringComparison.Ordinal)
            || text.Contains("vehicle", StringComparison.Ordinal))
            return 14;
        if (text.Contains("manager", StringComparison.Ordinal) || text.Contains("global", StringComparison.Ordinal)
            || text.Contains("stats", StringComparison.Ordinal) || text.Contains("state", StringComparison.Ordinal))
            return 5;
        if (text.Contains("obstacle", StringComparison.Ordinal) || text.Contains("bullet", StringComparison.Ordinal)
            || text.Contains("projectile", StringComparison.Ordinal) || text.Contains("particle", StringComparison.Ordinal)
            || text.Contains("menu", StringComparison.Ordinal))
            return -8;
        return 0;
    }

    internal static IReadOnlyList<BuiltinSwitchHighlight> BuildBuiltinSwitchHighlights(
        EngineSnapshot snapshot,
        string? activeIdentity)
    {
        if (!snapshot.Complete || snapshot.WatchOnly || snapshot.Players.Count == 0)
            return [];

        var results = new List<BuiltinSwitchHighlight>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var player in snapshot.Players)
        {
            if (IsDedicatedInventoryPlayer(player)) continue;
            bool isPrimary = string.Equals(player.Identity, activeIdentity, StringComparison.Ordinal);
            foreach (var field in player.Fields)
            {
                if (string.Equals(field.Name, "engine.TimeScale", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(field.Name, "Time.timeScale", StringComparison.OrdinalIgnoreCase))
                    continue;
                bool canApply = TrainerCatalog.CanApply(snapshot, field);
                if (!canApply) continue;

                bool isBoolSwitch = field.Type == "Bool" && TrainerCatalog.IsTentativeGameSwitch(field);
                bool isNativeMult = !isBoolSwitch && isPrimary && IsNativeGameplayMultiplierField(field);
                if (!isBoolSwitch && !isNativeMult) continue;

                string dedup = $"{player.Identity}:{field.Name}";
                if (!seen.Add(dedup)) continue;

                if (isBoolSwitch)
                {
                    bool isOn = field.Value.Equals("true", StringComparison.OrdinalIgnoreCase) || field.Value == "1";
                    results.Add(new(player.Identity, field, isOn ? "false" : "true", true, true));
                }
                else
                {
                    if (!double.TryParse(field.Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double cur)
                        || !double.IsFinite(cur) || cur <= 0 || cur > 1000)
                        continue;
                    double nextVal = cur < 1.5 ? 2.0 : cur < 4.5 ? 5.0 : 1.0;
                    string nextText = nextVal.ToString("G4", System.Globalization.CultureInfo.InvariantCulture);
                    results.Add(new(player.Identity, field, nextText, false, true));
                }
            }
        }

        return results
            .OrderByDescending(r => r.IsBooleanSwitch)
            .ThenBy(r => r.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .Take(16)
            .ToArray();
    }

    static bool IsNativeGameplayMultiplierField(EngineAttribute field)
    {
        if (field.Type is not ("Float32" or "Float64")) return false;
        string lower = (field.Name + " " + field.SourceName).ToLowerInvariant();
        if (lower.Contains("timescale", StringComparison.Ordinal)
            || lower.Contains("camera", StringComparison.Ordinal)
            || lower.Contains("audio", StringComparison.Ordinal)
            || lower.Contains("sound", StringComparison.Ordinal)
            || lower.Contains("volume", StringComparison.Ordinal)
            || lower.Contains("ui", StringComparison.Ordinal)
            || lower.Contains("font", StringComparison.Ordinal)
            || lower.Contains("anim", StringComparison.Ordinal)
            || lower.Contains("shake", StringComparison.Ordinal)
            || lower.Contains("particle", StringComparison.Ordinal)
            || lower.Contains("shadow", StringComparison.Ordinal)
            || lower.Contains("lod", StringComparison.Ordinal))
            return false;
        bool hasMultToken = lower.Contains("multiplier", StringComparison.Ordinal)
            || lower.Contains("mult", StringComparison.Ordinal)
            || lower.EndsWith("scale", StringComparison.Ordinal)
            || lower.Contains("rate", StringComparison.Ordinal);
        if (!hasMultToken) return false;
        return lower.Contains("exp", StringComparison.Ordinal)
            || lower.Contains("gold", StringComparison.Ordinal)
            || lower.Contains("coin", StringComparison.Ordinal)
            || lower.Contains("money", StringComparison.Ordinal)
            || lower.Contains("drop", StringComparison.Ordinal)
            || lower.Contains("loot", StringComparison.Ordinal)
            || lower.Contains("damage", StringComparison.Ordinal)
            || lower.Contains("dmg", StringComparison.Ordinal)
            || lower.Contains("atk", StringComparison.Ordinal)
            || lower.Contains("attack", StringComparison.Ordinal)
            || lower.Contains("speed", StringComparison.Ordinal)
            || lower.Contains("move", StringComparison.Ordinal)
            || lower.Contains("gain", StringComparison.Ordinal)
            || lower.Contains("grow", StringComparison.Ordinal)
            || lower.Contains("heal", StringComparison.Ordinal)
            || lower.Contains("cooldown", StringComparison.Ordinal)
            || lower.Contains("cd", StringComparison.Ordinal)
            || lower.Contains("score", StringComparison.Ordinal)
            || lower.Contains("research", StringComparison.Ordinal)
            || lower.Contains("gather", StringComparison.Ordinal);
    }

    internal static IReadOnlyList<CrossObjectHighlight> BuildCrossObjectHighlights(
        EngineSnapshot snapshot,
        string? activeIdentity,
        Func<EngineSnapshot, EnginePlayer, TrainerRankSnapshot> ranker)
    {
        if (!snapshot.Complete || snapshot.Players.Count <= 1)
            return [];

        var rankedEntries = new List<(int PlayerIndex, CrossObjectHighlight Item)>();
        for (int playerIdx = 0; playerIdx < snapshot.Players.Count; playerIdx++)
        {
            var player = snapshot.Players[playerIdx];
            if (player.Identity == activeIdentity) continue;
            var attrs = CandidateAttributesForPlayer(player);
            if (attrs.Count == 0) continue;
            var ranks = ranker(snapshot, player);
            string objectLabel = ShortObjectLabel(player.DisplayName);
            foreach (var field in attrs)
            {
                if (!TrainerCatalog.IsScalarField(field) || !TrainerCatalog.HasScalarReading(field)
                    || TrainerRow.IsDerivedCacheAttribute(field))
                    continue;
                if (field.Type == "Bool" && field.Value.Equals("false", StringComparison.OrdinalIgnoreCase) && !field.CanTrialWrite)
                    continue;

                bool canApply = TrainerCatalog.CanApply(snapshot, field);
                ranks.Fields.TryGetValue(field.Name, out var detail);
                string title = detail?.Label ?? TrainerCatalog.ChineseTitle(field);
                bool adapterCore = string.Equals(field.Group, "核心状态", StringComparison.Ordinal);
                bool nonZero = double.TryParse(field.Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double num) && Math.Abs(num) > 1e-9;
                bool isLiveCapacityOrResource = adapterCore && nonZero
                    && (title.Contains("补给", StringComparison.Ordinal)
                        || title.Contains("人口", StringComparison.Ordinal)
                        || title.Contains("居民", StringComparison.Ordinal)
                        || title.Contains("产出", StringComparison.Ordinal)
                        || title.Contains("资源", StringComparison.Ordinal)
                        || field.Name.Contains("supply", StringComparison.OrdinalIgnoreCase)
                        || field.Name.Contains("population", StringComparison.OrdinalIgnoreCase));
                int score = (detail?.Score ?? 0) + (canApply ? 20 : 0) + (detail != null && IsTrainerLabel(detail.Label) ? 8 : 0)
                    + (adapterCore && nonZero ? 14 : 0)
                    + (isLiveCapacityOrResource ? 48 : 0);
                rankedEntries.Add((playerIdx, new(player.Identity, objectLabel, field.Name, title, field.Value, score, canApply)));
            }
        }

        var perObjectTop = rankedEntries
            .GroupBy(e => e.Item.Identity, StringComparer.Ordinal)
            .SelectMany(group => group
                .OrderByDescending(e => e.Item.CanApply)
                .ThenByDescending(e => e.Item.Score)
                .ThenBy(e => e.Item.FieldName, StringComparer.OrdinalIgnoreCase)
                .Take(3))
            .OrderByDescending(e => e.Item.CanApply)
            .ThenByDescending(e => e.Item.Score)
            .ThenBy(e => e.PlayerIndex)
            .ThenBy(e => e.Item.FieldName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var selected = new List<CrossObjectHighlight>(12);
        var titleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var pickedKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in perObjectTop)
        {
            if (selected.Count >= 12) break;
            int cnt = titleCounts.TryGetValue(entry.Item.DisplayTitle, out int c) ? c : 0;
            if (cnt >= 2) continue;
            string dedup = $"{entry.Item.Identity}:{entry.Item.FieldName}";
            if (!pickedKeys.Add(dedup)) continue;
            selected.Add(entry.Item);
            titleCounts[entry.Item.DisplayTitle] = cnt + 1;
        }
        if (selected.Count < 12)
        {
            foreach (var entry in perObjectTop)
            {
                if (selected.Count >= 12) break;
                string dedup = $"{entry.Item.Identity}:{entry.Item.FieldName}";
                if (!pickedKeys.Add(dedup)) continue;
                selected.Add(entry.Item);
            }
        }
        return selected.ToArray();
    }

    static string ShortObjectLabel(string displayName)
    {
        string text = displayName.Trim();
        int bullet = text.IndexOf(" · ", StringComparison.Ordinal);
        if (bullet > 0)
        {
            int openParen = text.LastIndexOf('（', bullet);
            int closeParen = openParen >= 0 ? text.IndexOf('）', bullet) : -1;
            if (openParen < 0 || closeParen < 0)
                text = text[..bullet].Trim();
        }
        int slash = text.LastIndexOfAny(['/', '\\']);
        return slash >= 0 && slash + 1 < text.Length ? text[(slash + 1)..] : text;
    }

    static string CompactPillObjectLabel(string displayName)
    {
        string text = ShortObjectLabel(displayName);
        // Strip verbose count-only parentheticals like "（304 项数值 · 命中 429 项官方变量名）" while keeping
        // informative stat summaries like "（提供补给 20 · 生命 1270）".
        int open = text.IndexOf('（');
        if (open > 0)
        {
            string inside = text[open..];
            if (inside.Contains("项数值", StringComparison.Ordinal) || inside.Contains("项属性", StringComparison.Ordinal))
                text = text[..open].Trim();
        }
        return text;
    }

    internal static IReadOnlyList<ObjectSwitcherPill> BuildObjectSwitcherPills(
        EngineSnapshot snapshot,
        string? activeIdentity)
    {
        if (!snapshot.Complete || snapshot.Players.Count <= 1)
            return [];

        var eligible = snapshot.Players
            .Where(p => !IsDedicatedInventoryPlayer(p) && p.Fields.Count > 0)
            .ToList();
        if (eligible.Count <= 1) return [];

        const int MaxInlinePills = 5;
        var chosen = eligible.Take(MaxInlinePills).ToList();
        if (!string.IsNullOrEmpty(activeIdentity)
            && !chosen.Any(p => string.Equals(p.Identity, activeIdentity, StringComparison.Ordinal))
            && eligible.FirstOrDefault(p => string.Equals(p.Identity, activeIdentity, StringComparison.Ordinal)) is { } activePlayer)
        {
            chosen[^1] = activePlayer;
        }

        return chosen.Select(p => new ObjectSwitcherPill(
            p.Identity,
            CompactPillObjectLabel(p.DisplayName),
            string.Equals(p.Identity, activeIdentity, StringComparison.Ordinal),
            p.Fields.Count)).ToArray();
    }

    static readonly string[][] SnapbackSemanticGroups =
    [
        ["补给", "人口", "居民", "劳动力", "supply", "population", "resident", "manpower", "housing"],
        ["生命", "血量", "health", "hp", "vital"],
        ["攻击", "伤害", "attack", "atk", "damage", "dmg"],
        ["防御", "护甲", "护盾", "defense", "def", "armor", "shield"],
        ["金钱", "金币", "货币", "gold", "money", "coin", "cash"],
        ["食物", "粮食", "food", "grain", "ration"],
        ["木材", "物资", "建材", "wood", "lumber", "material"],
        ["矿石", "石材", "铁矿", "ore", "stone", "iron"],
        ["弹药", "子弹", "ammo", "bullet", "clip", "magazine"],
        ["体力", "耐力", "精力", "stamina", "energy"],
        ["魔力", "法力", "蓝量", "mana", "mp"]
    ];

    static readonly string[] SourceProviderTokens =
    [
        "提供", "上限", "基础", "最大", "产出", "生产力", "max", "base", "cap", "provide", "limit", "capacity", "income"
    ];

    internal static SnapbackSourceHint? FindRelatedCrossObjectSource(
        EngineSnapshot? snapshot,
        string? activeIdentity,
        EngineAttribute field)
    {
        if (snapshot is not { Complete: true, WatchOnly: false, Players.Count: > 1 })
            return null;

        string srcHaystack = $"{field.Label} {field.SourceName} {field.Name}".ToLowerInvariant();
        var matchedGroups = new List<int>(2);
        for (int g = 0; g < SnapbackSemanticGroups.Length; g++)
        {
            if (SnapbackSemanticGroups[g].Any(tok => srcHaystack.Contains(tok, StringComparison.Ordinal)))
                matchedGroups.Add(g);
        }
        if (matchedGroups.Count == 0) return null;

        SnapbackSourceHint? best = null;
        int bestScore = int.MinValue;

        for (int pIdx = 0; pIdx < snapshot.Players.Count; pIdx++)
        {
            var player = snapshot.Players[pIdx];
            if (string.Equals(player.Identity, activeIdentity, StringComparison.Ordinal)
                || IsDedicatedInventoryPlayer(player))
                continue;

            string objLabel = CompactPillObjectLabel(player.DisplayName);
            foreach (var cand in player.Fields)
            {
                if (cand.Type == "Bool" || !TrainerCatalog.CanApply(snapshot, cand)
                    || !TrainerCatalog.HasScalarReading(cand) || TrainerRow.IsDerivedCacheAttribute(cand))
                    continue;
                if (string.Equals(cand.Name, field.Name, StringComparison.Ordinal))
                    continue;

                string candHaystack = $"{cand.Label} {cand.SourceName} {cand.Name}".ToLowerInvariant();
                bool sharesGroup = false;
                foreach (int g in matchedGroups)
                {
                    if (SnapbackSemanticGroups[g].Any(tok => candHaystack.Contains(tok, StringComparison.Ordinal)))
                    {
                        sharesGroup = true;
                        break;
                    }
                }
                if (!sharesGroup) continue;

                bool positiveVal = double.TryParse(cand.Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double num) && num > 0;
                bool isProvider = SourceProviderTokens.Any(tok => candHaystack.Contains(tok, StringComparison.Ordinal));
                bool isCore = string.Equals(cand.Group, "核心状态", StringComparison.Ordinal);

                int score = (isProvider ? 50 : 10)
                    + (positiveVal ? 35 : -20)
                    + (isCore ? 20 : 0)
                    - pIdx * 4;
                if (score > bestScore)
                {
                    bestScore = score;
                    string candTitle = string.IsNullOrWhiteSpace(cand.Label) ? TrainerCatalog.ChineseTitle(cand) : cand.Label;
                    best = new SnapbackSourceHint(player.Identity, objLabel, cand.Name, candTitle, cand.Value);
                }
            }
        }

        return bestScore > 0 ? best : null;
    }

    TrainerTranslationField[] CollectCrossObjectTranslationFields(EngineSnapshot snapshot, EnginePlayer activePlayer,
        string engine, IEnumerable<EngineAttribute> priorityFields, int limit)
    {
        var collected = new List<TrainerTranslationField>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Append(EngineAttribute field)
        {
            if (collected.Count >= limit) return;
            var item = DescribeTrainerField(field, engine, trainerRankingPriors);
            string packContext = ActiveGamePackIndexFor(snapshot) != null ? currentGamePackContext : "";
            if (TrainerTranslationMetadata(engine, item, currentResolvedGenreKey, packContext) is not { } metadata) return;
            string dedup = $"{metadata.Owner}:{metadata.Field}:{metadata.Type}:{metadata.Genre}";
            if (seen.Add(dedup)) collected.Add(metadata);
        }

        foreach (var field in priorityFields) Append(field);
        if (snapshot.GenericReadOnly && snapshot.Players.Count > 1 && collected.Count < limit)
        {
            foreach (var player in snapshot.Players)
            {
                if (player.Identity == activePlayer.Identity) continue;
                foreach (var field in CandidateAttributesForPlayer(player).Where(TrainerCatalog.HasScalarReading))
                {
                    if (collected.Count >= limit) break;
                    Append(field);
                }
                if (collected.Count >= limit) break;
            }
        }
        return collected.ToArray();
    }

    internal async Task RefreshLocalAiInventoryAsync()
    {
        int version = ++healthVersion;
        var hwRec = GetHardwareAiRecommendation();
        var inv = await localModelEndpoint.ProbeInventoryAsync();
        if (version != healthVersion || closing || localModelStarting || localModelStopping) return;
        ApplyLocalAiInventoryProbe(inv, hwRec);
    }

    internal void ApplyLocalAiInventoryProbe(LocalAiInventory inv, HardwareTierRecommendation hwRec)
    {
        lastAiInventory = inv;
        if (inv.Online) localModelLastError = null;
        if (!localAiAutoAdapt && selectedAiTier == LocalAiTier.ZeroModelT0)
        {
            UpdateLocalAiIndicators(inv.Online ? LocalModelStatus.ColdInstalled : LocalModelStatus.Offline);
            return;
        }

        // 1. If any compatible model is already resident in Ollama (on 11435 or 11434), attach to it seamlessly!
        if (localAiAutoAdapt && inv.Online && inv.ResidentTags.Count > 0)
        {
            foreach (var tier in new[] { LocalAiTier.Enhanced7B, LocalAiTier.Light3B })
            {
                var (resolvedTier, residentTag) = LocalOllamaRuntime.ResolveInstalledModel(tier, inv.ResidentTags, allowSafeDowngrade: false);
                if (!string.IsNullOrEmpty(residentTag))
                {
                    selectedAiTier = resolvedTier;
                    LocalTrainerTranslator.ActiveModel = residentTag;
                    LocalOllamaRuntime.ForcePureCpu = LocalHardwareAdvisor.ShouldForcePureCpuForTier(resolvedTier, hwRec.Hardware);
                    UpdateLocalAiIndicators(LocalModelStatus.ResidentReady);
                    return;
                }
            }
        }

        // 2. When the user has not enabled a local model yet (still on T0), stay calmly on T0
        //    ("Local AI: off") instead of flagging a false "AI offline / not loaded" warning on launch.
        if (localAiAutoAdapt && selectedAiTier == LocalAiTier.ZeroModelT0)
        {
            if (hwRec.RecommendedTier != LocalAiTier.ZeroModelT0)
            {
                var (resolvedTier, bestTag) = inv.Online
                    ? LocalOllamaRuntime.ResolveInstalledModel(hwRec.RecommendedTier, inv.InstalledTags, allowSafeDowngrade: true)
                    : (hwRec.RecommendedTier, null);
                LocalTrainerTranslator.ActiveModel = bestTag ?? LocalAiModels.ForTier(resolvedTier).ModelTag;
                LocalOllamaRuntime.ForcePureCpu = inv.Online && !string.IsNullOrEmpty(bestTag)
                    ? LocalHardwareAdvisor.ShouldForcePureCpuForTier(resolvedTier, hwRec.Hardware)
                    : hwRec.UsePureCpu;
            }
            else
            {
                LocalOllamaRuntime.ForcePureCpu = true;
            }
            UpdateLocalAiIndicators(inv.Online ? LocalModelStatus.ColdInstalled : LocalModelStatus.Offline);
            return;
        }

        // 3. Otherwise (a tier was explicitly enabled or attached), reconcile status against current inventory.
        if (localAiAutoAdapt)
        {
            if (hwRec.RecommendedTier == LocalAiTier.ZeroModelT0)
            {
                selectedAiTier = LocalAiTier.ZeroModelT0;
                LocalOllamaRuntime.ForcePureCpu = true;
                UpdateLocalAiIndicators(inv.Online ? LocalModelStatus.ColdInstalled : LocalModelStatus.Offline);
                return;
            }
            if (inv.Online)
            {
                var (resolvedTier, bestTag) = LocalOllamaRuntime.ResolveInstalledModel(hwRec.RecommendedTier, inv.InstalledTags, allowSafeDowngrade: true);
                if (!string.IsNullOrEmpty(bestTag))
                {
                    selectedAiTier = resolvedTier;
                    LocalTrainerTranslator.ActiveModel = bestTag;
                    LocalOllamaRuntime.ForcePureCpu = LocalHardwareAdvisor.ShouldForcePureCpuForTier(resolvedTier, hwRec.Hardware);
                    UpdateLocalAiIndicators(LocalModelStatus.ColdInstalled);
                    return;
                }
            }
            selectedAiTier = hwRec.RecommendedTier;
            LocalOllamaRuntime.ForcePureCpu = hwRec.UsePureCpu;
        }

        var current = LocalAiModels.ForTier(selectedAiTier);
        var (_, matchedTag) = inv.Online
            ? LocalOllamaRuntime.ResolveInstalledModel(selectedAiTier, inv.InstalledTags, allowSafeDowngrade: false)
            : (selectedAiTier, null);
        LocalTrainerTranslator.ActiveModel = matchedTag ?? current.ModelTag;
        bool hasConfiguredModelsDir = inv.Online && string.IsNullOrEmpty(matchedTag)
            && inv.ActiveEndpoint?.Port != LocalModelEndpoint.DefaultPort
            && LocalModelImporter.HasConfiguredModelsDirectory();
        var status = !inv.Online ? LocalModelStatus.Offline
            : matchedTag != null && inv.IsResident(matchedTag) ? LocalModelStatus.ResidentReady
            : !string.IsNullOrEmpty(matchedTag) || hasConfiguredModelsDir ? LocalModelStatus.ColdInstalled
            : LocalModelStatus.ModelMissing;
        UpdateLocalAiIndicators(status);
    }

    void UpdateLocalAiIndicators(LocalModelStatus status, bool starting = false, bool stopping = false)
    {
        localModelStatus = status;
        var profile = LocalAiModels.ForTier(selectedAiTier);
        string tag = profile.ShortName;
        var file = new PanelLanguage.Fragment(selectedAiTier == LocalAiTier.Enhanced7B ? "Tier.Resources7" : "Tier.Resources3");
        PanelLanguage.Fragment label;
        PanelLanguage.Fragment tip;
        PanelLanguage.Fragment hint;
        string visualState;
        bool isStarting = starting || localModelStarting;
        bool isStopping = stopping || localModelStopping;
        bool busy = isStarting || isStopping;
        if (isStarting)
        {
            label = new PanelLanguage.Fragment("Trainer.LocalAiStarting", tag);
            hint = new PanelLanguage.Fragment("Trainer.StartingHint", tag, file);
            tip = new PanelLanguage.Fragment("Trainer.StartingTip", tag);
            visualState = "starting";
        }
        else if (isStopping)
        {
            label = new PanelLanguage.Fragment("Trainer.LocalAiStopping");
            hint = new PanelLanguage.Fragment("Trainer.StoppingHint");
            tip = new PanelLanguage.Fragment("Trainer.StoppingTip");
            visualState = "starting";
        }
        else
        {
            var warning = CurrentTiers().Warning;
            if (warning != null)
            {
                label = new(warning);
                hint = tip = new("Health.Hint", label, new PanelLanguage.Fragment("Health.Repair"));
                visualState = "warn";
            }
            else if (selectedAiTier == LocalAiTier.ZeroModelT0)
            {
                label = new("Trainer.LocalAiOff");
                hint = new("Trainer.BytesHint");
                tip = new("Trainer.AiIdleHint");
                visualState = "idle";
            }
            else
            {
                label = new("Trainer.LocalAiOn", tag);
                hint = new("Trainer.ResidentHint", tag, file);
                tip = new("Trainer.ResidentTip", tag, file);
                visualState = "active";
            }
        }
        if (LocalAiButton != null)
        {
            label.BindTo(LocalAiButton, Button.ContentProperty);
            tip.BindTo(LocalAiButton, ToolTipProperty);
            LocalAiButton.IsEnabled = !busy;
            LocalAiButton.Tag = visualState;
        }
        if (LocalAiVramHint != null)
        {
            hint.BindTo(LocalAiVramHint, TextBlock.TextProperty);
            tip.BindTo(LocalAiVramHint, ToolTipProperty);
        }
        tierComparison?.RenderSnapshot(CurrentTiers());
        trainer?.SetLocalAiState(label, tip, !busy, visualState);
    }

    void LocalAi_Click(object sender, RoutedEventArgs e) => ShowLocalAiMenu(LocalAiButton);

    internal void ShowLocalAiMenu(FrameworkElement? anchor)
    {
        if (closing || trainerOffline || localModelStarting || localModelStopping) return;
        anchor ??= LocalAiButton;
        if (anchor == null) return;

        BuildLocalAiMenu(anchor, GetHardwareAiRecommendation()).IsOpen = true;
    }

    LocalAiMenu BuildLocalAiMenu(FrameworkElement anchor, HardwareTierRecommendation advice)
    {
        var menu = new LocalAiMenu(CurrentTiers(), advice, localAiAutoAdapt,
            lastAiInventory?.ActiveEndpoint?.Port) { PlacementTarget = anchor };
        menu.Auto.Click += (_, _) => _ = SelectHardwareAdaptiveLocalAiAsync();
        menu.Light.Click += (_, _) => Select(LocalAiTier.Light3B);
        menu.Enhanced.Click += (_, _) => Select(LocalAiTier.Enhanced7B);
        menu.Off.Click += (_, _) => Select(LocalAiTier.ZeroModelT0);
        menu.Setup.Click += (_, _) => ShowLocalSetup(Window.GetWindow(anchor) ?? this);
        menu.Compare.Click += (_, _) => ShowTierComparison(Window.GetWindow(anchor) ?? this);
        return menu;

        void Select(LocalAiTier tier)
        {
            localAiAutoAdapt = false;
            _ = SelectLocalAiTierAsync(tier);
        }
    }

    bool InLocalCooldown => trainerTranslator?.GetCooldownState().InBackoff == true ||
        trainerFieldAdvisor?.GetCooldownState().InBackoff == true;
    DateTimeOffset guideFailedUntil;
    bool GuidancePaused => guideFailedUntil > DateTimeOffset.UtcNow;

    void OnGuidanceStatus(bool failed)
    {
        if (closing || localModelStarting || localModelStopping) return;
        guideFailedUntil = failed ? DateTimeOffset.UtcNow.AddSeconds(30) : default;
        UpdateLocalAiIndicators(localModelStatus);
    }

    LocalTierPresentation CurrentTiers()
    {
        bool loading = localModelStarting || localModelStopping;
        var state = LocalTierPresentation.From(loading ? LocalModelStatus.Offline : localModelStatus,
            selectedAiTier, LocalTrainerTranslator.ActiveModel, lastAiInventory, DateTimeOffset.UtcNow);
        string? warning = loading ? null : LocalTierPresentation.WarningKey(selectedAiTier, localModelStatus,
            GuidancePaused ? "Tier.Timeout" : localModelLastError?.Key, InLocalCooldown,
            state.Active == selectedAiTier);
        return warning == null ? state : state with { Active = LocalAiTier.ZeroModelT0, Warning = warning };
    }

    // Only while a model is resident. The ordinary UI timer never loads or warms a model.
    DateTimeOffset nextHealthRead, nextHealthRender;
    bool healthReadPending;
    int healthVersion;
    readonly CancellationTokenSource healthLifetime = new();

    void RefreshResidentStatus()
    {
        if (closing || trainerOffline || localModelStarting || localModelStopping ||
            selectedAiTier == LocalAiTier.ZeroModelT0 || localModelStatus != LocalModelStatus.ResidentReady) return;
        var now = DateTimeOffset.UtcNow;
        if (now < nextHealthRender) return;
        nextHealthRender = now.AddSeconds(1);
        if ((LocalAiButton.Tag as string == "warn") != (CurrentTiers().Warning != null))
            UpdateLocalAiIndicators(localModelStatus);
        if (healthReadPending || now < nextHealthRead) return;
        _ = CheckResidentAsync(localModelEndpoint.ProbeInventoryAsync);
    }

    async Task CheckResidentAsync(Func<CancellationToken,Task<LocalAiInventory>> probe)
    {
        if (healthReadPending) return;
        int version = healthVersion;
        string model = LocalTrainerTranslator.ActiveModel;
        healthReadPending = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(healthLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            LocalAiInventory? inventory = null;
            bool timedOut = false;
            try { inventory = await probe(timeout.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException
                or ObjectDisposedException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException)
            { timedOut = ex is OperationCanceledException or TimeoutException; }
            if (closing || version != healthVersion || model != LocalTrainerTranslator.ActiveModel ||
                localModelStarting || localModelStopping || selectedAiTier == LocalAiTier.ZeroModelT0) return;
            lastAiInventory = inventory;
            localModelLastError = timedOut ? new("Tier.Timeout") : null;
            var status = inventory?.Online != true ? LocalModelStatus.Offline :
                inventory.IsResident(model) ? LocalModelStatus.ResidentReady :
                inventory.IsInstalled(model) ? LocalModelStatus.ColdInstalled : LocalModelStatus.ModelMissing;
            UpdateLocalAiIndicators(status);
        }
        finally
        {
            nextHealthRead = DateTimeOffset.UtcNow.AddSeconds(15);
            healthReadPending = false;
        }
    }

    TierComparisonWindow? tierComparison;
    LocalSetupWindow? localSetupWindow;

    void CompareTiers_Click(object sender, RoutedEventArgs e) => ShowTierComparison(this);

    void ShowLocalSetup(Window owner)
    {
        if (closing) return;
        if (localSetupWindow != null) { localSetupWindow.Activate(); return; }
        localSetupWindow = new LocalSetupWindow(
            CurrentTiers,
            EnsureOllamaReadyForImportAsync,
            async () =>
            {
                await RefreshLocalAiInventoryAsync();
                RefreshTrainer();
            })
        { Owner = owner };
        try { localSetupWindow.ShowDialog(); }
        finally { localSetupWindow = null; }
    }

    async Task<bool> EnsureOllamaReadyForImportAsync()
    {
        var inv = await localModelEndpoint.ProbeInventoryAsync();
        if (inv.Online)
        {
            lastAiInventory = inv;
            return true;
        }
        var (launched, _) = await TryLaunchLocal3BServerAsync();
        if (!launched) return false;
        for (int i = 0; i < 12 && !closing; i++)
        {
            await Task.Delay(350);
            inv = await localModelEndpoint.ProbeInventoryAsync();
            if (inv.Online)
            {
                lastAiInventory = inv;
                return true;
            }
        }
        return false;
    }

    void ShowTierComparison(Window owner)
    {
        if (closing) return;
        if (tierComparison != null) { tierComparison.Activate(); return; }
        tierComparison = new TierComparisonWindow(CurrentTiers()) { Owner = owner };
        try { tierComparison.ShowDialog(); }
        finally { tierComparison = null; }
    }

    async Task SelectHardwareAdaptiveLocalAiAsync()
    {
        if (closing || trainerOffline || localModelStarting || localModelStopping) return;
        localAiAutoAdapt = true;
        var hwRec = GetHardwareAiRecommendation();
        if (hwRec.RecommendedTier == LocalAiTier.ZeroModelT0)
        {
            await DisableLocalAiAsync();
            return;
        }
        await SelectLocalAiTierAsync(hwRec.RecommendedTier, allowSafeDowngrade: true);
    }

    async Task DisableLocalAiAsync()
    {
        if (closing || trainerOffline || localModelStarting || localModelStopping) return;
        healthVersion++;
        guideFailedUntil = default;
        localModelStopping = true;
        UpdateLocalAiIndicators(localModelStatus, stopping: true);
        try
        {
            var invBefore = await localModelEndpoint.ProbeInventoryAsync();
            if (invBefore.Online)
            {
                foreach (string resident in invBefore.ResidentTags)
                    await localModelEndpoint.UnloadAsync(resident);
            }
            StopManagedOllamaProcess();
            if (!closing)
            {
                selectedAiTier = LocalAiTier.ZeroModelT0;
                localModelLastError = null;
                ResetTrainerTranslations();
                lastAiInventory = await localModelEndpoint.ProbeInventoryAsync();
                var nextStatus = lastAiInventory.Online ? LocalModelStatus.ColdInstalled : LocalModelStatus.Offline;
                localModelStatus = nextStatus;
            }
        }
        finally
        {
            localModelStopping = false;
            if (!closing)
            {
                UpdateLocalAiIndicators(localModelStatus);
                RefreshTrainer();
            }
        }
    }

    async Task SelectLocalAiTierAsync(LocalAiTier tier, bool allowSafeDowngrade = false)
    {
        if (closing || trainerOffline || localModelStarting || localModelStopping) return;
        if (tier == LocalAiTier.ZeroModelT0)
        {
            await DisableLocalAiAsync();
            return;
        }

        var hwRec = GetHardwareAiRecommendation();
        bool sameRunning = localModelStatus == LocalModelStatus.ResidentReady && selectedAiTier == tier && CurrentTiers().Active == tier;
        if (sameRunning)
        {
            var tCooldown = trainerTranslator?.GetCooldownState() ?? default;
            var aCooldown = trainerFieldAdvisor?.GetCooldownState() ?? default;
            if (tCooldown.InBackoff || aCooldown.InBackoff)
            {
                trainerTranslator?.ResetBackoff();
                trainerFieldAdvisor?.ResetBackoff();
                trainerLastRanks = null;
                UpdateLocalAiIndicators(LocalModelStatus.ResidentReady);
                RefreshTrainer();
            }
            return;
        }

        bool tierChanged = selectedAiTier != tier;
        selectedAiTier = tier;
        var profile = LocalAiModels.ForTier(tier);
        LocalTrainerTranslator.ActiveModel = profile.ModelTag;
        LocalOllamaRuntime.ForcePureCpu = LocalHardwareAdvisor.ShouldForcePureCpuForTier(tier, hwRec.Hardware);

        healthVersion++;
        guideFailedUntil = default;
        localModelStarting = true;
        localModelLastError = null;
        UpdateLocalAiIndicators(localModelStatus, starting: true);
        try
        {
            var inv = await localModelEndpoint.ProbeInventoryAsync();
            if (closing) return;
            var (_, preTag) = inv.Online
                ? LocalOllamaRuntime.ResolveInstalledModel(tier, inv.InstalledTags, allowSafeDowngrade)
                : (tier, null);
            bool needManagedLaunch = !inv.Online
                || (string.IsNullOrEmpty(preTag)
                    && inv.ActiveEndpoint?.Port != LocalModelEndpoint.DefaultPort
                    && !string.IsNullOrEmpty(ResolveOllamaModelsDirectory()));
            if (needManagedLaunch)
            {
                var (launchedOk, launchError) = await TryLaunchLocal3BServerAsync();
                if (closing) return;
                if (launchedOk)
                {
                    for (int i = 0; i < 38 && !closing; i++)
                    {
                        if (managedOllamaProcess is { HasExited: true })
                        {
                            localModelLastError = new("Tier.Stopped");
                            break;
                        }
                        await Task.Delay(400);
                        inv = await localModelEndpoint.ProbeInventoryAsync();
                        if (inv.Online && (!needManagedLaunch || inv.ActiveEndpoint?.Port == LocalModelEndpoint.DefaultPort))
                            break;
                    }
                    if (!inv.Online && localModelLastError == null)
                        localModelLastError = new("Tier.Timeout");
                }
                else if (!inv.Online)
                {
                    localModelLastError = new(launchError);
                }
            }

            lastAiInventory = inv;
            LocalModelStatus status;
            if (!inv.Online)
            {
                status = LocalModelStatus.Offline;
            }
            else
            {
                var (resolvedTier, resolvedTag) = LocalOllamaRuntime.ResolveInstalledModel(tier, inv.InstalledTags, allowSafeDowngrade);
                if (string.IsNullOrEmpty(resolvedTag))
                {
                    status = LocalModelStatus.ModelMissing;
                    localModelLastError = new("Tier.NotFound", profile.ShortName);
                }
                else
                {
                    if (resolvedTier != selectedAiTier)
                    {
                        selectedAiTier = resolvedTier;
                        tierChanged = true;
                        profile = LocalAiModels.ForTier(resolvedTier);
                    }
                    LocalTrainerTranslator.ActiveModel = resolvedTag;
                    LocalOllamaRuntime.ForcePureCpu = LocalHardwareAdvisor.ShouldForcePureCpuForTier(resolvedTier, hwRec.Hardware);
                    status = await localModelEndpoint.SwitchModelAsync(resolvedTag);
                    lastAiInventory = await localModelEndpoint.ProbeInventoryAsync();
                    if (status == LocalModelStatus.ModelMissing)
                        localModelLastError = new("Tier.NotFound", profile.ShortName);
                    else if (status != LocalModelStatus.ResidentReady && localModelLastError == null)
                        localModelLastError = new("Tier.LoadFailed", profile.ShortName);
                }
            }

            if (closing) return;
            if (status == LocalModelStatus.ResidentReady) localModelLastError = null;
            localModelStatus = status;
            if (status == LocalModelStatus.ResidentReady)
            {
                if (tierChanged) ResetTrainerTranslations();
                trainerTranslator?.ResetBackoff();
                trainerFieldAdvisor?.ResetBackoff();
                trainerLastRanks = null;
                RefreshTrainer();
            }
        }
        finally
        {
            localModelStarting = false;
            if (closing)
                StopManagedOllamaProcess();
            else
                UpdateLocalAiIndicators(localModelStatus);
        }
    }

    internal void DisposeLocalAiProcess() => StopManagedOllamaProcess();

    void StopManagedOllamaProcess()
    {
        var proc = managedOllamaProcess;
        managedOllamaProcess = null;
        if (proc == null) return;
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Ignore already-exited or permission-bounded child cleanup errors.
        }
        finally
        {
            proc.Dispose();
        }
    }

    async Task<(bool Launched, string ErrorKey)> TryLaunchLocal3BServerAsync()
    {
        if (await TryLaunchSiblingLocal3BAsync()) return (true, "");

        string? ollamaExe = FindLocalOllamaExecutable();
        if (string.IsNullOrEmpty(ollamaExe))
        {
            return (false, "Tier.ServiceMissing");
        }
        try
        {
            if (closing) return (false, "Tier.Closing");
            StopManagedOllamaProcess();
            var startInfo = new ProcessStartInfo(ollamaExe, "serve")
            {
                WorkingDirectory = Path.GetDirectoryName(ollamaExe) ?? AppContext.BaseDirectory,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            startInfo.Environment["OLLAMA_HOST"] = $"127.0.0.1:{LocalModelEndpoint.DefaultPort}";
            startInfo.Environment["OLLAMA_NO_CLOUD"] = "1";
            startInfo.Environment["OLLAMA_CREATE_REMOTE"] = "0";
            startInfo.Environment["OLLAMA_NOPRUNE"] = "1";
            string? modelsDir = ResolveOllamaModelsDirectory();
            if (!string.IsNullOrEmpty(modelsDir))
                startInfo.Environment["OLLAMA_MODELS"] = modelsDir;

            if (closing) return (false, "Tier.Closing");
            managedOllamaProcess = Process.Start(startInfo);
            if (closing)
            {
                StopManagedOllamaProcess();
                return (false, "Tier.Closing");
            }
            if (managedOllamaProcess == null)
            {
                return (false, "Tier.StartFailed");
            }
            return (true, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            return (false, "Tier.StartFailed");
        }
    }

    static string? FindLocalOllamaExecutable() => LocalModelImporter.FindLocalOllamaExecutable();

    static string? ResolveOllamaModelsDirectory() => LocalModelImporter.ResolveOllamaModelsDirectory();

    async Task<bool> TryLaunchSiblingLocal3BAsync()
    {
        try
        {
            string? dir = Path.GetDirectoryName(Environment.ProcessPath);
            if (string.IsNullOrEmpty(dir)) dir = AppContext.BaseDirectory;
            string script = Path.Combine(dir, "Start-Local3B-11435.cmd");
            if (!File.Exists(script)) return false;

            using var check = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{script}\" --check\"")
            {
                WorkingDirectory = dir,
                CreateNoWindow = true,
                UseShellExecute = false
            });
            if (check == null) return false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                await check.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { check.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            if (check.ExitCode != 0 || closing) return false;

            StopManagedOllamaProcess();
            if (closing) return false;
            managedOllamaProcess = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{script}\"\"")
            {
                WorkingDirectory = dir,
                CreateNoWindow = true,
                UseShellExecute = false
            });
            if (closing)
            {
                StopManagedOllamaProcess();
                return false;
            }
            return managedOllamaProcess != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
