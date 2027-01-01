using System.Buffers.Binary;
using System.Security.Cryptography;

namespace CheatL.Core;

public readonly record struct ObservedPercentMatch(decimal Before, decimal After, bool Direct, bool Ratio, bool Rounded)
{
    public int MatchedPairs { get; init; } = 1;
    public (decimal Before, decimal After)? Capacities { get; init; }
}

internal readonly record struct ObservedPercentEvidence(
    ValueChange Samples, ValueChange LiveChange, ObservedPercentMatch Match, int ChangeCount, long Query);

public sealed record ObservedNumber(string Id, NumberKind Kind, string Value, string LastChange, string Binding, string Evidence = "")
{
    public int EvidenceRank { get; init; }
    public ObservedPercentMatch? PercentMatch { get; init; }
}
public sealed record ObservedNumberGroup(string Id, IReadOnlyList<ObservedNumber> Alternatives, string Reason)
{
    public int HudPriority { get; init; }
    public int EvidenceRank { get; init; }
    public bool UnusualTransition { get; init; }
    public int TransitionMatches { get; init; } = 1;
    public bool RepeatedTransition { get; init; }
    public int PercentMatchCount { get; init; }
}
public sealed record ObservedNumberPage(int Page, int PageCount, int Count, int TypeCount, IReadOnlyList<ObservedNumberGroup> Groups)
{
    public IReadOnlyList<ObservedNumber> Numbers => Groups.SelectMany(group => group.Alternatives).ToArray();
}

public sealed partial class Scanner
{
    const int ObservedNumberPageSize = 64;
    const double RecentTransitionSeconds = 60;
    const int PercentObservationRank = 2;
    readonly record struct ObservedTransition(int Evidence, string Before, string After);
    readonly record struct ProjectionType(Candidate Candidate, (int Evidence, int PercentMatches, bool Ordinary, int Shape) Rank,
        VisualHudAnchor? Hud, int Next = -1);
    readonly record struct ProjectionHead(int First, int Last, int Lead);
    readonly byte[] observedGroupKey = RandomNumberGenerator.GetBytes(32);
    readonly HashSet<ulong> observedSummaryAddresses = [];
    // The flat type list keeps each address's alternatives in encounter order without per-address collections.
    readonly Dictionary<ulong, int> observedProjectionIndexes = [];
    readonly List<ProjectionType> observedProjectionTypes = [];
    readonly List<ProjectionHead> observedProjectionHeads = [];
    readonly Dictionary<ObservedTransition,
        (int Matches, ulong FirstAddress, (int Evidence, int PercentMatches, bool Ordinary, int Shape) Rank)> observedTransitions = [];
    long observedBindingSequence;
    long lastPercentQuery;

    bool NumericReadsReady => running && (firstWindowReady || exactComplete) && !exactSearching && memory.IsAlive;

    public ObservedNumberPage ReadObservedNumbers(int page = 0, bool includeRows = true,
        IReadOnlyList<string>? retainedCandidateIds = null, HudNumericEvidence? hud = null)
    {
        lock (gate)
        {
            if (!NumericReadsReady) return new(0, 0, 0, 0, []);
            double now = clock.Elapsed.TotalSeconds;
            if (!includeRows)
            {
                observedSummaryAddresses.Clear();
                int summaryTypeCount = 0;
                foreach (var candidate in candidates.Values)
                {
                    if (!IsObservedNumber(candidate, now)) continue;
                    observedSummaryAddresses.Add(candidate.Address);
                    summaryTypeCount++;
                }
                int summaryCount = observedSummaryAddresses.Count;
                var (summaryPage, summaryPages) = ObservedPageBounds(page, summaryCount);
                return new(summaryPage, summaryPages, summaryCount, summaryTypeCount, []);
            }

            HashSet<ulong>? retainedAddresses = null;
            if (retainedCandidateIds != null)
            {
                // An ineligible sibling can still identify an address whose other types remain live.
                retainedAddresses = [];
                foreach (string id in retainedCandidateIds.Take(ObservedNumberPageSize * 6))
                    if (candidates.TryGetValue(id, out var retained)) retainedAddresses.Add(retained.Address);
            }

            try
            {
                return ProjectObservedNumbers(page, retainedAddresses, now, hud);
            }
            finally
            {
                observedProjectionIndexes.Clear();
                // Release candidate references before the lock is released.
                observedProjectionTypes.Clear();
                observedProjectionHeads.Clear();
                observedTransitions.Clear();
            }
        }
    }

