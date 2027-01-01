namespace CheatL.Assistant;

public sealed record DisassemblyPlainExplanation(
    string PlainSummary,
    string RecommendedAction,
    string Caution,
    StaticCueAdvice? StaticCue,
    DecisionMotifMatch? DecisionMotif = null);

/// <summary>
/// Deterministic, zero-VRAM plain-Chinese explainer for captured x64/x86 memory-writing instructions
/// (DR0 hardware write breakpoints or third-party AOB patches). Combines instruction semantics with the
/// R-04 zero-error StaticCueIndexAdvisor. Strictly read-only; never modifies target process memory.
/// </summary>
public static class DisassemblyPlainAdvisor
{
    static readonly Lazy<DecisionIndexStore> DefaultDecisionIndex = new(() => new DecisionIndexStore());

    public static DisassemblyPlainExplanation Explain(
        string? instructionSummary,
        bool canSafeNop,
        bool canNonDecreasingDetour,
        bool canFixedValueDetour,
        bool isNopPatch = false,
        bool hasComparisonNearby = false,
        bool hasFactionHint = false,
        StaticCueIndexAdvisor? cueIndex = null,
        DecisionIndexStore? decisionIndex = null)
    {
        string raw = (instructionSummary ?? "").Trim();
        string lower = raw.ToLowerInvariant();
        string[] tokens = lower.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        string op = tokens.Length > 0 ? tokens[0] : "";
        if (op == "lock" && tokens.Length > 1)
            op = "lock " + tokens[1];

        string summary;
        string action;
        string caution;

        if (op is "subss" or "vsubss" or "subsd" or "vsubsd" or "fsub" or "fsubp")
        {
            string precision = op.Contains("sd", StringComparison.Ordinal) ? "双精度浮点" : "单精度浮点";
            summary = $"{precision}扣减指令（每次触发都会把目标数值减去指定量）";
            action = canNonDecreasingDetour
                ? "推荐优先用「只增不减跳板」或「NOP 拦截」阻止扣减"
                : canSafeNop ? "推荐用「NOP 拦截」跳过扣减" : "建议记录调用上下文后再决定拦截方式";
            caution = "先对照玩家与非目标单位，确认该扣减函数是否敌我共用";
        }
        else if (op is "sub" or "dec" or "sbb" or "lock sub" or "lock dec")
        {
            summary = "整数扣减指令（每次消耗或受伤时直接递减目标整数）";
            action = canNonDecreasingDetour
                ? "推荐优先用「只增不减跳板」或「NOP 拦截」阻止减少"
                : canSafeNop ? "推荐用「NOP 拦截」阻止扣减" : "建议观察前后变化再确认是否可安全拦截";
            caution = "若同一函数同时扣减敌人或建筑，直接 NOP 可能让敌人也不掉血";
        }
        else if (op is "movss" or "vmovss" or "movsd" or "vmovsd" or "fstp" or "fst")
        {
            string precision = op.Contains("sd", StringComparison.Ordinal) ? "双精度浮点" : "单精度浮点";
            summary = $"{precision}写入指令（将计算后的新浮点值直接写回目标内存）";
            action = canNonDecreasingDetour
                ? "推荐优先用「只增不减跳板」（保留增加、拦截减少），其次「固定写入值」"
                : canFixedValueDetour ? "推荐用「固定写入值」保持目标数" : "谨慎直接 NOP，避免把正常回复或拾取一起拦掉";
            caution = "mov 类写回常同时承接增减两种事件，直接 NOP 往往会冻结正常回复";
        }
        else if (op is "mov" or "movq" or "movd" or "movzx" or "movsx" or "fistp" or "xchg")
        {
            bool isWide = lower.Contains("qword", StringComparison.Ordinal) || lower.Contains("rax", StringComparison.Ordinal)
                || lower.Contains("rbx", StringComparison.Ordinal) || lower.Contains("rcx", StringComparison.Ordinal)
                || lower.Contains("rdx", StringComparison.Ordinal);
            summary = isWide
                ? "64 位寄存器写入指令（可能写大整数或对象指针）"
                : "整数直接写回指令（将新计算结果写入目标地址）";
            action = canNonDecreasingDetour
                ? "推荐优先用「只增不减跳板」，需要定值时再用「固定写入值」"
                : canFixedValueDetour ? "推荐用「固定写入值」或先核对原值宽度" : "建议先核对字段宽度与归属对象";
            caution = isWide
                ? "64 位写回可能是指针或句柄，切勿盲目写大数或直接 NOP"
                : "先确认写入的不是纯界面显示缓存，并在事件后核对真实结算";
        }
        else if (op is "add" or "inc" or "addss" or "vaddss" or "addsd" or "vaddsd" or "lock xadd" or "lock add")
        {
            summary = "数值累加/变更指令（正负增量都可能经由该指令写回）";
            action = canNonDecreasingDetour
                ? "推荐优先用「只增不减跳板」，保留正增长、拦截负扣减"
                : "先观察增加与减少两种动作是否都命中此指令";
            caution = "许多游戏用 add 加上负数实现扣血/扣费，盲目 NOP 会连正增益一起拦掉";
        }
        else if (op.Contains("mul", StringComparison.Ordinal))
        {
            summary = "乘法运算指令（常用于伤害倍率、产出倍率或单次结算系数）";
            action = "先区分这是倍率系数还是余额本身，再决定是否修改";
            caution = "乘法可能只影响单次结算或共享给所有单位";
        }
        else if (op is "nop" or "fnop")
        {
            summary = "空操作填充片段（原逻辑已被跳过）";
            action = "对照开启与恢复后的真实事件，确认无副作用";
            caution = "不能仅凭空操作推断功能一定安全或仅限玩家";
        }
        else if (op is "ret" or "retn")
        {
            summary = "提前返回指令（跳过后续函数体）";
            action = "核对返回值与调用者，对照触发与未触发事件";
            caution = "提前返回可能跳过状态清理或正常存档同步";
        }
        else
        {
            summary = string.IsNullOrWhiteSpace(raw) ? "待捕获写入指令" : $"内存访问/变更指令（{raw}）";
            action = canNonDecreasingDetour
                ? "可先尝试「只增不减跳板」，关闭或断开时会自动 100% 还原"
                : "建议先观察触发时机与数值变化，再决定补丁方式";
            caution = "所有代码补丁均支持随时一键还原，修改前先确认对象归属";
        }

        var clues = StaticCueIndexAdvisor.ExtractCluesFromDisassembly(raw, isNopPatch, hasComparisonNearby, hasFactionHint);
        var cue = clues.Count > 0 ? (cueIndex ?? StaticCueIndexAdvisor.Default).Query("模块扫描", clues) : null;
        DecisionMotifMatch? motif = string.IsNullOrWhiteSpace(raw)
            ? null
            : (decisionIndex ?? DefaultDecisionIndex.Value).QueryOpcodeMotif([raw]);
        return new DisassemblyPlainExplanation(summary, action, caution, cue, motif);
    }

    public static string FormatOneLine(DisassemblyPlainExplanation exp)
    {
        string core = $"白话解读：{exp.PlainSummary} · {exp.RecommendedAction}。注意：{exp.Caution}。";
        if (exp.DecisionMotif is { } m)
            core += $" [{m.GuidanceZh}]";
        if (exp.StaticCue is { } cue)
            core += $" [R-04 核对路线：{cue.Route}｜{cue.Check}]";
        return core;
    }
}
