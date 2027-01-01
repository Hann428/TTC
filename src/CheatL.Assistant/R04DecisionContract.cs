using System.Text.Json;

namespace CheatL.Assistant;

/// <summary>
/// Method E-2: Closed-set 31-class R04 decision contract (<c>cheatl.r04_decision/2</c>).
/// Replaces verbatim 3-sentence Chinese memorization with a canonical ASCII <c>route_code</c> enum
/// deterministically mapped to verified (Route, Check, Risk) descriptions.
/// </summary>
public sealed record R04DecisionProjection(
    string RouteCode,
    string RouteZh,
    string CheckZh,
    string RiskZh);

public sealed record R04EnumDecision(
    string BasisCode,
    string RouteCode,
    bool RuntimeVerified,
    R04DecisionProjection Projection);

public static class R04DecisionContract
{
    public static readonly IReadOnlyList<string> ValidBasisCodes =
    [
        "static_symbol_def",
        "author_claim",
        "synthetic_scenario"
    ];

    static readonly Dictionary<string, R04DecisionProjection> Projections = new(StringComparer.Ordinal)
    {
        ["verify_branch_ownership"] = new("verify_branch_ownership", "核对分支条件", "用目标与非目标对象做对照", "条件可能与归属无关"),
        ["distinguish_rate_vs_balance"] = new("distinguish_rate_vs_balance", "区分倍率与余额", "比较相同事件前后的增量和单位", "运算可能只影响一次结算"),
        ["verify_object_reference"] = new("verify_object_reference", "核对对象引用", "比较事件前后及换对象后的引用身份", "同宽整数也可能被误判成指针"),
        ["trace_written_object"] = new("trace_written_object", "追踪被写入的对象", "核对字段宽度、归属和下一次结算", "可能写入展示缓存"),
        ["await_resource_event"] = new("await_resource_event", "等资源事件", "分别观察增加、减少和停止操作", "静止时无法核对变化率"),
        ["verify_skipped_behavior"] = new("verify_skipped_behavior", "核对被跳过的行为", "对照事件和恢复后的变化", "不能仅凭空操作推断无限资源"),
        ["await_ui_instance"] = new("await_ui_instance", "等界面实例创建", "打开、关闭再打开后比较资源", "可能仅更新显示"),
        ["verify_faction_scope"] = new("verify_faction_scope", "核对阵营和对象范围", "对照玩家、友方与非友方的同类事件", "一个条件分支未必只影响己方"),
        ["distinguish_suppress_vs_refill"] = new("distinguish_suppress_vs_refill", "区分抑制扣减与事后回补", "观察扣减、补给与解除后的变化", "减法也可能用于其他对象"),
        ["verify_reload_condition"] = new("verify_reload_condition", "核对重载条件", "在副本中比较保存和重新载入结果", "局内和持久档案可能不同步"),
        ["verify_creation_timing"] = new("verify_creation_timing", "核对创建时机", "对照已开始和新创建的任务", "队列中的任务可能保留原时长"),
        ["verify_return_and_caller"] = new("verify_return_and_caller", "核对返回值和调用者", "对照触发与未触发事件", "返回指令本身不能证明停止消耗"),
        ["await_turn_settlement"] = new("await_turn_settlement", "等回合结算", "比较回合前、结算后及解除后", "本回合的读数不能证明效果"),
        ["verify_value_bounds"] = new("verify_value_bounds", "核对上下限", "比较等于和略低于容量的目标", "超限输入可能被钳位"),
        ["distinguish_floor_vs_lock"] = new("distinguish_floor_vs_lock", "区分保底与数值锁定", "分别验证高余量和低余量下的扣减", "保底允许余量下降"),
        ["locate_by_resource_key"] = new("locate_by_resource_key", "按资源键定位当前对象", "区分键、余额、同名副本和换局", "键名相同不能证明指针仍有效"),
        ["verify_event_ordering"] = new("verify_event_ordering", "核对事件顺序", "对照扣减、死亡判定和回补时机", "周期回补可能晚于状态锁存"),
        ["find_upstream_storage"] = new("find_upstream_storage", "寻找上游存储", "用两次不同事件区分源值与缓存", "加快写缓存不能证明锁住源值"),
        ["verify_save_runtime_sync"] = new("verify_save_runtime_sync", "核对存档和局内的双向联系", "备份副本后比对两次保存与重载", "只能证明持久化时不能声称实时锁定"),
        ["distinguish_damage_source"] = new("distinguish_damage_source", "区分伤害来源", "比较相同目标在两种事件下的变化", "不应承诺全免疫"),
        ["verify_unit_and_rounding"] = new("verify_unit_and_rounding", "核对单位和舍入", "比较两次不同幅度变化及逆向换算", "纯比例拟合不保证固定倍率"),
        ["keep_unknown"] = new("keep_unknown", "保留未知", "先核对实体摘要及版本", "不能把旧实现转给新版本")
    };

    public static IReadOnlyCollection<string> ValidRouteCodes => Projections.Keys;

    public static bool TryGetProjection(string routeCode, out R04DecisionProjection projection)
    {
        if (string.IsNullOrWhiteSpace(routeCode))
        {
            projection = default!;
            return false;
        }
        return Projections.TryGetValue(routeCode.Trim(), out projection!);
    }

    /// <summary>
    /// Parse a strict <c>cheatl.r04_decision/2</c> JSON payload. Fails closed if <c>basis_code</c> or
    /// <c>route_code</c> is outside the closed enum set, or if <c>runtime_verified</c> is true without
    /// caller-confirmed runtime evidence.
    /// </summary>
    public static bool TryParse(string json, bool allowRuntimeVerified, out R04EnumDecision? decision)
    {
        decision = null;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("basis_code", out var basisEl) || basisEl.ValueKind != JsonValueKind.String) return false;
            if (!root.TryGetProperty("route_code", out var routeEl) || routeEl.ValueKind != JsonValueKind.String) return false;
            if (!root.TryGetProperty("runtime_verified", out var rvEl)
                || (rvEl.ValueKind != JsonValueKind.True && rvEl.ValueKind != JsonValueKind.False)) return false;

            string basis = basisEl.GetString()!.Trim();
            string route = routeEl.GetString()!.Trim();
            bool rv = rvEl.GetBoolean();
            if (!ValidBasisCodes.Contains(basis, StringComparer.Ordinal)) return false;
            if (rv && !allowRuntimeVerified) return false;
            if (!TryGetProjection(route, out var projection)) return false;

            decision = new R04EnumDecision(basis, route, rv, projection);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
