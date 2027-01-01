using System.Text.Json;

namespace CheatL.Assistant.AgentTools;

public enum TtcToolRiskLevel
{
    ReadOnly,
    Mutating
}

public enum TtcToolExecutionStatus
{
    Succeeded,
    RequiresExplicitUserConfirmation,
    BudgetExceeded,
    UnknownTool,
    Rejected
}

public sealed record TtcToolDefinition(
    string Name,
    TtcToolRiskLevel RiskLevel,
    string DescriptionZh,
    bool RequiresRollbackPlan);

public sealed record TtcToolCallRequest(
    string CallId,
    string ToolName,
    string ArgumentsJson);

public sealed record TtcPendingMutationProposal(
    string ProposalId,
    string ToolName,
    string TargetSummary,
    string PlannedChangeSummary,
    string RollbackSummary,
    string ArgumentsJson);

public sealed record TtcToolCallResult(
    string CallId,
    string ToolName,
    TtcToolExecutionStatus Status,
    string PayloadJson,
    TtcPendingMutationProposal? PendingProposal = null);

/// <summary>
/// Safe tool dispatcher for Page 4 External API (DeepSeek / Ollama / OpenAI-compatible) agent control.
/// Enforces two hard invariants:
/// 1. ReadOnly tool chains are capped per user turn (default 8 steps) to bound latency & token cost.
/// 2. Mutating tools NEVER execute directly from an LLM call; they always produce a previewable
///    TtcPendingMutationProposal requiring explicit user approval via ExecuteApprovedProposalAsync.
/// </summary>
public sealed class TtcToolDispatcher
{
    public const int DefaultMaxReadOnlyStepsPerTurn = 8;

