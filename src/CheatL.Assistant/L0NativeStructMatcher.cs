using System.Collections.Frozen;
using Microsoft.Data.Sqlite;

namespace CheatL.Assistant;

public sealed record L0ObservedNeighborSlot(
    int OffsetBytes,
    string RelativeOffset,
    string KindName,
    double NumericValue);

public sealed record L0NativeClassRole(
    string ClassToken,
    string ConceptId,
    string RoleTier,
    string ZhLabel,
    bool IsSlgOrPartyArray,
    bool IsScaffoldOrNoise,
    string RecommendedContract,
    int MaterialCount);

public sealed record L0NativeStructLayoutPrior(
    string LayoutSignature,
    string ConceptId,
    string RoleTier,
    string ZhLabel,
    bool IsSlgOrPartyArray,
    bool IsScaffoldOrNoise,
    string RecommendedContract,
    int MaterialCount);

public sealed record L0DiscoveryPlaybook(
    string ArchetypeCode,
    string ArchetypeZh,
    string TargetEngineClass,
    string StorageWidthHint,
    string DiscoveryMethod,
    string AntiSnapbackMethod,
    string RecommendedContract,
    bool IsSlgMultiUnit,
    int SourceCount,
    string ReverseStepsZh);

public sealed record L0NoiseSignature(
    string SignatureToken,
    string ArchetypeCode,
    string ArchetypeZh,
    int SourceCount);

public sealed record L0FieldLexiconEntry(
    string FieldToken,
    string ZhLabel,
    string RoleTier,
    string ValueKind,
    bool IsNoise,
    int MaterialCount);

public sealed record L0NativeNeighborhoodAnalysis(
    L0NativeStructLayoutPrior? MatchedLayout,
    string SummaryHint,
    IReadOnlyDictionary<string, string> SlotHints);

/// <summary>
/// Local read-only structural and discovery-playbook matcher using optional L0 v4.4/v4.5 tables
/// (prior_discovery_playbooks, prior_noise_signatures, and legacy v4.4 noise checks) plus local
/// value-pair heuristics. Gracefully degrades when older SQLite snapshots lack optional tables.
/// </summary>
public sealed class L0NativeStructMatcher
{
    readonly FrozenDictionary<string, L0NativeClassRole> classRoles;
    readonly FrozenDictionary<string, L0NativeStructLayoutPrior> structLayouts;
    readonly IReadOnlyList<L0DiscoveryPlaybook> playbooks;
    readonly FrozenDictionary<string, L0NoiseSignature> noiseSignatures;
    readonly FrozenDictionary<string, L0FieldLexiconEntry> fieldLexicon;

    public bool HasNativeClassPriors => classRoles.Count > 0;
    public bool HasNativeLayoutPriors => structLayouts.Count > 0;
    public bool HasDiscoveryPlaybooks => playbooks.Count > 0;
    public bool HasFieldLexicon => fieldLexicon.Count > 0;
    public int ClassRoleCount => classRoles.Count;
    public int StructLayoutCount => structLayouts.Count;
    public int PlaybookCount => playbooks.Count;
    public int NoiseSignatureCount => noiseSignatures.Count;
    public int FieldLexiconCount => fieldLexicon.Count;

    public static L0NativeStructMatcher Empty { get; } = new(
        FrozenDictionary<string, L0NativeClassRole>.Empty,
        FrozenDictionary<string, L0NativeStructLayoutPrior>.Empty,
        [],
        FrozenDictionary<string, L0NoiseSignature>.Empty,
        FrozenDictionary<string, L0FieldLexiconEntry>.Empty);

    L0NativeStructMatcher(
        FrozenDictionary<string, L0NativeClassRole> classRoles,
        FrozenDictionary<string, L0NativeStructLayoutPrior> structLayouts,
        IReadOnlyList<L0DiscoveryPlaybook> playbooks,
        FrozenDictionary<string, L0NoiseSignature> noiseSignatures,
        FrozenDictionary<string, L0FieldLexiconEntry> fieldLexicon)
    {
        this.classRoles = classRoles;
        this.structLayouts = structLayouts;
        this.playbooks = playbooks;
        this.noiseSignatures = noiseSignatures;
        this.fieldLexicon = fieldLexicon;
    }

