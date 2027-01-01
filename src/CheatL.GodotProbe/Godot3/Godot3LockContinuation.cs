// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
using System.Globalization;
using static CheatL.GodotProbe.AdaptationHints;

namespace CheatL.GodotProbe;

internal sealed partial class Godot3AdapterSession
{
    // The slot is anchored by an independently owned run record. The scene
    // actor and its stats may be replaced while this record stays live.
    sealed record WaveState(Member Number, Member Active, long Wave, bool Fighting);
    sealed record FollowSource(OwnedObject Wallet, bool CurrentHealth, Reference? Actor, Reference? Stats,
        FieldSource Field, long Wave, bool SawIntermission = false);
    readonly Dictionary<(string Identity, string Field), FollowSource> followSources = [];

    FollowSource? FindFollowSource(GodotReader reader, FieldSource field)
    {
        if (field.References.Count == 0 || currentWallet is not { } wallet) return null;
        if (SameObject(field.Owner, wallet.Candidate.Object) && field.References is [var origin]
            && origin == wallet.Reference
            && ReadLiveClue(new(field.Member.Name, field.Member.Value, GodotReader.TypeName(field.Member.Type))) == LiveClues.Money)
            return new(wallet, false, null, null, field, 0);
        if (wallet.Reference.Member.Type != 19 || field.References is not [var actor, var stats]
            || actor.Member.Type != 19 || actor != currentActor?.Reference
            || !IsCurrentStats(stats.Member.Name)
            || ReadLiveClue(new(field.Member.Name, field.Member.Value, GodotReader.TypeName(field.Member.Type))) != LiveClues.Health
            || ReadWave(reader, wallet.Reference.Owner) is not { Fighting: true } wave
            || !ActorMatchesSlot(reader.Refresh(stats.Owner)))
            return null;
        return new(wallet, true, actor, stats, field, wave.Wave);
    }

    LockLocation? FollowLock(GodotReader reader, Godot4TrialTarget pin, bool allowDiscovery)
    {
        var key = (pin.Identity, pin.Storage.Field.Name);
        if (!followSources.TryGetValue(key, out var follow)) return null;
        var location = ResolveFollow(reader, follow, pin, allowDiscovery, out var next);
        if (next == null) return location;
        if (location.Waiting) followSources[key] = next;
        return location.Waiting ? location : location with { Bound = () =>
        {
            followSources[key] = next;
            BindOverviewHealth(reader, next);
        } };
    }

    LockLocation ResolveFollow(GodotReader reader, FollowSource follow, Godot4TrialTarget pin,
        bool allowDiscovery, out FollowSource? next)
    {
        next = null;
        if (ReadFollowRun(reader, follow, out var run, out var liveWallet) is { } unavailable)
            return unavailable;

        if (!follow.CurrentHealth)
        {
            var field = follow.Field with { References = [liveWallet!] };
            var target = ResolveTarget(reader, field, pin);
            // The wallet's object and scalar storage must stay the same even if
            // the backing reference array was reallocated.
            return target == null ? StopFollow("余额字段的类型或存储已经改变") : new(target);
        }

        if (ReadWave(run) is not { } wave) return WaitFor("等待局内波次状态");
        if (wave.Wave < follow.Wave || wave.Wave - follow.Wave > 1)
            return StopFollow("局内波次不连续");
        if (!wave.Fighting)
        {
            next = follow with { SawIntermission = true };
            return WaitFor("等待下一波");
        }
        if (wave.Wave == follow.Wave && follow.SawIntermission) return WaitFor("等待下一波编号");
        if (FollowActor(reader, follow, wave.Wave != follow.Wave, allowDiscovery) is not { } selectedActor)
            return WaitFor("等待当前玩家的战斗对象");
        var (actorRef, actor) = selectedActor;
        if (actor.Fields.Any(field => ValidFlag(field, "dead", "isdead") && field.Value == "true"))
            return StopFollow("玩家已死亡");
        if (actor.Fields.Any(field => ValidFlag(field, "cleaningup", "isqueuedfordeletion") && field.Value == "true"))
            return WaitFor("战斗对象正在切换");
        if (!ActorMatchesSlot(actor)) return StopFollow("战斗对象的玩家位置已经改变");
        var statMember = actor.Fields.SingleOrDefault(field => field.Name == follow.Stats!.Member.Name);
        if (statMember == null || statMember.Type != follow.Stats!.Member.Type)
            return StopFollow("战斗属性引用的类型已经改变");
        var stats = ReadReference(reader, actor, statMember);
        if (stats == null) return WaitFor("等待当前生命对象");
        var old = follow.Field.Owner;
        bool nextWave = wave.Wave != follow.Wave;
        var owner = ReadReferencedRecord(reader, stats, old);
        if (owner == null) return WaitFor("等待当前生命存储");
        if (nextWave == SameObject(actor, follow.Stats!.Owner) || nextWave == SameObject(owner, old))
            return WaitFor("等待波次与战斗对象一致");

        var oldField = follow.Field.Member;
        var member = owner.Fields.SingleOrDefault(field => field.Name == oldField.Name);
        if (owner.Script != old.Script || member == null || member.Index != oldField.Index || member.Type != oldField.Type
            || !nextWave && (!SameObject(owner, old) || member.Address != oldField.Address))
            return StopFollow("当前生命的脚本、类型或字段布局已经改变");
        if (!double.TryParse(member.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double health) || health <= 0)
            return nextWave ? WaitFor("等待新波生命初始化") : StopFollow("原战斗对象生命已归零");

        var location = new FieldSource(owner, member, [liveWallet!, actorRef, stats]);
        var targetHealth = ReadHealthTarget(reader, location, pin, wave);
        if (targetHealth == null) return WaitFor("等待波次及生命原值稳定");
        if (nextWave) next = follow with { Actor = actorRef, Stats = stats, Field = location, Wave = wave.Wave, SawIntermission = false };
        return new(targetHealth, Recheck: () => ReadHealthTarget(reader, location, pin, wave));
    }