    static readonly IReadOnlyDictionary<string, TtcToolDefinition> BuiltInCatalog =
        new Dictionary<string, TtcToolDefinition>(StringComparer.Ordinal)
        {
            ["ttc_get_session_overview"] = new("ttc_get_session_overview", TtcToolRiskLevel.ReadOnly, "只读查询当前已连接游戏进程、引擎与会话摘要", false),
            ["diagnose_discovery_gap"] = new("diagnose_discovery_gap", TtcToolRiskLevel.ReadOnly, "根据已有快照与存档状态给出离线排查建议，不执行操作", false),
            ["ttc_query_methodology"] = new("ttc_query_methodology", TtcToolRiskLevel.ReadOnly, "按概念查询离线经验与需求统计，不能证明实机效果", false),
            ["ttc_query_decision_index"] = new("ttc_query_decision_index", TtcToolRiskLevel.ReadOnly, "零显存查询本机 decision-index.sqlite 汇编骨架与结构体共现先验", false),
            ["ttc_query_experience_store"] = new("ttc_query_experience_store", TtcToolRiskLevel.ReadOnly, "查询本机 experience-store.sqlite 已验证历史经验", false),
            ["ttc_scan_exact"] = new("ttc_scan_exact", TtcToolRiskLevel.ReadOnly, "执行只读多线程精确查找或缩窄", false),
            ["ttc_scan_grouped"] = new("ttc_scan_grouped", TtcToolRiskLevel.ReadOnly, "执行只读多值联合结构体簇查找", false),
            ["ttc_read_neighborhood"] = new("ttc_read_neighborhood", TtcToolRiskLevel.ReadOnly, "只读读取候选邻域摘要与共现提示", false),
            ["ttc_capture_dr0_writer"] = new("ttc_capture_dr0_writer", TtcToolRiskLevel.ReadOnly, "读取第 2 页最近一次手动观察的结果与摘要", false),
            ["ttc_list_engine_fields"] = new("ttc_list_engine_fields", TtcToolRiskLevel.ReadOnly, "只读列出已识别引擎具名属性快照", false),
            ["ttc_get_ranked_player_fields"] = new("ttc_get_ranked_player_fields", TtcToolRiskLevel.ReadOnly, "一步只读返回已按先验排序、带语义名与可改标记的玩家属性列表（省 Token 首选）", false),
        ["ttc_advise_r04_route"] = new("ttc_advise_r04_route", TtcToolRiskLevel.ReadOnly, "基于静态/DR0写入线索运行闭集 R04 枚举研判（优先调用已载入的本机模型，离线自动静态规则兜底）", false),
            ["ttc_list_scan_candidates"] = new("ttc_list_scan_candidates", TtcToolRiskLevel.ReadOnly, "只读列出第 2 页变化候选快照（含地址、类型、当前值与趋势）", false),
            ["ttc_read_memory_preview"] = new("ttc_read_memory_preview", TtcToolRiskLevel.ReadOnly, "只读读取指定地址的 Hex 转储与 x86/x64 反汇编上下文（零写入）", false),
            ["ttc_pointer_scan_readonly"] = new("ttc_pointer_scan_readonly", TtcToolRiskLevel.ReadOnly, "只读执行 1–3 级静态基址指针扫描，返回 Module+Offset 指针链", false),
            ["ttc_inspect_save_summary"] = new("ttc_inspect_save_summary", TtcToolRiskLevel.ReadOnly, "只读查看当前存档或候选存档摘要、文件头与双档差异", false),
            ["ttc_inspect_game_capabilities"] = new("ttc_inspect_game_capabilities", TtcToolRiskLevel.ReadOnly, "只读静态侦察游戏引擎、反作弊/加壳/ACTk/加密容器、内嵌脚本VM、数值编码陷阱与推荐路线", false),
            ["ttc_list_pack_entries"] = new("ttc_list_pack_entries", TtcToolRiskLevel.ReadOnly, "只读检索游戏资源包（ZIP/PAK/PCK/ASAR/RGSS/RPA/VPK/松散配置）条目清单（零落盘）", false),
            ["ttc_read_pack_entry"] = new("ttc_read_pack_entry", TtcToolRiskLevel.ReadOnly, "只读分页读取资源包内指定文本/配置/脚本条目的 UTF-8 切片（单次上限 8 KiB）", false),
            ["ttc_search_static_symbols"] = new("ttc_search_static_symbols", TtcToolRiskLevel.ReadOnly, "只读检索静态类/字段/方法/RTTI/GML/IL2CPP 符号（支持 scope: all|types|fields|methods|rtti）", false),
            ["ttc_inspect_binary_structure"] = new("ttc_inspect_binary_structure", TtcToolRiskLevel.ReadOnly, "只读分析游戏目录内指定 PE 模块的架构、区段熵值、编译器、导入VM/图形库、导出表与 RTTI", false),
            ["ttc_find_string_xrefs"] = new("ttc_find_string_xrefs", TtcToolRiskLevel.ReadOnly, "只读在指定 PE 只读数据段定位关键词字符串并用 Iced 反查代码段引用点、x64 .pdata 函数边界与直接调用方", false),
            ["ttc_decompile_managed_method"] = new("ttc_decompile_managed_method", TtcToolRiskLevel.ReadOnly, "只读按需反编译 Unity Mono / Godot C# / MonoGame / .NET 托管程序集的单个方法或类型源码（零加载、有界字符截断）", false),
            ["ttc_generate_aob_signature"] = new("ttc_generate_aob_signature", TtcToolRiskLevel.ReadOnly, "只读在指定 PE 目标 RVA 处用 Iced 自动通配重定位位移与跳转目标，生成跨版本唯一的通配 AOB 特征码", false),
            ["ttc_inspect_save_checksum"] = new("ttc_inspect_save_checksum", TtcToolRiskLevel.ReadOnly, "只读体检当前游戏已发现存档的尾部/头部 IEEE CRC32、Adler32 或双档疑似自定义校验和（严格限游戏自身存档）", false),
            ["ttc_lookup_game_dictionary"] = new("ttc_lookup_game_dictionary", TtcToolRiskLevel.ReadOnly, "只读从游戏资源包与数据表提取物品/武器/技能/角色/资源 ID 与名称词典（RPG Maker/Unity/UE .locres/BSA/LSPK/BND/松散表）", false),
            ["ttc_relocate_static_anchor"] = new("ttc_relocate_static_anchor", TtcToolRiskLevel.ReadOnly, "只读跨版本静态锚点重定位：依次尝试通配 AOB 扫描、锚点字符串反查并重建唯一 AOB、或托管符号静态核验", false),

            ["ttc_propose_scalar_write"] = new("ttc_propose_scalar_write", TtcToolRiskLevel.Mutating, "提议修改已定位标量或引擎字段（须用户确认或按确认设置放行）", true),
            ["ttc_verify_field_effect"] = new("ttc_verify_field_effect", TtcToolRiskLevel.Mutating, "一步完成试写、即时回读、观察回弹与可选自动还原，直接返回防回弹与建议策略（省 Token）", true),
            ["ttc_propose_code_patch"] = new("ttc_propose_code_patch", TtcToolRiskLevel.Mutating, "提议部署可回滚 NOP / 条件跳板（须用户确认或按确认设置放行）", true),
            ["ttc_propose_add_to_ttc_table"] = new("ttc_propose_add_to_ttc_table", TtcToolRiskLevel.Mutating, "提议收录条目至我的 TTC 表或生成中心（须用户显式确认）", false),
            ["ttc_propose_restore_all"] = new("ttc_propose_restore_all", TtcToolRiskLevel.Mutating, "提议立即无损还原全部已部署代码补丁并解除锁定（须用户显式确认）", false),
        };

