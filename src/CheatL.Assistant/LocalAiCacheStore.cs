using System.Text.Encodings.Web;
using System.Text.Json;

namespace CheatL.Assistant;

/// <summary>
/// Model-tag-scoped disk cache for local AI field translations and action policy advices.
/// Stored under %LocalAppData%\CheatL\local-ai-cache.json with atomic writes and silent corrupt-file recovery.
/// Contains only desensitized static field tokens and short Chinese labels (never paths, PIDs, or addresses).
/// </summary>
public sealed class LocalAiCacheStore
{
    const int SchemaVersion = 2;
    const int MaxTranslations = 4096;
    const int MaxAdvices = 2048;

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    static readonly Lazy<LocalAiCacheStore> DefaultInstance = new(() => new LocalAiCacheStore(DefaultCachePath()));

    public static LocalAiCacheStore Default => DefaultInstance.Value;

    public static string DefaultCachePath() => Path.Combine(UserDataPaths.Root, "local-ai-cache.json");

    readonly string path;
    readonly object gate = new();
    readonly Dictionary<string, string?> translations = new(StringComparer.Ordinal);
    readonly Dictionary<string, CachedAdviceRecord> advices = new(StringComparer.Ordinal);
    bool loaded;
    bool dirty;
    int saveQueued;

    sealed record CachedAdviceRecord(string? Label, string? Policy, string Reason);

    sealed class DiskPayload
    {
        public int Version { get; set; } = SchemaVersion;
        public Dictionary<string, string?>? Translations { get; set; }
        public Dictionary<string, CachedAdviceRecord>? Advices { get; set; }
    }

    public LocalAiCacheStore(string cachePath)
    {
        path = cachePath;
    }

    public string CachePath => path;