    static LockLocation? ReadFollowRun(GodotReader reader, FollowSource follow, out ScriptRecord? run, out Reference? walletLink)
    {
        var wallet = follow.Wallet;
        run = reader.Refresh(wallet.Reference.Owner);
        walletLink = null;
        if (run == null)
            return reader.LiveIdentity(wallet.Reference.Owner)
                ? WaitFor("等待局内数据重读") : StopFollow("局次已经结束或改变");
        if (SceneEnded(run)) return StopFollow("本局已经结束");
        var link = ReadReference(reader, run, wallet.Reference.Member);
        if (link == null)
            return reader.LiveIdentity(wallet.Candidate.Object)
                ? WaitFor("等待局内玩家引用") : StopFollow("局内玩家已离开");
        if (link.Target != wallet.Reference.Target || !reader.LiveIdentity(wallet.Candidate.Object))
            return StopFollow("局内玩家已经改变");
        walletLink = link;
        return null;
    }

    void BindOverviewHealth(GodotReader reader, FollowSource binding)
    {
        overviewHealth = binding;
        currentActor = new(Describe(reader, binding.Stats!.Owner), binding.Actor!);
    }

    static Godot4TrialTarget? ReadHealthTarget(GodotReader reader, FieldSource location, Godot4TrialTarget pin, WaveState wave)
    {
        if (ResolveTarget(reader, location, pin) is not { } target
            || !double.TryParse(target.Storage.Field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || value <= 0 || ReadWave(reader, location.References[0].Owner) != wave
            || reader.ReadVariant(wave.Number) is not { } number || BitConverter.ToUInt32(number) != wave.Number.Type
            || BitConverter.ToInt64(number, 8) != wave.Wave
            || reader.ReadVariant(wave.Active) is not { } active || BitConverter.ToUInt32(active) != 1 || active[8] != 1)
            return null;
        var guards = target.Storage.ContextGuards!.Concat(new Godot4MemoryGuard[]
        {
            new(wave.Number.Address - 8, number[..16]),
            new(wave.Active.Address - 8, active[..9])
        }).ToList();
        var actor = reader.Refresh(location.References[2].Owner);
        var scene = reader.Refresh(location.References[1].Owner);
        var slot = PlayerSlot(actor);
        if (actor == null || scene == null || SceneEnded(scene) || slot is not { Type: 2, Value: "0" }
            || reader.ReadVariant(slot) is not { } slotBytes || BitConverter.ToUInt32(slotBytes) != 2
            || BitConverter.ToInt64(slotBytes, 8) != 0) return null;
        guards.Add(new(slot.Address - 8, slotBytes[..16]));
        foreach (var flag in actor.Fields.Where(field => ValidFlag(field, "dead", "isdead")
            || ValidFlag(field, "cleaningup", "isqueuedfordeletion")))
        {
            if (reader.ReadVariant(flag) is not { } bytes || BitConverter.ToUInt32(bytes) != 1 || bytes[8] != 0) return null;
            guards.Add(new(flag.Address - 8, bytes[..9]));
        }
        foreach (var flag in scene.Fields.Where(IsSceneEndFlag))
        {
            if (reader.ReadVariant(flag) is not { } bytes || BitConverter.ToUInt32(bytes) != 1 || bytes[8] != 0) return null;
            guards.Add(new(flag.Address - 8, bytes[..9]));
        }
        return target with { Storage = target.Storage with { ContextGuards = guards } };
    }

    (Reference, ScriptRecord)? FollowActor(GodotReader reader, FollowSource follow, bool nextWave, bool allowDiscovery)
    {
        var previous = follow.Actor!;
        var root = reader.Refresh(previous.Owner);
        // Some games update an existing scene owner. Others instantiate a new
        // owner when the wave advances. Use the already observed script and
        // member plus a unique live actor in the same single-player slot.
        if (!nextWave)
        {
            if (root == null || ReadReference(reader, root, previous.Member) is not { } link) return null;
            var actor = ReadReferencedRecord(reader, link, follow.Stats!.Owner);
            return actor == null ? null : (link, actor);
        }
        if (root != null && !SceneEnded(root) && ReadReference(reader, root, previous.Member) is { } direct
            && ReadReferencedRecord(reader, direct, follow.Stats!.Owner) is { } actorAtRoot
            && actorAtRoot.Script == follow.Stats!.Owner.Script && !SameObject(actorAtRoot, follow.Stats!.Owner)
            && ActorMatchesSlot(actorAtRoot))
            return (direct, actorAtRoot);

        if (!allowDiscovery) return null;
        var available = reader.DiscoverKnownScripts([previous.Owner]);
        var replacements = new List<(Reference Reference, ScriptRecord Actor)>();
        foreach (var candidate in available)
        {
            if (reader.Refresh(candidate) is not { } live || SceneEnded(live)
                || ReadReference(reader, live, previous.Member) is not { } link
                || ReadReferencedRecord(reader, link) is not { } actor || actor.Script != follow.Stats!.Owner.Script
                || SameObject(actor, follow.Stats!.Owner) || !ActorMatchesSlot(actor)) continue;
            replacements.Add((link, actor));
            if (replacements.Count > 1 && replacements[0].Actor.Id != actor.Id) return null;
        }
        return replacements.Count == 0 ? null : replacements[0];
    }

    ScriptRecord? ReadReferencedRecord(GodotReader reader, Reference link, ScriptRecord? known = null)
    {
        if (known?.Object == link.Target && reader.Refresh(known) is { } cached) return cached;
        var match = objects.Values.FirstOrDefault(candidate => candidate.Object.Object == link.Target);
        return match != null && reader.Refresh(match.Object) is { } fresh ? fresh
            : reader.DiscoverReferences([link.Owner], [link.Target]).SingleOrDefault();
    }

    static bool SameObject(ScriptRecord left, ScriptRecord right) => left.Table == right.Table && left.Id == right.Id
        && left.Object == right.Object && left.Script == right.Script && left.Instance == right.Instance;

    static Member? PlayerSlot(ScriptRecord? actor)
        => actor?.Fields.SingleOrDefault(member => Token(member.Name) is "playerindex" or "playerslot");
    static bool ActorMatchesSlot(ScriptRecord? actor) => PlayerSlot(actor) is { Type: 2, Value: "0" };
    static bool SceneEnded(ScriptRecord scene) => scene.Fields.Any(field => IsSceneEndFlag(field) && field.Value == "true");
    static bool IsSceneEndFlag(Member field) => ValidFlag(field, "cleaningup", "isrunlost") || ValidFlag(field, "isrunwon", "runended");

    static WaveState? ReadWave(GodotReader reader, ScriptRecord run) => ReadWave(reader.Refresh(run));
    static WaveState? ReadWave(ScriptRecord? run)
    {
        var number = run?.Fields.SingleOrDefault(field => Token(field.Name) is "currentwave" or "currentround");
        var active = run?.Fields.SingleOrDefault(field => ValidFlag(field, "waveinprogress", "roundinprogress"));
        if (number?.Type != 2 || !long.TryParse(number.Value, CultureInfo.InvariantCulture, out long wave) || wave < 0
            || active?.Value is not ("true" or "false")) return null;
        return new(number, active, wave, active.Value == "true");
    }

    static bool ValidFlag(Member field, string first, string second) => field.Type == 1
        && (Token(field.Name) == first || Token(field.Name) == second);

    static LockLocation WaitFor(string reason) => new(Waiting: true, Message: reason + " · 保留锁定目标");
    static LockLocation StopFollow(string reason) => new(Message: reason);

}