    readonly Dictionary<string, Func<string, CancellationToken, Task<string>>> readOnlyHandlers = new(StringComparer.Ordinal);
    readonly Dictionary<string, Func<string, TtcPendingMutationProposal>> proposalBuilders = new(StringComparer.Ordinal);
    readonly Dictionary<string, Func<TtcPendingMutationProposal, CancellationToken, Task<string>>> approvedMutationHandlers = new(StringComparer.Ordinal);
    readonly Dictionary<string, (TtcPendingMutationProposal Proposal,
        Func<TtcPendingMutationProposal, CancellationToken, Task<string>>? Executor)> pendingProposals = new(StringComparer.Ordinal);

    readonly object turnGate = new();
    readonly int maxReadOnlySteps;
    int readOnlyStepsUsed;
    long turnNumber;
    readonly HashSet<string> issuedCalls = new(StringComparer.Ordinal);
    readonly HashSet<string> issuedProposals = new(StringComparer.Ordinal);
    readonly HashSet<string> reservedTargets = new(StringComparer.OrdinalIgnoreCase);
    readonly Queue<string> recentIds = new();

    public static bool IsConsistentBatch(IEnumerable<string> names)
    {
        bool change=false;
        foreach (var name in names)
        {
            if (!BuiltInCatalog.TryGetValue(name,out var definition)) return false;
            if (definition.RiskLevel!=TtcToolRiskLevel.Mutating) continue;
            if (change) return false;
            change=true;
        }
        return true;
    }

    static string Reservation(TtcPendingMutationProposal proposal)
    {
        using var json=JsonDocument.Parse(proposal.ArgumentsJson);
        var root=json.RootElement;
        string? Read(string key) => root.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String
            ? v.GetString()?.Trim() : null;
        return Read("target") is {Length:>0} target ? $"{Read("scope")}\n{target}" :
            $"{proposal.ToolName}\n{proposal.TargetSummary.Trim()}";
    }

    public TtcToolDispatcher(int maxReadOnlyStepsPerTurn = DefaultMaxReadOnlyStepsPerTurn)
    {
        maxReadOnlySteps = Math.Clamp(maxReadOnlyStepsPerTurn, 1, 32);
    }

    public static IReadOnlyList<TtcToolDefinition> Catalog { get; } = BuiltInCatalog.Values.ToArray();