    public bool CanSearchFromHud
    {
        get
        {
            lock (gate) return running && memory.IsAlive && !disposed
                && !candidates.Values.Any(c => c.Confirmed || c.TrialWritten || c.LockedBytes != null || c.RequiresReconfirmation);
        }
    }

    public bool HasObservedHudValue(HudNumericEvidence hud, decimal value)
    {
        lock (gate)
        {
            double now = clock.Elapsed.TotalSeconds;
            return NumericReadsReady && candidates.Values.Any(candidate => IsObservedNumber(candidate, now)
                && hud.Match(candidate.Kind, candidate.LastBytes)?.NumericValue == value);
        }
    }

    ObservedNumberPage ProjectObservedNumbers(int page, HashSet<ulong>? retainedAddresses, double now, HudNumericEvidence? hud)
    {
        var types = observedProjectionTypes;
        var heads = observedProjectionHeads;
        foreach (var candidate in candidates.Values)
        {
            if (!IsObservedNumber(candidate, now)) continue;
            int index = types.Count;
            var item = new ProjectionType(candidate, ObservedRank(candidate, now), hud?.Match(candidate.Kind, candidate.LastBytes));
            types.Add(item);
            if (!observedProjectionIndexes.TryGetValue(candidate.Address, out int groupIndex))
            {
                observedProjectionIndexes.Add(candidate.Address, heads.Count);
                heads.Add(new(index, index, index));
                continue;
            }
            var group = heads[groupIndex];
            var leader = types[group.Lead];
            int rankOrder = (item.Hud?.ConfidenceWeight ?? 0).CompareTo(leader.Hud?.ConfidenceWeight ?? 0);
            if (rankOrder == 0) rankOrder = item.Rank.CompareTo(leader.Rank);
            bool better = rankOrder > 0 || rankOrder == 0 && (int)candidate.Kind < (int)leader.Candidate.Kind;
            types[group.Last] = types[group.Last] with { Next = index };
            heads[groupIndex] = group with { Last = index, Lead = better ? index : group.Lead };
        }

        var (currentPage, pageCount) = ObservedPageBounds(page, heads.Count);
        var transitions = observedTransitions;
        foreach (var group in heads)
        {
            var lead = types[group.Lead];
            if (TransitionFor(lead.Candidate, lead.Rank.Evidence, now) is not { } transition) continue;
            ulong address = lead.Candidate.Address;
            if (!transitions.TryGetValue(transition, out var prior))
            {
                transitions.Add(transition, (1, address, lead.Rank));
                continue;
            }
            int rankOrder = lead.Rank.CompareTo(prior.Rank);
            bool first = rankOrder > 0 || rankOrder == 0 && address < prior.FirstAddress;
            transitions[transition] = first ? (prior.Matches + 1, address, lead.Rank)
                : (prior.Matches + 1, prior.FirstAddress, prior.Rank);
        }

        var projection = heads.Select(group =>
        {
            var lead = types[group.Lead];
            ulong address = lead.Candidate.Address;
            if (TransitionFor(lead.Candidate, lead.Rank.Evidence, now) is not { } transition)
                return (Group: group, Address: address, lead.Rank, Matches: 1, Repeated: false);
            var match = transitions[transition];
            return (Group: group, Address: address, lead.Rank, match.Matches, Repeated: match.FirstAddress != address);
        });
        if (retainedAddresses != null)
            projection = projection.Where(item => retainedAddresses.Contains(item.Address)).Take(ObservedNumberPageSize);
        else
            projection = projection.OrderByDescending(item => types[item.Group.Lead].Hud?.ConfidenceWeight ?? 0)
                .ThenByDescending(item => item.Rank.Evidence).ThenByDescending(item => item.Rank.PercentMatches)
                .ThenByDescending(item => item.Rank.Ordinary)
                .ThenBy(item => item.Repeated).ThenByDescending(item => item.Rank.Shape).ThenBy(item => item.Address)
                .Skip(currentPage * ObservedNumberPageSize).Take(ObservedNumberPageSize);

        var groups = projection.Select(item =>
        {
            var alternatives = Alternatives(item.Group.First).OrderByDescending(candidate => candidate.Hud?.ConfidenceWeight ?? 0)
                .ThenByDescending(candidate => candidate.Rank)
                .ThenBy(candidate => candidate.Candidate.Kind)
                .Select(candidate => CreateObservedNumber(candidate.Candidate, now, candidate.Rank.Evidence,
                    unusualTransition: !candidate.Rank.Ordinary)).ToArray();
            var representative = types[item.Group.First].Candidate;
            string id = representative.ObservedGroupId ??= ObservedGroupId(representative.Address);
            var anchor = types[item.Group.Lead].Hud;
            string reason = anchor == null ? alternatives[0].Evidence : $"{HudNumericEvidence.Describe(anchor)} · {alternatives[0].Evidence}";
            return new ObservedNumberGroup(id, alternatives, reason)
            {
                HudPriority = anchor?.ConfidenceWeight ?? 0,
                EvidenceRank = item.Rank.Evidence,
                UnusualTransition = !item.Rank.Ordinary,
                TransitionMatches = item.Matches,
                RepeatedTransition = item.Repeated,
                PercentMatchCount = item.Rank.PercentMatches
            };
        }).ToArray();
        return new(currentPage, pageCount, heads.Count, types.Count, groups);

        IEnumerable<ProjectionType> Alternatives(int index)
        {
            while (index >= 0)
            {
                var item = types[index];
                yield return item;
                index = item.Next;
            }
        }
    }

