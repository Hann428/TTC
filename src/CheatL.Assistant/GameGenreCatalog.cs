using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CheatL.Assistant;

public sealed record GameGenreLookupResult(
    string GenreKey,
    string SourceTag,
    string RawTags = "");

/// <summary>
/// Cross-game pre-stage genre catalog combining:
///   1) Local persistent cache (%LocalAppData%/CheatL/genre-cache.json),
///   2) Optional compact offline AppID->subgenre lookup file (genre-index.json next to executable),
///   3) Optional read-only Steam Store public appdetails lookup (only AppID sent, auto-cached).
/// Never stores game-specific modification logic; deleting the index degrades cleanly to local inference.
/// </summary>
public sealed class GameGenreCatalog
{
    const long MaxIndexBytes = 8 * 1024 * 1024;
    const int MaxCacheEntries = 2048;

    static readonly HashSet<string> AllowedGenreKeys = new(StringComparer.Ordinal)
    {
        "roguelite_combat", "action_combat", "shooter", "rpg",
        "survival_crafting", "driving_survival", "strategy_management",
        "city_builder", "story_narrative", "life_sim_growth",
        "platformer_adventure", "puzzle_turn_based"
    };

    static readonly (string GenreKey, string[] Keywords)[] OnlineKeywordRules =
    [
        ("puzzle_turn_based", ["益智", "解谜", "推箱子", "步数", "回合解谜", "逻辑", "puzzle", "sokoban", "turn-based tactics", "match-3", "grid-based"]),
        ("roguelite_combat", ["肉鸽", "轻度 rogue", "类 rogue", "类幸存者", "幸存者类", "吸血鬼幸存者", "割草", "弹幕射击", "弹幕天堂", "roguelike", "roguelite", "bullet heaven", "survivors-like"]),
        ("shooter", ["射击", "第一人称射击", "第三人称射击", "枪战", "shooter", "fps", "first-person shooter", "third-person shooter", "gunplay"]),
        ("driving_survival", ["竞速", "赛车", "驾驶", "汽车模拟", "车辆", "racing", "driving", "offroad", "vehicle"]),
        ("city_builder", ["城市营造", "城市建造", "城市建设", "城镇建造", "城镇建设", "建造村庄", "建造城镇", "建造城市", "基地建设", "基地建造", "殖民模拟", "定居点", "城建", "模拟建造", "基建", "city builder", "city-building", "city building", "colony sim", "town builder", "village builder", "base building", "base-building", "settlement"]),
        ("survival_crafting", ["生存制作", "开放世界生存", "生存", "制作", "荒野求生", "survival craft", "survival"]),
        ("life_sim_growth", ["农场模拟", "种田", "生活模拟", "恋爱模拟", "养成", "farming sim", "life sim", "dating sim"]),
        ("platformer_adventure", ["平台跳跃", "银河恶魔城", "横版过关", "platformer", "metroidvania"]),
        ("story_narrative", ["视觉小说", "互动小说", "剧情丰富", "文字冒险", "visual novel", "interactive fiction"]),
        ("strategy_management", ["策略", "即时战略", "回合制策略", "塔防", "经营管理", "大战略", "strategy", "rts", "tower defense", "management", "4x"]),
        ("rpg", ["角色扮演", "动作角色扮演", "日式角色扮演", "rpg", "jrpg", "arpg", "crpg"]),
        ("action_combat", ["类魂", "砍杀", "清版动作", "格斗", "动作冒险", "动作", "souls-like", "hack and slash", "action", "fighting"])
    ];

    public static string DisplayLabel(string? genreKey) => genreKey?.Trim().ToLowerInvariant() switch
    {
        "puzzle_turn_based" => "益智解谜 / 回合步数",
        "roguelite_combat" => "肉鸽战斗",
        "action_combat" => "动作战斗",
        "shooter" => "射击战斗",
        "rpg" => "角色扮演",
        "survival_crafting" => "生存制作",
        "driving_survival" => "驾驶生存",
        "strategy_management" => "策略经营",
        "city_builder" => "城市建造",
        "story_narrative" => "剧情叙事",
        "life_sim_growth" => "模拟养成",
        "platformer_adventure" => "平台冒险",
        _ => ""
    };

