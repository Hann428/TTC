// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe.Unity;

/// <summary>
/// Cross-game generic, self-verifying bridge for games that split a single HUD-displayed currency
/// into two additive runtime storage buckets (e.g. a persistent Profile/Currency/Wallet/Bank balance
/// plus a current-run/session Resources/Player pickup counter, displayed on the HUD as <c>A + B</c>).
///
/// Verification invariant: activates ONLY when the exact C# <c>System.String</c> representation of
/// <c>A + B</c> is observed in live readable/writable managed heap memory while <c>A</c> alone is not,
/// guaranteeing zero false positives on games whose profile and run currencies are displayed separately.
/// </summary>
internal static class UnityAdditiveCurrencyBridge
{
    internal sealed record PairKey(
        string PrimaryFieldName,
        string CompanionFieldName,
        ulong PrimaryAddress,
        ulong CompanionAddress);

    internal sealed record ActivePair(
        PairKey Key,
        Godot4TrialTarget PrimaryRaw,
        Godot4TrialTarget CompanionRaw,
        long PrimaryValue,
        long CompanionValue)
    {
        public long TotalValue => PrimaryValue + CompanionValue;
    }

    const long MaxScanRegionBytes = 32L * 1024 * 1024;
    const long MaxTotalScanBytes = 3L * 1024 * 1024 * 1024;
    const int MaxScanMilliseconds = 1500;
    const long MinVerifyTailBytes = 128L * 1024 * 1024;

    internal static (Godot4TrialTarget Primary, Godot4TrialTarget Companion, long ValA, long ValB)? FindCandidatePair(
        IReadOnlyList<Godot4TrialTarget> targets)
    {
        var primaries = new List<(Godot4TrialTarget Target, long Val, string Root)>();
        var companions = new List<(Godot4TrialTarget Target, long Val, string Root)>();

        foreach (var t in targets)
        {
            var f = t.Storage.Field;
            if (f.Type is not ("Int32" or "UInt32" or "Int64" or "UInt64")) continue;
            if (f.Structure?.SupersededByPair == true) continue;
            if (EngineFieldNames.ResourceClueForPath(f.Name) is not { ConceptId: "M-0064", IsCapacity: false })
                continue;
            if (!long.TryParse(f.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val)
                || val < 0 || val > 1_000_000_000L)
                continue;

            string low = f.Name.ToLowerInvariant();
            if (low.Contains("spent", StringComparison.Ordinal) || low.Contains("cost", StringComparison.Ordinal)
                || low.Contains("price", StringComparison.Ordinal) || low.Contains("max", StringComparison.Ordinal)
                || low.Contains("limit", StringComparison.Ordinal) || low.Contains("rate", StringComparison.Ordinal)
                || low.Contains("income", StringComparison.Ordinal) || low.Contains("enemy", StringComparison.Ordinal)
                || low.Contains("monster", StringComparison.Ordinal) || low.Contains("npc", StringComparison.Ordinal)
                || low.Contains("cache", StringComparison.Ordinal))
                continue;

            string root = CurrencyRoot(EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(f.Name)));
            bool isPersistent = low.Contains("profile", StringComparison.Ordinal)
                || low.Contains("currency", StringComparison.Ordinal)
                || low.Contains("wallet", StringComparison.Ordinal)
                || low.Contains("bank", StringComparison.Ordinal)
                || low.Contains("account", StringComparison.Ordinal)
                || low.Contains("meta", StringComparison.Ordinal);
            bool isSession = !isPersistent
                && (low.Contains("resource", StringComparison.Ordinal)
                    || low.Contains("player", StringComparison.Ordinal)
                    || low.Contains("session", StringComparison.Ordinal)
                    || low.Contains("run", StringComparison.Ordinal)
                    || low.Contains("level", StringComparison.Ordinal)
                    || low.Contains("stage", StringComparison.Ordinal)
                    || low.Contains("match", StringComparison.Ordinal));

            if (isPersistent) primaries.Add((t, val, root));
            else if (isSession) companions.Add((t, val, root));
        }

        if (primaries.Count == 0 || companions.Count == 0) return null;

