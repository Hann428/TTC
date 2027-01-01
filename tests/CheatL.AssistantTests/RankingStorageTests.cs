using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using Microsoft.Data.Sqlite;

static class RankingStorageTests
{
    public static void Run(Action<bool, string> check)
    {
        string path = Path.Combine(Path.GetTempPath(), $"CheatL-RankingStorage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        try
        {
            CheckSnapshots(check, path);
            CheckStrategyExtension(check, path);
            CheckFeedback(check, path);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(path)) File.Delete(file);
            Directory.Delete(path);
        }
        CheckRealCatalogs(check);
        CheckRealV31(check);
    }

    static void CheckSnapshots(Action<bool, string> check, string root)
    {
        string catalog = Path.Combine(root, "fresh generation.sqlite");
        string incoming = Path.Combine(root, "completed.sqlite");
        var store = new L0PriorStore(catalog);
        check(store.GetRankingSnapshot() is { Status: L0PriorStatus.Unavailable, Reason: "catalog_missing" }
            && !File.Exists(catalog), "ranking snapshot starts unavailable without creating a catalog");
        CreateFixture(incoming, wrongTopologyColumns: true);
        File.Move(incoming, catalog);
        var snapshot = store.RefreshRankingSnapshot();
        check(snapshot.Status == L0PriorStatus.Available && snapshot.Extensions.Count == 4
            && !snapshot.Extensions.Contains("prior_engine_topology")
            && snapshot.MatchTopology("godot", "weapon") is null
            && snapshot.StoragePatterns is [{ FidelityTier: "runtime_paired", ScoreDelta: 25 }],
            "a completed generation is detected and a wrong-column table disables only that extension");
        check(ReferenceEquals(store.GetRankingSnapshot(), snapshot)
            && ReferenceEquals(store.RefreshRankingSnapshot(), snapshot),
            "identical generation reuses the same immutable lookup snapshot");
        check(snapshot.MatchComponent("GODOT", "Ｍｏｖｅｒ", "Speed") is { ZhLabel: "移动速度", Confidence: 0.95 }
            && snapshot.MatchComponent("godot", "weapon", "speed") is { ZhLabel: "攻击速度" }
            && snapshot.MatchComponent("godot", "animationplayer", "speed") is { ConceptId: "", RoleTier: "noise" }
            && snapshot.MatchComponent("godot", "spawner", "speed") is { ZhLabel: "游戏引擎速度" }
            && snapshot.MatchComponent("unreal", "spawner", "speed") is { ZhLabel: "刷怪速度" }
            && snapshot.MatchComponent("unreal", "unlisted", "speed") is { ZhLabel: "全引擎速度" },
            "component semantics obey all four precedence tiers, including an empty noise concept");
        check(snapshot.Fingerprints is [{ SubGenre: "roguelite_combat", Token: "health", TokenKind: "field" }]
            && snapshot.GenrePriority("roguelite_combat", "M-0003") is { PriorityRank: 1, TypicalMax: null }
            && snapshot.LegacyPattern("godot", "roguelite_combat", "M-0003") is { GenreHint: "unknown", MaterialCount: 3 }
            && snapshot.LegacySymbol("godot", "speed") is { ConceptId: "M-0124" },
            "new fingerprint and genre hints coexist with old concept and symbol indexes");
        CreateFixture(incoming, wrongTopologyColumns: false);
        File.SetLastWriteTimeUtc(incoming, DateTime.UtcNow.AddSeconds(3));
        File.Move(incoming, catalog, overwrite: true);
        var replacement = store.RefreshRankingSnapshot();
        check(!ReferenceEquals(snapshot, replacement) && snapshot.MatchTopology("godot", "weapon") is null
            && replacement.Extensions.Count == 5
            && replacement.ModificationStrategies.Count == 0
            && replacement.MatchTopology("godot", "weapon") is { RoleKind: "weapon_ability", DrillDepthHint: 2 }
            && replacement.MatchTopology("unreal", "weapon") is { PriorityBoost: 8 }
            && replacement.MatchTopology("godot", "animationplayer") is { IsNoise: true },
            "atomic replacement publishes topology and preserves readers of the previous snapshot");
        File.WriteAllBytes(catalog + "-wal", []);
        check(store.RefreshRankingSnapshot() is { Status: L0PriorStatus.Unavailable, Reason: "catalog_has_active_sidecar" }
            && replacement.MatchTopology("godot", "weapon") is not null,
            "sidecar on a purported finished replacement fails closed without mutating prior readers");
        File.Delete(catalog + "-wal");
        check(store.RefreshRankingSnapshot().Extensions.Count == 5, "sidecar-free generation recovers without restart");
        File.Move(catalog, incoming);
        check(ReferenceEquals(store.GetRankingSnapshot(), store.GetRankingSnapshot())
            && store.GetRankingSnapshot().MatchComponent("godot", "weapon", "speed") is not null,
            "hot ranking getter and lookups never reopen the cached catalog");
    }

