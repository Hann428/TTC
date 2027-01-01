namespace CheatL.Core;

public sealed record CustomTableTargetReading(string Name, string ValueType, string Value);

public sealed record CustomTableTargetChange(int Index, string Name, string ValueType, string Before, string After);

public sealed record CustomTableTargetPreview(IReadOnlyList<CustomTableTargetChange> Changes, int Ambiguous, int Skipped)
{
    public static CustomTableTargetPreview Create(IReadOnlyList<CustomTableItem> table,
        IReadOnlyList<CustomTableTargetReading> readings, CustomTableGameHint current)
    {
        var scoped = table.Select((item, index) => (item, index)).Where(row => row.item.Game.AppliesTo(current))
            .ToLookup(row => CustomTablePack.NameKey(row.item.Entry.Label), StringComparer.OrdinalIgnoreCase);
        var changes = new List<CustomTableTargetChange>();
        int ambiguous = 0, skipped = 0;
        foreach (var group in readings.GroupBy(reading => CustomTablePack.NameKey(reading.Name ?? ""), StringComparer.OrdinalIgnoreCase))
        {
            var matches = scoped[group.Key].Take(2).ToArray();
            if (group.Key.Length == 0 || matches.Length == 0)
            {
                skipped += group.Count();
                continue;
            }
            if (matches.Length != 1 || group.Count() != 1)
            {
                ambiguous += group.Count();
                continue;
            }
            var (item, index) = matches[0];
            var reading = group.First();
            var destination = item.Entry;
            string target = destination.Scaled ? EngineValueFormat.Input(destination.AsField(reading.Value)) : reading.Value;
            if (destination.ValueType != reading.ValueType || destination.TargetValue == target
                || !CustomTablePack.ValidValue(target, destination, allowEmpty: false))
                skipped++;
            else
                changes.Add(new(index, destination.Label, destination.ValueType, destination.TargetValue, target));
        }
        return new(changes.AsReadOnly(), ambiguous, skipped);
    }
}