    public static string BuildCompactToolProtocolGuide() =>
        "如需进一步调用 TTC 工具，请在回复中输出 <tool_call>{\"name\":\"工具名\",\"arguments\":{...}}</tool_call>：\n" +
        "识别项过少时调用 diagnose_discovery_gap({})，可选 concept_slug。只返回建议，不执行查找或写入。\n" +
        "离线经验只读查询 ttc_query_methodology({\"concept_slug\":\"money\"})，可用 general、health、money、items_inventory 等。经验不能当作实机验证。\n" +
        "静态逆向与解包只读工具（建议先查能力边界再动手）：ttc_inspect_game_capabilities({}), ttc_list_pack_entries({\"query\":\"\",\"ext\":\"\",\"limit\":30}), ttc_read_pack_entry({\"pack\":\"相对路径\",\"entry\":\"条目路径\",\"offset\":0,\"max_bytes\":4096}), ttc_search_static_symbols({\"query\":\"health\",\"scope\":\"all|types|fields|methods|rtti\",\"limit\":30}), ttc_inspect_binary_structure({\"module\":\"Game.exe\"}), ttc_find_string_xrefs({\"query\":\"TakeDamage\",\"module\":\"Game.exe\",\"limit\":5}), ttc_decompile_managed_method({\"type\":\"PlayerStats\",\"method\":\"TakeDamage\",\"assembly\":\"Assembly-CSharp.dll\",\"max_chars\":6000}), ttc_generate_aob_signature({\"rva\":\"0x12340\",\"module\":\"Game.exe\"}), ttc_inspect_save_checksum({\"save_path\":\"\",\"compare_path\":\"\"}), ttc_lookup_game_dictionary({\"query\":\"sword\",\"category\":\"\",\"limit\":30}), ttc_relocate_static_anchor({\"old_aob\":\"48 8B 05 ?? ?? ?? ??\",\"anchor_string\":\"TakeDamage\",\"managed_type\":\"\",\"module\":\"Game.exe\"})。\n" +
        "动态内存与存档只读工具（与静态合计每轮最多 8 步，优先用高层一步工具省 Token）：ttc_get_ranked_player_fields({\"filter\":\"\",\"limit\":30,\"writable_only\":false}), ttc_advise_r04_route({\"evidence\":\"\",\"opcode\":\"\",\"field_hint\":\"\"}), ttc_get_session_overview, ttc_list_engine_fields({\"filter\":\"\"}), ttc_list_scan_candidates({\"filter\":\"\"}), ttc_scan_exact({\"value\":\"100\",\"type\":\"int32|float|auto\",\"addresses\":[],\"max_results\":30}), ttc_scan_grouped({\"values\":\"817,185,255\",\"window_bytes\":256,\"min_matched\":0,\"type\":\"auto\"}), ttc_read_neighborhood, ttc_capture_dr0_writer, ttc_read_memory_preview({\"address\":\"0x...或模块+0x...\",\"mode\":\"both\"}), ttc_pointer_scan_readonly({\"target_address\":\"0x...\",\"max_depth\":2,\"max_offset\":256}), ttc_inspect_save_summary({\"compare_path\":\"\"}), ttc_query_decision_index({\"concept_key\":\"health\"}), ttc_query_experience_store。\n" +
        "写入/验证提案（按确认设置走确认卡或安全自动执行）：ttc_verify_field_effect({\"scope\":\"engine|scan\",\"target\":\"字段或候选ID\",\"trial_value\":\"试写值\",\"observe_ms\":1200,\"auto_revert\":true}), ttc_propose_scalar_write({\"scope\":\"engine|scan\",\"target\":\"字段或候选ID\",\"new_value\":\"值\"}), ttc_propose_code_patch({\"action\":\"apply_non_decreasing|apply_nop|apply_fixed_value\",\"fixed_value\":\"\"}), ttc_propose_add_to_ttc_table({\"scope\":\"engine|scan\",\"target\":\"字段名或已确认ID\",\"label\":\"展示名\"}), ttc_propose_restore_all({})。";

    public event Action<string>? ProposalDiscarded;

    public int ReadOnlyStepsUsed { get { lock (turnGate) return readOnlyStepsUsed; } }
    public int MaxReadOnlySteps => maxReadOnlySteps;

    const int MaxPendingProposalsPerTurn = 8;