    readonly object gate = new();
    readonly string indexPath;
    readonly string cachePath;
    Dictionary<string, string>? offlineIndex;
    Dictionary<string, CacheEntry>? cache;

    sealed record CacheEntry(string GenreKey, string RawTags, string SourceTag, string UpdatedUtc);

    public GameGenreCatalog(string? indexPath = null, string? cachePath = null)
    {
        this.indexPath = string.IsNullOrWhiteSpace(indexPath)
            ? Path.Combine(AppContext.BaseDirectory, "genre-index.json")
            : indexPath;
        this.cachePath = string.IsNullOrWhiteSpace(cachePath)
            ? Path.Combine(UserDataPaths.Root, "genre-cache.json")
            : cachePath;
    }

    public int OfflineEntryCount
    {
        get
        {
            lock (gate)
            {
                EnsureOfflineLoaded();
                return offlineIndex?.Count ?? 0;
            }
        }
    }

    public GameGenreLookupResult? TryLookupLocal(string? appId)
    {
        if (!IsValidAppId(appId)) return null;
        string id = appId!.Trim();
        lock (gate)
        {
            EnsureCacheLoaded();
            if (cache != null && cache.TryGetValue(id, out var cached) && AllowedGenreKeys.Contains(cached.GenreKey))
                return new(cached.GenreKey, cached.SourceTag, cached.RawTags);

            EnsureOfflineLoaded();
            if (offlineIndex != null && offlineIndex.TryGetValue(id, out var key) && AllowedGenreKeys.Contains(key))
                return new(key, "对照表");
        }
        return null;
    }

    public void RecordKnownGenre(string? appId, string genreKey, string sourceTag, string rawTags = "")
    {
        if (!IsValidAppId(appId) || !AllowedGenreKeys.Contains(genreKey)) return;
        string id = appId!.Trim();
        lock (gate)
        {
            EnsureCacheLoaded();
            cache ??= new(StringComparer.Ordinal);
            if (cache.Count >= MaxCacheEntries && !cache.ContainsKey(id))
            {
                string? oldest = cache.OrderBy(kv => kv.Value.UpdatedUtc, StringComparer.Ordinal).FirstOrDefault().Key;
                if (oldest != null) cache.Remove(oldest);
            }
            cache[id] = new(genreKey, GameProfile.Clean(rawTags, 160), GameProfile.Clean(sourceTag, 32),
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            SaveCacheLocked();
        }
    }

    /// <summary>
    /// Optional read-only Steam Store lookup sending ONLY numeric AppID + schinese language.
    /// Automatically caches resolved genre locally so subsequent sessions work 100% offline.
    /// </summary>
    public async Task<GameGenreLookupResult?> LookupOnlineSteamAsync(
        string? appId, CancellationToken token, HttpMessageHandler? handler = null)
    {
        if (!IsValidAppId(appId)) return null;
        string id = appId!.Trim();
        if (TryLookupLocal(id) is { } existing)
            return existing;

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancel.CancelAfter(TimeSpan.FromSeconds(8));
        using var http = new HttpClient(new ResponseLimitHandler(
            handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }));
        using var response = await http.GetAsync(
            $"https://store.steampowered.com/api/appdetails?appids={id}&l=schinese",
            HttpCompletionOption.ResponseHeadersRead, cancel.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(cancel.Token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancel.Token).ConfigureAwait(false);

        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty(id, out var root) || root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;
        if (data.TryGetProperty("type", out var typ) && typ.ValueKind == JsonValueKind.String
            && !string.Equals(typ.GetString(), "game", StringComparison.OrdinalIgnoreCase))
            return null;

        var genreNames = new List<string>();
        if (data.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in genres.EnumerateArray().Take(8))
            {
                if (g.ValueKind == JsonValueKind.Object
                    && g.TryGetProperty("description", out var d)
                    && d.ValueKind == JsonValueKind.String
                    && d.GetString() is { Length: > 0 } text)
                    genreNames.Add(GameProfile.Clean(text, 60));
            }
        }
        string shortDesc = data.TryGetProperty("short_description", out var sd) && sd.ValueKind == JsonValueKind.String
            ? GameProfile.Clean(sd.GetString(), 400) : "";
        string rawTags = string.Join(" / ", genreNames);
        string? classified = ClassifyStoreMetadata(genreNames, shortDesc);
        if (classified == null)
            return null;

        RecordKnownGenre(id, classified, "在线查询", rawTags);
        return new(classified, "在线查询", rawTags);
    }

