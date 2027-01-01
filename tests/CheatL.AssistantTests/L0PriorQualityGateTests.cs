using System.Security.Cryptography;
using System.Text.Json;
using CheatL.Core;
using Microsoft.Data.Sqlite;

internal static class L0PriorQualityGateTests
{
    internal static void Run(Action<bool, string> check)
    {
        string fixtureRoot = Directory.CreateTempSubdirectory("cheatl-l0-quality-").FullName;
        string path = Path.Combine(fixtureRoot, "l0-prior-gate-fixture.sqlite");
        string sidecar = path + "-wal";
        string policyPath = Path.Combine(fixtureRoot, "invalid-policy.json");
        string protectedKey = new('a', 64);
        var policy = new L0AuditPolicy("fixture-policy", [protectedKey], ["fictionalsettingtitle"]);
        try
        {
            var positiveFields = L0PriorQualityVocabulary.Suites.SelectMany(suite => suite.Positives)
                .Select(EngineFieldNames.GameplayToken).Distinct(StringComparer.Ordinal).ToArray();
            check(L0PriorQualityVocabulary.Suites.Length == 4
                && L0PriorQualityVocabulary.Suites.All(suite => suite.Positives.Length == 20
                    && suite.Positives.Select(EngineFieldNames.GameplayToken).Distinct(StringComparer.Ordinal).Count() == 20)
                && L0PriorQualityVocabulary.Noise.Distinct(StringComparer.Ordinal).Count() >= 50,
                "L0 gate fixed holdout denominator is 80 positives and at least 50 unique negatives");
            using (var db = OpenFixture())
            {
                Execute(db, """
                    CREATE TABLE build_metadata(key TEXT, value TEXT);
                    INSERT INTO build_metadata VALUES
                        ('schema_version','cheatl.l0_prior/1'), ('evidence_tier','static_only'),
                        ('training_approved','0'), ('extensions_version','cheatl.l0_prior_ext/1');
                    CREATE TABLE prior_engine_concept_patterns(engine_family TEXT,genre_hint TEXT,concept_id TEXT,sample_count INTEGER,material_count INTEGER);
                    CREATE TABLE prior_symbol_clues(engine_family TEXT,symbol_token TEXT,concept_id TEXT,hit_count INTEGER,material_count INTEGER);
                    CREATE TABLE prior_genre_concept_priority(sub_genre TEXT,concept_id TEXT,priority_rank INTEGER,weight REAL,typical_unit TEXT,
                        typical_min REAL,typical_max REAL,sample_count INTEGER,material_count INTEGER);
                    CREATE TABLE prior_genre_fingerprints(sub_genre TEXT,token TEXT,token_kind TEXT,weight REAL,material_count INTEGER);
                    CREATE TABLE prior_component_field_semantics(engine_family TEXT,owner_class_token TEXT,field_token TEXT,concept_id TEXT,
                        zh_label TEXT,role_tier TEXT,confidence REAL,hit_count INTEGER,material_count INTEGER);
                    CREATE TABLE prior_engine_topology(engine_family TEXT,node_token TEXT,role_kind TEXT,
                        drill_depth_hint INTEGER,priority_boost REAL,is_noise INTEGER,is_combat_entity INTEGER,material_count INTEGER);
                    CREATE TABLE prior_storage_patterns(engine_family TEXT,pattern_id TEXT,live_pattern TEXT,superseded_base_pattern TEXT,
                        fidelity_tier TEXT,score_delta REAL,note_zh TEXT);
                    CREATE TABLE prior_modification_strategies(engine_family TEXT,sub_genre TEXT,trigger_pattern TEXT,strategy_kind TEXT,
                        target_root_hint TEXT,target_token_pattern TEXT,target_type_hint TEXT,action_hint TEXT,
                        priority_weight REAL,material_count INTEGER,note_zh TEXT);
                    INSERT INTO prior_modification_strategies VALUES
                        ('godot','general','fixture','fixture','fixture','health','int','set_zero',10,7,'fixture row');
                    """);
                foreach (string field in positiveFields)
                    Execute(db, """
                        INSERT INTO prior_component_field_semantics VALUES ('*','*',$field,'M-0001','夹具','primary',0.9,3,2);
                        """, ("$field", field));
            }

            string before = Hash();
            L0AuditReport initial = L0PriorQualityGate.Audit(path, policy);
            check(initial.Passed && initial.CatalogSha256 == before && Hash() == before && !File.Exists(sidecar),
                "L0 gate admits a bound synthetic baseline without changing catalog bytes or journals");
            check(Evidence(initial, "real_loading_contract").GetProperty("accepted").GetInt32() == 1,
                "L0 gate counts accepted rows from the actual ranking store");

            Mutate("INSERT INTO prior_modification_strategies SELECT * FROM prior_modification_strategies");
            var duplicate = L0PriorQualityGate.Audit(path, policy);
            check(duplicate.Passed && Evidence(duplicate, "real_loading_contract").GetProperty("accepted").GetInt32() == 2,
                "L0 gate compares accepted strategy rows as a multiset without losing duplicates");
            Mutate("DELETE FROM prior_modification_strategies WHERE rowid > 1");
            Mutate("""
                INSERT INTO prior_modification_strategies VALUES
                    ('godot','general','fixture','fixture','fixture',$token,'int','set_zero',10,7,'long selector'),
                    ('godot','general','fixture','fixture','fixture','health','int','set_zero',-1,7,'bad weight');
                """, ("$token", new string('h', 81)));
            var rejected = Evidence(L0PriorQualityGate.Audit(path, policy), "real_loading_contract");
            check(rejected.GetProperty("rejected").GetInt32() == 2 &&
                rejected.GetProperty("rejectedReasons").GetProperty("target_token_pattern_exceeds_runtime_limit").GetInt32() == 1,
                "L0 gate reports exact rejects from the runtime strategy predicate");
            Mutate("DELETE FROM prior_modification_strategies WHERE rowid > 1");

            Mutate("""
                INSERT INTO prior_component_field_semantics VALUES
                    ('unity','shopmanager','m_health','M-0001','夹具','primary',0.9,0,0),
                    ('*','*','Bad Token','M-0001','夹具','primary',0.9,0,0),
                    ('*','*','','M-0001','夹具','primary',0.9,0,0),
                    ('*','*','shotgunswing','M-0001','夹具','primary',0.9,0,0),
                    ('*','*','firefontkerning','M-0001','夹具','primary',0.9,0,0),
                    ('unreal','gameusersettings','attackpower','M-0001','夹具','primary',0.9,3,2);
                """);
            var contaminated = L0PriorQualityGate.Audit(path, policy);
            check(Evidence(contaminated, "canonical_field_tokens").GetProperty("rejected").GetInt32() == 3,
                "L0 gate rejects underscores empty tokens spaces and capitals");
            check(Evidence(contaminated, "registered_owner_classes").GetProperty("rejected").GetInt32() == 1,
                "L0 gate accepts official engine owners and rejects non-registered ones");
            check(!Gate(contaminated, "zero_evidence_and_combinations").Passed &&
                Evidence(contaminated, "zero_evidence_and_combinations").GetProperty("suspiciousZeroEvidence").GetInt32() == 2,
                "L0 gate blocks both ranged/melee and element/metadata unsupported synthetic combinations");
            Mutate("DELETE FROM prior_component_field_semantics WHERE hit_count=0");
            Mutate("UPDATE prior_component_field_semantics SET hit_count=-1 WHERE field_token='health'");
            var invalidSupport = L0PriorQualityGate.Audit(path, policy);
            check(!Gate(invalidSupport, "zero_evidence_and_combinations").Passed &&
                Evidence(invalidSupport, "zero_evidence_and_combinations").GetProperty("invalidSupportCounts").GetInt32() == 1,
                "L0 gate disallows negative evidence counts");
            Mutate("UPDATE prior_component_field_semantics SET hit_count=3 WHERE field_token='health'");
            Mutate("UPDATE prior_modification_strategies SET material_count=0");
            var zeroStrategy = L0PriorQualityGate.Audit(path, policy);
            check(Gate(zeroStrategy, "real_loading_contract").Passed && !Gate(zeroStrategy, "zero_evidence_and_combinations").Passed,
                "L0 gate distinguishes a loaded advisory row from one with no corpus support");
            Mutate("UPDATE prior_modification_strategies SET material_count=7");

            Mutate("""
                INSERT INTO build_metadata VALUES('fixture_protection',$key);
                UPDATE prior_modification_strategies SET note_zh='Fictional_setting title';
                """, ("$key", protectedKey.ToUpperInvariant()));
            var leak = L0PriorQualityGate.Audit(path, policy);
            var leakEvidence = Evidence(leak, "title_and_protection_leakage");
            string wire = JsonSerializer.Serialize(leak);
            check(!Gate(leak, "title_and_protection_leakage").Passed && leakEvidence.GetProperty("titleRows").GetInt32() == 1
                && leakEvidence.GetProperty("protectedRows").GetInt32() == 1 &&
                !wire.Contains(protectedKey, StringComparison.OrdinalIgnoreCase) &&
                !wire.Contains("Fictional_setting title", StringComparison.Ordinal),
                "L0 gate checks text anywhere in the catalog and does not emit protected strings");
            Mutate("DELETE FROM build_metadata WHERE key='fixture_protection'; UPDATE prior_modification_strategies SET note_zh='fixture row'");

            Mutate("""
                INSERT INTO prior_component_field_semantics VALUES
                    ('godot','node','id','M-0001','夹具','primary',0.9,3,2),
                    ('godot','*','index','M-0001','夹具','primary',0.9,3,2),
                    ('*','monobehaviour','version','M-0001','夹具','primary',0.9,3,2),
                    ('*','*','count','M-0001','夹具','primary',0.9,3,2);
                DELETE FROM prior_component_field_semantics WHERE field_token='health';
                """);
            var holdout = L0PriorQualityGate.Audit(path, policy);
            check(!Gate(holdout, "fixed_positive_holdout").Passed && !Gate(holdout, "fixed_noise_holdout").Passed &&
                Evidence(holdout, "fixed_noise_holdout").GetProperty("hits").EnumerateArray()
                    .Select(row => row.GetString()).SequenceEqual(new[] { "count", "id", "index", "version" }),
                "L0 gate tests all four fallback layers and keeps missing positives in their fixed denominator");

            before = Hash();
            File.WriteAllBytes(sidecar, [0]);
            check(!Gate(L0PriorQualityGate.Audit(path, policy), "single_file_integrity").Passed && Hash() == before,
                "L0 gate refuses a sidecar before SQLite is opened");
            File.Delete(sidecar);
            File.WriteAllText(policyPath, """{"schema":"cheatl.l0_audit_policy/1","protected_keys":[],"protected_titles":[]}""");
            bool rejectedPolicy = false;
            try { _ = L0AuditPolicy.Load(policyPath); }
            catch (InvalidDataException) { rejectedPolicy = true; }
            check(rejectedPolicy, "L0 audit rejects an empty protection policy");

            Mutate("CREATE VIEW unregistered_view AS SELECT 'fixture'");
            check((string)Gate(L0PriorQualityGate.Audit(path, policy), "catalog_read").Evidence == "sqlite_schema_outside_audit_bounds",
                "L0 gate rejects a view before querying the schema data");
            Mutate("DROP VIEW unregistered_view; CREATE TABLE prior_component_cooccurrence(forged TEXT)");
            check((string)Gate(L0PriorQualityGate.Audit(path, policy), "catalog_read").Evidence == "static_evidence_column_mismatch",
                "L0 audit rejects a forged v3.9 observation table with the wrong columns");
            Mutate("DROP TABLE prior_component_cooccurrence; CREATE TABLE prior_material_engine_annotations(material_sha256 TEXT,engine_family TEXT,channel_count INTEGER)");
            check((string)Gate(L0PriorQualityGate.Audit(path, policy), "catalog_read").Evidence == "incomplete_static_evidence_tables",
                "L0 audit rejects a partial set of v3.9 observation tables");
            Mutate("DROP TABLE prior_material_engine_annotations; CREATE TABLE unregistered_table(value TEXT)");
            check((string)Gate(L0PriorQualityGate.Audit(path, policy), "catalog_read").Evidence == "sqlite_schema_outside_audit_bounds",
                "L0 gate rejects an unregistered ordinary table");
            Mutate("DROP TABLE unregistered_table; CREATE TABLE concept_key_map(key TEXT, generated TEXT AS (key || 'a'))");
            check((string)Gate(L0PriorQualityGate.Audit(path, policy), "catalog_read").Evidence == "sqlite_generated_or_hidden_columns",
                "L0 gate rejects computed columns in a registered table");
            Mutate("DROP TABLE concept_key_map; INSERT INTO build_metadata VALUES('over_limit',$value)", ("$value", new string('x', 32_769)));
            check((string)Gate(L0PriorQualityGate.Audit(path, policy), "catalog_read").Evidence == "audit_text_length_limit",
                "L0 gate refuses oversized text during the bounded local scan");

            File.WriteAllText(path, "not a database");
            before = Hash();
            check(!L0PriorQualityGate.Audit(path, policy).Passed && Hash() == before,
                "L0 gate rejects corrupt catalogs without repairing or changing them");
        }
        finally
        {
            File.Delete(sidecar);
            File.Delete(path);
            File.Delete(policyPath);
            Directory.Delete(fixtureRoot);
        }

        string Hash()
        {
            using var file = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(file));
        }

        SqliteConnection OpenFixture()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            return db;
        }

        void Mutate(string sql, params (string Key, object Value)[] parameters)
        {
            using var db = OpenFixture();
            Execute(db, sql, parameters);
        }
    }

    static L0AuditCheck Gate(L0AuditReport report, string name) => report.Checks.Single(check => check.Name == name);

    static JsonElement Evidence(L0AuditReport report, string name) =>
        JsonSerializer.SerializeToElement(Gate(report, name).Evidence, new JsonSerializerOptions(JsonSerializerOptions.Web));

    static void Execute(SqliteConnection db, string sql, params (string Key, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value);
        command.ExecuteNonQuery();
    }
}
