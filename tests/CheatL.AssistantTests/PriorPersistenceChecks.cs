using System.Security.Cryptography;
using System.Text.Json;
using CheatL.Assistant;
using Microsoft.Data.Sqlite;

namespace CheatL.AssistantTests;

internal static class PriorPersistenceChecks
{
    static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    static SqliteConnection OpenReadOnly(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(path).AbsoluteUri + "?mode=ro&immutable=1", Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    static void CheckReceipt(string path, JsonElement receipt, Action<bool, string> check)
    {
        var hash = receipt.GetProperty("output_sha256").GetProperty(Path.GetFileName(path)).GetString();
        check(string.Equals(hash, Digest(path), StringComparison.OrdinalIgnoreCase), $"digest {Path.GetFileName(path)}");
        using var db = OpenReadOnly(path);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        var tables = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) tables.Add(reader.GetString(0));
        check(tables.Count == (Path.GetFileName(path) == "l0-prior.sqlite" ? 19 : 4), "physical table inventory");
        foreach (var table in tables)
        {
            if (table.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) throw new InvalidDataException();
            command.CommandText = $"SELECT COUNT(*) FROM main.{table}";
            long count = (long)command.ExecuteScalar()!;
            check(receipt.GetProperty("rows").GetProperty(table).GetInt64() == count, $"physical {table} {count}");
        }
    }

