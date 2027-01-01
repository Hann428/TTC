using System.Security.Cryptography;
using CheatL.Assistant;
using Microsoft.Data.Sqlite;

static class L0PriorTests
{
    public static void Run(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "CheatL-L0Prior-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string good = Path.Combine(root, "先验 提示#1%.sqlite");
        string missing = Path.Combine(root, "missing.sqlite");
        string invalid = Path.Combine(root, "invalid.sqlite");
        string malformed = Path.Combine(root, "malformed.sqlite");
        string sidecar = good + "-wal";
        const string environmentName = "CHEATL_L0_PRIOR_PATH";
        string? previousPath = Environment.GetEnvironmentVariable(environmentName);
        try
        {
            CreateCatalog(good, "cheatl.l0_prior/1", "static_only", "0");
            string initialHash = Hash(good);
            DateTime initialWriteTime = File.GetLastWriteTimeUtc(good);
            var store = new L0PriorStore(good, id => id == "M-0003" ? "生命" : null);
            check(store.GetRankingSnapshot() is { Status: L0PriorStatus.Available, CatalogVersion: "v3.1" },
                "diagnostic catalog version comes from the admitted prior release metadata");
            var exact = store.Query(" GODOT ", "Action", [" ＦＵＥＬ ", "fuel", "' OR TRUE", "stamina"], 1, 1);
            check(exact.Status == L0PriorStatus.Available && exact.Reason is null
                && exact.ElapsedMs >= 0 && exact.Disclaimer == "static_only_non_authoritative"
                && exact.Patterns is [L0PriorPattern { ConceptId: "M-0003", Label: "生命", GenreHint: "action",
                    MaterialCount: 7, SampleCount: 9 }]
                && exact.SymbolClues is [L0PriorSymbolClue { SymbolToken: "fuel", ConceptId: "M-0003",
                    Label: "生命", MaterialCount: 10, HitCount: 24 }],
                "exact gameplay bucket, bounded scores, immutable URI escaping, normalized roots and label mapping");

            var fallback = store.Query("godot", "sandbox", ["fuel", "stamina"]);
            check(fallback.Patterns is [L0PriorPattern { ConceptId: "M-0007", Label: "M-0007", GenreHint: "unknown" }]
                && fallback.SymbolClues.Count == 2 && fallback.SymbolClues[1].SymbolToken == "stamina",
                "same-engine unknown gameplay fallback and stable token proof counts");
            check(store.Query("unknown", "action", ["fuel"]).Patterns.Count == 0
                && store.Query("unresolved", "action", ["fuel"]).SymbolClues.Count == 0
                && store.Query("unreal", "action", ["fuel"]).Patterns.Count == 0,
                "unknown engines and other engine records cannot supply fallback priors");
            check(store.Query("godot", "action", ["fuel"], 0, 0) is { Patterns.Count: 0, SymbolClues.Count: 0 },
                "zero limits disable pattern and symbol row reads");
            check(Hash(good) == initialHash && File.GetLastWriteTimeUtc(good) == initialWriteTime
                && !File.Exists(sidecar) && !File.Exists(good + "-shm") && !File.Exists(good + "-journal"),
                "original bytes and write time are stable; no SQLite sidecar was created");

            Environment.SetEnvironmentVariable(environmentName, good);
            check(new L0PriorStore().Query("godot", "action", []).Status == L0PriorStatus.Available
                && new L0PriorStore(missing).Query("godot", "action", []) is
                    { Status: L0PriorStatus.Unavailable, Reason: "catalog_missing" }
                && !File.Exists(missing),
                "environment path works and explicit missing path degrades without creating a file");
            File.WriteAllBytes(sidecar, []);
            check(store.Query("godot", "action", []) is
                { Status: L0PriorStatus.Unavailable, Reason: "catalog_has_active_sidecar" },
                "active sidecar rejects immutable read");
            File.Delete(sidecar);

            foreach ((string schema, string tier, string approved, bool valid) in new[]
            {
                ("cheatl.l0_prior/1", "static_only", "false", true),
                ("cheatl.l0_prior/2", "static_only", "0", false),
                ("cheatl.l0_prior/1", "runtime_verified", "0", false),
                ("cheatl.l0_prior/1", "static_only", "true", false)
            })
            {
                CreateCatalog(invalid, schema, tier, approved);
                var result = new L0PriorStore(invalid).Query("godot", "action", []);
                check(valid ? result.Status == L0PriorStatus.Available
                    : result is { Status: L0PriorStatus.Unavailable, Reason: "catalog_metadata_outside_contract" },
                    "schema, evidence tier and training flag govern prior admission");
                File.Delete(invalid);
            }
            File.WriteAllText(malformed, "not a SQLite catalog");
            check(new L0PriorStore(malformed).Query("godot", "action", []) is
                { Status: L0PriorStatus.Unavailable, Reason: "catalog_unreadable" },
                "malformed file returns a controlled unavailable result");
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentName, previousPath);
            foreach (string artifact in new[] { good, invalid, malformed })
                foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
                    File.Delete(artifact + suffix);
            Directory.Delete(root);
        }

