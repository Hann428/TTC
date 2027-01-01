// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CheatL.Core;

namespace CheatL.GodotProbe;

// Detects when an explicitly applied numeric write succeeded on immediate readback
// yet was overwritten back near its pre-write value on a subsequent poll (derived/mirror field).
internal sealed class WriteSnapbackTracker
{
    const string SnapbackWarning = "⚠ 派生缓存（应用后已被游戏重算回弹）· 仅保留锁定，建议改同域源头词条或规则开关";
    const int MaxObservationPolls = 80;
    static readonly TimeSpan MaxObservationWindow = TimeSpan.FromSeconds(20);

    sealed class PendingCheck(string binding, double before, double target, DateTimeOffset appliedUtc)
    {
        public string Binding { get; } = binding;
        public double Before { get; } = before;
        public double Target { get; } = target;
        public DateTimeOffset AppliedUtc { get; } = appliedUtc;
        public int Polls { get; set; }
    }

    readonly Dictionary<(string Identity, string Field), PendingCheck> pending = [];
    readonly Dictionary<(string Identity, string Field), string> snapbackBindings = [];

    internal bool HasSnapback(string identity, string fieldName) =>
        snapbackBindings.ContainsKey((identity, fieldName));

    internal void Clear()
    {
        pending.Clear();
        snapbackBindings.Clear();
    }

    internal void RecordApplied(string identity, string fieldName, string? storageBinding, string beforeText,
        string targetText, EngineWriteResult? result, DateTimeOffset? now = null)
    {
        if (result is not { Attempted: true, ReadBackMatches: true } || string.IsNullOrEmpty(storageBinding))
            return;
        if (!TryParseFinite(beforeText, out double before) || !TryParseFinite(targetText, out double target))
            return;
        if (Math.Abs(target - before) < 0.01)
            return;

        var key = (identity, fieldName);
        pending[key] = new(storageBinding, before, target, now ?? DateTimeOffset.UtcNow);
        snapbackBindings.Remove(key);
    }

    internal EngineAttribute[] Annotate(string identity, EngineAttribute[] fields, IReadOnlySet<string>? lockedFields = null,
        DateTimeOffset? now = null)
    {
        if (pending.Count == 0 && snapbackBindings.Count == 0)
            return fields;

        var timestamp = now ?? DateTimeOffset.UtcNow;
        EngineAttribute[]? updated = null;
        for (int i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            var key = (identity, field.Name);
            bool isLocked = lockedFields?.Contains(field.Name) == true;
            if (isLocked)
            {
                pending.Remove(key);
                continue;
            }

            if (pending.TryGetValue(key, out var check))
            {
                if (field.StorageBinding != check.Binding || timestamp - check.AppliedUtc > MaxObservationWindow)
                {
                    pending.Remove(key);
                }
                else if (TryParseFinite(field.Value, out double live))
                {
                    check.Polls++;
                    double jump = Math.Abs(check.Target - check.Before);
                    double distToBefore = Math.Abs(live - check.Before);
                    double distToTarget = Math.Abs(live - check.Target);
                    bool revertedNearBefore = distToBefore <= Math.Max(0.5, Math.Abs(check.Before) * 0.08)
                        && distToTarget >= Math.Max(0.5, jump * 0.5);
                    bool collapsedPastBefore = distToTarget >= Math.Max(1.0, jump * 0.75)
                        && (check.Target > check.Before
                            ? live <= check.Before + Math.Max(0.5, Math.Abs(check.Before) * 0.1)
                            : live >= check.Before - Math.Max(0.5, Math.Abs(check.Before) * 0.1));
                    if (revertedNearBefore || collapsedPastBefore)
                    {
                        snapbackBindings[key] = check.Binding;
                        pending.Remove(key);
                    }
                    else if (check.Polls >= MaxObservationPolls)
                    {
                        pending.Remove(key);
                    }
                }
            }

            if (snapbackBindings.TryGetValue(key, out var flaggedBinding))
            {
                if (field.StorageBinding != flaggedBinding)
                {
                    snapbackBindings.Remove(key);
                    continue;
                }
                updated ??= (EngineAttribute[])fields.Clone();
                string note = string.IsNullOrWhiteSpace(field.Note)
                    ? SnapbackWarning
                    : field.Note.Contains("回弹", StringComparison.Ordinal) ? field.Note : $"{SnapbackWarning} · {field.Note}";
                updated[i] = field with
                {
                    Note = note,
                    EditScope = "派生缓存",
                    ObservedSnapback = true,
                    RevertProne = true,
                    ActionPolicyReason = "实测应用后被游戏快速写回原区，已自动收口为仅锁定",
                    EvidenceRank = Math.Min(field.EvidenceRank, 3),
                    Group = field.Group == "核心状态" ? "" : field.Group
                };
            }
        }
        return updated ?? fields;
    }

    static bool TryParseFinite(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
}
