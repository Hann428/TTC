// SPDX-License-Identifier: GPL-3.0-or-later
namespace CheatL.Core;

public sealed record EngineGuidedDiscoveryHints(
    IReadOnlyList<string> PriorityClasses,
    IReadOnlyList<string> PriorityFields,
    IReadOnlyList<string> CustomWrapperClasses);

/// <summary>
/// Thread-safe, per-session guided discovery hints produced by the local 3B/7B
/// pre-discovery commander from offline static metadata. Strictly bounded to
/// priority/wrapper hints — never grants write permission or bypasses guards.
/// </summary>
public static class GuidedDiscoveryHints
{
    sealed record Snapshot(
        HashSet<string> PriorityClasses,
        HashSet<string> PriorityFields,
        HashSet<string> CustomWrapperClasses);

    static readonly Snapshot EmptySnapshot = new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    static volatile Snapshot current = EmptySnapshot;

    public static bool HasHints
    {
        get
        {
            var s = current;
            return s.PriorityClasses.Count > 0 || s.PriorityFields.Count > 0 || s.CustomWrapperClasses.Count > 0;
        }
    }

    public static void Clear() => current = EmptySnapshot;

    public static void Set(EngineGuidedDiscoveryHints? hints)
    {
        if (hints == null)
        {
            current = EmptySnapshot;
            return;
        }
        var classes = NormalizeSet(hints.PriorityClasses, 16);
        var fields = NormalizeSet(hints.PriorityFields, 24);
        var wrappers = NormalizeSet(hints.CustomWrapperClasses, 12);
        current = (classes.Count == 0 && fields.Count == 0 && wrappers.Count == 0)
            ? EmptySnapshot
            : new Snapshot(classes, fields, wrappers);
    }

    public static int ScoreClassBoost(string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return 0;
        var set = current.PriorityClasses;
        if (set.Count == 0) return 0;
        return MatchesSymbol(set, className) ? 45 : 0;
    }

    public static int ScoreFieldBoost(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return 0;
        var set = current.PriorityFields;
        if (set.Count == 0) return 0;
        return MatchesSymbol(set, fieldName) ? 35 : 0;
    }

    public static bool IsGuidedWrapperClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        var set = current.CustomWrapperClasses;
        if (set.Count == 0) return false;
        return MatchesSymbol(set, className);
    }

    static HashSet<string> NormalizeSet(IReadOnlyList<string>? items, int limit)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (items == null) return set;
        foreach (string raw in items)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string s = raw.Trim();
            if (s.Length == 0 || s.Length > 128) continue;
            set.Add(s);
            string simple = SimplifySymbol(s);
            if (simple.Length > 0) set.Add(simple);
            if (set.Count >= limit * 2) break;
        }
        return set;
    }

    static bool MatchesSymbol(HashSet<string> set, string symbol)
    {
        if (set.Contains(symbol)) return true;
        string simple = SimplifySymbol(symbol);
        return simple.Length > 0 && set.Contains(simple);
    }

    static string SimplifySymbol(string symbol)
    {
        string s = symbol.Trim();
        int tick = s.IndexOf('`');
        if (tick > 0) s = s[..tick];
        int dot = s.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < s.Length) s = s[(dot + 1)..];
        int plus = s.LastIndexOf('+');
        if (plus >= 0 && plus + 1 < s.Length) s = s[(plus + 1)..];
        if (s.StartsWith("m_", StringComparison.OrdinalIgnoreCase) && s.Length > 2)
            s = s[2..];
        return s.TrimStart('_');
    }
}