    public static string? ClassifyStoreMetadata(IReadOnlyList<string> genreLabels, string shortDescription)
    {
        // Prefer specific sub-genre cues from short description (e.g. puzzle/sokoban/roguelite/fps)
        // combined with Steam official genre labels.
        string joinedGenres = string.Join(" ", genreLabels).ToLowerInvariant();
        string descBlob = (joinedGenres + " " + shortDescription).ToLowerInvariant();
        bool officialSimOrStrategy = MatchesKeyword(joinedGenres, "模拟") || MatchesKeyword(joinedGenres, "策略")
            || MatchesKeyword(joinedGenres, "simulation") || MatchesKeyword(joinedGenres, "strategy");
        bool officialAction = MatchesKeyword(joinedGenres, "动作") || MatchesKeyword(joinedGenres, "action");
        bool hasBuildSettlement = (MatchesKeyword(descBlob, "建造") || MatchesKeyword(descBlob, "建设") || MatchesKeyword(descBlob, "营造")
                || MatchesKeyword(descBlob, "build") || MatchesKeyword(descBlob, "building"))
            && (MatchesKeyword(descBlob, "村庄") || MatchesKeyword(descBlob, "村落") || MatchesKeyword(descBlob, "城镇")
                || MatchesKeyword(descBlob, "城市") || MatchesKeyword(descBlob, "定居点") || MatchesKeyword(descBlob, "基地")
                || MatchesKeyword(descBlob, "殖民地") || MatchesKeyword(descBlob, "家园") || MatchesKeyword(descBlob, "village")
                || MatchesKeyword(descBlob, "town") || MatchesKeyword(descBlob, "city") || MatchesKeyword(descBlob, "settlement")
                || MatchesKeyword(descBlob, "colony"));
        if (officialSimOrStrategy && hasBuildSettlement)
            return "city_builder";

        // Check specific high-signal sub-genres first (puzzle, shooter, roguelite, driving, city builder, survival, life sim, platformer)
        foreach (var (key, keywords) in OnlineKeywordRules)
        {
            if (key is "action_combat" or "rpg" or "strategy_management")
                continue;
            // Official Simulation/Strategy games without Action tag must not be misclassified as combat/shooter from blurb words.
            if (officialSimOrStrategy && !officialAction && key is "roguelite_combat" or "shooter")
                continue;
            if (keywords.Any(kw => MatchesKeyword(descBlob, kw)))
                return key;
        }
        foreach (var (key, keywords) in OnlineKeywordRules)
        {
            if (keywords.Any(kw => MatchesKeyword(joinedGenres, kw)))
                return key;
        }
        foreach (var (key, keywords) in OnlineKeywordRules)
        {
            if (officialSimOrStrategy && !officialAction && key is "roguelite_combat" or "shooter" or "action_combat")
                continue;
            if (keywords.Any(kw => MatchesKeyword(descBlob, kw)))
                return key;
        }
        return null;
    }

    static bool MatchesKeyword(string lowerBlob, string kw)
    {
        if (string.IsNullOrEmpty(kw)) return false;
        if (kw[0] > 127) return lowerBlob.Contains(kw, StringComparison.Ordinal);
        int pos = 0;
        while ((pos = lowerBlob.IndexOf(kw, pos, StringComparison.Ordinal)) >= 0)
        {
            int end = pos + kw.Length;
            bool leftOk = pos == 0 || !char.IsAsciiLetterOrDigit(lowerBlob[pos - 1]);
            bool rightOk = end == lowerBlob.Length || !char.IsAsciiLetterOrDigit(lowerBlob[end]);
            if (leftOk && rightOk) return true;
            pos = end;
        }
        return false;
    }