    public bool HasHandler(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName) || !BuiltInCatalog.TryGetValue(toolName, out var def))
            return false;
        lock (turnGate)
        {
            return def.RiskLevel == TtcToolRiskLevel.ReadOnly
                ? readOnlyHandlers.ContainsKey(toolName)
                : proposalBuilders.ContainsKey(toolName) && approvedMutationHandlers.ContainsKey(toolName);
        }
    }

    public IReadOnlyList<string> ListUnregisteredTools() =>
        BuiltInCatalog.Keys.Where(name => !HasHandler(name)).ToArray();

    public void ResetTurnBudget()
    {
        string[] discardedIds;
        lock (turnGate)
        {
            turnNumber++;
            issuedCalls.Clear();
            reservedTargets.Clear();
            readOnlyStepsUsed = 0;
            discardedIds = [.. pendingProposals.Keys];
            pendingProposals.Clear();
        }
        foreach (string id in discardedIds)
            try { ProposalDiscarded?.Invoke(id); } catch { }
    }

    public sealed record Activation(string trigger, int mentions, string advice);
    public sealed record Demand(int total, int wand, int fling, int xiumaster, string tier);
    public sealed record Methodology(IReadOnlyList<Activation> Hints, Demand? Demand);

    public sealed record GapAction(string action, string advice, string? number_type);
    public sealed record GapState(int objects, int fields, string state, IReadOnlyList<GapAction> cards);

    public void RegisterDiscoveryGap(Func<string?, CancellationToken, Task<GapState>> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        RegisterReadOnlyHandler("diagnose_discovery_gap", async (json, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            const string invalid = """{"error":"invalid_arguments","runtime_verified":false}""";
            if (!ValidArguments(json)) return invalid;
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return invalid;
            string? slug = null;
            foreach (var arg in doc.RootElement.EnumerateObject())
            {
                if (arg.Name != "concept_slug" || arg.Value.ValueKind != JsonValueKind.String ||
                    arg.Value.GetString() is not { Length: >0 and <=48 } s ||
                    !s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) return invalid;
                slug = s.ToLowerInvariant();
            }
            var state = await lookup(slug, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return JsonSerializer.Serialize(new { state.objects, state.fields, state.state,
                cards = state.cards.Take(3), runtime_verified = false, evidence = "offline_guidance" });
        });
    }

    public void RegisterMethodology(Func<string, Methodology> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        RegisterReadOnlyHandler("ttc_query_methodology", (json, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            const string invalid = """{"error":"invalid_concept","runtime_verified":false}""";
            if (!ValidArguments(json)) return Task.FromResult(invalid);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("concept_slug", out var value) || value.ValueKind != JsonValueKind.String ||
                value.GetString() is not { Length: > 0 and <= 48 } slug ||
                !slug.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                return Task.FromResult(invalid);
            slug = slug.ToLowerInvariant();
            var response = lookup(slug);
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                concept_slug = slug, activation_hints = response.Hints.Take(6),
                feature_demand = response.Demand, runtime_verified = false, evidence = "offline_aggregate"
            }));
        });
    }

    public void RegisterReadOnlyHandler(string toolName, Func<string, CancellationToken, Task<string>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (string.IsNullOrWhiteSpace(toolName) || !BuiltInCatalog.TryGetValue(toolName, out var def) || def.RiskLevel != TtcToolRiskLevel.ReadOnly)
            throw new ArgumentException($"Tool '{toolName}' is not a registered ReadOnly tool.", nameof(toolName));
        lock (turnGate)
            readOnlyHandlers[toolName] = handler;
    }

    public void RegisterMutatingHandler(
        string toolName,
        Func<string, TtcPendingMutationProposal> proposalBuilder,
        Func<TtcPendingMutationProposal, CancellationToken, Task<string>> approvedExecutor)
    {
        ArgumentNullException.ThrowIfNull(proposalBuilder);
        ArgumentNullException.ThrowIfNull(approvedExecutor);
        if (string.IsNullOrWhiteSpace(toolName) || !BuiltInCatalog.TryGetValue(toolName, out var def) || def.RiskLevel != TtcToolRiskLevel.Mutating)
            throw new ArgumentException($"Tool '{toolName}' is not a registered Mutating tool.", nameof(toolName));
        lock (turnGate)
        {
            proposalBuilders[toolName] = proposalBuilder;
            approvedMutationHandlers[toolName] = approvedExecutor;
        }
    }

    static bool Visible(string? value) => value is { Length: >0 and <=4096 } && !string.IsNullOrWhiteSpace(value)
        && value.All(c => !char.IsControl(c) && char.GetUnicodeCategory(c) is not
            (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
             or System.Globalization.UnicodeCategory.ParagraphSeparator));

    internal static bool ValidArguments(string? json)
    {
        if (json is not { Length: >0 and <=16384 }) return false;
        static bool Valid(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String)
                return value.GetString() is { } text && (text.Length == 0 || Visible(text));
            if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().All(Valid);
            if (value.ValueKind != JsonValueKind.Object) return true;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return value.EnumerateObject().All(p => Visible(p.Name) && seen.Add(p.Name) && Valid(p.Value));
        }
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            return doc.RootElement.ValueKind == JsonValueKind.Object && Valid(doc.RootElement);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { return false; }
    }

    public async Task<TtcToolCallResult> DispatchFromModelAsync(TtcToolCallRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (request == null || string.IsNullOrWhiteSpace(request.ToolName))
            return new TtcToolCallResult(request?.CallId ?? "", request?.ToolName ?? "", TtcToolExecutionStatus.UnknownTool,
                """{"error":"unknown_tool","tool":""}""");

        if (!BuiltInCatalog.TryGetValue(request.ToolName, out var def))
        {
            return new TtcToolCallResult(
                request.CallId, request.ToolName, TtcToolExecutionStatus.UnknownTool,
                JsonSerializer.Serialize(new { error = "unknown_tool", tool = request.ToolName }));
        }

        if (def.RiskLevel == TtcToolRiskLevel.Mutating)
        {
            if (!Visible(request.CallId) || request.CallId.Length > 128 || !ValidArguments(request.ArgumentsJson))
                return new(request.CallId, request.ToolName, TtcToolExecutionStatus.Rejected, """{"error":"invalid_arguments"}""");
            // Hard invariant: LLM tool call can NEVER directly mutate memory or patches
            long requestTurn;
            Func<string, TtcPendingMutationProposal>? builder;
            lock (turnGate)
            {
                if (pendingProposals.Count >= MaxPendingProposalsPerTurn)
                {
                    return new(request.CallId, request.ToolName, TtcToolExecutionStatus.BudgetExceeded,
                        JsonSerializer.Serialize(new { error = "pending_proposal_budget_exceeded", limit = MaxPendingProposalsPerTurn }));
                }
                if (issuedCalls.Count>=64 || !issuedCalls.Add(request.CallId))
                    return new(request.CallId, request.ToolName, TtcToolExecutionStatus.Rejected, """{"error":"replayed_call"}""");
                requestTurn = turnNumber;
                proposalBuilders.TryGetValue(request.ToolName, out builder);
            }
            TtcPendingMutationProposal? proposal;
            try
            {
                proposal = builder != null
                    ? builder(request.ArgumentsJson ?? "{}")
                    : new TtcPendingMutationProposal(
                        Guid.NewGuid().ToString("N")[..12],
                        request.ToolName,
                        "待确认目标",
                        def.DescriptionZh,
                        def.RequiresRollbackPlan ? "退出或点击「全部还原」时 100% 恢复原字节" : "仅界面状态操作",
                        request.ArgumentsJson ?? "{}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                return new(request.CallId, request.ToolName, TtcToolExecutionStatus.Rejected,
                    JsonSerializer.Serialize(new { error = "invalid_arguments" }));
            }
            if (proposal == null)
                return new(request.CallId, request.ToolName, TtcToolExecutionStatus.Rejected, """{"error":"invalid_proposal"}""");
            bool accepted;
            bool alreadyPending;
            bool capReached = false;
            lock (turnGate)
            {
                alreadyPending = !string.IsNullOrWhiteSpace(proposal.ProposalId)
                    && pendingProposals.ContainsKey(proposal.ProposalId);
                capReached = pendingProposals.Count >= MaxPendingProposalsPerTurn;
                approvedMutationHandlers.TryGetValue(request.ToolName, out var bound);
                accepted = !ct.IsCancellationRequested && !capReached && requestTurn == turnNumber
                    && ReferenceEquals(builder, proposalBuilders.GetValueOrDefault(request.ToolName))
                    && Visible(proposal.ProposalId) && proposal.ProposalId.Length <= 128 && proposal.ToolName == request.ToolName
                    && Visible(proposal.TargetSummary) && Visible(proposal.PlannedChangeSummary)
                    && proposal.ArgumentsJson == request.ArgumentsJson
                    && (Visible(proposal.RollbackSummary) || !def.RequiresRollbackPlan && proposal.RollbackSummary == "")
                    && !alreadyPending && !issuedProposals.Contains(proposal.ProposalId)
                    && (builder==null || reservedTargets.Add(Reservation(proposal)))
                    && pendingProposals.TryAdd(proposal.ProposalId, (proposal, bound));
                if (accepted)
                {
                    issuedProposals.Add(proposal.ProposalId);
                    recentIds.Enqueue(proposal.ProposalId);
                    if (recentIds.Count>512) issuedProposals.Remove(recentIds.Dequeue());
                }
            }
            if (!accepted)
            {
                if (!alreadyPending && !string.IsNullOrWhiteSpace(proposal.ProposalId))
                    try { ProposalDiscarded?.Invoke(proposal.ProposalId); } catch { }
                ct.ThrowIfCancellationRequested();
                return capReached
                    ? new(request.CallId, request.ToolName, TtcToolExecutionStatus.BudgetExceeded,
                        JsonSerializer.Serialize(new { error = "pending_proposal_budget_exceeded", limit = MaxPendingProposalsPerTurn }))
                    : new(request.CallId, request.ToolName, TtcToolExecutionStatus.Rejected, """{"error":"invalid_proposal"}""");
            }
            return new TtcToolCallResult(
                request.CallId,
                request.ToolName,
                TtcToolExecutionStatus.RequiresExplicitUserConfirmation,
                JsonSerializer.Serialize(new
                {
                    status = "awaiting_user_confirmation",
                    proposal_id = proposal.ProposalId,
                    target = proposal.TargetSummary,
                    change = proposal.PlannedChangeSummary,
                    rollback = proposal.RollbackSummary
                }),
                proposal);
        }

        Func<string, CancellationToken, Task<string>>? handler;
        long readTurn;
        lock (turnGate)
        {
            if (readOnlyStepsUsed >= maxReadOnlySteps)
                return new(request.CallId, request.ToolName, TtcToolExecutionStatus.BudgetExceeded,
                    JsonSerializer.Serialize(new { error = "readonly_step_budget_exceeded", limit = maxReadOnlySteps }));
            if (!readOnlyHandlers.TryGetValue(request.ToolName, out handler))
                return new(request.CallId, request.ToolName, TtcToolExecutionStatus.Rejected,
                    JsonSerializer.Serialize(new { error = "handler_not_bound", tool = request.ToolName }));
            readOnlyStepsUsed++;
            readTurn = turnNumber;
        }
        try
        {
            string resultJson = await handler(request.ArgumentsJson, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (turnGate)
                if (readTurn != turnNumber || !ReferenceEquals(handler, readOnlyHandlers.GetValueOrDefault(request.ToolName)))
                    return new(request.CallId, request.ToolName, TtcToolExecutionStatus.Rejected, """{"error":"stale_read"}""");
            return new TtcToolCallResult(request.CallId, request.ToolName, TtcToolExecutionStatus.Succeeded, resultJson);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return new TtcToolCallResult(
                request.CallId,
                request.ToolName,
                TtcToolExecutionStatus.Rejected,
                JsonSerializer.Serialize(new { error = "tool_handler_exception", tool = request.ToolName }));
        }
    }

    public async Task<TtcToolCallResult> ExecuteApprovedProposalAsync(string proposalId, bool explicitUserApproved, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(proposalId))
            return new("", "", TtcToolExecutionStatus.Rejected, """{"error":"proposal_not_found"}""");

        TtcPendingMutationProposal? proposal;
        Func<TtcPendingMutationProposal, CancellationToken, Task<string>>? executor = null;
        lock (turnGate)
        {
            if (!pendingProposals.Remove(proposalId, out var pending))
                return new(proposalId, "", TtcToolExecutionStatus.Rejected, """{"error":"proposal_not_found"}""");
            proposal = pending.Proposal;
            if (explicitUserApproved && ReferenceEquals(pending.Executor, approvedMutationHandlers.GetValueOrDefault(proposal.ToolName)))
                executor = pending.Executor;
        }

        if (!explicitUserApproved)
        {
            try { ProposalDiscarded?.Invoke(proposalId); } catch { }
            return new TtcToolCallResult(
                proposalId, proposal.ToolName, TtcToolExecutionStatus.Rejected,
                JsonSerializer.Serialize(new { status = "rejected_by_user" }));
        }

        if (executor == null)
        {
            try { ProposalDiscarded?.Invoke(proposalId); } catch { }
            return new TtcToolCallResult(
                proposalId, proposal.ToolName, TtcToolExecutionStatus.Rejected,
                JsonSerializer.Serialize(new { error = "mutation_executor_not_bound" }));
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            string resultJson = await executor(proposal, ct).ConfigureAwait(false);
            return new TtcToolCallResult(proposalId, proposal.ToolName, TtcToolExecutionStatus.Succeeded, resultJson, proposal);
        }
        catch (OperationCanceledException)
        {
            try { ProposalDiscarded?.Invoke(proposalId); } catch { }
            throw;
        }
        catch (Exception)
        {
            try { ProposalDiscarded?.Invoke(proposalId); } catch { }
            return new TtcToolCallResult(
                proposalId,
                proposal.ToolName,
                TtcToolExecutionStatus.Rejected,
                JsonSerializer.Serialize(new { error = "mutation_executor_exception", tool = proposal.ToolName }),
                proposal);
        }
    }
}
