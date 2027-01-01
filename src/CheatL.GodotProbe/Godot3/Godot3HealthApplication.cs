// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
using System.Globalization;

namespace CheatL.GodotProbe;

internal sealed partial class Godot3AdapterSession
{
    sealed record HealthApplication(FollowSource Binding, Godot4TrialTarget Pin, decimal Remaining,
        bool EndObserved = false, bool WasLocked = false);

    HealthApplication? healthApplication;
    string applicationStatus = "";

    void StartHealthApplication(IMemorySource source, GodotReader reader, FollowSource binding,
        Godot4TrialTarget pin, EngineWriteResult application)
    {
        healthApplication = null;
        applicationStatus = "";
        if (!application.ReadBackMatches || !PositiveHealth(application.ObservedValue, out decimal applied))
            return;

        var location = ResolveFollow(reader, binding, pin, false, out var next);
        if (next != null || location.Target is not { } live || location.Recheck == null
            || !PositiveHealth(live.Storage.Field.Value, out decimal remaining))
        {
            applicationStatus = "生命已应用，等待本局战斗对象与局内记录稳定后重新应用可建立续接。";
            return;
        }
        healthApplication = new(binding, live, remaining);
        var record = remaining == applied ? SyncRunHealth(source, reader, binding, live, location.Recheck) : null;
        applicationStatus = record?.ReadBackMatches == true
            ? $"生命已应用为 {HealthText(remaining)}，已同步局内记录。换波续接实际剩余。"
            : $"已记录同局生命续接，当前实读 {HealthText(remaining)}。{record?.Message}";
    }

    void ContinueHealthApplication(IMemorySource source, GodotReader reader)
    {
        if (healthApplication is not { } state) return;
        var binding = state.Binding;
        if (ReadFollowRun(reader, binding, out var run, out var liveWallet) is { } unavailable)
        {
            if (!unavailable.Waiting) EndApplication(unavailable.Message);
            return;
        }
        if (ReadWave(run) is not { } wave) return;
        bool locked = locks.Status.Entries?.Any(entry => entry.Active && entry.Identity == state.Pin.Identity
            && entry.Field == state.Pin.Storage.Field.Name) == true;
        if (wave.Wave < binding.Wave || wave.Wave - binding.Wave > 1)
        {
            EndApplication("局内波次不连续");
            return;
        }
        if (!wave.Fighting)
        {
            if (ConfirmedIntermissionDeath(reader, binding, liveWallet!, state.Pin))
            {
                EndApplication("玩家已死亡");
                return;
            }
            if (state.EndObserved) return;
            state = state with { Binding = binding with { SawIntermission = true } };
            if (wave.Wave != binding.Wave
                || ReadRunHealth(reader, binding, liveWallet!, state.Pin.Identity) is not { } record
                || ReadWave(reader, run!) != wave)
            {
                healthApplication = state;
                applicationStatus = $"等待核对本波结束生命，保留最近实读 {HealthText(state.Remaining)}。";
                return;
            }
            if (!state.WasLocked)
            {
                if (!PositiveHealth(record.Storage.Field.Value, out decimal end))
                {
                    EndApplication("局内生命已归零");
                    return;
                }
                state = state with { Remaining = end };
            }
            healthApplication = state with { EndObserved = true };
            applicationStatus = $"生命应用已记录波末 {HealthText(state.Remaining)}，等待新波。";
            return;
        }

        // A verified release during the original battle lets the final run
        // record settle damage, even if the combat scalar is temporarily unreadable.
        if (state.WasLocked && !binding.SawIntermission && wave.Wave == binding.Wave
            && !locked && !locks.Conflicts(state.Pin))
            healthApplication = state = state with { WasLocked = false };

        var location = ResolveFollow(reader, binding, state.Pin, true, out var replacement);
        if (location.Target is not { } live || !PositiveHealth(live.Storage.Field.Value, out decimal health))
        {
            if (!location.Waiting) EndApplication(location.Message);
            return;
        }
        if (replacement == null || locked || locks.Conflicts(live))
        {
            healthApplication = new(replacement ?? binding, live, health, WasLocked: locked || locks.Conflicts(live));
            return;
        }

        BindOverviewHealth(reader, replacement);
        if (ReadMaximumHealth(reader, replacement, live) is not { } maximum
            || !PositiveHealth(maximum.Storage.Field.Value, out decimal limit))
            return;

        if (health == state.Remaining || health > limit)
        {
            healthApplication = new(replacement, live, health);
            applicationStatus = $"第 {wave.Wave} 波接上现有生命 {HealthText(health)}。";
            return;
        }
        // A first sample below maximum may reflect a start-of-wave effect or damage.
        // It gives no evidence for subtracting the gap from the saved health.
        if (health < limit)
        {
            healthApplication = new(replacement, live, health);
            applicationStatus = $"第 {wave.Wave} 波保留实读生命 {HealthText(health)} / {HealthText(limit)}，开波初值未确认，下波继续核对。";
            return;
        }
        decimal carried = state.Remaining;
        var maxStorage = maximum.Storage;
        Godot4TrialTarget GuardMaximum(Godot4TrialTarget target)
            => WithGuards(target, [..maxStorage.ContextGuards!, new(maxStorage.Address, maxStorage.Bytes)]);
        Godot4TrialTarget? Resolve()
        {
            if (location.Recheck?.Invoke() is not { } fresh
                || ReadMaximumHealth(reader, replacement, fresh) is not { } queried
                || queried.Fingerprint != maximum.Fingerprint
                || !queried.Storage.Bytes.SequenceEqual(maxStorage.Bytes)
                || !Godot4Trial.SameContext(maxStorage, queried.Storage)) return null;
            return GuardMaximum(fresh);
        }

        var target = GuardMaximum(live);
        if (Godot4Trial.EncodeTarget(target, HealthText(carried)) == null)
        {
            EndApplication("续接生命超出当前字段存储范围");
            return;
        }
        fieldEvidence.InvalidatePending("跨波应用改变了生命，请重新记录游玩前值。");
        var result = WriteContinuation(source, target, HealthText(carried), Resolve);
        if (!result.ReadBackMatches)
        {
            if (result.Attempted) EndApplication(result.Message);
            return;
        }

        // The wave is consumed once. A subsequent loss of life must never
        // cause another reapplication of its starting value.
        healthApplication = new(replacement, live, carried);
        var updated = location.Recheck?.Invoke();
        var sync = updated != null && updated.Storage.Field.Value == result.ObservedValue && location.Recheck != null
            ? SyncRunHealth(source, reader, replacement, updated, location.Recheck) : null;
        applicationStatus = $"第 {wave.Wave} 波生命已续接 {HealthText(carried)}，本波按游戏伤害及回血结算。"
            + (sync is { ReadBackMatches: false } ? $" 局内记录同步反馈：{sync.Message}" : "");
    }