        string? real = Environment.GetEnvironmentVariable("CHEATL_L0_TEST_PATH");
        if (!string.IsNullOrWhiteSpace(real))
        {
            string initialHash = Hash(real);
            var realStore = new L0PriorStore(real);
            check(realStore.GetRankingSnapshot() is
                { Status: L0PriorStatus.Available, CatalogVersion: "cheatl.l0_prior/1（无发行版本）" },
                "older L0 metadata reports the schema and leaves the missing release version explicit");
            var result = realStore.Query("unreal", "action", ["playerspeed_f"]);
            check(result.Status == L0PriorStatus.Available && result.Patterns.Count > 0
                && result.SymbolClues.Any(clue => clue.SymbolToken == "playerspeed_f")
                && Hash(real) == initialHash
                && !File.Exists(real + "-wal") && !File.Exists(real + "-shm") && !File.Exists(real + "-journal"),
                "real sealed L0 v2.1 reads patterns and known symbol and preserves bytes and sidecars");
            double[] warmed = Enumerable.Range(0, 32)
                .Select(_ => realStore.Query("unreal", "action", ["playerspeed_f"]).ElapsedMs).Order().ToArray();
            Console.WriteLine(FormattableString.Invariant(
                $"L0 v2.1 real lookup: first {result.ElapsedMs:F3} ms, warm p50 {warmed[15]:F3} ms, p95 {warmed[30]:F3} ms, max {warmed[^1]:F3} ms"));
        }
    }

    static void CreateCatalog(string path, string schema, string tier, string approved)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE build_metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE prior_engine_concept_patterns(
                engine_family TEXT, genre_hint TEXT, concept_id TEXT, sample_count INTEGER, material_count INTEGER);
            CREATE TABLE prior_symbol_clues(
                engine_family TEXT, symbol_token TEXT, concept_id TEXT, hit_count INTEGER, material_count INTEGER);
            INSERT INTO build_metadata VALUES ('schema_version', $schema), ('evidence_tier', $tier),
                ('training_approved', $approved), ('prior_release', 'v3.1');
            INSERT INTO prior_engine_concept_patterns VALUES
                ('godot','action','M-0003',9,7), ('godot','action','M-0001',2,2),
                ('godot','action','unresolved',100,100), ('godot','unknown','M-0007',20,10),
                ('unknown','action','M-0001',100,100), ('unresolved','action','M-0001',100,100);
            INSERT INTO prior_symbol_clues VALUES
                ('godot','fuel','M-0003',24,10), ('godot','stamina','M-0007',4,3),
                ('godot','fuel','unresolved',100,100), ('unknown','fuel','M-0001',30,30),
                ('unresolved','fuel','M-0001',30,30);
            """;
        command.Parameters.AddWithValue("$schema", schema);
        command.Parameters.AddWithValue("$tier", tier);
        command.Parameters.AddWithValue("$approved", approved);
        command.ExecuteNonQuery();
    }

    static string Hash(string path)
    {
        using var source = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(source));
    }
}