        // Pick the strongest matching pair sharing the same currency root and distinct storage addresses.
        foreach (var p in primaries.OrderByDescending(x => x.Val).ThenByDescending(x => x.Target.Storage.Field.EvidenceRank))
        {
            foreach (var c in companions.OrderByDescending(x => x.Val).ThenByDescending(x => x.Target.Storage.Field.EvidenceRank))
            {
                if (p.Target.Storage.Address == c.Target.Storage.Address) continue;
                if (p.Root != c.Root) continue;
                return (p.Target, c.Target, p.Val, c.Val);
            }
        }
        return null;
    }

    static string CurrencyRoot(string token) => token switch
    {
        "gold" or "goldinternal" or "coin" or "coins" or "coinsinternal" => "gold",
        "money" or "moneyinternal" or "cash" or "currency" or "currencyinternal" or "credits" or "funds" => "money",
        _ => token
    };

    /// <summary>
    /// Searches readable/writable memory regions (ordered by proximity to <paramref name="anchorAddress"/>)
    /// for exact C# <c>System.String</c> headers (<c>[int32 len][UTF-16LE chars]</c>) proving that
    /// <c>valA + valB</c> is rendered on the live HUD while <c>valA</c> alone is not.
    /// </summary>
    internal static bool VerifyAdditiveHudConsensus(IMemorySource source, ulong anchorAddress, long valA, long valB)
    {
        long sum = valA + valB;
        if (valA <= 0 || valB <= 0 || sum < 10 || sum > 1_000_000_000L)
            return false;

        var sumNeedles = BuildCSharpNumberStringNeedles(sum);
        var baseNeedles = BuildCSharpNumberStringNeedles(valA);

        var rawRegions = source is NativeMemorySource nms
            ? nms.PrivateWritableRegions(4 * 1024 * 1024)
            : source.Regions();
        var regions = rawRegions
            .Where(static r => r.Length > 0 && r.Length <= MaxScanRegionBytes)
            .OrderBy(r =>
            {
                ulong dist = r.Address >= anchorAddress ? r.Address - anchorAddress : anchorAddress - r.Address;
                return dist;
            })
            .ToArray();

        if (regions.Length == 0) return false;

        var sw = Stopwatch.StartNew();
        long totalRead = 0;
        long bytesAfterSumHit = 0;
        bool sumFound = false;

        const int ChunkSize = 4 * 1024 * 1024;
        const int Overlap = 64;
        byte[] buffer = new byte[ChunkSize + Overlap];

        foreach (var region in regions)
        {
            if (totalRead >= MaxTotalScanBytes || sw.ElapsedMilliseconds >= MaxScanMilliseconds)
                break;

            int offset = 0;
            while (offset < region.Length && totalRead < MaxTotalScanBytes && sw.ElapsedMilliseconds < MaxScanMilliseconds)
            {
                int toRead = Math.Min(ChunkSize, region.Length - offset);
                int readStart = offset > 0 ? Math.Max(0, offset - Overlap) : 0;
                int actualLen = Math.Min(buffer.Length, region.Length - readStart);
                if (actualLen < 8) break;

                if (!source.Read(region.Address + (ulong)readStart, buffer, actualLen))
                {
                    offset += toRead;
                    continue;
                }

                var span = buffer.AsSpan(0, actualLen);
                totalRead += toRead;
                if (sumFound) bytesAfterSumHit += toRead;

                if (ContainsAnyNeedle(span, baseNeedles))
                    return false;

                if (!sumFound && ContainsAnyNeedle(span, sumNeedles))
                    sumFound = true;

                offset += toRead;
            }

            if (sumFound && bytesAfterSumHit >= MinVerifyTailBytes)
                return true;
        }

        return sumFound;
    }

    static byte[][] BuildCSharpNumberStringNeedles(long value)
    {
        string plain = value.ToString(CultureInfo.InvariantCulture);
        if (value < 1000)
            return [EncodeCSharpString(plain)];
        string groupedComma = value.ToString("N0", CultureInfo.InvariantCulture);
        string groupedSpace = groupedComma.Replace(',', ' ');
        return
        [
            EncodeCSharpString(plain),
            EncodeCSharpString(groupedComma),
            EncodeCSharpString(groupedSpace)
        ];
    }

    static byte[] EncodeCSharpString(string text)
    {
        byte[] bytes = new byte[4 + text.Length * 2];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0, 4), text.Length);
        Encoding.Unicode.GetBytes(text, bytes.AsSpan(4));
        return bytes;
    }

    static bool ContainsAnyNeedle(ReadOnlySpan<byte> haystack, byte[][] needles)
    {
        foreach (byte[] needle in needles)
        {
            int idx = haystack.IndexOf(needle);
            while (idx >= 0)
            {
                // Verify UTF-16 null terminator right after chars when in bounds (C# System.String is NUL-terminated).
                int after = idx + needle.Length;
                if (after + 2 > haystack.Length || (haystack[after] == 0 && haystack[after + 1] == 0))
                    return true;
                int next = haystack[(idx + 2)..].IndexOf(needle);
                idx = next >= 0 ? idx + 2 + next : -1;
            }
        }
        return false;
    }

    internal static Godot4TrialTarget ProjectPrimaryDisplay(ActivePair pair)
    {
        var orig = pair.PrimaryRaw.Storage.Field;
        string note = pair.CompanionValue > 0
            ? (string.IsNullOrWhiteSpace(orig.Note)
                ? $"已合并显示主余额与本局增量（{pair.PrimaryValue} + {pair.CompanionValue} = {pair.TotalValue}）；修改与锁定均按游戏显示总值自动换算。"
                : $"{orig.Note} · 已合并显示总值（{pair.PrimaryValue} + {pair.CompanionValue} = {pair.TotalValue}）")
            : orig.Note;
        var projectedField = orig with
        {
            Value = pair.TotalValue.ToString(CultureInfo.InvariantCulture),
            Note = note
        };
        return pair.PrimaryRaw with { Storage = pair.PrimaryRaw.Storage with { Field = projectedField } };
    }

    internal static Godot4TrialTarget MarkCompanionSuperseded(Godot4TrialTarget companionRaw)
    {
        var orig = companionRaw.Storage.Field;
        var structure = (orig.Structure ?? new("", "", "runtime")) with { SupersededByPair = true };
        var supersededField = orig with { Structure = structure };
        return companionRaw with { Storage = companionRaw.Storage with { Field = supersededField } };
    }

    /// <summary>
    /// Executes a guarded user write of <paramref name="edit"/> against a verified additive currency pair.
    /// When <c>desiredTotal &gt;= liveB</c>, writes <c>desiredTotal - liveB</c> to primary <c>A</c>
    /// (preserving <c>B</c> intact); when <c>desiredTotal &lt; liveB</c>, zeroes <c>A</c> and sets <c>B = desiredTotal</c>.
    /// </summary>
    internal static EngineWriteResult ExecuteAdditiveWrite(
        IMemorySource source,
        long ticks,
        ActivePair pair,
        EngineWriteRequest edit,
        Func<Godot4TrialTarget?> resolvePrimary,
        Func<Godot4TrialTarget?> resolveCompanion,
        out Godot4TrialTarget? updatedPrimaryRaw,
        out long observedDisplayTotal,
        out long appliedPrimaryRawValue)
    {
        updatedPrimaryRaw = null;
        observedDisplayTotal = pair.TotalValue;
        appliedPrimaryRawValue = pair.PrimaryValue;

        if (!long.TryParse(edit.NewValue?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long desiredTotal)
            || desiredTotal < 0 || desiredTotal > 2_000_000_000L)
        {
            return new(false, false, "请输入有效的非负整数目标值。");
        }

        var freshA = resolvePrimary();
        var freshB = resolveCompanion();
        if (freshA == null || freshB == null
            || !long.TryParse(freshA.Storage.Field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long liveA)
            || !long.TryParse(freshB.Storage.Field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long liveB))
        {
            return new(false, false, "分桶货币对象守卫校验失败（可能已切场景），已取消写入。");
        }

        long liveTotal = liveA + liveB;
        observedDisplayTotal = liveTotal;
        if (!edit.PreparingLock
            && long.TryParse(edit.ExpectedValue?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long expectedTotal)
            && expectedTotal != liveTotal)
        {
            return new(false, false, $"当前总值已变为 {liveTotal}（与面板读数 {expectedTotal} 不一致），已取消写入。");
        }

        long targetA = desiredTotal >= liveB ? desiredTotal - liveB : 0L;
        appliedPrimaryRawValue = targetA;
        var writeAEdit = edit with
        {
            ExpectedValue = freshA.Storage.Field.Value,
            NewValue = targetA.ToString(CultureInfo.InvariantCulture)
        };
        var resA = Godot4Trial.Apply(source, ticks, freshA, writeAEdit, resolvePrimary);
        if (!resA.Attempted || !resA.ReadBackMatches)
            return resA;

        if (desiredTotal < liveB)
        {
            var writeBEdit = edit with
            {
                Field = freshB.Storage.Field.Name,
                Type = freshB.Storage.Field.Type,
                StorageBinding = freshB.Storage.Field.StorageBinding ?? "",
                ExpectedValue = freshB.Storage.Field.Value,
                NewValue = desiredTotal.ToString(CultureInfo.InvariantCulture)
            };
            var resB = Godot4Trial.Apply(source, ticks, freshB, writeBEdit, resolveCompanion);
            if (!resB.Attempted || !resB.ReadBackMatches)
                return new(true, false, $"主余额已归零，但本局增量调整失败：{resB.Message}");
        }

        var afterA = resolvePrimary();
        var afterB = resolveCompanion();
        updatedPrimaryRaw = afterA;
        if (afterA != null && afterB != null
            && long.TryParse(afterA.Storage.Field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long a2)
            && long.TryParse(afterB.Storage.Field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long b2))
        {
            observedDisplayTotal = a2 + b2;
            bool ok = observedDisplayTotal == desiredTotal;
            return new(true, ok, ok
                ? $"已按显示总值写入并回读核验：{liveTotal} → {observedDisplayTotal}（底层 {a2} + {b2}）。"
                : $"写入后合并回读为 {observedDisplayTotal}（目标 {desiredTotal}）。");
        }

        return new(true, false, "写入已完成，但合并回读校验失败。");
    }

    internal static void SyncActiveLock(
        IMemorySource source,
        long ticks,
        ActivePair pair,
        long lockedDisplayTotal,
        Func<Godot4TrialTarget?> resolvePrimary,
        Func<Godot4TrialTarget?> resolveCompanion)
    {
        var freshA = resolvePrimary();
        var freshB = resolveCompanion();
        if (freshA == null || freshB == null
            || !long.TryParse(freshA.Storage.Field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long liveA)
            || !long.TryParse(freshB.Storage.Field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long liveB))
            return;

        if (liveA + liveB == lockedDisplayTotal) return;
        long targetA = lockedDisplayTotal >= liveB ? lockedDisplayTotal - liveB : 0L;
        if (liveA != targetA)
        {
            var reqA = new EngineWriteRequest(ticks, freshA.Identity, freshA.Storage.Field.Name, freshA.Storage.Field.Type,
                freshA.Storage.Field.Value, targetA.ToString(CultureInfo.InvariantCulture),
                GamePaused: false, UserInitiated: true, PreparingLock: true)
                { StorageBinding = freshA.Storage.Field.StorageBinding ?? "" };
            Godot4Trial.Apply(source, ticks, freshA, reqA, resolvePrimary);
        }
        if (lockedDisplayTotal < liveB)
        {
            var reqB = new EngineWriteRequest(ticks, freshB.Identity, freshB.Storage.Field.Name, freshB.Storage.Field.Type,
                freshB.Storage.Field.Value, lockedDisplayTotal.ToString(CultureInfo.InvariantCulture),
                GamePaused: false, UserInitiated: true, PreparingLock: true)
                { StorageBinding = freshB.Storage.Field.StorageBinding ?? "" };
            Godot4Trial.Apply(source, ticks, freshB, reqB, resolveCompanion);
        }
    }
}