    static bool IsValidAppId(string? appId) =>
        !string.IsNullOrWhiteSpace(appId) && Regex.IsMatch(appId.Trim(), "^[0-9]{1,12}$");

    void EnsureOfflineLoaded()
    {
        if (offlineIndex != null) return;
        offlineIndex = new(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(indexPath)) return;
            var fi = new FileInfo(indexPath);
            if (fi.Length <= 0 || fi.Length > MaxIndexBytes) return;
            using var stream = File.OpenRead(indexPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("schema", out var sc) || sc.ValueKind != JsonValueKind.String || sc.GetString() != "cheatl.genre_index/1")
                return;
            if (!doc.RootElement.TryGetProperty("by_appid", out var map) || map.ValueKind != JsonValueKind.Object)
                return;
            foreach (var prop in map.EnumerateObject())
            {
                if (IsValidAppId(prop.Name) && prop.Value.ValueKind == JsonValueKind.String
                    && prop.Value.GetString() is { } g && AllowedGenreKeys.Contains(g))
                    offlineIndex[prop.Name] = g;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            offlineIndex.Clear();
        }
    }

    void EnsureCacheLoaded()
    {
        if (cache != null) return;
        cache = new(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(cachePath)) return;
            var fi = new FileInfo(cachePath);
            if (fi.Length <= 0 || fi.Length > 2 * 1024 * 1024) return;
            using var stream = File.OpenRead(cachePath);
            using var doc = JsonDocument.Parse(stream);
            string? schema = doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("schema", out var sc) && sc.ValueKind == JsonValueKind.String
                ? sc.GetString() : null;
            if (schema is not ("cheatl.genre_cache/2" or "cheatl.genre_cache/1"))
                return;
            bool legacyV1 = schema == "cheatl.genre_cache/1";
            if (!doc.RootElement.TryGetProperty("entries", out var map) || map.ValueKind != JsonValueKind.Object)
                return;
            foreach (var prop in map.EnumerateObject())
            {
                if (!IsValidAppId(prop.Name) || prop.Value.ValueKind != JsonValueKind.Object) continue;
                string g = prop.Value.TryGetProperty("genre", out var ge) && ge.ValueKind == JsonValueKind.String ? ge.GetString() ?? "" : "";
                if (!AllowedGenreKeys.Contains(g)) continue;
                string tags = prop.Value.TryGetProperty("raw_tags", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString() ?? "" : "";
                string src = prop.Value.TryGetProperty("source", out var sr) && sr.ValueKind == JsonValueKind.String ? sr.GetString() ?? "缓存" : "缓存";
                // Drop stale v1 online-lookup entries so games misclassified by older keyword rules auto-refresh cleanly.
                if (legacyV1 && src != "用户确认") continue;
                string utc = prop.Value.TryGetProperty("updated_utc", out var ut) && ut.ValueKind == JsonValueKind.String ? ut.GetString() ?? "" : "";
                cache[prop.Name] = new(g, tags, src, utc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            cache.Clear();
        }
    }

    void SaveCacheLocked()
    {
        if (cache == null) return;
        string? tmp = null;
        try
        {
            string? dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tmp = cachePath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            var payload = new
            {
                schema = "cheatl.genre_cache/2",
                entries = cache.ToDictionary(
                    kv => kv.Key,
                    kv => new
                    {
                        genre = kv.Value.GenreKey,
                        raw_tags = kv.Value.RawTags,
                        source = kv.Value.SourceTag,
                        updated_utc = kv.Value.UpdatedUtc
                    })
            };
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, cachePath, overwrite: true);
            tmp = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache persistence is best-effort; never disrupt gameplay or ranking.
        }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch { } }
        }
    }
}
