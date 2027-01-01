// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal static class LinkedPointApply
{
    const long MaximumExactCount = 9_007_199_254_740_991;

    internal sealed record Companion(Godot4Storage Earned, Godot4Storage Cap);
    readonly record struct Counts(long Available, long Earned, long Cap)
    {
        internal bool Valid => Available >= 0 && Available <= Earned
            && Earned <= Cap && Cap <= MaximumExactCount;
    }

    readonly record struct PairBytes(byte[] Primary, byte[] Secondary)
    {
        internal bool Matches(PairBytes other) =>
            Primary.SequenceEqual(other.Primary) && Secondary.SequenceEqual(other.Secondary);
    }

    sealed record PairEdit(Godot4Storage Secondary, PairBytes Before, PairBytes After, string TargetValue,
        bool SecondaryFirst = false, Godot4Storage? Cap = null);

    internal static string StorageBinding(Godot4TrialTarget target)
    {
        var points = target.Points ?? throw new ArgumentException("Missing point companion.", nameof(target));
        return EngineObservationBinding.Create(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Purpose = "linked-point-storage",
            Available = Godot4Trial.StorageBinding(target),
            Earned = BoundStorage(points.Earned),
            Cap = BoundStorage(points.Cap)
        }));
    }

    internal static string EffectiveStorageBinding(Godot4TrialTarget target)
    {
        var effective = target.LinkedEffectiveValue ?? throw new ArgumentException("Missing effective value.", nameof(target));
        return EngineObservationBinding.Create(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Purpose = "linked-effective-storage",
            Source = Godot4Trial.StorageBinding(target),
            Effective = new
            {
                effective.Address, Width = effective.Bytes.Length, effective.Field.Name, effective.Field.Type,
                effective.GuardAddress, effective.GuardBytes, effective.ContextGuards
            }
        }));
    }

    static object BoundStorage(Godot4Storage storage) => new
    {
        storage.Address, storage.Bytes, storage.Field.Name, storage.Field.Type, storage.GuardAddress,
        storage.GuardBytes, storage.ContextGuards
    };

    internal static EngineWriteResult Apply(IMemorySource source, long ticks, Godot4TrialTarget prior,
        EngineWriteRequest request, Func<Godot4TrialTarget?> resolve)
    {
        if (!Authorized(source, ticks, prior, request) || request.PreparingLock
            || prior.Points is not { } points || !ValidLayout(prior.Storage, points.Earned, points.Cap)
            || !string.Equals(request.StorageBinding, StorageBinding(prior), StringComparison.Ordinal)
            || ReadCounts(prior) is not { Valid: true } before)
            return Reject("点数归属、已展示原值或显式应用授权已变化。");

        long spent = before.Earned - before.Available;
        if (!long.TryParse(request.NewValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long available)
            || available < 0 || available > before.Cap - spent)
            return Reject($"可用点数须为 0～{before.Cap - spent} 的整数。");
        // Preserve available <= earned even between the two scalar writes.
        return ApplyPair(source, ticks, prior, new(points.Earned,
            new(Encode(prior.Storage, before.Available), Encode(points.Earned, before.Earned)),
            new(Encode(prior.Storage, available), Encode(points.Earned, available + spent)),
            Text(available), SecondaryFirst: available > before.Available, Cap: points.Cap), resolve);
    }

    internal static EngineWriteResult ApplyEffective(IMemorySource source, long ticks, Godot4TrialTarget prior,
        EngineWriteRequest request, Func<Godot4TrialTarget?> resolve)
    {
        if (!Authorized(source, ticks, prior, request)
            || request.PreparingLock && prior.Storage.Field.CanLock != true
            || prior.LinkedEffectiveValue is not { } effective || !ValidLayout(prior.Storage, effective)
            || !string.Equals(request.StorageBinding, EffectiveStorageBinding(prior), StringComparison.Ordinal)
            || DecodePositiveScalar(prior.Storage) is not { } original || DecodePositiveScalar(effective) != original)
            return Reject("倍率来源、生效值或显式应用授权已变化。");

        bool integers = RequiresInteger(prior, effective);
        var sourceBytes = EncodeMultiplier(prior, prior.Storage, request.NewValue, integers);
        var effectiveBytes = EncodeMultiplier(prior, effective, request.NewValue, integers);
        if (sourceBytes == null || effectiveBytes == null)
            return Reject(integers ? "倍率须为范围内的大于零的整数。" : "倍率须为范围内的大于零的有限数。");

        string targetValue = prior.Storage.Field.Type == "Int64" ? Text(BitConverter.ToInt64(sourceBytes))
            : BitConverter.ToDouble(sourceBytes).ToString("R", CultureInfo.InvariantCulture);
        // Change the source before the effective value so any normal recalculation sees the intended source.
        return ApplyPair(source, ticks, prior, new(effective, new(prior.Storage.Bytes, effective.Bytes),
            new(sourceBytes, effectiveBytes), targetValue), resolve);
    }

    internal static byte[]? EncodeEffectiveTarget(Godot4TrialTarget target, string value)
        => target.LinkedEffectiveValue is { } effective && ValidLayout(target.Storage, effective)
            ? EncodeMultiplier(target, effective, value, RequiresInteger(target, effective)) : null;

    static bool RequiresInteger(Godot4TrialTarget target, Godot4Storage effective)
        => target.Storage.Field.Type == "Int64" || effective.Field.Type == "Int64";

    static byte[]? EncodeMultiplier(Godot4TrialTarget target, Godot4Storage storage, string value, bool integer)
        => Godot4Trial.Encode(value, storage.Field.Type, Math.Max(double.Epsilon, target.Minimum),
            integer ? Math.Min(MaximumExactCount, target.Maximum) : target.Maximum, integer);

    static bool Authorized(IMemorySource source, long ticks, Godot4TrialTarget target, EngineWriteRequest request)
        => request.UserInitiated && request.StartTicks == ticks
            && source.IsAlive && source.StartTicks == ticks && request.Identity == target.Identity
            && request.Field == target.Storage.Field.Name && request.Type == target.Storage.Field.Type
            && request.ExpectedValue == target.Storage.Field.Value;

    static EngineWriteResult ApplyPair(IMemorySource source, long ticks, Godot4TrialTarget prior,
        PairEdit edit, Func<Godot4TrialTarget?> resolve)
    {
        var (secondary, before, after, targetText, secondaryFirst, cap) = edit;
        bool isPoints = cap != null;
        string kind = isPoints ? "点数" : "倍率";
        bool attempted = false;
        try
        {
            if (!Observe(before) || !Observe(before, secondaryLast: secondaryFirst))
                return Reject(isPoints ? "可用点数、累计点数或上限在写入前已变化。" : "倍率来源、生效值或当前修正在写入前已变化。");
            if (after.Matches(before))
                return new(false, true, $"当前{kind}已是目标值，无需写入。", ObservedValue: targetText);

            var first = secondaryFirst ? secondary : prior.Storage;
            var second = secondaryFirst ? prior.Storage : secondary;
            byte[] firstValue = secondaryFirst ? after.Secondary : after.Primary;
            byte[] secondValue = secondaryFirst ? after.Primary : after.Secondary;
            byte[] firstOriginal = secondaryFirst ? before.Secondary : before.Primary;
            var midpoint = secondaryFirst ? before with { Secondary = firstValue } : before with { Primary = firstValue };

            attempted = true;
            if (!source.Write(first.Address, firstValue) || !Observe(midpoint, secondaryLast: !secondaryFirst))
                return Uncertain("首项写入或随后的归属核对未确认。");

            bool secondConfirmed = source.Write(second.Address, secondValue);
            if (Observe(after))
                return new(true, true, isPoints ? "可用点数和累计点数均已回读核对，已消费点数保持不变。"
                    : "出手伤害倍率的来源与生效值均已回读核对。", ObservedValue: targetText);

            // Compensate only a confirmed first write when an unsuccessful second
            // write left the exact owned midpoint. Preserve any intervening changes.
            if (!secondConfirmed && Observe(midpoint, secondaryLast: secondaryFirst))
            {
                source.Write(first.Address, firstOriginal);
                if (Observe(before))
                    return new(true, false, "第二项写入未完成，已恢复并核对两项原值。", ObservedValue: prior.Storage.Field.Value);
            }
            return Uncertain("两项写后结果未能一并确认。");
        }
        catch (Exception error)
        {
            return attempted ? Uncertain($"{kind}写后核对中断（{error.GetType().Name}）。")
                : Reject($"写前{kind}核对未完成。");
        }

        bool Current() => source.IsAlive && source.StartTicks == ticks;
        EngineWriteResult Uncertain(string message) => new(true, false, message + $"请核对游戏内{kind}后再操作。");

        bool Observe(PairBytes expected, bool secondaryLast = false)
        {
            if (!Current() || resolve() is not { } fresh
                || fresh.Identity != prior.Identity || fresh.Fingerprint != prior.Fingerprint
                || !SameStorage(prior.Storage, fresh.Storage)
                || !isPoints && (fresh.Minimum != prior.Minimum || fresh.Maximum != prior.Maximum
                    || fresh.IntegerOnly != prior.IntegerOnly)
                || !fresh.Storage.Bytes.SequenceEqual(expected.Primary))
                return false;

            var freshSecondary = isPoints ? fresh.Points?.Earned : fresh.LinkedEffectiveValue;
            if (freshSecondary == null || !SameStorage(secondary, freshSecondary)
                || !freshSecondary.Bytes.SequenceEqual(expected.Secondary))
                return false;
            if (cap != null && (fresh.Points?.Cap is not { } freshCap || !SameStorage(cap, freshCap)
                || !freshCap.Bytes.SequenceEqual(cap.Bytes) || !Matches(freshCap, cap.Bytes)))
                return false;

            bool matches = secondaryLast
                ? Matches(fresh.Storage, expected.Primary) && Matches(freshSecondary, expected.Secondary)
                : Matches(freshSecondary, expected.Secondary) && Matches(fresh.Storage, expected.Primary);
            return matches && Current();
        }

        bool Matches(Godot4Storage storage, byte[] expected)
        {
            foreach (var context in storage.ContextGuards ?? [])
            {
                var current = new byte[context.Bytes.Length];
                if (!source.Read(context.Address, current, current.Length) || !current.SequenceEqual(context.Bytes))
                    return false;
            }
            var guard = storage.GuardBytes!;
            var node = new byte[sizeof(long) + guard.Length];
            return source.Read(storage.Address, node, node.Length)
                && node.AsSpan(0, sizeof(long)).SequenceEqual(expected)
                && node.AsSpan(sizeof(long)).SequenceEqual(guard);
        }
    }

    static EngineWriteResult Reject(string message) => new(false, false, message + "未写入。");
    static string Text(long count) => count.ToString(CultureInfo.InvariantCulture);

    static bool SameStorage(Godot4Storage expected, Godot4Storage current)
        => expected.Address == current.Address && expected.Bytes.Length == current.Bytes.Length
            && expected.Field.Name == current.Field.Name && expected.Field.Type == current.Field.Type
            && expected.GuardAddress == current.GuardAddress && !current.PairedValue
            && expected.GuardBytes!.SequenceEqual(current.GuardBytes ?? [])
            && Godot4Trial.SameContext(expected, current);

    static bool ValidLayout(params Godot4Storage[] fields)
    {
        if (fields.Any(field => field.Bytes.Length != sizeof(long) || field.PairedValue
            || field.Field.Type is not ("Int64" or "Float64") || field.Address == 0
            || field.GuardBytes is not { Length: > 0 } guard
            || field.Address > ulong.MaxValue - sizeof(long) - (ulong)guard.Length
            || field.GuardAddress != field.Address + sizeof(long)))
            return false;
        var ordered = fields.OrderBy(field => field.Address).ToArray();
        for (int index = 1; index < ordered.Length; index++)
        {
            var previous = ordered[index - 1];
            if (previous.GuardAddress + (ulong)previous.GuardBytes!.Length > ordered[index].Address) return false;
        }
        return true;
    }

    static Counts? ReadCounts(Godot4TrialTarget target)
        => target.Points is { } points && Decode(target.Storage) is { } available
            && Decode(points.Earned) is { } earned && Decode(points.Cap) is { } cap
            ? new(available, earned, cap) : null;

    static long? Decode(Godot4Storage storage)
    {
        if (storage.Field.Type == "Int64") return BitConverter.ToInt64(storage.Bytes);
        double number = BitConverter.ToDouble(storage.Bytes);
        return double.IsFinite(number) && number >= 0 && number <= MaximumExactCount && Math.Truncate(number) == number
            ? (long)number : null;
    }

    static byte[] Encode(Godot4Storage storage, long count) => storage.Field.Type == "Int64"
        ? BitConverter.GetBytes(count) : BitConverter.GetBytes((double)count);

    static double? DecodePositiveScalar(Godot4Storage storage)
    {
        if (storage.Field.Type == "Int64")
        {
            long value = BitConverter.ToInt64(storage.Bytes);
            return value is > 0 and <= MaximumExactCount ? value : null;
        }
        double number = BitConverter.ToDouble(storage.Bytes);
        return double.IsFinite(number) && number > 0 ? number : null;
    }
}