    void EndApplication(string reason)
    {
        healthApplication = null;
        applicationStatus = $"生命应用续接结束（{reason}）。";
    }

    static bool ConfirmedIntermissionDeath(GodotReader reader, FollowSource binding, Reference walletLink,
        Godot4TrialTarget pin)
    {
        if (binding.Stats is not { } stats || reader.Refresh(stats.Owner) is not { } actor
            || !ActorMatchesSlot(actor)
            || !actor.Fields.Any(field => ValidFlag(field, "dead", "isdead") && field.Value == "true"))
            return false;

        // The scene can stop fighting before its final health update reaches the run record.
        var location = binding.Field with { References = [walletLink, stats with { Owner = actor }] };
        return ResolveTarget(reader, location, pin) is { } target
            && decimal.TryParse(target.Storage.Field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal health)
            && health == 0;
    }

    static Godot4TrialTarget? ReadRunHealth(GodotReader reader, FollowSource binding, Reference walletLink, string identity)
    {
        if (reader.Refresh(binding.Wallet.Candidate.Object) is not { } player
            || player.Fields.SingleOrDefault(field => Token(field.Name) is "currenthealth" or "currenthp") is not { } member
            || member.Type != binding.Field.Member.Type
            || ReadReferenceGuards(reader, [walletLink]) is not { } guards) return null;
        return ReadTarget(reader, new(player, member, [walletLink]), identity,
            new(member.Name, member.Value, GodotReader.TypeName(member.Type)), guards);
    }

    Godot4TrialTarget? ReadMaximumHealth(GodotReader reader, FollowSource binding, Godot4TrialTarget health)
    {
        if (reader.Refresh(binding.Stats!.Owner) is not { } actor
            || actor.Fields.SingleOrDefault(field => field.Type == 17 && IsMaximumStats(field.Name)) is not { } member
            || ReadReference(reader, actor, member) is not { } link
            || ReadReferencedRecord(reader, link) is not { } stats || SameObject(stats, binding.Field.Owner)
            || stats.Fields.SingleOrDefault(field => field.Name == binding.Field.Member.Name) is not { Type: 2 or 3 } max
            || ReadReferenceGuards(reader, [link]) is not { } guards) return null;
        return ReadTarget(reader, new(stats, max, [link]), health.Identity,
            new(max.Name, max.Value, GodotReader.TypeName(max.Type)), guards);
    }

    EngineWriteResult? SyncRunHealth(IMemorySource source, GodotReader reader, FollowSource binding,
        Godot4TrialTarget health, Func<Godot4TrialTarget?> recheck)
    {
        Godot4TrialTarget? Resolve()
        {
            if (ReadFollowRun(reader, binding, out _, out var walletLink) != null
                || recheck() is not { } live || !live.Storage.Bytes.SequenceEqual(health.Storage.Bytes)
                || ReadRunHealth(reader, binding, walletLink!, health.Identity) is not { } record
                || locks.Conflicts(record)) return null;
            return WithGuards(record, [..live.Storage.ContextGuards!, new(live.Storage.Address, live.Storage.Bytes)]);
        }
        return Resolve() is { } target ? WriteContinuation(source, target, health.Storage.Field.Value, Resolve) : null;
    }

    EngineWriteResult WriteContinuation(IMemorySource source, Godot4TrialTarget target,
        string value, Func<Godot4TrialTarget?> resolve)
    {
        var field = target.Storage.Field;
        EngineWriteRequest request = new(ticks, target.Identity, field.Name, field.Type, field.Value, value, false);
        var result = Godot4Trial.ApplyContinuation(source, ticks, target, request, resolve);
        Observe(request, result);
        return result;
    }

    static Godot4TrialTarget WithGuards(Godot4TrialTarget target, IReadOnlyList<Godot4MemoryGuard> extra)
        => target with { Storage = target.Storage with { ContextGuards = [..target.Storage.ContextGuards!, ..extra] } };

    static bool PositiveHealth(string? raw, out decimal value)
        => decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value > 0;

    static string HealthText(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}