    static ObservedTransition? TransitionFor(Candidate candidate, int evidence, double now)
    {
        if (candidate.LastChange is not { } change || now - change.After.Time > RecentTransitionSeconds)
            return null;
        // Rounded and percent matches share the latest successful display pair within each query type.
        bool displayPair = evidence == PercentObservationRank || evidence == 3 && candidate.PairedObservationRounded;
        return displayPair
            ? new(evidence, "", "") : new(evidence, change.Before.Text, change.After.Text);
    }

    static (int Page, int PageCount) ObservedPageBounds(int page, int groupCount)
    {
        int pageCount = (groupCount + ObservedNumberPageSize - 1) / ObservedNumberPageSize;
        return (Math.Clamp(page, 0, Math.Max(0, pageCount - 1)), pageCount);
    }

    string ObservedGroupId(ulong address)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, address);
        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(observedGroupKey, bytes, digest);
        return Convert.ToHexString(digest);
    }

    (int Evidence, int PercentMatches, bool Ordinary, int Shape) ObservedRank(Candidate candidate, double now)
    {
        var change = candidate.LastChange;
        // Keep weak, value-shape ordering stable for this observed binding across pages.
        int shape = candidate.ObservedShapeRank ??= candidate.NumericShapeScore;
        bool ordinary = change is null || !Numbers.UnusualObservation(change.Before.Number, change.After.Number, candidate.Kind);
        if (change == null || now - change.After.Time > RecentTransitionSeconds) return (0, 0, ordinary, shape);
        var pair = ObservedPairRank(candidate, change, now);
        if (pair.Evidence != 0) return (pair.Evidence, pair.PercentMatches, true, shape);
        if (ReferenceEquals(candidate.DirectionObservedChange, change)) return (1, 0, true, shape);
        if (candidate.Changes >= 3 && now - change.After.Time <= 5 && candidate.History.HasRecentAlternation(now, 5))
            return (-1, 0, ordinary, shape);
        if (candidate.Changes >= 5 && candidate.History.HasSustainedChanges(now, 5))
            return (-2, 0, ordinary, shape);
        return (0, 0, ordinary, shape);
    }

    (int Evidence, int PercentMatches) ObservedPairRank(Candidate candidate, ValueChange? current, double now)
    {
        if (current == null) return default;
        if (ReferenceEquals(candidate.PairedObservedChange, current)) return (3, 0);
        if (candidate.PercentObservedChange is { } percent && percent.Query == lastPercentQuery
            && ReferenceEquals(percent.LiveChange, current)
            && now - percent.Samples.After.Time <= RecentTransitionSeconds)
            return (PercentObservationRank, percent.Match.MatchedPairs);
        return default;
    }

    ObservedNumber CreateObservedNumber(Candidate candidate, double now, int evidenceRank, bool unusualTransition)
    {
        var percent = evidenceRank == PercentObservationRank ? candidate.PercentObservedChange : null;
        string evidence = evidenceRank switch
        {
            3 when candidate.PairedObservationRounded => "前后值按画面取整吻合",
            3 => "前后值吻合",
            PercentObservationRank when percent?.Match.Capacities != null => "按输入容量换算吻合 · 归属待核对",
            PercentObservationRank => "百分比前后值吻合 · 归属待核对",
            1 => "事件方向吻合",
            -1 => "短时间反复回到同一对读数",
            -2 => "短时间持续频繁变化",
            _ when unusualTransition => "极小浮点或数量级跳变 · 优先级较低",
            _ when candidate.LastChange is { } recent && now - recent.After.Time <= RecentTransitionSeconds => "仅采到数值变化",
            _ => "当前实读值"
        };
        var change = percent?.Samples ?? candidate.LastChange;
        return new(candidate.Id, candidate.Kind, Numbers.Format(candidate.LastBytes, candidate.Kind),
            change is not null ? $"{change.Before.Text} → {change.After.Text}" : "",
            candidate.ObservedBinding ??= $"observed-number:{++observedBindingSequence}", evidence)
        {
            EvidenceRank = evidenceRank,
            PercentMatch = percent?.Match,
        };
    }

    public ConfirmedNumber ApplyObservedNumber(string id, string binding, string displayedValue, string target)
    {
        lock (gate)
        {
            var candidate = Get(id);
            if (!NumericReadsReady || !IsObservedNumber(candidate, clock.Elapsed.TotalSeconds)
                || string.IsNullOrEmpty(binding) || string.IsNullOrEmpty(displayedValue)
                || candidate.ObservedBinding != binding)
                throw new InvalidOperationException("候选位置或类型已变化，请重新选择当前实读项。");

            if (target.Contains('%') || target.Contains('％'))
                throw new FormatException("百分号用于筛选。应用时请输入所选类型的原始数值。");

            var field = new EngineAttribute(id, displayedValue, candidate.Kind.ToString());
            string raw = EngineValueFormat.Raw(field, target)
                ?? throw new FormatException("请输入符合选定存储类型的数值。");
            WriteObservedValue(candidate, raw, displayedValue);
            ConfirmCandidate(candidate);
            candidate.ObservedBinding = null;
            candidate.ObservedShapeRank = null;
            candidate.Name = $"推测数值 · {candidate.Kind}";
            return new(candidate.Id, candidate.Name, candidate.Kind, Numbers.Format(candidate.LastBytes, candidate.Kind),
                candidate.Evidence, true, true, false, null)
            {
                StorageBinding = ConfirmedStorageBinding(candidate)
            };
        }
    }

    bool IsObservedNumber(Candidate candidate, double now) =>
        !candidate.Confirmed && HasFreshRead(candidate, now)
        && (exactDisplayedIds == null || exactDisplayedIds.Contains(candidate.Id))
        && candidate.LastBytes.Length == Numbers.Size(candidate.Kind)
        && double.IsFinite(Numbers.Decode(candidate.LastBytes, candidate.Kind));
}