    const long MaxCatalogBytes = 128L * 1024 * 1024;
    const int MaxRowsPerTable = 50_000;

    static string SafeString(SqliteDataReader r, int ordinal, string fallback = "") =>
        r.IsDBNull(ordinal) ? fallback : Convert.ToString(r.GetValue(ordinal)) ?? fallback;

    static int SafeInt32(SqliteDataReader r, int ordinal, int fallback = 0)
    {
        if (r.IsDBNull(ordinal)) return fallback;
        try { return Convert.ToInt32(r.GetValue(ordinal)); }
        catch { return fallback; }
    }

    public static L0NativeStructMatcher Load(string? sqlitePath)
    {
        if (string.IsNullOrWhiteSpace(sqlitePath))
            return Empty;
        try
        {
            if (!Path.IsPathFullyQualified(sqlitePath) || sqlitePath.StartsWith(@"\\", StringComparison.Ordinal))
                return Empty;
            string? root = Path.GetPathRoot(sqlitePath);
            if (string.IsNullOrEmpty(root) || new DriveInfo(root).DriveType == DriveType.Network)
                return Empty;
            string fullPath = Path.GetFullPath(sqlitePath);
            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxCatalogBytes)
                return Empty;

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = new Uri(fullPath).AbsoluteUri + "?mode=ro&immutable=1",
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 1
            };
            using var conn = new SqliteConnection(builder.ConnectionString);
            conn.Open();
            using (var setup = conn.CreateCommand())
            {
                setup.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY;";
                setup.ExecuteNonQuery();
            }

