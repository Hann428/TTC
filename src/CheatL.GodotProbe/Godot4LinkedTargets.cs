// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe;

internal enum LinkedRoute { Actor, Parent, Reference, Nested, ChildReference, SceneParent, SceneReference }
internal sealed record LinkedOwner(Godot4Object Overview, Godot4Object Actor, Godot4Object Component,
    LinkedRoute Route, string? ReferenceName, bool SceneBound, Godot4Object? IntermediateParent = null)
{
    internal bool IsSceneManager => Route is LinkedRoute.SceneParent or LinkedRoute.SceneReference;
}
internal sealed record LinkedWrapper(Godot4Object Object, string? Getter, bool Paired);
internal sealed record LinkedScalar(LinkedOwner Owner, string RawField, LinkedWrapper? Wrapper);

public sealed partial class Godot4Session
{
    IReadOnlyList<Godot4MemoryGuard>? ReadLinkedGuards(Godot4Reader reader, Godot4Table currentTable,
        BoundedReader budget, LinkedOwner owner, IReadOnlyList<Godot4MemoryGuard>? samePollActorGuards = null)
    {
        if (owner.Component.Id != owner.Actor.Id && !SameStorageOwner(owner.Component, reader.ById(currentTable, owner.Component.Id)))
            return null;

        var guards = new List<Godot4MemoryGuard>();
        // Projection may share evidence captured in this poll only. Actions
        // always resolve both owners and re-read the original actor or scene proof.
        if (samePollActorGuards is { Count: > 0 }) guards.AddRange(samePollActorGuards);
        else
        {
            if (!SameStorageOwner(owner.Overview, reader.ById(currentTable, owner.Overview.Id))
                || !SameStorageOwner(owner.Actor, reader.ById(currentTable, owner.Actor.Id))) return null;
            if (owner.SceneBound)
            {
                if (ReadSceneContext(reader, currentTable, budget, out var sceneGuards) != (owner.Overview.Id, owner.Actor.Id)
                    || sceneGuards is not { Count: > 0 }) return null;
                guards.AddRange(sceneGuards);
            }
            else if (SingleReference(ReadGuardedReferences(reader, currentTable, owner.Overview, IsActorReference, guards),
                IsActorReference) != owner.Actor.Id) return null;
            if (!reader.CaptureLiveGuards(currentTable, owner.Overview, guards)
                || !reader.CaptureLiveGuards(currentTable, owner.Actor, guards)) return null;
        }
        switch (owner.Route)
        {
            case LinkedRoute.Actor when owner.Component == owner.Actor:
                break;
            case LinkedRoute.Parent when owner.Component.Id != owner.Actor.Id:
                if (!GuardParent(owner.Component, owner.Actor)) return null;
                break;
            case LinkedRoute.Nested when owner.IntermediateParent is { } intermediate:
                if (!SameStorageOwner(intermediate, reader.ById(currentTable, intermediate.Id))
                    || !GuardParent(owner.Component, intermediate)
                    || !GuardParent(intermediate, owner.Actor)
                    || !reader.CaptureLiveGuards(currentTable, intermediate, guards)) return null;
                break;
            case LinkedRoute.SceneParent when owner.SceneBound && owner.Component.Id != owner.Actor.Id:
                if (!GuardParent(owner.Component, owner.Overview)) return null;
                break;
            case LinkedRoute.Reference when owner.Component.Id != owner.Actor.Id:
            case LinkedRoute.SceneReference when owner.SceneBound && owner.Component.Id != owner.Actor.Id:
            case LinkedRoute.ChildReference when owner.Component.Id != owner.Actor.Id:
                var origin = owner.IsSceneManager ? owner.Overview : owner.Actor;
                if (owner.Route == LinkedRoute.ChildReference)
                {
                    if (owner.IntermediateParent is not { } child || child.Id == owner.Component.Id
                        || !SameStorageOwner(child, reader.ById(currentTable, child.Id))
                        || !GuardParent(child, owner.Actor)
                        || !reader.CaptureLiveGuards(currentTable, child, guards)) return null;
                    origin = child;
                }
                if (owner.ReferenceName is not { Length: > 0 } name) return null;
                if (owner.Route is LinkedRoute.SceneReference or LinkedRoute.ChildReference)
                {
                    bool Matches(EngineAttribute field) => field.Type is "Object" or "Nil"
                        && Reference(field).Name == name;
                    var cells = new Dictionary<string, Godot4MemoryGuard>(StringComparer.Ordinal);
                    var ownerGuards = new List<Godot4MemoryGuard>();
                    var fields = reader.FieldsWithReferenceGuards(currentTable, origin, Matches, cells, ownerGuards)
                        .Where(Matches).Take(2).ToArray();
                    if (fields is not [var reference] || Reference(reference).Target != owner.Component.Id
                        || ownerGuards.Count == 0 || !cells.TryGetValue(reference.Name, out var referenceCell)) return null;
                    guards.AddRange(ownerGuards);
                    guards.Add(referenceCell);
                }
                else
                {
                    bool Match(LiveReference reference) => reference.Name == name;
                    var components = ReadGuardedReferences(reader, currentTable, origin, Match, guards);
                    if (SingleReference(components, Match) != owner.Component.Id) return null;
                }
                var observedParent = reader.Parent(currentTable, owner.Component, out var optionalParentGuards);
                if (owner.Route == LinkedRoute.ChildReference && !SameStorageOwner(origin, observedParent)
                    || (owner.Route is LinkedRoute.SceneReference or LinkedRoute.ChildReference) && optionalParentGuards.Count == 0
                    || observedParent != null && !SameStorageOwner(origin, observedParent)
                    || observedParent == null && optionalParentGuards.Count > 0
                    && BitConverter.ToUInt64(optionalParentGuards[^1].Bytes) != 0) return null;
                guards.AddRange(optionalParentGuards);
                break;
            default:
                return null;
        }

        if (owner.Component.Id != owner.Actor.Id && !reader.CaptureLiveGuards(currentTable, owner.Component, guards))
            return null;

        bool GuardParent(Godot4Object child, Godot4Object expectedParent)
        {
            var observed = reader.Parent(currentTable, child, out var parentGuards);
            if (!SameStorageOwner(expectedParent, observed) || parentGuards.Count == 0) return false;
            guards.AddRange(parentGuards);
            return true;
        }
        return guards;
    }

