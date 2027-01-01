// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CheatL.Core;
using static CheatL.GodotProbe.AdaptationHints;

namespace CheatL.GodotProbe;

// Session-local evidence. Names and observed correlations are advisory; the
// writer must independently resolve the current object graph and storage.
internal sealed class Godot4FieldEvidence
{
    internal readonly record struct Context(string Identity, Godot4Object? Owner, ulong Scene, ulong Actor);
    internal readonly record struct Number(string Type, string Raw, long Integer, double Real, string? Binding = null)
    {
        public int CompareTo(Number other) => Type is "Int32" or "Int64" ? Integer.CompareTo(other.Integer) : Real.CompareTo(other.Real);
        public bool ComparableTo(Number other) => Type == other.Type && Binding != "" && Binding == other.Binding;
    }
    sealed record Baseline(Context Context, string Event, Dictionary<string, Number> Values, bool CoverageLimited);
    readonly record struct EventEvidence(string Type, string? Binding, string Role, int Count, bool SawGain, bool SawSpend)
    {
        public int Strength(LiveClues clues) => Role == "balance" && !HasBalanceClue(clues) && !(SawGain && SawSpend)
            ? 1 : Count;
    }
    readonly Dictionary<Context, Dictionary<string, EventEvidence>> observations = [];
    Baseline? baseline;
    public FieldObservationStatus? Status { get; private set; }

    public bool HasHistory(Context context) => observations.TryGetValue(context, out var history) && history.Count > 0;