            var tables = new HashSet<string>(StringComparer.Ordinal);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name IS NOT NULL LIMIT 256";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) tables.Add(SafeString(reader, 0));
            }

            var classes = new Dictionary<string, L0NativeClassRole>(StringComparer.OrdinalIgnoreCase);
            if (tables.Contains("prior_native_class_roles"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT class_token, concept_id, role_tier, zh_label, is_slg_or_party_array,
                           is_scaffold_or_noise, recommended_contract, material_count
                    FROM main.prior_native_class_roles
                    WHERE material_count >= 2 AND class_token IS NOT NULL
                    LIMIT {MaxRowsPerTable}
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string tok = SafeString(r, 0);
                    if (tok.Length == 0) continue;
                    classes[tok] = new L0NativeClassRole(
                        tok, SafeString(r, 1), SafeString(r, 2), SafeString(r, 3),
                        SafeInt32(r, 4) != 0, SafeInt32(r, 5) != 0, SafeString(r, 6), SafeInt32(r, 7));
                }
            }

            var layouts = new Dictionary<string, L0NativeStructLayoutPrior>(StringComparer.Ordinal);
            if (tables.Contains("prior_native_struct_layouts"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT layout_signature, concept_id, role_tier, zh_label, is_slg_or_party_array,
                           is_scaffold_or_noise, recommended_contract, material_count
                    FROM main.prior_native_struct_layouts
                    WHERE material_count >= 3 AND layout_signature IS NOT NULL
                    LIMIT {MaxRowsPerTable}
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string sig = SafeString(r, 0);
                    if (sig.Length == 0) continue;
                    layouts[sig] = new L0NativeStructLayoutPrior(
                        sig, SafeString(r, 1), SafeString(r, 2), SafeString(r, 3),
                        SafeInt32(r, 4) != 0, SafeInt32(r, 5) != 0, SafeString(r, 6), SafeInt32(r, 7));
                }
            }

            var loadedPlaybooks = new List<L0DiscoveryPlaybook>();
            if (tables.Contains("prior_discovery_playbooks"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT archetype_code, archetype_zh, target_engine_class, storage_width_hint,
                           discovery_method, anti_snapback_method, recommended_contract,
                           is_slg_multi_unit, source_count, reverse_steps_zh
                    FROM main.prior_discovery_playbooks
                    WHERE source_count >= 3 AND archetype_code IS NOT NULL
                    ORDER BY source_count DESC, archetype_code ASC
                    LIMIT {MaxRowsPerTable}
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string code = SafeString(r, 0);
                    if (code.Length == 0) continue;
                    loadedPlaybooks.Add(new L0DiscoveryPlaybook(
                        code, SafeString(r, 1), SafeString(r, 2), SafeString(r, 3),
                        SafeString(r, 4), SafeString(r, 5), SafeString(r, 6),
                        SafeInt32(r, 7) != 0, SafeInt32(r, 8), SafeString(r, 9)));
                }
            }

            var loadedNoises = new Dictionary<string, L0NoiseSignature>(StringComparer.OrdinalIgnoreCase);
            if (tables.Contains("prior_noise_signatures"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT signature_token, archetype_code, archetype_zh, source_count
                    FROM main.prior_noise_signatures
                    WHERE source_count >= 5 AND signature_token IS NOT NULL
                    LIMIT {MaxRowsPerTable}
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string tok = SafeString(r, 0);
                    if (tok.Length == 0) continue;
                    loadedNoises[tok] = new L0NoiseSignature(tok, SafeString(r, 1), SafeString(r, 2), SafeInt32(r, 3));
                }
            }

            var loadedLexicon = new Dictionary<string, L0FieldLexiconEntry>(StringComparer.OrdinalIgnoreCase);
            if (tables.Contains("prior_native_field_lexicon"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT field_token, zh_label, role_tier, value_kind, is_noise, material_count
                    FROM main.prior_native_field_lexicon
                    WHERE material_count >= 2 AND field_token IS NOT NULL
                    LIMIT {MaxRowsPerTable}
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string tok = SafeString(r, 0);
                    if (tok.Length == 0) continue;
                    loadedLexicon[tok] = new L0FieldLexiconEntry(
                        tok, SafeString(r, 1), SafeString(r, 2), SafeString(r, 3), SafeInt32(r, 4) != 0, SafeInt32(r, 5));
                }
            }

            if (classes.Count == 0 && layouts.Count == 0 && loadedPlaybooks.Count == 0 && loadedNoises.Count == 0 && loadedLexicon.Count == 0)
                return Empty;

            return new L0NativeStructMatcher(
                classes.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                layouts.ToFrozenDictionary(StringComparer.Ordinal),
                loadedPlaybooks,
                loadedNoises.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                loadedLexicon.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
            or InvalidOperationException or InvalidCastException or ArgumentException)
        {
            return Empty;
        }
    }

    static readonly FrozenDictionary<string, string> BuiltinParserTokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["hp"] = "生命值", ["max_hp"] = "生命上限", ["add_hp"] = "附加生命", ["hp_range"] = "生命范围",
        ["mp"] = "魔法值", ["max_mp"] = "魔法上限", ["add_mp"] = "附加魔法", ["mp_range"] = "魔法范围",
        ["sp"] = "体力/技能点", ["ap"] = "行动点", ["st"] = "气力/耐力", ["add_st"] = "附加耐力",
        ["exp"] = "经验值", ["level"] = "等级", ["use_level"] = "需求等级", ["job"] = "职业", ["real_job"] = "基础职业",
        ["gold"] = "金钱", ["money"] = "金钱", ["cost"] = "买价", ["sell"] = "卖价", ["price"] = "价格",
        ["attr_str"] = "力量", ["attr_con"] = "体质", ["attr_dex"] = "敏捷/反应", ["attr_mind"] = "精神/智力",
        ["add_attr_str"] = "附加力量", ["add_attr_con"] = "附加体质", ["add_attr_dex"] = "附加敏捷", ["add_attr_mind"] = "附加精神",
        ["attack_power"] = "攻击力", ["add_attack_power"] = "附加攻击力", ["defense"] = "防御力", ["add_defense"] = "附加防御",
        ["magic_power"] = "魔击力", ["magic_power_max"] = "魔击上限", ["add_magic_power"] = "附加魔击",
        ["speed"] = "速度", ["add_speed"] = "附加速度", ["move_point"] = "移动力", ["max_num"] = "最大持有数",
        ["attack_range"] = "攻击范围", ["effect_range"] = "效果范围", ["critical_range"] = "暴击率",
        ["hit_ratio"] = "命中率", ["use_ratio"] = "使用率", ["get_ratio"] = "掉落/获取率",
        ["ratio_hit"] = "命中修正", ["ratio_miss"] = "闪避修正", ["ratio_steal"] = "偷窃率", ["ratio_attack_x2"] = "连击率",
        ["item_max"] = "物品上限", ["magic_max"] = "魔法上限", ["special_flag"] = "特殊词条",
        ["equip_weapon"] = "装备武器", ["equip_armor"] = "装备防具", ["equip_head"] = "装备头饰", ["equip_foot"] = "装备鞋靴"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a concise Chinese display label for an official native parser/data-table field name
    /// using L0 v4.6 prior_native_field_lexicon plus generic cross-game parser roots.
    /// </summary>
    public string? ResolveFieldZhLabel(string? rawFieldName)
    {
        if (string.IsNullOrWhiteSpace(rawFieldName)) return null;
        string clean = rawFieldName.Trim();
        if (fieldLexicon.TryGetValue(clean, out var exact) && !string.IsNullOrWhiteSpace(exact.ZhLabel))
            return exact.ZhLabel;
        string compact = clean.Replace("_", "", StringComparison.Ordinal);
        if (fieldLexicon.TryGetValue(compact, out var compactHit) && !string.IsNullOrWhiteSpace(compactHit.ZhLabel))
            return compactHit.ZhLabel;
        if (BuiltinParserTokens.TryGetValue(clean, out string? builtin))
            return builtin;
        return null;
    }

    public bool IsKnownNoiseSignature(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        string clean = label.Trim();
        if (noiseSignatures.ContainsKey(clean)) return true;
        if (fieldLexicon.TryGetValue(clean, out var entry) && entry.IsNoise) return true;
        return false;
    }

    static readonly (string[] Needles, string[] CodeTokens)[] LabelPlaybookMap =
    [
        (["生命", "血量", "hp", "health"], ["health", "hp"]),
        (["魔法", "魔力", "法力", "mp", "mana"], ["mana", "mp"]),
        (["体力", "體力", "耐力", "stamina", "energy"], ["stamina", "energy"]),
        (["金錢", "金钱", "金币", "金幣", "所持金", "資金", "资金", "gold", "money", "coin", "currency"], ["currency", "gold", "money", "coin"]),
        (["经验", "經驗", "exp", "xp", "等级", "等級", "level"], ["exp", "xp", "level"]),
        (["力量", "攻击", "攻擊", "伤害", "傷害", "atk", "str", "damage"], ["damage", "attack", "strength"]),
        (["防御", "防禦", "护甲", "護甲", "def", "armor"], ["defense", "armor"]),
        (["速度", "敏捷", "移動", "移动", "speed", "agi", "mov"], ["speed", "agility", "move"]),
        (["弹药", "彈藥", "ammo"], ["ammo"]),
        (["冷却", "冷卻", "cooldown", "timer"], ["cooldown", "timer"])
    ];

    public L0DiscoveryPlaybook? RecommendPlaybookForLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label) || playbooks.Count == 0) return null;
        string lower = label.ToLowerInvariant();
        string[]? targets = null;
        foreach (var (needles, codeTokens) in LabelPlaybookMap)
        {
            if (needles.Any(n => lower.Contains(n, StringComparison.Ordinal)))
            {
                targets = codeTokens;
                break;
            }
        }
        if (targets == null) return null;
        // playbooks is already ordered by source_count DESC
        return playbooks.FirstOrDefault(p => targets.Any(t => p.ArchetypeCode.Contains(t, StringComparison.Ordinal)));
    }

    public L0NativeClassRole? ClassifyClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className) || classRoles.Count == 0) return null;
        string clean = className.Contains("::", StringComparison.Ordinal)
            ? className[(className.LastIndexOf("::", StringComparison.Ordinal) + 2)..]
            : className.Trim();

        if (classRoles.TryGetValue(clean, out var exact))
            return exact;
        if (clean.Length > 2 && clean[0] == 'C' && char.IsUpper(clean[1])
            && classRoles.TryGetValue(clean[1..], out var strippedC))
            return strippedC;
        return null;
    }

    public L0NativeNeighborhoodAnalysis AnalyzeNeighborhood(
        IReadOnlyList<L0ObservedNeighborSlot> slots,
        string targetKindName,
        double? targetNumericValue = null)
    {
        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        if (slots.Count == 0)
            return new L0NativeNeighborhoodAnalysis(null, "", hints);

        // 1. Build canonical layout signature starting from target (+0x0) + forward primary aligned neighbors
        var forwardPrimary = slots
            .Where(s => s.OffsetBytes > 0 && s.OffsetBytes <= 0x100)
            .GroupBy(s => s.OffsetBytes)
            .OrderBy(g => g.Key)
            .Select(g => g.FirstOrDefault(s => string.Equals(s.KindName, targetKindName, StringComparison.OrdinalIgnoreCase)) ?? g.First())
            .Take(7)
            .ToList();

        L0NativeStructLayoutPrior? matched = null;
        if (structLayouts.Count > 0 && forwardPrimary.Count >= 1)
        {
            // Try longest prefix first down to 2 slots
            for (int take = Math.Min(forwardPrimary.Count, 7); take >= 1; take--)
            {
                string sig = $"+0x0:{targetKindName};" + string.Join(";", forwardPrimary.Take(take).Select(s => $"+0x{s.OffsetBytes:X}:{s.KindName}"));
                if (structLayouts.TryGetValue(sig, out var hit))
                {
                    matched = hit;
                    break;
                }
            }
        }

        // 2. Per-slot lightweight structural heuristics (all explicitly labeled 推测·待核对)
        foreach (var slot in slots)
        {
            string key = SlotHintKey(slot.RelativeOffset, slot.KindName);
            if (hints.ContainsKey(key)) continue;

            if (targetNumericValue is double tv && string.Equals(slot.KindName, targetKindName, StringComparison.OrdinalIgnoreCase) && Math.Abs(slot.OffsetBytes) is 4 or 8)
            {
                if (tv > 0 && slot.NumericValue > 0 && slot.NumericValue >= tv && slot.NumericValue <= tv * 20)
                {
                    hints[key] = slot.NumericValue == tv
                        ? "推测：同值成对字段（疑似当前/上限·待核对）"
                        : "推测：相邻较大同类值（疑似上限/容量·待核对）";
                    continue;
                }
                if (tv > 0 && slot.NumericValue > 0 && slot.NumericValue < tv && tv <= slot.NumericValue * 20)
                {
                    hints[key] = "推测：相邻较小同类值（疑似当前值/次级资源·待核对）";
                    continue;
                }
            }

            if (matched is { IsScaffoldOrNoise: true } && slot.OffsetBytes > 0 && slot.OffsetBytes <= 0x40)
            {
                hints[key] = $"推测：{matched.ZhLabel}（疑似非属性噪声·待核对）";
            }
        }

        string summary = matched is { IsScaffoldOrNoise: true }
            ? $"L0 噪声结构提示：{matched.ZhLabel}（{matched.MaterialCount} 份 CT 统计，疑似坐标/噪声，请谨慎核对）。"
            : "";

        return new L0NativeNeighborhoodAnalysis(matched, summary, hints);
    }

    public static string SlotHintKey(string relativeOffset, string kindName) => $"{relativeOffset}:{kindName}";
}
