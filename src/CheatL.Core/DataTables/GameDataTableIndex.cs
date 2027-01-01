using System.Collections.ObjectModel;
using System.Globalization;

namespace CheatL.Core.DataTables;

public sealed record DataTableRecordFingerprint(int RecordIndex, string DisplayKey,
    IReadOnlyDictionary<string, long> IntegerFields, IReadOnlyDictionary<string, double> FloatFields);

public sealed record DataTableFieldSummary(string FieldName, int OccurrenceCount, double Minimum, double Maximum, bool AllInteger);

/// <summary>Immutable derived metadata only; never opens files or touches processes.</summary>
public sealed class GameDataTableIndex
{
    public IReadOnlyList<DataTableRecordFingerprint> Records { get; }
    public IReadOnlyList<DataTableFieldSummary> FieldSummaries { get; }
    public IReadOnlyDictionary<int, string> IdNameDictionary { get; }
    public IReadOnlyDictionary<int, string> SequentialNameDictionary { get; }

    public GameDataTableIndex(GameDataTableDocument document)
    {
        var records = new List<DataTableRecordFingerprint>();
        var summaries = new Dictionary<string, (int Count, double Min, double Max, bool Integer)>(StringComparer.Ordinal);
        var names = new Dictionary<int, string>();
        var sequentialNames = new Dictionary<int, string>();
        var conflictingNames = new HashSet<int>();
        foreach (var record in document.Records)
        {
            var integers = new Dictionary<string, long>(StringComparer.Ordinal);
            var floats = new Dictionary<string, double>(StringComparer.Ordinal);
            var counts = record.Fields.GroupBy(f => f.Name).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (var field in record.Fields.Where(f => f.IsNumeric))
            {
                bool integer = field.ValueType == "Integer";
                double value = double.Parse(field.OriginalValue, CultureInfo.InvariantCulture);
                // Ambiguous repeated names are kept in the document, never collapsed into one fingerprint value.
                if (counts[field.Name] == 1)
                {
                    // UInt64 can exceed the signed fingerprint range. Keep its original text and summary.
                    if (!integer) floats.Add(field.Name, value);
                    else if (long.TryParse(field.OriginalValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed))
                        integers.Add(field.Name, signed);
                }
                var previous = summaries.GetValueOrDefault(field.Name, (0, value, value, true));
                summaries[field.Name] = (previous.Item1 + 1, Math.Min(previous.Item2, value), Math.Max(previous.Item3, value), previous.Item4 && integer);
            }
            records.Add(new(record.RecordIndex, record.DisplayKey, new ReadOnlyDictionary<string, long>(integers), new ReadOnlyDictionary<string, double>(floats)));
            if (!string.IsNullOrWhiteSpace(record.DisplayKey))
                sequentialNames.TryAdd(record.RecordIndex + 1, record.DisplayKey);
            string? id = new[] { "id", "index" }.Select(k => record.Fields.FirstOrDefault(f => f.Name.Equals(k, StringComparison.OrdinalIgnoreCase))?.OriginalValue).FirstOrDefault(v => v != null);
            string? name = new[] { "code", "name", "title", "defName" }.Select(k => record.Fields.FirstOrDefault(f => f.Name.Equals(k, StringComparison.OrdinalIgnoreCase))?.OriginalValue).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            if (int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int key) && name != null)
            {
                if (names.TryGetValue(key, out string? previous) && previous != name) conflictingNames.Add(key);
                else names.TryAdd(key, name);
            }
        }
        foreach (int key in conflictingNames) names.Remove(key);
        Records = records.AsReadOnly();
        FieldSummaries = summaries.Select(p => new DataTableFieldSummary(p.Key, p.Value.Count, p.Value.Min, p.Value.Max, p.Value.Integer)).ToList().AsReadOnly();
        IdNameDictionary = new ReadOnlyDictionary<int, string>(names);
        SequentialNameDictionary = new ReadOnlyDictionary<int, string>(sequentialNames);
    }
}