    public static string BuildKey(string modelTag, TrainerTranslationField field) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { modelTag.Trim(), field.Engine, field.Owner, field.Field, field.Type, field.Genre,
                LocalTrainerTranslator.NormalizePackContext(field.PackContext) })));

    public bool TryGetTranslation(string modelTag, TrainerTranslationField field, out string? label)
    {
        lock (gate)
        {
            EnsureLoadedLocked();
            return translations.TryGetValue(BuildKey(modelTag, field), out label);
        }
    }

    public void SetTranslation(string modelTag, TrainerTranslationField field, string? label, bool persistNow = false)
    {
        lock (gate)
        {
            EnsureLoadedLocked();
            if (translations.Count >= MaxTranslations)
                TrimOldest(translations, MaxTranslations / 4);
            translations[BuildKey(modelTag, field)] = label;
            dirty = true;
        }
        if (persistNow) Flush();
        else ScheduleFlush();
    }

    public void SetTranslationsBatch(string modelTag, IReadOnlyList<(TrainerTranslationField Field, string? Label)> items, bool persistNow = false)
    {
        if (items.Count == 0) return;
        lock (gate)
        {
            EnsureLoadedLocked();
            foreach (var (field, label) in items)
            {
                if (translations.Count >= MaxTranslations)
                    TrimOldest(translations, MaxTranslations / 4);
                translations[BuildKey(modelTag, field)] = label;
            }
            dirty = true;
        }
        if (persistNow) Flush();
        else ScheduleFlush();
    }

    public bool TryGetAdvice(string modelTag, TrainerTranslationField field, out FieldPolicyAdvice? advice)
    {
        lock (gate)
        {
            EnsureLoadedLocked();
            if (!advices.TryGetValue(BuildKey(modelTag, field), out var rec))
            {
                advice = null;
                return false;
            }
            advice = ToAdvice(rec);
            return true;
        }
    }

    public void SetAdvicesBatch(string modelTag, IReadOnlyList<(TrainerTranslationField Field, FieldPolicyAdvice? Advice)> items, bool persistNow = false)
    {
        if (items.Count == 0) return;
        lock (gate)
        {
            EnsureLoadedLocked();
            foreach (var (field, advice) in items)
            {
                if (advices.Count >= MaxAdvices)
                    TrimOldest(advices, MaxAdvices / 4);
                advices[BuildKey(modelTag, field)] = FromAdvice(advice);
            }
            dirty = true;
        }
        if (persistNow) Flush();
        else ScheduleFlush();
    }

    readonly object ioGate = new();

    public void Flush()
    {
        lock (ioGate)
        {
            DiskPayload snapshot;
            lock (gate)
            {
                if (!dirty) return;
                snapshot = new DiskPayload
                {
                    Version = SchemaVersion,
                    Translations = new Dictionary<string, string?>(translations, StringComparer.Ordinal),
                    Advices = new Dictionary<string, CachedAdviceRecord>(advices, StringComparer.Ordinal)
                };
                dirty = false;
            }
            WriteAtomic(snapshot);
        }
    }

    void ScheduleFlush()
    {
        if (Interlocked.CompareExchange(ref saveQueued, 1, 0) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350).ConfigureAwait(false);
                Flush();
            }
            catch
            {
                // Disk persistence is strictly best-effort; never crash the UI or translator.
            }
            finally
            {
                Interlocked.Exchange(ref saveQueued, 0);
                bool moreDirty;
                lock (gate) moreDirty = dirty;
                if (moreDirty) ScheduleFlush();
            }
        });
    }

    void EnsureLoadedLocked()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            if (!File.Exists(path)) return;
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > 4 * 1024 * 1024) return;
            string raw = File.ReadAllText(path);
            var payload = JsonSerializer.Deserialize<DiskPayload>(raw, JsonOpts);
            if (payload == null || payload.Version != SchemaVersion) return;
            if (payload.Translations != null)
            {
                foreach (var kv in payload.Translations.Take(MaxTranslations))
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                        translations[kv.Key] = kv.Value is { } v && LocalTrainerTranslator.IsTrainerLabel(v) ? v.Trim() : null;
                }
            }
            if (payload.Advices != null)
            {
                foreach (var kv in payload.Advices.Take(MaxAdvices))
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                        advices[kv.Key] = kv.Value;
                }
            }
        }
        catch
        {
            // Silently ignore corrupt or inaccessible cache file.
            translations.Clear();
            advices.Clear();
        }
    }

    void WriteAtomic(DiskPayload payload)
    {
        string? tmp = null;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            tmp = path + ".tmp." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOpts));
            File.Move(tmp, path, overwrite: true);
            tmp = null;
        }
        catch
        {
            // Best-effort cache persistence.
        }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch { } }
        }
    }

    static void TrimOldest<TVal>(Dictionary<string, TVal> map, int dropCount)
    {
        var keys = map.Keys.Take(Math.Max(1, dropCount)).ToArray();
        foreach (string key in keys)
            map.Remove(key);
    }

    static CachedAdviceRecord FromAdvice(FieldPolicyAdvice? advice) => advice == null
        ? new(null, null, "")
        : new(advice.Label, advice.RecommendedPolicy switch
        {
            AdvisedActionPolicy.ApplyAndLock => "apply_and_lock",
            AdvisedActionPolicy.LockOnly => "lock_only",
            AdvisedActionPolicy.ApplyOnly => "apply_only",
            AdvisedActionPolicy.ReadOnly => "readonly",
            _ => null
        }, advice.Reason);

    static FieldPolicyAdvice? ToAdvice(CachedAdviceRecord rec)
    {
        string? label = rec.Label is { } l && LocalTrainerTranslator.IsTrainerLabel(l) ? l.Trim() : null;
        AdvisedActionPolicy? policy = rec.Policy switch
        {
            "apply_and_lock" => AdvisedActionPolicy.ApplyAndLock,
            "lock_only" => AdvisedActionPolicy.LockOnly,
            "apply_only" => AdvisedActionPolicy.ApplyOnly,
            "readonly" => AdvisedActionPolicy.ReadOnly,
            _ => null
        };
        if (label == null && policy == null) return null;
        string reason = string.IsNullOrWhiteSpace(rec.Reason) ? "" : rec.Reason.Trim();
        return new FieldPolicyAdvice(label, policy, reason);
    }

    /// <summary>Strips optional Markdown code fences around a JSON object returned by a local model.</summary>
    internal static string StripJsonFences(string content)
    {
        string s = content.Trim();
        if (!s.StartsWith("```", StringComparison.Ordinal))
            return s;
        int firstNewline = s.IndexOf('\n');
        if (firstNewline < 0) return s;
        int endFence = s.LastIndexOf("```", StringComparison.Ordinal);
        if (endFence <= firstNewline) return s;
        return s[(firstNewline + 1)..endFence].Trim();
    }
}
