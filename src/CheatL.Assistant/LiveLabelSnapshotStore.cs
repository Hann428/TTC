using System.Text;
using System.Text.Json;

namespace CheatL.Assistant;

public sealed record LiveLabelCandidateItem(
    int Rank,
    string Name,
    string Label,
    string Type,
    string Value,
    bool CanApply,
    int Score,
    string? SuggestedGroup,
    string? SuggestedPolicy,
    bool Changed,
    string Verdict);

public sealed record LiveLabelSnapshotRecord(
    string Schema,
    string Utc,
    string Engine,
    string GameFingerprint,
    string PlayerIdentity,
    string Action,
    string ChosenField,
    string PreviousValue,
    string NewValue,
    string ObservedValue,
    bool ReadBackMatches,
    int ChosenRank,
    bool LocalModelActive,
    IReadOnlyList<LiveLabelCandidateItem> Candidates);

/// <summary>
/// Appends live gameplay apply/lock candidate ranking snapshots as bounded JSONL lines under user local storage.
/// Stores field metadata and values only (never raw memory dumps or game binaries) so real gameplay tests double
/// as ground-truth ranking labels for evaluating prior-only vs local-model ranking gains.
/// </summary>
public sealed class LiveLabelSnapshotStore
{
    public const string SchemaVersion = "cheatl.live_label_snapshot/1";
    const long MaxFileBytes = 16L * 1024 * 1024;
    const int MaxCandidatesPerSnapshot = 120;
    static readonly object WriteGate = new();
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    readonly string filePath;

    public LiveLabelSnapshotStore(string? customFilePath = null)
    {
        filePath = string.IsNullOrWhiteSpace(customFilePath)
            ? Path.Combine(UserDataPaths.Root, "live-labels", "live-ranking-labels.jsonl")
            : Path.GetFullPath(customFilePath);
    }

    public string FilePath => filePath;

    public bool TryAppend(LiveLabelSnapshotRecord snapshot)
    {
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.ChosenField))
            return false;
        try
        {
            var bounded = snapshot.Candidates.Count > MaxCandidatesPerSnapshot
                ? snapshot with { Candidates = snapshot.Candidates.Take(MaxCandidatesPerSnapshot).ToArray() }
                : snapshot;
            string line = JsonSerializer.Serialize(bounded, JsonOptions) + "\n";
            byte[] utf8 = Encoding.UTF8.GetBytes(line);

            lock (WriteGate)
            {
                string? dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                if (File.Exists(filePath))
                {
                    if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0)
                        return false;
                    var info = new FileInfo(filePath);
                    if (info.Length + utf8.Length > MaxFileBytes)
                    {
                        string rotated = Path.Combine(
                            dir!,
                            $"live-ranking-labels-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}.jsonl");
                        File.Move(filePath, rotated, overwrite: false);
                    }
                }
                using var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(utf8, 0, utf8.Length);
                stream.Flush();
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    public IReadOnlyList<LiveLabelSnapshotRecord> ReadAll(int maxRows = 2000)
    {
        var rows = new List<LiveLabelSnapshotRecord>();
        if (maxRows <= 0 || !File.Exists(filePath)) return rows;
        try
        {
            if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0)
                return rows;
            foreach (string line in File.ReadLines(filePath, Encoding.UTF8))
            {
                if (rows.Count >= maxRows) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var item = JsonSerializer.Deserialize<LiveLabelSnapshotRecord>(line, JsonOptions);
                    if (item is { Schema: SchemaVersion } && !string.IsNullOrWhiteSpace(item.ChosenField))
                        rows.Add(item);
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return rows;
        }
        return rows;
    }
}