    Godot4TrialTarget LinkedTarget(LinkedOwner owner, string rawField, Godot4Storage storage,
        IReadOnlyList<Godot4MemoryGuard> guards, LinkedWrapper? wrapper = null)
    {
        var child = owner.Component;
        string fingerprint = $"direct:linked:{owner.Overview.Id}:{owner.Actor.Id}:{child.Id}:{child.Address}:{child.InstanceOffset}:{child.ScriptId}:{owner.Route}:{owner.ReferenceName}:{owner.SceneBound}:{storage.Field.Type}";
        if (owner.IntermediateParent is { } parent)
            fingerprint += $":intermediate:{parent.Id}:{parent.Address}:{parent.InstanceOffset}:{parent.ScriptId}";
        if (wrapper != null)
            fingerprint += $":wrapper:{wrapper.Object.Id}:{wrapper.Object.Address}:{wrapper.Object.ScriptPath}:{wrapper.Getter ?? rawField}:{wrapper.Paired}";
        var linked = DirectTarget($"{StartTicks}:godot4:{owner.Overview.Id}", child,
            storage with { ContextGuards = [..storage.ContextGuards ?? [], ..guards] }) with
        {
            Fingerprint = fingerprint,
            LinkedField = new(owner, rawField, wrapper)
        };
        return linked with
        {
            Storage = linked.Storage with
            {
                Field = linked.Storage.Field with { StorageBinding = Godot4Trial.StorageBinding(linked) }
            }
        };
    }

