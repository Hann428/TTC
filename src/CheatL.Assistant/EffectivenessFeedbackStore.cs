using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CheatL.Assistant;

public enum EffectivenessVerdict { None, Effective, Ineffective }

public sealed record EffectivenessFeedbackKey(string GameKey, string EngineFamily, string SubGenre,
    string OwnerClassToken, string FieldToken, string EditScope, string StorageKind, bool HasPairedSibling,
    bool StableGameIdentity = true);

public sealed record EffectivenessFeedbackAdvice(EffectivenessVerdict Verdict, int ScoreAdjustment, int DistinctOtherGames = 0);

public sealed class EffectivenessFeedbackStore(string? explicitPath = null)
{
    const string ExportSchema = "cheatl.effectiveness_feedback/1";
    static readonly EffectivenessFeedbackAdvice NoAdvice = new(EffectivenessVerdict.None, 0);
    static readonly ConcurrentDictionary<string, SharedState> States = new(StringComparer.OrdinalIgnoreCase);
    static readonly FrozenSet<string> Genres = new[]
    {
        "action_combat", "city_builder", "driving_survival", "general", "life_sim_growth", "platformer_adventure",
        "roguelite_combat", "rpg", "shooter", "story_narrative", "strategy_management", "survival_crafting", "unknown"
    }.ToFrozenSet(StringComparer.Ordinal);
    static readonly FrozenSet<string> Engines = new[]
    {
        "godot", "godot3", "godot4", "unreal", "unreal4", "unreal5", "ue4", "ue5", "unity", "unity_mono", "unity_il2cpp",
        "lua", "rpgmaker", "gamemaker", "cryengine", "monogame", "re_engine", "frostbite", "creation",
        "source", "goldsrc", "dotnet_clr", "renpy", "cocos", "phaser", "custom_native", "other", "unknown"
    }.ToFrozenSet(StringComparer.Ordinal);
    static readonly FrozenSet<string> Scopes = new[]
    {
        "player", "component", "scene", "direct", "source", "base_and_total", "total_only", "config", "exploration",
        "game_switch", "unknown"
    }.ToFrozenSet(StringComparer.Ordinal);
    static readonly FrozenSet<string> StorageKinds = new[]
    {
        "runtime_paired", "runtime_direct", "cached_only", "init_config", "derived_readonly", "unknown"
    }.ToFrozenSet(StringComparer.Ordinal);
    static readonly FrozenSet<string> Reasons = new[]
    {
        "user_marked", "observed_effect", "no_effect", "wrong_scope", "wrong_owner", "lost_on_refresh", "reverted"
    }.ToFrozenSet(StringComparer.Ordinal);

    SharedState? state;

    public bool CanRecord(EffectivenessFeedbackKey key) => Normalize(key) is not null;

    public EffectivenessFeedbackAdvice GetAdvice(EffectivenessFeedbackKey key)
    {
        var normalized = Normalize(key);
        if (normalized is null) return NoAdvice;
        try { return Snapshot(GetState()).GetAdvice(normalized); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return NoAdvice;
        }
    }

    public EffectivenessFeedbackAdvice Toggle(EffectivenessFeedbackKey key, EffectivenessVerdict verdict,
        string reasonCode = "user_marked")
    {
        var normalized = Normalize(key);
        if (normalized is null || verdict is not (EffectivenessVerdict.Effective or EffectivenessVerdict.Ineffective))
            return NoAdvice;
        var target = GetState();
        lock (target.Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target.Path)!);
            using var connection = Open(target.Path, SqliteOpenMode.ReadWriteCreate);
            using var transaction = connection.BeginTransaction(deferred: false);
            Initialize(connection, transaction);
            byte[] salt = ReadSalt(connection, transaction);
            string game = Pseudonym(salt, normalized);
            var exact = new ExactKey(game, normalized.Structure);
            var old = ReadExact(connection, transaction, exact);
            if (old?.Verdict == verdict)
                DeleteExact(connection, transaction, exact);
            else
                WriteExact(connection, transaction, game, normalized, verdict,
                    Reasons.Contains(reasonCode) ? reasonCode : "user_marked");

            if (old is { StableGameIdentity: true } && old.Structure != normalized.Structure)
                UpdateStructure(connection, transaction, old.Structure);
            if (old is { StableGameIdentity: true } || normalized.StableGameIdentity)
                UpdateStructure(connection, transaction, normalized.Structure);

