namespace CheatL.Core;

public sealed record EngineFieldRow(EngineAttribute Field, int Number, string ThreeSeconds, string OneSecond)
{
    public string Guess
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Field.Label) || Field.Label == Field.Name || Field.Label == "待判断")
                return "待判断";
            if (!Field.Label.Any(c => c is >= '\u3400' and <= '\u9fff'))
            {
                string translated = TrainerCatalog.ChineseTitle(Field);
                return translated.EndsWith("待译", StringComparison.Ordinal) ? "待判断" : translated;
            }
            return Field.Label;
        }
    }
    public string Name => Field.Name;
    public string DisplayName => string.IsNullOrEmpty(Field.SourceName) ? Name : Field.SourceName + " · " + Name;
    public string Value => Field.Value;
    public string DisplayValue
    {
        get
        {
            string current = EngineValueFormat.Display(Field, Value);
            if (EngineValueFormat.VehicleCapacityAndPercent(Field) is { } quantity)
                return current + " / " + quantity;
            if (Field.ObservedTotalValue.Length > 0)
            {
                string capOrTotal = EngineValueFormat.Display(Field, Field.ObservedTotalValue);
                return Field.Structure?.Topology is "inventory_item" or "rtti_inventory"
                    ? current + " / 上限 " + capOrTotal
                    : current + " → " + capOrTotal;
            }
            return current;
        }
    }
    public string DisplayThreeSeconds => EngineValueFormat.Display(Field, ThreeSeconds);
    public string DisplayOneSecond => EngineValueFormat.Display(Field, OneSecond);
    public string DisplayNumber => Number.ToString("D3");
}

// Field numbers cover the current view. Historical samples have a separate budget.
// Neither filtering nor reordering assigns new IDs or creates extra samples.
public sealed class EngineFieldHistory
{
    const int HistoryFieldCapacity = 769;
    sealed class Track(EngineAttribute field)
    {
        public double Scale = field.EditScale;
        public string Unit = field.EditUnit;
        public string Type = field.Type;
        public string? StorageBinding = field.StorageBinding;
        public readonly Queue<(DateTimeOffset Time, string Value)> Samples = new();
    }
    readonly Dictionary<string, int> numbers = new(StringComparer.Ordinal);
    readonly Dictionary<string, Track> tracks = new(StringComparer.Ordinal);
    int nextNumber;
    public string Identity { get; private set; } = "";
    public void Clear() { numbers.Clear(); tracks.Clear(); nextNumber = 0; Identity = ""; }
    public void Sample(string identity, IReadOnlyList<EngineAttribute> fields, DateTimeOffset time)
    {
        if (Identity != identity) { Clear(); Identity = identity; }
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
            if (active.Add(field.Name) && numbers.TryAdd(field.Name, nextNumber + 1)) nextNumber++;
        foreach (string key in numbers.Keys.Where(key => !active.Contains(key)).ToArray()) numbers.Remove(key);

        var current = fields.Take(HistoryFieldCapacity).DistinctBy(f => f.Name).ToArray();
        var keys = current.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var key in tracks.Keys.Where(k => !keys.Contains(k)).ToArray()) tracks.Remove(key);
        foreach (var field in current)
        {
            if (!tracks.TryGetValue(field.Name, out var track)) tracks.Add(field.Name, track = new(field));
            if (track.Scale != field.EditScale || track.Unit != field.EditUnit || track.Type != field.Type || track.StorageBinding != field.StorageBinding)
            {
                track.Samples.Clear();
                track.Scale = field.EditScale;
                track.Unit = field.EditUnit;
                track.Type = field.Type;
                track.StorageBinding = field.StorageBinding;
            }
            if (track.Samples.Count > 0 && track.Samples.Last().Time >= time) continue;
            track.Samples.Enqueue((time, field.Value));
            while (track.Samples.Count > 24) track.Samples.Dequeue();
        }
    }
    public EngineFieldRow Row(EngineAttribute field, DateTimeOffset now)
    {
        int number = numbers.GetValueOrDefault(field.Name);
        if (!tracks.TryGetValue(field.Name, out var track) || track.Scale != field.EditScale || track.Unit != field.EditUnit || track.Type != field.Type
            || track.StorageBinding != field.StorageBinding) return new(field, number, "—", "—");
        string At(double seconds)
        {
            var sample = track.Samples.LastOrDefault(s => s.Time <= now.AddSeconds(-seconds));
            return sample.Time == default || now - sample.Time > TimeSpan.FromSeconds(seconds + 1.5)
                ? "—" : sample.Value;
        }
        return new(field, number, At(3), At(1));
    }
}