    Godot4TrialTarget? ResolveLinkedField(Godot4Reader reader, Godot4Table currentTable, BoundedReader budget,
        Godot4TrialTarget pin, LinkedScalar member)
    {
        try
        {
            if (ReadLinkedGuards(reader, currentTable, budget, member.Owner) is not { } guards) return null;
            Godot4Storage? storage;
            if (member.Wrapper is { } wrapper)
            {
                var obj = wrapper.Getter is { } getter
                    ? reader.RefProperty(currentTable, member.Owner.Component, getter, out var referenceGuards)
                    : ResolveScriptedWrapper(reader, currentTable, member.Owner.Component, member.RawField,
                        out referenceGuards);
                if (!SameStorageOwner(wrapper.Object, obj) || referenceGuards.Count == 0) return null;
                storage = wrapper.Paired
                    ? reader.ModifiedPair(currentTable, obj!, captureGuards: true)
                    : reader.CachedCandidate(currentTable, obj!, captureGuards: true);
                guards = [..guards, ..referenceGuards];
            }
            else
            {
                var scalars = new Dictionary<string, Godot4Storage>(StringComparer.Ordinal);
                reader.Fields(currentTable, member.Owner.Component, observeLayout: false, directScalars: scalars);
                storage = scalars.GetValueOrDefault(member.RawField);
            }
            if (storage == null || storage.Field.Type != pin.Storage.Field.Type) return null;
            return LinkedTarget(member.Owner, member.RawField, storage with
            {
                Field = pin.Storage.Field with
                {
                    Value = storage.Field.Value,
                    ObservedTotalValue = storage.Field.ObservedTotalValue
                }
            }, guards, member.Wrapper);
        }
        catch (Exception error) when (error is TimeoutException or InvalidDataException
            || error is IOException and not Godot4ValueRaceException)
        {
            return null;
        }
    }

    static bool IsScriptedWrapperReference(EngineAttribute field)
        => field.Type == "Object" && field.ReferenceObjectId.Length != 0;

    static bool IsNativeValueWrapper(Godot4Object? wrapper)
        => wrapper?.ScriptPath is "native://ModifiedIntValue" or "native://ModifiedFloatValue";

    static Godot4Object? ResolveScriptedWrapper(Godot4Reader reader, Godot4Table table,
        Godot4Object component, string name, out IReadOnlyList<Godot4MemoryGuard> guards)
    {
        guards = [];
        if (component.InstanceOffset < 0) return null;
        bool Matches(EngineAttribute field) => field.Name == name && IsScriptedWrapperReference(field);
        var cells = new Dictionary<string, Godot4MemoryGuard>(StringComparer.Ordinal);
        var ownerGuards = new List<Godot4MemoryGuard>();
        var current = reader.FieldsWithReferenceGuards(table, component, Matches, cells, ownerGuards)
            .SingleOrDefault(Matches);
        return current == null ? null : ScriptedWrapper(reader, table, current, cells, ownerGuards, out guards);
    }

    static Godot4Object? ScriptedWrapper(Godot4Reader reader, Godot4Table table, EngineAttribute field,
        IReadOnlyDictionary<string, Godot4MemoryGuard> cells, List<Godot4MemoryGuard> ownerGuards,
        out IReadOnlyList<Godot4MemoryGuard> guards)
    {
        guards = [];
        var wrapper = GuardReferencedObject(reader, table, field, cells, ownerGuards, out guards);
        return IsNativeValueWrapper(wrapper) ? wrapper : null;
    }

    static Godot4Object? GuardReferencedObject(Godot4Reader reader, Godot4Table table, EngineAttribute field,
        IReadOnlyDictionary<string, Godot4MemoryGuard> cells, List<Godot4MemoryGuard> ownerGuards,
        out IReadOnlyList<Godot4MemoryGuard> guards)
    {
        guards = [];
        if (ownerGuards.Count == 0 || !cells.TryGetValue(field.Name, out var cell)
            || !ulong.TryParse(field.ReferenceObjectId, out ulong id)
            || reader.ById(table, id) is not { } wrapper) return null;
        var binding = new List<Godot4MemoryGuard>(ownerGuards) { cell };
        if (!reader.CaptureLiveGuards(table, wrapper, binding)) return null;
        guards = binding;
        return wrapper;
    }
}
