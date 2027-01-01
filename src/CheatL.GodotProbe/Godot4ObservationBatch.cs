// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe;

public sealed partial class Godot4Session
{
    internal bool SupportsObservationBatch => table != null;

    internal EngineObservationBatchResult ReadObservationBatch(IMemorySource source, BoundedReader budget,
        EngineObservationBatchRequest request)
    {
        if (table is not { } knownTable)
            throw new InvalidDataException("请先完成结构读取，再采集对象变化。");
        if (!source.IsAlive || source.ProcessId != Pid || source.StartTicks != StartTicks || request.StartTicks != StartTicks)
            throw new InvalidDataException("进程身份已变化，请重新采集。");

        var started = DateTimeOffset.UtcNow;
        // A verified native catalog is read-only here. Do not discover or recalibrate
        // metadata in the active browsing session to satisfy an observation batch.
        var reader = new Godot4Reader(budget, source.Modules[0], layout, native.ClassCount == 0 ? null : native);
        var currentTable = reader.RefreshTable(knownTable);
        var samples = request.ObjectIds.Select(id => ReadObservationObject(reader, currentTable, budget, id)).ToArray();
        if (!source.IsAlive || source.StartTicks != StartTicks)
            throw new InvalidDataException("进程在观测期间已变化，请重新采集。");
        return new(request.Id, started, DateTimeOffset.UtcNow, samples);
    }

    static EngineObservationBatchSample ReadObservationObject(Godot4Reader reader, Godot4Table currentTable,
        BoundedReader budget, ulong id)
    {
        var owner = reader.ById(currentTable, id);
        EngineObservationBatchSample Unread() => new(id, owner?.ScriptPath ?? "", [], ReadSucceeded: false);
        if (owner == null) return Unread();

        var locations = new Dictionary<string, Godot4Storage>(StringComparer.Ordinal);
        var fields = reader.ObservationFields(currentTable, owner, locations, out bool coverageLimited);
        if (fields.Count == 0) return Unread();
        var numbers = Godot4FieldEvidence.Read(fields);
        int maximum = EngineObservationBatchRequest.MaximumFieldsPerObject;
        coverageLimited |= numbers.Count > maximum;

        bool Current(ulong address, byte[] expected) => budget.Raw(address, expected.Length) is { } read
            && read.AsSpan().SequenceEqual(expected);
        var samples = new List<EngineObservationBatchField>(Math.Min(numbers.Count, maximum));
        foreach (var (name, number) in numbers.Take(maximum))
        {
            if (!locations.TryGetValue(name, out var storage)
                || !Current(storage.Address, storage.Bytes)
                || storage.GuardBytes is { } guard && !Current(storage.GuardAddress, guard)
                || storage.ContextGuards?.Any(context => !Current(context.Address, context.Bytes)) == true)
                return Unread();
            samples.Add(new(name, number.Type, ObservationBinding(owner, storage), number.Raw));
        }
        return reader.ById(currentTable, id) == owner
            ? new(id, owner.ScriptPath, samples, NumericCoverageLimited: coverageLimited) : Unread();
    }

    static string ObservationBinding(Godot4Object owner, Godot4Storage storage)
    {
        var material = new StringBuilder();
        material.Append(FormattableString.Invariant($"godot4:{owner.Id}:{owner.Address}:{owner.InstanceOffset}:{owner.ScriptId}:"));
        material.Append(FormattableString.Invariant($"{storage.Address}:{storage.Bytes.Length}:{storage.GuardAddress}:"));
        material.Append(Convert.ToHexString(storage.GuardBytes ?? []));
        foreach (var context in storage.ContextGuards ?? [])
        {
            material.Append(FormattableString.Invariant($":{context.Address}:"));
            material.Append(Convert.ToHexString(context.Bytes));
        }
        material.Append(':').Append(storage.Field.Type).Append(':').Append(storage.Field.Name);
        // The scalar value changes between samples and is never part of the binding.
        return EngineObservationBinding.Create(material.ToString());
    }
}