    static void CheckStrategyExtension(Action<bool, string> check, string root)
    {
        string catalog = Path.Combine(root, "strategy extension.sqlite");
        CreateFixture(catalog, wrongTopologyColumns: false);
        using (var connection = Open(catalog))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE prior_modification_strategies(engine_family TEXT, priority_weight REAL)";
            command.ExecuteNonQuery();
        }
        var malformed = new L0PriorStore(catalog).GetRankingSnapshot();
        check(malformed.Status == L0PriorStatus.Available && malformed.Extensions.Count == 5
            && !malformed.Extensions.Contains("prior_modification_strategies")
            && malformed.ModificationStrategies.Count == 0
            && malformed.MatchComponent("godot", "mover", "speed") is { ZhLabel: "移动速度" },
            "wrong-column strategy extension leaves all v3.1 ranking tables available");

        var first = new L0ModificationStrategy("*", "*", "global_time_scale", "engine_time_dilation",
            "worldsettings", "timedilation|timescale*", "float", "scale", 100, 0, "时间倍率候选");
        var second = first with { EngineFamily = "godot", SubGenre = "general",
            TargetTokenPattern = "*" + new string('a', 79), TargetTypeHint = "*", ActionHint = "set_one",
            PriorityWeight = 0, MaterialCount = 3, NoteZh = new string('验', 120) };
        using (var connection = Open(catalog))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DROP TABLE prior_modification_strategies;
                CREATE TABLE prior_modification_strategies(
                    engine_family TEXT NOT NULL, sub_genre TEXT NOT NULL, trigger_pattern TEXT NOT NULL,
                    strategy_kind TEXT NOT NULL, target_root_hint TEXT NOT NULL, target_token_pattern TEXT NOT NULL,
                    target_type_hint TEXT NOT NULL, action_hint TEXT NOT NULL, priority_weight REAL NOT NULL,
                    material_count INTEGER NOT NULL, note_zh TEXT NOT NULL);
                """;
            command.ExecuteNonQuery();
            Insert(second);
            Insert(first);
            Insert(first with { EngineFamily = "remote/engine" });
            Insert(first with { SubGenre = "RPG" });
            Insert(first with { TriggerPattern = "bad/trigger" });
            Insert(first with { StrategyKind = "bad;strategy" });
            Insert(first with { TargetRootHint = "" });
            Insert(first with { TargetTokenPattern = "node/field*" });
            Insert(first with { TargetTokenPattern = "timedilation||timescale" });
            Insert(first with { TargetTokenPattern = "|timescale" });
            Insert(first with { TargetTokenPattern = second.TargetTokenPattern + "a" });
            Insert(first with { TargetTypeHint = "unsupported" });
            Insert(first with { ActionHint = "unsupported" });
            Insert(first with { PriorityWeight = 101 });
            Insert(first with { PriorityWeight = -1 });
            Insert(first with { MaterialCount = -1 });
            Insert(first with { NoteZh = "含控制符\n" });
            Insert(first with { NoteZh = second.NoteZh + "验" });
            command.Parameters.Clear();
            command.CommandText = """
                INSERT INTO prior_modification_strategies VALUES
                  ('*','*','global_time_scale','engine_time_dilation','worldsettings','timescale*','float','scale','invalid',1,'非法权重'),
                  ('*','*','global_time_scale','engine_time_dilation','worldsettings','timescale*','float','scale',10,0.5,'非法计数')
                """;
            command.ExecuteNonQuery();

            void Insert(L0ModificationStrategy row)
            {
                command.Parameters.Clear();
                command.CommandText = """
                    INSERT INTO prior_modification_strategies VALUES
                      ($engine,$genre,$trigger,$strategy,$root,$token,$type,$action,$priority,$count,$note)
                    """;
                command.Parameters.AddWithValue("$engine", row.EngineFamily);
                command.Parameters.AddWithValue("$genre", row.SubGenre);
                command.Parameters.AddWithValue("$trigger", row.TriggerPattern);
                command.Parameters.AddWithValue("$strategy", row.StrategyKind);
                command.Parameters.AddWithValue("$root", row.TargetRootHint);
                command.Parameters.AddWithValue("$token", row.TargetTokenPattern);
                command.Parameters.AddWithValue("$type", row.TargetTypeHint);
                command.Parameters.AddWithValue("$action", row.ActionHint);
                command.Parameters.AddWithValue("$priority", row.PriorityWeight);
                command.Parameters.AddWithValue("$count", row.MaterialCount);
                command.Parameters.AddWithValue("$note", row.NoteZh);
                command.ExecuteNonQuery();
            }
        }

        string digest = Hash(catalog);
        var store = new L0PriorStore(catalog);
        var snapshot = store.GetRankingSnapshot();
        check(snapshot.Status == L0PriorStatus.Available && snapshot.Extensions.Count == 6
            && snapshot.Extensions.Contains("prior_modification_strategies")
            && snapshot.ModificationStrategies.SequenceEqual([first, second])
            && snapshot.ModificationStrategies is IList<L0ModificationStrategy> { IsReadOnly: true },
            "synthetic v3.2 snapshot validates every strategy field and exposes only immutable static hints in priority order");
        check(snapshot.Fingerprints.Count == 1 && snapshot.StoragePatterns.Count == 1
            && snapshot.MatchTopology("godot", "weapon") is { DrillDepthHint: 2 }
            && snapshot.LegacySymbol("godot", "speed") is { ConceptId: "M-0124" }
            && ReferenceEquals(snapshot, store.RefreshRankingSnapshot())
            && Hash(catalog) == digest && !new[] { "-wal", "-shm", "-journal" }.Any(suffix => File.Exists(catalog + suffix)),
            "synthetic v3.2 retains existing ranking data and its readonly catalog stays byte-identical");
    }

    static void CreateFixture(string path, bool wrongTopologyColumns)
    {
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE build_metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO build_metadata VALUES ('schema_version','cheatl.l0_prior/1'), ('evidence_tier','static_only'),
                ('training_approved','0'), ('extensions_version','cheatl.l0_prior_ext/1');
            CREATE TABLE prior_engine_concept_patterns(engine_family,genre_hint,concept_id,sample_count,material_count);
            INSERT INTO prior_engine_concept_patterns VALUES ('godot','unknown','M-0003',7,3);
            CREATE TABLE prior_symbol_clues(engine_family,symbol_token,concept_id,hit_count,material_count);
            INSERT INTO prior_symbol_clues VALUES ('godot','speed','M-0124',5,2);
            CREATE TABLE prior_genre_concept_priority(sub_genre,concept_id,priority_rank,weight,typical_unit,
                typical_min,typical_max,sample_count,material_count);
            INSERT INTO prior_genre_concept_priority VALUES ('roguelite_combat','M-0003',1,100,'',0,NULL,7,3);
            CREATE TABLE prior_genre_fingerprints(sub_genre,token,token_kind,weight,material_count);
            INSERT INTO prior_genre_fingerprints VALUES ('roguelite_combat','health','field',3.5,3),
                ('wrong','evaded/path','field',3.0,3);
            CREATE TABLE prior_component_field_semantics(engine_family,owner_class_token,field_token,concept_id,zh_label,
                role_tier,confidence,hit_count,material_count);
            INSERT INTO prior_component_field_semantics VALUES
                ('godot','mover','speed','M-0124','移动速度','core',0.95,10,3),
                ('godot','weapon','speed','M-0012','攻击速度','primary',0.95,10,3),
                ('godot','animationplayer','speed','','动画速度','noise',0.6,10,3),
                ('godot','*','speed','M-0124','游戏引擎速度','primary',0.8,10,3),
                ('*','spawner','speed','M-0167','刷怪速度','secondary',0.6,10,3),
                ('*','*','speed','M-0124','全引擎速度','primary',0.8,10,3);
            CREATE TABLE prior_storage_patterns(engine_family,pattern_id,live_pattern,superseded_base_pattern,
                fidelity_tier,score_delta,note_zh);
            INSERT INTO prior_storage_patterns VALUES
                ('godot','paired','_modified*|*(baseandtotal)','base*','runtime_paired',25,'实时配对');
            """;
        command.ExecuteNonQuery();
        command.CommandText = wrongTopologyColumns ? "CREATE TABLE prior_engine_topology(engine_family,node_token)"
            : """
            CREATE TABLE prior_engine_topology(engine_family,node_token,role_kind,drill_depth_hint,priority_boost,
                is_noise,is_combat_entity,material_count);
            INSERT INTO prior_engine_topology VALUES ('godot','weapon','weapon_ability',2,18,0,0,3),
                ('*','weapon','weapon_ability',1,8,0,0,3), ('*','animationplayer','utility_noise',0,-15,1,0,3);
            """;
        command.ExecuteNonQuery();
    }

    static void CheckFeedback(Action<bool, string> check, string root)
    {
        string path = Path.Combine(root, "effects.sqlite");
        var store = new EffectivenessFeedbackStore(path);
        var alpha = new EffectivenessFeedbackKey("steam:111", "godot4", "action_combat", "Weapon", "Speed",
            "基础及总计", "runtime_paired", true);
        var beta = alpha with { GameKey = "steam:222" };
        var fresh = alpha with { GameKey = "steam:333" };
        var local = alpha with { GameKey = @"C:\Users\Temp\SecretGame.exe", StableGameIdentity = false };
        check(store.GetAdvice(alpha) is { Verdict: EffectivenessVerdict.None, ScoreAdjustment: 0 }
            && !File.Exists(path), "reading feedback on a clean install is empty and does not create a database");
        check(store.Toggle(alpha, EffectivenessVerdict.Ineffective, "no_effect").Verdict == EffectivenessVerdict.Ineffective
            && store.GetAdvice(beta) is { Verdict: EffectivenessVerdict.None, DistinctOtherGames: 1, ScoreAdjustment: -3 }
            && store.GetAdvice(beta with { HasPairedSibling = false }).ScoreAdjustment == 0,
            "exact no-effect mark and light structure-based downgrade require matching paired storage");
        check(store.GetAdvice(local) is { Verdict: EffectivenessVerdict.None, ScoreAdjustment: -3 }
            && store.Toggle(local, EffectivenessVerdict.Ineffective).Verdict == EffectivenessVerdict.Ineffective
            && store.GetAdvice(beta).DistinctOtherGames == 1,
            "unknown game can receive structural advice and keep an exact mark without casting a cross-game vote");
        check(store.Toggle(beta, EffectivenessVerdict.Ineffective).Verdict == EffectivenessVerdict.Ineffective
            && store.GetAdvice(fresh) is { DistinctOtherGames: 2, ScoreAdjustment: -12 },
            "two distinct consistent game identities produce the stronger structural weight");
        var afterNewBuild = alpha with { EngineFamily = "godot", SubGenre = "roguelite_combat" };
        check(store.GetAdvice(afterNewBuild).Verdict == EffectivenessVerdict.Ineffective
            && store.Toggle(afterNewBuild, EffectivenessVerdict.Effective).Verdict == EffectivenessVerdict.Effective
            && store.GetAdvice(fresh) is { DistinctOtherGames: 2, ScoreAdjustment: 0 },
            "same game across builds is one upserted vote and opposing votes cancel");
        var reopened = new EffectivenessFeedbackStore(path);
        reopened.Reload();
        check(reopened.GetAdvice(afterNewBuild).Verdict == EffectivenessVerdict.Effective
            && reopened.Toggle(afterNewBuild, EffectivenessVerdict.Effective).Verdict == EffectivenessVerdict.None
            && store.GetAdvice(fresh) is { DistinctOtherGames: 1, ScoreAdjustment: -3 },
            "persisted exact feedback can be reloaded and revoked across store instances");
        using (var connection = Open(path))
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT effective_count, ineffective_count, distinct_games_json FROM effectiveness_structure";
            using var row = query.ExecuteReader();
            check(row.Read() && row.GetInt64(0) == 0 && row.GetInt64(1) == 1
                && JsonDocument.Parse(row.GetString(2)).RootElement.GetArrayLength() == 1 && !row.Read(),
                "transactional SQLite aggregate counts and pseudonym list reflect the revoked exact vote");
        }
        check(!store.CanRecord(beta with { OwnerClassToken = @"C:\Users\Private\weapon.gd" })
            && !store.CanRecord(beta with { FieldToken = "0xfeeddeed" })
            && !store.CanRecord(beta with { FieldToken = "PID_4321" })
            && store.Toggle(beta with { FieldToken = "4900" }, EffectivenessVerdict.Effective).Verdict == EffectivenessVerdict.None,
            "paths, address-shaped tokens and PID-shaped tokens are not admissible feedback symbols");
        store.Toggle(fresh with { StorageKind = @"\127.0.0.1\a", SubGenre = @"C:\Private\contract" },
            EffectivenessVerdict.Effective, "raw PID 8400 and address 0xc001");
        using var stream = new MemoryStream();
        string moved = path + ".moved";
        File.Move(path, moved);
        int exported = store.Export(stream);
        string json = Encoding.UTF8.GetString(stream.ToArray());
        string[] allowed = ["schema", "recorded_at", "engine_family", "sub_genre", "owner_class_token", "field_token",
            "edit_scope", "has_paired_sibling", "storage_kind", "verdict", "reason_code", "game_hash_short"];
        string[] lines = json.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        check(exported == 2 && lines.Length == 2 && lines.All(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.EnumerateObject().Select(field => field.Name).SequenceEqual(allowed)
                    && document.RootElement.GetProperty("schema").GetString() == "cheatl.effectiveness_feedback/1"
                    && document.RootElement.GetProperty("game_hash_short").GetString() is { Length: 32 };
            }) && !json.Contains("SecretGame") && !json.Contains("steam:") && !json.Contains("127.0.0.1")
            && !json.Contains("Private") && !json.Contains("PID") && !json.Contains("0xc001")
            && !Encoding.UTF8.GetString(File.ReadAllBytes(moved)).Contains("SecretGame")
            && store.GetAdvice(fresh).Verdict == EffectivenessVerdict.Effective && !File.Exists(path),
            "JSONL uses the whitelist, omits unstable identities and reads cached pseudonymous rows without SQLite I/O");
    }

    static void CheckRealCatalogs(Action<bool, string> check)
    {
        string? v21 = Environment.GetEnvironmentVariable("CHEATL_L0_TEST_PATH");
        if (!string.IsNullOrEmpty(v21))
        {
            var snapshot = new L0PriorStore(v21).GetRankingSnapshot();
            check(snapshot.Status == L0PriorStatus.Available && snapshot.Extensions.Count == 0
                && snapshot.LegacySymbol("unreal", "playerspeed_f") is not null
                && snapshot.LegacyPattern("godot", "unknown", "M-0003") is not null,
                "real L0 v2.1 has no extensions and exposes its legacy symbol and engine indexes");
        }
        string? v3 = Environment.GetEnvironmentVariable("CHEATL_L0_V3_TEST_PATH");
        if (string.IsNullOrEmpty(v3)) return;
        string hash = Hash(v3);
        var store = new L0PriorStore(v3);
        long start = Stopwatch.GetTimestamp();
        var real = store.GetRankingSnapshot();
        double cold = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        check(real.Status == L0PriorStatus.Available && real.Extensions.Count == 5
            && real.Fingerprints.Count == 124 && real.StoragePatterns.Count == 12
            && real.MatchComponent("godot", "mover", "speed") is { ZhLabel: "移动速度" }
            && real.MatchComponent("godot", "weapon", "speed") is { ZhLabel: "攻击速度" }
            && real.MatchComponent("godot", "spawner", "speed") is { ZhLabel: "刷怪速度" }
            && real.MatchComponent("godot", "animationplayer", "speed") is { ZhLabel: "动画速度", RoleTier: "noise" }
            && real.MatchTopology("godot", "weapon") is { DrillDepthHint: 2 }
            && real.GenrePriority("roguelite_combat", "M-0232") is { PriorityRank: 1 }
            && Hash(v3) == hash && !new[] { "-wal", "-shm", "-journal" }.Any(suffix => File.Exists(v3 + suffix)),
            "real L0 v3 loads all five extensions and representative owner-specific semantics without mutations");
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 1000; i++)
            _ = store.GetRankingSnapshot().MatchComponent("godot", "weapon", "speed");
        double warm = Stopwatch.GetElapsedTime(start).TotalMilliseconds / 1000;
        Console.WriteLine(FormattableString.Invariant($"L0 v3 snapshot: cold {cold:F3} ms; warm average {warm:F5} ms over 1000 indexed lookups"));
    }

    static void CheckRealV31(Action<bool, string> check)
    {
        string? path = Environment.GetEnvironmentVariable("CHEATL_L0_V31_TEST_PATH");
        if (string.IsNullOrEmpty(path)) return;

        const string frozenSha = "608C5A570DF7612672D0565795C5EB2D6001ED0372EFB5B070715461F33A65BD";
        string[] sidecars = ["-wal", "-shm", "-journal"];
        check(Hash(path) == frozenSha && !sidecars.Any(suffix => File.Exists(path + suffix)),
            "real L0 v3.1 starts at the pinned digest without SQLite sidecars");

        var store = new L0PriorStore(path);
        var snapshot = store.GetRankingSnapshot();
        check(snapshot.Status == L0PriorStatus.Available && snapshot.Extensions.SetEquals([
                "prior_genre_concept_priority", "prior_genre_fingerprints", "prior_component_field_semantics",
                "prior_engine_topology", "prior_storage_patterns"])
            && snapshot.Fingerprints.Count == 304 && snapshot.StoragePatterns.Count == 12
            && snapshot.ModificationStrategies.Count == 0,
            "real L0 v3.1 loads five extensions with all 304 fingerprints and 12 storage patterns");
        check(snapshot.MatchComponent("godot", "mover", "speed") is { EngineFamily: "*", ZhLabel: "移动速度", RoleTier: "core" }
            && snapshot.MatchComponent("godot", "weapon", "speed") is { EngineFamily: "*", ZhLabel: "攻击速度", RoleTier: "primary" }
            && snapshot.MatchComponent("godot", "animationplayer", "speed") is { EngineFamily: "*", RoleTier: "noise" }
            && snapshot.MatchComponent("godot", "other", "modifieddefense") is { EngineFamily: "godot", OwnerClassToken: "*" }
            && snapshot.MatchComponent("other", "other", "health") is { EngineFamily: "*", OwnerClassToken: "*", RoleTier: "core" },
            "real L0 v3.1 preserves engine and owner wildcard semantics with distinct ranking roles");
        check(snapshot.MatchTopology("godot", "weapon") is { EngineFamily: "*", RoleKind: "weapon_ability", DrillDepthHint: 2 }
            && snapshot.MatchTopology("godot", "animationplayer") is { EngineFamily: "godot", IsNoise: true, PriorityBoost: -30 }
            && snapshot.MatchTopology("lua", "inventory") is { EngineFamily: "lua", RoleKind: "player_component", DrillDepthHint: 1 }
            && snapshot.MatchTopology("godot", "inventory") is { EngineFamily: "*", RoleKind: "economy_inventory", DrillDepthHint: 2 },
            "real L0 v3.1 differentiates engine-specific topology from shared fallbacks");

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(Path.GetFullPath(path)).AbsoluteUri + "?mode=ro&immutable=1",
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT engine_family, owner_class_token, field_token, zh_label
            FROM prior_component_field_semantics
            """;
        int semanticsMatched = 0;
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var labels = new HashSet<string>(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                string engine = rows.GetString(0), owner = rows.GetString(1), token = rows.GetString(2), label = rows.GetString(3);
                if (snapshot.MatchComponent(engine, owner, token) is { } match && match.EngineFamily == engine
                    && match.OwnerClassToken == owner && match.FieldToken == token && match.ZhLabel == label)
                {
                    semanticsMatched++;
                    tokens.Add(token);
                    labels.Add(label);
                }
            }
        check(semanticsMatched == 1148 && tokens.Count == 1071 && labels.Count == 1073,
            $"real L0 v3.1 runtime resolves {semanticsMatched} semantic rows, {tokens.Count} distinct field tokens and {labels.Count} labels");

        command.CommandText = "SELECT engine_family, node_token, role_kind, drill_depth_hint, priority_boost FROM prior_engine_topology";
        int topologyMatched = 0;
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                string engine = rows.GetString(0), node = rows.GetString(1);
                if (snapshot.MatchTopology(engine, node) is { } match && match.EngineFamily == engine
                    && match.NodeToken == node && match.RoleKind == rows.GetString(2)
                    && match.DrillDepthHint == rows.GetInt32(3) && match.PriorityBoost == rows.GetDouble(4))
                    topologyMatched++;
            }
        check(topologyMatched == 195, $"real L0 v3.1 runtime resolves {topologyMatched} topology rows exactly");
        check(ReferenceEquals(snapshot, store.RefreshRankingSnapshot())
            && Hash(path) == frozenSha && !sidecars.Any(suffix => File.Exists(path + suffix)),
            "real L0 v3.1 hot snapshot remains reusable and the original catalog stays byte-identical");
    }

    static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    static string Hash(string path)
    {
        using var source = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(source));
    }
}