    public static Dictionary<string, Number> Read(IReadOnlyList<EngineAttribute> fields,
        IReadOnlyDictionary<string, string>? bindings = null)
        => fields.Where(f => f.Type is "Int32" or "Int64" or "Float32" or "Float64")
            .GroupBy(f => f.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .Select(g => g.First()).Select(f => (Field: f, Parsed: Parse(f)))
            .Where(pair => pair.Parsed.HasValue)
            .ToDictionary(pair => pair.Field.Name, pair => pair.Parsed!.Value with { Binding = BindingFor(bindings, pair.Field.Name) },
                StringComparer.Ordinal);

    // Null preserves the existing caller contract. An empty token marks an
    // unverified field when the caller requires a storage binding.
    public static string? BindingFor(IReadOnlyDictionary<string, string>? bindings, string name)
        => bindings?.GetValueOrDefault(name, "");

    static Number? Parse(EngineAttribute field)
    {
        if (field.Type is "Int32" or "Int64")
            return long.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long integer)
                ? new(field.Type, field.Value, integer, 0) : null;
        return double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) && double.IsFinite(real)
            ? new(field.Type, field.Value, 0, real) : null;
    }

    public void Clear()
    {
        baseline = null;
        Status = null;
        observations.Clear();
    }

    public void InvalidatePending(string message)
    {
        if (baseline == null) return;
        Status = new(baseline.Context.Identity, message);
        baseline = null;
    }
    public void Select(string identity)
    {
        if (baseline != null && baseline.Context.Identity != identity)
            InvalidatePending("所选对象已变，请重新记录前值。");
    }

    public void Prune(Func<Context, bool> keep)
    {
        if (baseline != null && !keep(baseline.Context))
            InvalidatePending("对象或场景已变，请重新记录前值。");
        foreach (var context in observations.Keys.Where(key => !keep(key)).ToArray()) observations.Remove(context);
    }

    public void Refresh(Context context, IReadOnlyList<EngineAttribute> fields,
        IReadOnlyDictionary<string, string>? bindings = null, bool coverageLimited = false)
    {
        if (!observations.TryGetValue(context, out var history)) return;
        var current = Read(fields, bindings);
        bool replaced = false;
        foreach (var (key, earlier) in history.ToArray())
        {
            if (!current.TryGetValue(key, out var value))
            {
                if (!coverageLimited)
                {
                    replaced |= earlier.Binding is { Length: > 0 };
                    history.Remove(key);
                }
                continue;
            }
            if (value.Binding == "") continue;
            if (value.Type == earlier.Type && value.Binding == earlier.Binding) continue;
            replaced |= value.Binding != earlier.Binding;
            history.Remove(key);
        }
        if (replaced && Status is { Armed: false } status && status.Identity == context.Identity)
            Status = new(context.Identity, "字段范围或存储已变，旧排序证据已失效。请重新记录前值。");
    }

    public void Observe(FieldObservationRequest request, Context? context, IReadOnlyList<EngineAttribute> fields,
        bool coverageLimited = false, IReadOnlyDictionary<string, string>? bindings = null)
    {
        if (request.Action == "cancel") { baseline = null; Status = null; return; }
        if (context is not {} current || request.Identity != current.Identity ||
            request.Event is not ("damage" or "gain" or "spend"))
        {
            baseline = null;
            Status = new(request.Identity, "未读到同一对象的数值，请重新记录前值。");
            return;
        }
        var values = Read(fields, bindings);
        coverageLimited |= values.Values.Any(value => value.Binding == "");
        if (request.Action == "begin")
        {
            int recorded = values.Count(pair => pair.Value.Binding != "");
            baseline = recorded == 0 ? null : new(current, request.Event, values, coverageLimited);
            string coverage = coverageLimited ? "字段范围未读齐。" : "";
            string message = baseline == null ? coverage + "当前未读到可对照的数值。"
                : coverageLimited ? $"{coverage}已记录 {recorded} 项供比较。"
                : $"已记录 {recorded} 项。只做一次所选操作，再点「核对变化」。";
            Status = new(current.Identity, message, baseline != null);
            return;
        }
        var before = baseline;
        baseline = null;
        bool partial = coverageLimited || before?.CoverageLimited == true;
        if (request.Action != "compare" || before == null || before.Context != current || before.Event != request.Event
            || (!partial && (before.Values.Count != values.Count
                || before.Values.Any(p => !values.TryGetValue(p.Key, out var value) || !value.ComparableTo(p.Value)))))
        {
            Status = new(current.Identity, "前值缺失，或场景、字段、类型、存储已变。请重新记录前值。");
            return;
        }
        int direction = request.Event == "gain" ? 1 : -1;
        if (partial)
        {
            var comparable = values.Where(p => before.Values.TryGetValue(p.Key, out var previous)
                && p.Value.ComparableTo(previous)).ToArray();
            int changedCount = comparable.Count(p => direction * p.Value.CompareTo(before.Values[p.Key]) > 0);
            Status = new(current.Identity, $"字段范围未读齐，已读取的 {comparable.Length} 项中有 {changedCount} 项方向相符。");
            return;
        }
        var matches = values.Where(p => direction * p.Value.CompareTo(before.Values[p.Key]) > 0).ToArray();
        int directionalCount = matches.Length;
        if (request.Event == "damage")
            matches = matches.Where(p => !HasMaximumHealthClue(p.Key, p.Value)
                && !HasMaximumHealthClue(p.Key, before.Values[p.Key])).ToArray();
        if (!observations.TryGetValue(current, out var history))
        {
            // No per-visit growth beyond the bounded object inventory.
            if (observations.Count >= 1024) observations.Clear();
            observations[current] = history = new(StringComparer.Ordinal);
        }
        string eventRole = request.Event == "damage" ? "health" : "balance";
        foreach (string key in history.Keys.ToArray())
        {
            if (history[key].Role != eventRole) continue;
            // Unchanged fields across a different stock item's pickup remain
            // candidates. A move opposite to the marked event is a conflict.
            if (!values.TryGetValue(key, out var value) || history[key].Type != value.Type || history[key].Binding != value.Binding
                || direction * value.CompareTo(before.Values[key]) < 0) history.Remove(key);
        }
        if (matches.Length != 1)
        {
            string noMatch = directionalCount > 0 ? "只有最大生命候选下降，当前生命仍待核对。" : "未找到方向相符的变化。";
            Status = new(current.Identity, matches.Length == 0 ? noMatch
                : $"{matches.Length} 项同向变化，暂不能区分；请换一种更单一的操作再核对。");
            return;
        }
        var match = matches[0];
        var field = fields.Single(f => f.Name == match.Key && f.Type == match.Value.Type);
        var clues = ReadLiveClue(field);
        bool configuration = IsConfiguration(field.Name);
        bool differentRole = IsActivityField(field.Name) || (eventRole == "health" ? HasBalanceClue(clues)
            : (clues & (LiveClues.Health | LiveClues.Maximum)) != 0);
        if (configuration || differentRole)
        {
            history.Remove(match.Key);
            string conflict = configuration ? "字段路径提示属于配置或模板" : "字段名提示另一类属性";
            Status = new(current.Identity, $"「{match.Key}」实读方向相符，{conflict}，含义待核对。");
            return;
        }
        var previous = history.GetValueOrDefault(match.Key);
        if (previous.Type != match.Value.Type || previous.Binding != match.Value.Binding || previous.Role != eventRole) previous = default;
        var evidence = new EventEvidence(match.Value.Type, match.Value.Binding, eventRole, Math.Min(9, previous.Count + 1),
            previous.SawGain || request.Event == "gain", previous.SawSpend || request.Event == "spend");
        history[match.Key] = evidence;
        string nextStep = evidence.Strength(clues) >= 2
            ? $"已有 {evidence.Count} 次标记操作的变化方向相符，已提升排序。"
            : eventRole == "balance" && !HasBalanceClue(clues)
                ? "再核对一次相反方向的独立操作。"
                : "再独立核对一次可提高排序。";
        Status = new(current.Identity, $"「{match.Key}」方向相符。{nextStep}");
    }

    static bool HasMaximumHealthClue(string name, Number value)
        => ReadLiveClue(new(name, value.Raw, value.Type)) == LiveClues.Maximum;

    static bool HasBalanceClue(LiveClues clues) => (clues & (LiveClues.Money | LiveClues.Inventory)) != 0;

    static bool IsConfiguration(string name)
    {
        if (EngineFieldNames.DictionaryKey(name) is not { } key)
            return name.Split('.').Any(EngineFieldNames.IsNonLiveScope);
        return EngineFieldNames.IsNonLiveScope(name[..name.IndexOf('[', StringComparison.Ordinal)])
            || key.Split('.').Any(EngineFieldNames.IsNonLiveScope);
    }

    static bool IsActivityField(string name)
    {
        string path = EngineFieldNames.DictionaryKey(name) ?? name;
        string leaf = EngineFieldNames.Normalize(path[(path.LastIndexOf('.') + 1)..]);
        return EngineFieldNames.IsActivity(leaf);
    }

    public (int Count, string Label) Match(Context context, EngineAttribute field, string? binding = null)
        => observations.TryGetValue(context, out var history) && history.TryGetValue(field.Name, out var result)
            && result.Type == field.Type && binding != "" && binding == result.Binding
            ? (result.Strength(ReadLiveClue(field)), result.Role == "health" ? "当前生命" : "局内余额／库存")
            : (0, "");
}