            var snapshot = ReadSnapshot(connection, transaction, salt);
            transaction.Commit();
            Volatile.Write(ref target.Snapshot, snapshot);
            return snapshot.GetAdvice(normalized);
        }
    }

    public int Export(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        int count = 0;
        foreach (var row in Snapshot(GetState()).Rows)
        {
            if (!row.StableGameIdentity) continue;
            destination.Write(JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = ExportSchema,
                recorded_at = row.RecordedAt,
                engine_family = row.Structure.Engine,
                sub_genre = row.SubGenre,
                owner_class_token = row.Structure.Owner,
                field_token = row.Structure.Field,
                edit_scope = row.Structure.Scope,
                has_paired_sibling = row.Structure.Paired,
                storage_kind = row.StorageKind,
                verdict = FormatVerdict(row.Verdict),
                reason_code = row.Reason,
                game_hash_short = row.Game
            }));
            destination.WriteByte((byte)'\n');
            count++;
        }
        return count;
    }

    public void Reload()
    {
        var target = GetState();
        lock (target.Gate)
            Volatile.Write(ref target.Snapshot, Load(target.Path));
    }

    SharedState GetState()
    {
        if (Volatile.Read(ref state) is { } current) return current;
        string? configured = explicitPath ?? Environment.GetEnvironmentVariable("CHEATL_FEEDBACK_DB_PATH");
        string path = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(UserDataPaths.Root, "feedback", "effectiveness.sqlite") : configured;
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("feedback_path_not_local");
        try { path = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException("feedback_path_not_local", ex);
        }
        string? pathRoot = Path.GetPathRoot(path);
        if (path.StartsWith(@"\\", StringComparison.Ordinal)
            || string.IsNullOrEmpty(pathRoot)
            || new DriveInfo(pathRoot).DriveType == DriveType.Network)
            throw new InvalidOperationException("feedback_path_not_local");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("feedback_path_not_local");
        string installationPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        if (path.StartsWith(installationPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("feedback_path_inside_installation");
        var shared = States.GetOrAdd(path, static value => new SharedState(value));
        // Re-opening a store is an explicit generation boundary. Keep hot reads I/O-free.
        lock (shared.Gate)
        {
            if (state is not null) return state;
            Volatile.Write(ref shared.Snapshot, Load(shared.Path));
            Volatile.Write(ref state, shared);
            return shared;
        }
    }

    static FeedbackSnapshot Snapshot(SharedState target)
    {
        if (Volatile.Read(ref target.Snapshot) is { } current) return current;
        lock (target.Gate)
        {
            var snapshot = target.Snapshot ?? Load(target.Path);
            Volatile.Write(ref target.Snapshot, snapshot);
            return snapshot;
        }
    }

    const long MaxFeedbackDbBytes = 32L * 1024 * 1024;
    const int MaxFeedbackRows = 100_000;

    static FeedbackSnapshot Load(string path)
    {
        if (!File.Exists(path)) return FeedbackSnapshot.Empty;
        try
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length <= 0 || info.Length > MaxFeedbackDbBytes)
                return FeedbackSnapshot.Empty;
            using var connection = Open(path, SqliteOpenMode.ReadOnly);
            using var transaction = connection.BeginTransaction(deferred: true);
            return ReadSnapshot(connection, transaction, ReadSalt(connection, transaction));
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
            or InvalidOperationException or InvalidCastException or ArgumentException
            or DllNotFoundException or TypeInitializationException)
        {
            return FeedbackSnapshot.Empty;
        }
    }

    static FeedbackSnapshot ReadSnapshot(SqliteConnection connection, SqliteTransaction transaction, byte[] salt)
    {
        using var command = CreateCommand(connection, transaction, """
            SELECT game_hash_short, engine_family, owner_class_token, field_token, edit_scope,
                has_paired_sibling, sub_genre, storage_kind, verdict, reason_code, updated_at, stable_game_identity
            FROM effectiveness_feedback
            ORDER BY game_hash_short, engine_family, owner_class_token, field_token, edit_scope
            LIMIT 100001
            """);
        using var rows = command.ExecuteReader();
        var feedback = new List<FeedbackRow>();
        int read = 0;
        while (rows.Read())
        {
            if (++read > MaxFeedbackRows) throw new InvalidOperationException("feedback_row_limit");
            var row = ReadRow(rows);
            if (row is { IsValid: true }) feedback.Add(row);
        }
        return new(salt, feedback);
    }

    static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            connection.Open();
            using (var timeoutCmd = connection.CreateCommand())
            {
                timeoutCmd.CommandText = "PRAGMA busy_timeout=2000;";
                timeoutCmd.ExecuteNonQuery();
            }
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    static void Initialize(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = CreateCommand(connection, transaction, """
            CREATE TABLE IF NOT EXISTS feedback_metadata (key TEXT PRIMARY KEY, value BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS effectiveness_feedback (
                game_hash_short TEXT NOT NULL, engine_family TEXT NOT NULL, owner_class_token TEXT NOT NULL,
                field_token TEXT NOT NULL, edit_scope TEXT NOT NULL, has_paired_sibling INTEGER NOT NULL,
                sub_genre TEXT NOT NULL, storage_kind TEXT NOT NULL, verdict TEXT NOT NULL,
                reason_code TEXT NOT NULL, updated_at TEXT NOT NULL, stable_game_identity INTEGER NOT NULL,
                PRIMARY KEY (game_hash_short, engine_family, owner_class_token, field_token, edit_scope));
            CREATE INDEX IF NOT EXISTS effectiveness_by_structure ON effectiveness_feedback
                (engine_family, owner_class_token, field_token, edit_scope, has_paired_sibling, stable_game_identity);
            CREATE TABLE IF NOT EXISTS effectiveness_structure (
                engine_family TEXT NOT NULL, owner_class_token TEXT NOT NULL, field_token TEXT NOT NULL,
                edit_scope TEXT NOT NULL, has_paired_sibling INTEGER NOT NULL,
                effective_count INTEGER NOT NULL, ineffective_count INTEGER NOT NULL, distinct_games_json TEXT NOT NULL,
                PRIMARY KEY (engine_family, owner_class_token, field_token, edit_scope, has_paired_sibling));
            INSERT OR IGNORE INTO feedback_metadata VALUES ('installation_salt', $salt);
            """);
        command.Parameters.AddWithValue("$salt", RandomNumberGenerator.GetBytes(32));
        command.ExecuteNonQuery();
    }

    static byte[] ReadSalt(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = CreateCommand(connection, transaction,
            "SELECT value FROM feedback_metadata WHERE key='installation_salt'");
        return command.ExecuteScalar() is byte[] { Length: 32 } salt
            ? salt : throw new InvalidOperationException("feedback_installation_salt_invalid");
    }

    static FeedbackRow? ReadExact(SqliteConnection connection, SqliteTransaction transaction, ExactKey exact)
    {
        using var command = CreateCommand(connection, transaction, """
            SELECT game_hash_short, engine_family, owner_class_token, field_token, edit_scope,
                has_paired_sibling, sub_genre, storage_kind, verdict, reason_code, updated_at, stable_game_identity
            FROM effectiveness_feedback
            WHERE game_hash_short=$game AND engine_family=$engine AND owner_class_token=$owner
                AND field_token=$field AND edit_scope=$scope
            """);
        BindExact(command, exact);
        using var result = command.ExecuteReader();
        return result.Read() ? ReadRow(result) : null;
    }

    static FeedbackRow? ReadRow(SqliteDataReader row)
    {
        for (int i = 0; i < 12; i++)
            if (row.IsDBNull(i)) return null;
        return new(row.GetString(0), new(row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
                row.GetInt64(5) == 1), row.GetString(6), row.GetString(7), ParseVerdict(row.GetString(8)),
                row.GetString(9), row.GetString(10), row.GetInt64(11) == 1);
    }

    static void DeleteExact(SqliteConnection connection, SqliteTransaction transaction, ExactKey exact)
    {
        using var command = CreateCommand(connection, transaction, """
            DELETE FROM effectiveness_feedback
            WHERE game_hash_short=$game AND engine_family=$engine AND owner_class_token=$owner
                AND field_token=$field AND edit_scope=$scope
            """);
        BindExact(command, exact);
        command.ExecuteNonQuery();
    }

    static void WriteExact(SqliteConnection connection, SqliteTransaction transaction, string game, NormalizedKey key,
        EffectivenessVerdict verdict, string reason)
    {
        using var command = CreateCommand(connection, transaction, """
            INSERT INTO effectiveness_feedback VALUES
                ($game, $engine, $owner, $field, $scope, $paired, $genre, $storage, $verdict, $reason, $time, $stable)
            ON CONFLICT (game_hash_short, engine_family, owner_class_token, field_token, edit_scope) DO UPDATE SET
                has_paired_sibling=excluded.has_paired_sibling, sub_genre=excluded.sub_genre,
                storage_kind=excluded.storage_kind, verdict=excluded.verdict, reason_code=excluded.reason_code,
                updated_at=excluded.updated_at, stable_game_identity=excluded.stable_game_identity
            """);
        BindExact(command, new(game, key.Structure));
        command.Parameters.AddWithValue("$paired", key.Structure.Paired);
        command.Parameters.AddWithValue("$genre", key.SubGenre);
        command.Parameters.AddWithValue("$storage", key.StorageKind);
        command.Parameters.AddWithValue("$verdict", FormatVerdict(verdict));
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$stable", key.StableGameIdentity);
        command.ExecuteNonQuery();
    }

    static void UpdateStructure(SqliteConnection connection, SqliteTransaction transaction, StructureKey key)
    {
        using var command = CreateCommand(connection, transaction, """
            DELETE FROM effectiveness_structure
            WHERE engine_family=$engine AND owner_class_token=$owner AND field_token=$field
                AND edit_scope=$scope AND has_paired_sibling=$paired;
            INSERT INTO effectiveness_structure
            SELECT $engine, $owner, $field, $scope, $paired,
                sum(verdict='effective'), sum(verdict='ineffective'), json_group_array(game_hash_short)
            FROM (SELECT game_hash_short, verdict FROM effectiveness_feedback
                WHERE engine_family=$engine AND owner_class_token=$owner AND field_token=$field
                    AND edit_scope=$scope AND has_paired_sibling=$paired AND stable_game_identity=1
                ORDER BY game_hash_short)
            HAVING count(*) > 0;
            """);
        BindStructure(command, key);
        command.Parameters.AddWithValue("$paired", key.Paired);
        command.ExecuteNonQuery();
    }

    static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    static void BindStructure(SqliteCommand command, StructureKey structure)
    {
        command.Parameters.AddWithValue("$engine", structure.Engine);
        command.Parameters.AddWithValue("$owner", structure.Owner);
        command.Parameters.AddWithValue("$field", structure.Field);
        command.Parameters.AddWithValue("$scope", structure.Scope);
    }

    static void BindExact(SqliteCommand command, ExactKey exact)
    {
        BindStructure(command, exact.Structure);
        command.Parameters.AddWithValue("$game", exact.Game);
    }

    static string Pseudonym(byte[] salt, NormalizedKey key) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(salt, Encoding.UTF8.GetBytes(
            (key.StableGameIdentity ? "stable|" : "local|") + key.GameKey)).AsSpan(0, 16));

    static NormalizedKey? Normalize(EffectivenessFeedbackKey key)
    {
        if (key.GameKey is not { Length: > 0 and <= 1024 } || string.IsNullOrWhiteSpace(key.GameKey)
            || key.GameKey.Any(char.IsControl)) return null;
        string owner = L0PriorStore.RankingToken(key.OwnerClassToken);
        string field = L0PriorStore.RankingToken(key.FieldToken);
        if (!IsSymbol(owner) || !IsSymbol(field)) return null;
        string engine = L0PriorStore.RankingToken(key.EngineFamily) switch
        {
            "godot3" or "godot4" => "godot",
            "unreal4" or "unreal5" or "ue4" or "ue5" => "unreal",
            var value when Engines.Contains(value) => value,
            _ => "unknown"
        };
        string genre = L0PriorStore.RankingToken(key.SubGenre);
        string storage = L0PriorStore.RankingToken(key.StorageKind);
        string scope = L0PriorStore.RankingToken(key.EditScope) switch
        {
            "直接成员" or "当前值" => "direct",
            "来源值" or "源头属性" => "source",
            "基础及总计" => "base_and_total",
            "只改总计" => "total_only",
            "配置(高级)" => "config",
            "探索试改" or "原始值" => "exploration",
            "游戏开关" => "game_switch",
            var value when Scopes.Contains(value) => value,
            _ => "unknown"
        };
        return new(key.GameKey.Trim().ToLowerInvariant(), new(engine, owner, field, scope, key.HasPairedSibling),
            Genres.Contains(genre) ? genre : "unknown", StorageKinds.Contains(storage) ? storage : "unknown",
            key.StableGameIdentity);
    }

    static bool IsSymbol(string value) => value.Length is > 0 and <= 64
        && value[0] is >= 'a' and <= 'z' or '_'
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')
        && value.Any(char.IsAsciiLetterLower)
        && !value.StartsWith("0x", StringComparison.Ordinal)
        && !(value.Length >= 12 && value.All(char.IsAsciiHexDigitLower))
        && !(value.StartsWith("pid_", StringComparison.Ordinal) && value.AsSpan(4).IndexOfAnyExceptInRange('0', '9') < 0)
        && !(value.StartsWith("pid", StringComparison.Ordinal) && value.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0);

    static string FormatVerdict(EffectivenessVerdict verdict) =>
        verdict == EffectivenessVerdict.Effective ? "effective" : "ineffective";

    static EffectivenessVerdict ParseVerdict(string text) => text switch
    {
        "effective" => EffectivenessVerdict.Effective,
        "ineffective" => EffectivenessVerdict.Ineffective,
        _ => EffectivenessVerdict.None
    };

    readonly record struct StructureKey(string Engine, string Owner, string Field, string Scope, bool Paired);

    readonly record struct ExactKey(string Game, string Engine, string Owner, string Field, string Scope)
    {
        public ExactKey(string game, StructureKey structure)
            : this(game, structure.Engine, structure.Owner, structure.Field, structure.Scope) { }

        public StructureKey Structure => new(Engine, Owner, Field, Scope, false);
    }

    sealed record NormalizedKey(string GameKey, StructureKey Structure, string SubGenre, string StorageKind,
        bool StableGameIdentity);

    sealed record FeedbackRow(string Game, StructureKey Structure, string SubGenre, string StorageKind,
        EffectivenessVerdict Verdict, string Reason, string RecordedAt, bool StableGameIdentity)
    {
        public bool IsValid => Game.Length == 32 && Game.All(char.IsAsciiHexDigitLower)
            && Engines.Contains(Structure.Engine) && IsSymbol(Structure.Owner) && IsSymbol(Structure.Field)
            && Scopes.Contains(Structure.Scope) && Genres.Contains(SubGenre) && StorageKinds.Contains(StorageKind)
            && Verdict != EffectivenessVerdict.None && Reasons.Contains(Reason)
            && DateTimeOffset.TryParseExact(RecordedAt, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    sealed class SharedState(string path)
    {
        public string Path { get; } = path;
        public object Gate { get; } = new();
        public FeedbackSnapshot? Snapshot;
    }

    sealed class FeedbackSnapshot
    {
        public static FeedbackSnapshot Empty { get; } = new([], []);
        readonly byte[] salt;
        public IReadOnlyList<FeedbackRow> Rows { get; }
        readonly Dictionary<ExactKey, EffectivenessVerdict> exact;
        readonly Dictionary<StructureKey, (int Effective, int Ineffective)> groups;

        public FeedbackSnapshot(byte[] salt, IReadOnlyList<FeedbackRow> rows)
        {
            this.salt = salt;
            Rows = rows;
            exact = new Dictionary<ExactKey, EffectivenessVerdict>(rows.Count);
            foreach (var row in rows)
                exact.TryAdd(new ExactKey(row.Game, row.Structure), row.Verdict);
            groups = rows
                .Where(row => row.StableGameIdentity).GroupBy(row => row.Structure)
                .ToDictionary(group => group.Key, group =>
                    (group.Count(row => row.Verdict == EffectivenessVerdict.Effective),
                        group.Count(row => row.Verdict == EffectivenessVerdict.Ineffective)));
        }

        public EffectivenessFeedbackAdvice GetAdvice(NormalizedKey key)
        {
            if (salt.Length == 0) return NoAdvice;
            string game = Pseudonym(salt, key);
            if (exact.TryGetValue(new(game, key.Structure), out var known))
                return new(known, known == EffectivenessVerdict.Effective ? 45 : -45);

            if (key.Structure.Owner == "unknown" || !groups.TryGetValue(key.Structure, out var group))
                return NoAdvice;
            int total = group.Effective + group.Ineffective;
            int sign = Math.Sign(group.Effective - group.Ineffective);
            int weight = total == 1 ? 3 : Math.Max(group.Effective, group.Ineffective) * 5L >= total * 4L ? 12 : 0;
            return new(EffectivenessVerdict.None, sign * weight, total);
        }
    }
}