    static void CheckVocabulary(SqliteConnection db, L0PriorStore store, L0RankingSnapshot snap,
        L0NativeStructMatcher native, Action<bool, string> check)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT engine_family,symbol_token,concept_id,hit_count,material_count FROM prior_symbol_clues " +
            "WHERE engine_family NOT IN ('unknown','unresolved') AND concept_id <> 'unresolved'";
        var symbols = new List<(string Engine, string Token, string Concept, long Hits, long Materials)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) symbols.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4)));
        foreach (var group in symbols.GroupBy(x => x.Engine))
        foreach (var batch in group.Chunk(40))
        {
            var direct = store.Query(group.Key, "unknown", batch.Select(x => x.Token.ToUpperInvariant()).ToArray(),
                maxPatterns: 0, maxSymbolClues: 40).SymbolClues.ToDictionary(x => x.SymbolToken);
            foreach (var x in batch)
            {
                var s = snap.LegacySymbol(group.Key, x.Token);
                if (s == null || s.ConceptId != x.Concept || s.HitCount != x.Hits || s.MaterialCount != x.Materials
                    || direct.GetValueOrDefault(x.Token.ToLowerInvariant()) != s) throw new InvalidDataException("symbol mismatch");
            }
        }
        int mixed = symbols.Count(x => x.Token.Any(char.IsAsciiLetterUpper));
        check(mixed > 0, $"both symbol readers {symbols.Count}, mixed-case {mixed}, missing 0");
        cmd.CommandText = "SELECT engine_family,owner_class_token,field_token,concept_id,zh_label,role_tier," +
            "confidence,hit_count,material_count,kind FROM prior_component_field_semantics";
        int n = 0;
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var row = new L0ComponentSemantics(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetString(4), r.GetString(5), r.GetDouble(6), r.GetInt64(7), r.GetInt64(8)) { Kind = r.GetString(9) };
                if (snap.MatchComponent(row.EngineFamily, row.OwnerClassToken, row.FieldToken) != row)
                    throw new InvalidDataException("component mismatch");
                n++;
            }
        check(n == snap.RankingRowCounts["prior_component_field_semantics"], $"component parity {n}");
        cmd.CommandText = "SELECT signature_token FROM prior_noise_signatures";
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (!native.IsKnownNoiseSignature(r.GetString(0))) throw new InvalidDataException("noise mismatch");
        check(native.NoiseSignatureCount > 0, "all noise signatures resolve");
        cmd.CommandText = "SELECT * FROM prior_storage_patterns ORDER BY engine_family,pattern_id";
        int storage = 0;
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (snap.StoragePatterns[storage++] != new L0StoragePattern(r.GetString(0), r.GetString(1), r.GetString(2),
                    r.GetString(3), r.GetString(4), r.GetDouble(5), r.GetString(6))) throw new InvalidDataException("storage mismatch");
        check(storage == snap.StoragePatterns.Count, $"storage parity {storage}");
    }

    public static void ReadSnapshot(string folder, Action<bool, string> check, bool requireV79 = false)
    {
        string l0 = Path.GetFullPath(Path.Combine(folder, "l0-prior.sqlite"));
        string di = Path.GetFullPath(Path.Combine(folder, "decision-index.sqlite"));
        var before = (Digest(l0), Digest(di));
        var store = new L0PriorStore(l0);
        var snap = store.GetRankingSnapshot();
        string version = snap.CatalogVersion ?? "";
        bool v79 = version == "v7.9";
        bool v81 = version == "v8.1";
        bool v82 = version == "v8.2";
        // v95 and v96 both fork v87 directly. Neither inherits v91-v94-only extensions.
        bool v96 = version == "v9.6";
        bool v95 = version == "v9.5";
        bool v94 = version == "v9.4";
        bool v93 = version == "v9.3" || v94;
        bool v92 = version == "v9.2" || v93;
        bool v91 = version == "v9.1" || v92;
        bool v90 = version == "v9.0" || v91;
        bool v89 = version == "v8.9" || v90;
        bool v88 = version == "v8.8" || v89;
        bool v87 = version == "v8.7" || v88 || v95 || v96;
        bool v86 = version == "v8.6" || v87;
        bool v85 = version == "v8.5" || v86;
        bool v84 = version == "v8.4" || v85;
        bool v83 = version == "v8.3" || v84;
        check(snap.Status == L0PriorStatus.Available && (v79 || (!requireV79 && (version == "v8.0" || v81 || v82 || v83))), version + " lexical contract");
        string release = version.Replace(".", "", StringComparison.Ordinal);
        check(snap.StoragePatterns.Count == (v79 ? 71 : 122) && snap.ModificationStrategies.Count == 5069, "storage and strategy totals");
        if (!v79)
        {
            using var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, $"l0-{release}-export-receipt.json")));
            CheckReceipt(l0, receipt.RootElement, check);
            CheckReceipt(di, receipt.RootElement, check);
            if (v82 || v83)
            {
                check(receipt.RootElement.GetProperty("schema").GetString() == $"cheatl.priors_{release}/1"
                    && !receipt.RootElement.GetProperty("training_approved").GetBoolean(), version + " offline contract");
                using var conn = OpenReadOnly(l0);
                using var query = conn.CreateCommand();
                query.CommandText = "SELECT sub_genre,concept_id,priority_rank FROM prior_genre_concept_priority";
                using var reader = query.ExecuteReader();
                var extensions = new HashSet<string>();
                int rows = 0;
                while (reader.Read())
                {
                    var concept = reader.GetString(1);
                    var item = snap.GenrePriority(reader.GetString(0), concept);
                    if (item == null || item.PriorityRank != reader.GetInt32(2))
                        throw new InvalidDataException("priority mismatch");
                    if (concept.StartsWith("EXT-", StringComparison.Ordinal)) extensions.Add(concept);
                    rows++;
                }
                if (v83)
                {
                    check(rows > 0 && extensions.SetEquals(["EXT-ACCURACY", "EXT-AFFINITY", "EXT-CLOCK-RATE", "EXT-COMBO", "EXT-DEFENSE", "EXT-DROP-RATE", "EXT-FIRE-RATE", "EXT-FOV", "EXT-GRAVITY", "EXT-HUNGER", "EXT-RECOIL", "EXT-STAT-EDIT", "EXT-STEALTH", "EXT-TURN-ENERGY"]),
                        $"{version} extension priorities {rows}/{rows}");
                    reader.Close();
                    if (v96)
                    {
                        var training = receipt.RootElement.GetProperty("public_training");
                        var panels = training.GetProperty("panel_hits").EnumerateObject().ToArray();
                        var folds = training.GetProperty("folds").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                        var axes = new HashSet<string> { "prompt","group","material","lexical_label","scenario_without_id" };
                        check(training.GetProperty("protected").GetInt32() == 8489 &&
                            training.GetProperty("protected_hits").GetInt32() == 0 &&
                            training.GetProperty("exam").GetInt32() == 476 &&
                            training.GetProperty("old27").GetInt32() == 27 &&
                            training.GetProperty("blind_prompts").GetInt32() == 364 &&
                            training.GetProperty("hits").EnumerateObject().All(h => h.Value.GetInt32() == 0) &&
                            panels.Select(p => p.Name).Distinct().Count() == 27 && panels.Any(p => p.Name == "heldout_exam") &&
                            panels.All(p => axes.SetEquals(p.Value.EnumerateObject().Select(a => a.Name)) &&
                                p.Value.EnumerateObject().All(a => a.Value.GetInt32() == 0)), "v96 exclusion evidence");
                        check(folds.Length == 5 && folds.Min() > 0 && folds.Sum() == training.GetProperty("groups").GetInt32()
                              && training.GetProperty("sources").EnumerateObject().Count() == 4, "v96 group folds");
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v96_parent_sha256'";
                        check((string)query.ExecuteScalar()! == "0b81198d075f1e63db0477a06684a2d55fd917e740be7dd06ba0799dbeda1500",
                            "v96 direct v87 parent");
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v96_public_vote_sha256'";
                        check((string)query.ExecuteScalar()! == training.GetProperty("rows_sha256").GetString(),
                            "v96 train-only vote digest");
                    }
                    if (v95)
                    {
                        var training = receipt.RootElement.GetProperty("public_training");
                        var panels = training.GetProperty("panel_hits").EnumerateObject().ToArray();
                        var folds = training.GetProperty("folds").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                        check(training.GetProperty("protected").GetInt32() == 8489 &&
                            training.GetProperty("exam").GetInt32() == 476 &&
                            training.GetProperty("old27").GetInt32() == 27 &&
                            training.GetProperty("hits").EnumerateObject().All(h => h.Value.GetInt32() == 0) &&
                            panels.Length == 26 && panels.All(p => p.Value.EnumerateObject().Count() == 5 &&
                                p.Value.EnumerateObject().All(axis => axis.Value.GetInt32() == 0)), "v95 exclusion evidence");
                        check(folds.Length == 5 && folds.Min() > 0 && folds.Sum() == training.GetProperty("groups").GetInt32()
                            && training.GetProperty("votes").GetInt32() <= training.GetProperty("source_votes").GetInt32(),
                            "v95 one group per fold");
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v95_parent_sha256'";
                        check((string)query.ExecuteScalar()! == "0b81198d075f1e63db0477a06684a2d55fd917e740be7dd06ba0799dbeda1500",
                            "v95 direct v87 parent");
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v95_roles'";
                        using var roles = JsonDocument.Parse((string)query.ExecuteScalar()!);
                        foreach (var (key,role) in new[]{("maxshield","shield_max"), ("jumpheight","jump_height"),
                            ("doublejump","jump_count"),("actionpoints","action_points"),("movementpoints","movement_points"),
                            ("troopcount","unit_count"),("instantrecruit","instant_recruit"),("rerolls","reroll_charges"),
                            ("timer","timer")})
                            check(roles.RootElement.GetProperty(key).GetProperty("role").GetString() == role,"v95 typed role "+key);
                    }
                    if (v94)
                    {
                        var training = receipt.RootElement.GetProperty("public_training");
                        check(training.GetProperty("hits").EnumerateObject().All(h => h.Value.GetInt32()==0),
                            "v94 training exclusions");
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v94_roles'";
                        using var names = JsonDocument.Parse((string)query.ExecuteScalar()!);
                        foreach (var (key,role) in new[]{("stealthstate","concealment"),("remainingshield","shield_remaining"),
                            ("jumpheight","jump_height"),("doublejump","air_jump")})
                            check(names.RootElement.GetProperty(key).GetProperty("role").GetString()==role,"v94 typed role "+key);
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v94_train_cooccurrence'";
                        using var matrix = JsonDocument.Parse((string)query.ExecuteScalar()!);
                        check(matrix.RootElement.EnumerateObject().Count()==14 && JsonElement.DeepEquals(matrix.RootElement,
                            training.GetProperty("cooccurrence")),"v94 training counts per category");
                    }
                    if (v93)
                    {
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v93_engine_support'";
                        using var support = JsonDocument.Parse((string)query.ExecuteScalar()!);
                        var votes = receipt.RootElement.GetProperty("public_training").GetProperty("independent");
                        check(votes.GetProperty("games").GetInt32() > 0 &&
                            JsonElement.DeepEquals(support.RootElement, votes.GetProperty("engine_support")),
                            "v93 independent game totals");
                    }
                    if (v92)
                    {
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v92_compound_routes'";
                        using var routes = JsonDocument.Parse((string)query.ExecuteScalar()!);
                        foreach (var (key,code) in new[]{("playerspeed","M-0124"),("vehiclespeed","M-0128"),
                            ("gamespeed","M-0148"),("currentshield","M-0235"),("shieldcapacity","M-0236")})
                            check(routes.RootElement.GetProperty(key).GetProperty("code").GetString()==code,"v92 route "+key);
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v92_train_compounds'";
                        using var evidence = JsonDocument.Parse((string)query.ExecuteScalar()!);
                        check(JsonElement.DeepEquals(evidence.RootElement,receipt.RootElement.GetProperty("public_training")
                            .GetProperty("compounds")), "v92 training route totals");
                    }
                    if (v91)
                    {
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v91_field_roles'";
                        using var roles = JsonDocument.Parse((string)query.ExecuteScalar()!);
                        var fields = roles.RootElement;
                        foreach (var (name, role) in new[]{("learningpoints","learning_points"),("focus","focus"),
                            ("flow","flow"),("poise","poise"),("staminaregen","recovery_rate"),("movespeed","speed"),
                            ("armor","armor"),("magicresist","magic_resistance"),("maxstacksize","stack_limit"),("currency","currency")})
                            check(fields.GetProperty(name).GetProperty("role").GetString()==role,"v91 fine role "+name);
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v91_l2_priorities'";
                        using var priorities = JsonDocument.Parse((string)query.ExecuteScalar()!);
                        check(priorities.RootElement.EnumerateObject().All(p=>p.Value.GetArrayLength()<=16) &&
                            priorities.RootElement.EnumerateObject().Count()==receipt.RootElement.GetProperty("public_training")
                                .GetProperty("subgenres").EnumerateObject().Count(), "v91 training subgenres");
                    }
                    if (v84)
                    {
                        query.CommandText = "SELECT value FROM build_metadata WHERE key='v84_rpgmaker_schemas'";
                        using var schemas = JsonDocument.Parse((string)query.ExecuteScalar()!);
                        var fields = schemas.RootElement.GetProperty("rows").EnumerateArray().ToArray();
                        check(fields.Length == 42 && fields.Select(x => x.GetProperty("edition").GetString()).Distinct().Count() == 3,
                            "v84 RPG Maker static references");
                    }
                    query.CommandText = "SELECT value FROM build_metadata WHERE key='v83_ontology_json'";
                    using var vocab = JsonDocument.Parse((string)query.ExecuteScalar()!);
                    check(vocab.RootElement.EnumerateObject().Count() == 64 &&
                        vocab.RootElement.EnumerateObject().All(p => p.Value.GetProperty("labels").EnumerateObject().Count() == 7),
                        "64 concepts with seven labels");
                    query.CommandText = "SELECT COUNT(DISTINCT concept_id) FROM concept_key_map";
                    check((long)query.ExecuteScalar()! == 64, "all concepts mapped");
                }
                else
                {
                    check(rows > 0 && extensions.SetEquals(["EXT-DEFENSE", "EXT-DROP-RATE", "EXT-STEALTH"]),
                        $"v82 priorities including three extensions {rows}/{rows}");
                    check(snap.GenrePriority("survival_crafting", "M-0064") is { PriorityRank: <= 6 }
                        && snap.GenrePriority("survival_crafting", "M-0043") is { PriorityRank: <= 6 },
                        "survival economy and items ranked separately");
                }
            }
            if (v81)
            {
                check(receipt.RootElement.GetProperty("schema").GetString() == "cheatl.priors_v81/1"
                    && !receipt.RootElement.GetProperty("training_approved").GetBoolean(), "v81 offline contract");
                using var conn = OpenReadOnly(l0);
                using var query = conn.CreateCommand();
                query.CommandText = "SELECT concept_en,concept_id FROM concept_key_map";
                using var reader = query.ExecuteReader();
                var keys = new Dictionary<string, string>(StringComparer.Ordinal);
                while (reader.Read()) keys.Add(reader.GetString(0), reader.GetString(1));
                check(!keys.ContainsValue("unresolved") && keys["hunger"] == "EXT-HUNGER"
                    && keys["stealth"] == "EXT-STEALTH" && keys["stat_edit"] == "EXT-STAT-EDIT",
                    "v81 vocabulary resolved");
                foreach (var pair in receipt.RootElement.GetProperty("mappings").EnumerateObject())
                    check(keys[pair.Name] == pair.Value.GetProperty("code").GetString()
                        && pair.Value.GetProperty("training_games").GetInt32() >= 5, "v81 key " + pair.Name);
            }
        }
        using (var db = OpenReadOnly(l0))
        {
            var native = L0NativeStructMatcher.Load(l0);
            CheckVocabulary(db, store, snap, native, check);
            foreach (var (table, count) in snap.RankingRowCounts.Concat(new Dictionary<string, int>
            {
                ["prior_discovery_playbooks"] = native.PlaybookCount,
                ["prior_noise_signatures"] = native.NoiseSignatureCount,
                ["prior_native_field_lexicon"] = native.FieldLexiconCount
            }))
            {
                using var cmd = db.CreateCommand();
                // Unknown engines and unresolved concepts are ineligible. Topology selects one role per node.
                cmd.CommandText = table switch
                {
                    "prior_engine_concept_patterns" or "prior_symbol_clues" =>
                        $"SELECT COUNT(*) FROM {table} WHERE engine_family NOT IN ('unknown','unresolved') AND concept_id <> 'unresolved'",
                    "prior_engine_topology" => "SELECT COUNT(*) FROM (SELECT DISTINCT engine_family,node_token FROM prior_engine_topology)",
                    _ => $"SELECT COUNT(*) FROM {table}"
                };
                long actual = (long)cmd.ExecuteScalar()!;
                check(count == actual && count > 0, $"reader {table} loaded {count}/{actual}");
            }
        }
        foreach (var family in "gamemaker godot unity_il2cpp unity_mono unreal rpgmaker monogame dotnet_clr re_engine frostbite cryengine creation source custom_native".Split(' '))
        {
            var advice = L0StrategyAdvisor.Match(snap, family, "unknown", "entry", "displayvalue", "", "Int32");
            check(advice?.StrategyKind == $"v79_{family}_display" && advice.PolicyHint == AdvisedActionPolicy.ReadOnly
                && snap.StoragePatterns.Count(p => p.EngineFamily == family) >= 3, family + " display advice");
            check(snap.ModificationStrategies.Count(p => p.EngineFamily == family && p.StrategyKind.StartsWith("v79_", StringComparison.Ordinal)) == 3,
                family + " three scoped strategies");
        }
        check(snap.LegacySymbol("unity", "converttodecimal")?.ConceptId == "M-0124" &&
              store.Query("unity", "unknown", ["ConvertToDecimal"]).SymbolClues.Any(x => x.ConceptId == "M-0124"),
              "mixed-case symbols resolve through both readers");
        var decision = new DecisionIndexStore(di);
        check(decision.TryReadMetadata() is { } meta && meta.CatalogVersion == $"v2.0.0-{release}"
            && meta is { OpcodeMotifCount: 5319,
            StructCooccurrenceCount: 5284, DiscoveryPriorCount: 531 }, "decision metadata");
        check(decision.GetDiagnosticsSummary().IsValidated, "decision table counts");
        DecisionAndExperienceChecks.VerifyLiveDecisionIndexCatalog(di);
        check(before == (Digest(l0), Digest(di)), "catalog digests unchanged");
    }

    public static void Run(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("assistant-persistence-");
        try
        {
            string file = Path.Combine(dir.FullName, "sample.sqlite");
            foreach (string state in new[] { "absent", "empty", "damaged" })
            {
                if (state != "absent") File.WriteAllText(file, state == "empty" ? "" : "invalid sqlite");
                var store = new L0PriorStore(file);
                check(store.GetRankingSnapshot().Status == L0PriorStatus.Unavailable &&
                    store.Query("cryengine", "", ["displayvalue"]).Status == L0PriorStatus.Unavailable &&
                    L0NativeStructMatcher.Load(file).PlaybookCount == 0, "L0 fallback " + state);
                var index = new DecisionIndexStore(file);
                check(index.TryReadMetadata() is null && !index.GetDiagnosticsSummary().IsValidated &&
                    index.QueryDiscoveryPriors("generic", "health", 3).Count == 0 &&
                    File.Exists(file) == (state != "absent"), "decision fallback " + state);
            }
            string exp = Path.Combine(dir.FullName, "experience.sqlite");
            var stores = Enumerable.Range(0, 4).Select(_ => new LocalExperienceStore(exp)).ToArray();
            Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
            {
                var store = stores[i % 4];
                var fp = store.TouchGameFingerprint("synthetic", 17, 100, "generic");
                if (!store.TryRecordVerifiedField(fp, "generic", "health", "counter", "engine_field", "field",
                        "Int32", "user_manual", succeeded: i % 2 == 0)) throw new InvalidDataException();
            });
            var reopened = new LocalExperienceStore(exp);
            var id = LocalExperienceStore.ComputeFingerprintId("synthetic", 17, 100, "generic");
            check(reopened.QueryFieldExperiences(id).Single() is { SuccessCount: 16, FailureCount: 16 },
                "concurrent upsert retains both counters across instances");
            string output = Path.Combine(dir.FullName, "review.jsonl");
            File.WriteAllText(output, "truncated{");
            Parallel.For(0, 4, i => stores[i].ExportDesensitizedJsonl(output));
            using var json = JsonDocument.Parse(File.ReadLines(output).Single());
            check(json.RootElement.ValueKind == JsonValueKind.Object && !dir.GetFiles("*.tmp").Any(), "atomic JSONL replacement");
            try { reopened.ExportDesensitizedFeedbackJsonl(exp + "-wal"); check(false, "database sidecar export"); }
            catch (ArgumentException) { check(true, "database sidecar preserved"); }

            string path = Path.Combine(dir.FullName, "feedback.sqlite");
            var key = new EffectivenessFeedbackKey("steam:789", "cryengine", "action_combat", "Actor",
                "Speed", "direct", "runtime_direct", false);
            var feedback = new EffectivenessFeedbackStore(path);
            Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 4 },
                _ => new EffectivenessFeedbackStore(path).Toggle(key, EffectivenessVerdict.Effective));
            feedback.Reload();
            check(feedback.GetAdvice(key).Verdict == EffectivenessVerdict.None, "even concurrent toggles cancel");
            feedback.Toggle(key, EffectivenessVerdict.Effective);
            var another = new EffectivenessFeedbackStore(path);
            check(another.GetAdvice(key).Verdict == EffectivenessVerdict.Effective, "feedback committed and reopened");
            File.Move(path, path + ".saved");
            check(new EffectivenessFeedbackStore(path).GetAdvice(key).Verdict == EffectivenessVerdict.None
                && !File.Exists(path), "fresh reader does not reuse a removed database");
            File.Move(path + ".saved", path);
            var prior = new L0PriorStore(file);
            check(prior.RefreshRankingSnapshot().Status == L0PriorStatus.Unavailable, "bad catalog refresh falls back");
            feedback.Reload();
            check(feedback.GetAdvice(key).Verdict == EffectivenessVerdict.Effective, "feedback recovers after explicit reload");
        }
        finally { dir.Delete(recursive: true); }
    }
}
