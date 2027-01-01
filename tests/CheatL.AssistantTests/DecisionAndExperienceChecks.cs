using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using CheatL.Assistant;
using CheatL.Assistant.AgentTools;
using Microsoft.Data.Sqlite;

namespace CheatL.AssistantTests;

internal static class DecisionAndExperienceChecks
{
    public static int RunAll(Action<bool, string> check)
    {
        int count = 0;
        void Verify(bool cond, string msg) { check(cond, msg); count++; }

        VerifyMethodology(Verify);
        RunDecisionIndexFixtureChecks(Verify);
        RunExperienceStoreChecks(Verify);
        RunExperienceReviewChecks(Verify);
        RunDiagnosticsAndTelemetryChecks(Verify);
        RunAgentToolDispatcherChecks(Verify);
        RunToolCatalogBoundaryChecks(Verify);
        RunTroubleshootAdvisorChecks(Verify);
        RunTroubleshootExperienceLoop(Verify);
        RunHelpLanguageChecks(Verify);
        return count;
    }

    public static void VerifyLiveDecisionIndexCatalog(string dbPath)
    {
        var store = new DecisionIndexStore(dbPath);
        var meta = store.TryReadMetadata();
        if (meta is null || meta.SchemaVersion != "decision_index/1" || !meta.ZeroGameNamesVerified
            || meta.OpcodeMotifCount < 1000 || meta.StructCooccurrenceCount < 1000 || meta.DiscoveryPriorCount < 50)
            throw new InvalidDataException($"Live decision-index metadata invalid: {meta}");
        Console.WriteLine($"PASS: decision-index {meta.CatalogVersion} loaded ({meta.OpcodeMotifCount} motifs, {meta.StructCooccurrenceCount} co-occurrences, {meta.DiscoveryPriorCount} discovery priors)");

        var motif = store.QueryOpcodeMotif(["subss [rcx+10], xmm0", "movss [rcx+10], xmm0"]);
        if (motif is null || motif.DistinctGameCount < 3 || string.IsNullOrWhiteSpace(motif.GuidanceZh))
            throw new InvalidDataException($"Live decision-index motif lookup failed: {motif}");
        Console.WriteLine($"PASS: motif lookup hit '{motif.MotifKey}' -> {motif.DominantMethod} (shared_risk={motif.SharedFuncRiskRate:P1}, games={motif.DistinctGameCount})");

        var neighbors = store.QueryStructNeighbors("health", 4, "Float32", 5);
        if (neighbors.Count == 0 || neighbors[0].DistinctGameCount < 3)
            throw new InvalidDataException("Live decision-index struct neighbor lookup returned empty for health+4 Float32");
        Console.WriteLine($"PASS: struct neighbor lookup for health+4 Float32 -> top={neighbors[0].NeighborConcept} ({neighbors[0].ConditionalProb:P1}, games={neighbors[0].DistinctGameCount})");

        var priors = store.QueryDiscoveryPriors("unity", "health", 3);
        if (priors.Count == 0 || priors[0].DistinctGameCount < 3)
            throw new InvalidDataException("Live decision-index discovery prior lookup returned empty for unity/health");
        Console.WriteLine($"PASS: discovery prior lookup for unity/health -> {priors[0].DiscoveryMethod} / {priors[0].AntiSnapbackMethod} ({priors[0].Confidence:P1})");
    }

    static void RunDecisionIndexFixtureChecks(Action<bool, string> check)
    {
        // 1. Motif key normalization order (seq3 -> seq2 -> op -> mnem)
        var keys = DecisionIndexStore.BuildMotifLookupKeys([
            "cmp byte ptr [rcx+48], 01",
            "jne 0x14001234",
            "subss [rcx+10], xmm0"
        ]);
        check(keys.Count == 4 && keys[0].StartsWith("seq3|cmp:", StringComparison.Ordinal)
            && keys[2] == "op|subss:mem_xmm" && keys[3] == "mnem|subss",
            "DecisionIndexStore normalizes x64 instructions into seq3/seq2/op/mnem lookup cascade");

        check(DecisionIndexStore.BucketOffset(0) == "same_slot"
            && DecisionIndexStore.BucketOffset(12) == "near_pos_4_16"
            && DecisionIndexStore.BucketOffset(-40) == "near_neg_20_64"
            && DecisionIndexStore.BucketOffset(180) == "mid_pos_68_256"
            && DecisionIndexStore.BucketOffset(4096) is null,
            "DecisionIndexStore buckets relative offsets cleanly and rejects out-of-window offsets");

        // 2. SQLite read-only lookup + fail-closed on unverified metadata
        string tmpDir = Path.Combine(Path.GetTempPath(), "cheatl-decidx-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        string okDb = Path.Combine(tmpDir, "decision-index.sqlite");
        string badDb = Path.Combine(tmpDir, "unverified.sqlite");
        try
        {
            CreateFixtureDecisionDb(okDb, zeroGameNamesVerified: true);
            CreateFixtureDecisionDb(badDb, zeroGameNamesVerified: false);

            var okStore = new DecisionIndexStore(okDb);
            var meta = okStore.TryReadMetadata();
            var mHit = okStore.QueryOpcodeMotif(["subss [rdi+24], xmm1"]);
            var nHit = okStore.QueryStructNeighbors("health", 8, "Int32", 3);
            var dHit = okStore.QueryDiscoveryPriors("godot", "currency", 3);
            check(meta is { ZeroGameNamesVerified: true, OpcodeMotifCount: 1 }
                && mHit is { DominantMethod: "code_injection_hook", SharedFuncRiskRate: >= 0.7, DistinctGameCount: 42 }
                && nHit.Count == 1 && nHit[0].NeighborConcept == "max_health"
                && dHit.Count == 1 && dHit[0].DiscoveryMethod == "exact_scan",
                "DecisionIndexStore queries validated SQLite motifs, struct neighbors, and discovery priors with fallback");

            var badStore = new DecisionIndexStore(badDb);
            check(badStore.TryReadMetadata() is null && badStore.QueryOpcodeMotif(["subss [rdi+24], xmm1"]) is null,
                "DecisionIndexStore fails closed when zero_game_names_verified metadata is not true");

            var explained = DisassemblyPlainAdvisor.Explain("subss [rdi+24], xmm1", true, true, true, decisionIndex: okStore);
            string formatted = DisassemblyPlainAdvisor.FormatOneLine(explained);
            check(explained.DecisionMotif is { DominantMethod: "code_injection_hook" } && formatted.Contains("跨42款游戏统计", StringComparison.Ordinal),
                "DisassemblyPlainAdvisor enriches DR0 explanation with cross-game decision-index guidance");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    static void RunExperienceStoreChecks(Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "cheatl-exp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        string dbPath = Path.Combine(tmpDir, "experience-store.sqlite");
        string exportPath = Path.Combine(tmpDir, "feedback.jsonl");
        try
        {
            var store = new LocalExperienceStore(dbPath);
            string fpV1 = store.TouchGameFingerprint("SyntheticGame.exe", 1700000001u, 0x01200000u, "native_x64");

            // Rejects raw_heap_address strictly
            bool rejectedRaw = !store.TryRecordVerifiedField(
                fpV1, "native_x64", "health", "生命", "raw_heap_address", "0x22AABBCC", "Float32", "user_manual");
            bool acceptedPtr = store.TryRecordVerifiedField(
                fpV1, "native_x64", "health", "生命", "pointer_chain", "base+0x120->0x10", "Float32", "user_manual",
                anchorConcept: null, relativeOffset: null, antiSnapbackMethod: "veh_guard");
            bool acceptedNeighbor = store.TryRecordVerifiedField(
                fpV1, "native_x64", "max_health", "最大生命", "struct_neighbor", "anchor:health+0x04", "Float32", "external_api_confirmed",
                anchorConcept: "health", relativeOffset: 4);

            var v1Fields = store.QueryFieldExperiences(fpV1);
            check(rejectedRaw && acceptedPtr && acceptedNeighbor && v1Fields.Count == 2,
                "LocalExperienceStore persists verified locators and strictly rejects raw_heap_address");

            // Game update (new PE timestamp) automatically downgrades v1 fixed pointers to stale_version
            string fpV2 = store.TouchGameFingerprint("SyntheticGame.exe", 1700009999u, 0x01240000u, "native_x64");
            var v1ActiveAfterUpdate = store.QueryFieldExperiences(fpV1, includeStale: false);
            var v1AllAfterUpdate = store.QueryFieldExperiences(fpV1, includeStale: true);
            check(fpV1 != fpV2 && v1ActiveAfterUpdate.Count == 0
                && v1AllAfterUpdate.Any(e => e.LocatorKind == "pointer_chain" && e.VersionStatus == "stale_version")
                && v1AllAfterUpdate.Any(e => e.LocatorKind == "struct_neighbor" && e.VersionStatus == "needs_reverify"),
                "LocalExperienceStore automatically marks old build pointers stale_version and neighbors needs_reverify after game update");

            // Negative feedback 3x penalty on harmful NOP
            store.RecordPatchOutcome(fpV2, "op|subss:mem_xmm", "nop_patch", effectConfirmed: true);
            store.RecordPatchOutcome(fpV2, "op|subss:mem_xmm", "nop_patch", effectConfirmed: false, sharedFuncObserved: true, failureReason: "enemy_affected");
            var risk = store.GetPatchRiskAssessment(fpV2, "op|subss:mem_xmm", "nop_patch");
            check(risk is { HasSideEffectHistory: true, FailureCount: 1, LastFailureReason: "enemy_affected" } && risk.ConfidenceScore < 0.4,
                "LocalExperienceStore records side-effect negative feedback and applies 3x risk penalty");

            // Desensitized export strips game name, fingerprint, and display label
            int exported = store.ExportDesensitizedFeedbackJsonl(exportPath);
            string jsonl = File.ReadAllText(exportPath);
            check(exported >= 3
                && !jsonl.Contains("syntheticgame", StringComparison.OrdinalIgnoreCase)
                && !jsonl.Contains(fpV1, StringComparison.OrdinalIgnoreCase)
                && !jsonl.Contains("最大生命", StringComparison.Ordinal)
                && jsonl.Contains("enemy_affected", StringComparison.Ordinal),
                "LocalExperienceStore desensitized JSONL export strips module names, fingerprints, and display labels");

            // Corrupt DB self-healing
            File.WriteAllText(dbPath, "NOT_A_VALID_SQLITE_HEADER");
            string fpHealed = store.TouchGameFingerprint("HealedGame.exe", 1700010000u, 0x00800000u, "unity");
            check(!string.IsNullOrEmpty(fpHealed), "LocalExperienceStore self-heals corrupt database file without crashing");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    static void RunExperienceReviewChecks(Action<bool, string> check)
    {
        string directory = Path.Combine(Path.GetTempPath(), "cheatl-exp-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string db = Path.Combine(directory, "fixture.sqlite"), jsonl = Path.Combine(directory, "export.jsonl");
        try
        {
            var store = new LocalExperienceStore(db);
            check(store.ListAllExperiences().Count == 0 && !store.DeleteExperienceById(3) && store.PurgeStaleExperiences() == 0
                && store.ExportDesensitizedJsonl(jsonl) == 0 && !File.Exists(db), "Empty review, purge and export never create a database");

            string old = store.TouchGameFingerprint("FixtureGame", 1, 200, "godot");
            const string privateText = "UNPUBLISHED.fixture.private-data";
            store.TryRecordVerifiedField(old, "godot", "health", privateText, "pointer_chain", privateText, "Int32", "user_manual");
            store.TryRecordVerifiedField(old, "godot", "currency", "Funds", "exact_scan_recipe", "coin-fixture", "Int32", "user_manual");
            string current = store.TouchGameFingerprint("FixtureGame", 2, 200, "godot");
            store.TryRecordVerifiedField(current, "godot", "health", privateText, "engine_field", "field-fixture", "Int32", "user_manual");
            store.RecordPatchOutcome(current, privateText, "fixture-outcome", false, true, privateText);
            store.RecordPatchOutcome(current, "fixture-success", "fixture-outcome", true);

            var all = store.ListAllExperiences();
            var active = store.ListAllExperiences("exact_match").Single();
            var stale = store.ListAllExperiences("stale_version").Single();
            var adverse = store.ListAllExperiences("side_effect").Single();
            check(all.Count == 5 && all.Select(row => row.Id).Distinct().Count() == 5 && active.Id > 0 && adverse.Id < 0
                && active.FingerprintSummary == current[..12] && active.SuccessCount == 1 && active.Confidence > adverse.Confidence
                && adverse.HasSideEffect && adverse.FailureCount == 1 && adverse.UpdatedUtc.Length > 0,
                "Field and outcome IDs remain distinct; filters, fingerprint summary, confidence and hit counts match source rows");
            check(store.ListAllExperiences(null, 2).Concat(store.ListAllExperiences(null, 3, 2)).Select(r => r.Id)
                .SequenceEqual(all.Select(r => r.Id)), "Paging preserves total order across the two record tables");
            byte[] pristine = File.ReadAllBytes(db);
            File.WriteAllText(jsonl, privateText);
            int exported = store.ExportDesensitizedJsonl(jsonl);
            string[] lines = File.ReadAllLines(jsonl);
            check(exported == 5 && lines.Length == 5 && lines.All(l => !l.Contains(privateText)
                && !l.Contains(current) && !l.Contains("FixtureGame", StringComparison.OrdinalIgnoreCase))
                && lines.All(l => JsonNode.Parse(l) is JsonObject) && pristine.SequenceEqual(File.ReadAllBytes(db)),
                "Review export replaces the selected JSONL, redacts local/free text and leaves source bytes untouched");
            bool refused = false;
            try { store.ExportDesensitizedJsonl(db); } catch (ArgumentException) { refused = true; }
            check(refused && File.ReadAllBytes(db).SequenceEqual(pristine), "Export refuses the live database as destination");
            check(store.DeleteExperienceById(adverse.Id) && !store.DeleteExperienceById(adverse.Id)
                && store.ListAllExperiences().Any(r => r.Id == stale.Id) && store.ListAllExperiences("side_effect").Count == 0,
                "Deleting a selected outcome cannot remove a field with the same table-local ID");
            check(store.PurgeStaleExperiences() == 1 && store.PurgeStaleExperiences() == 0
                && store.ListAllExperiences("needs_reverify").Count == 1 && store.ListAllExperiences().Count == 3
                && store.DeleteExperienceById(active.Id) && !store.DeleteExperienceById(long.MinValue),
                "Explicit stale purge preserves active, revalidation and outcome records; single field deletion is isolated");
            store.TryRecordVerifiedField(current, "godot", "energy", privateText, "engine_field", "failed-field",
                "Int32", "user_manual", succeeded: false);
            int reviewCount = store.ExportDesensitizedJsonl(jsonl);
            bool negativeField = File.ReadLines(jsonl).Select(line => JsonNode.Parse(line)!.AsObject())
                .Any(row => row["concept_key"]?.GetValue<string>() == "energy" && row["success_count"]?.GetValue<int>() == 0
                    && row["failure_count"]?.GetValue<int>() == 1);
            int legacyCount = store.ExportDesensitizedFeedbackJsonl(Path.Combine(directory, "legacy.jsonl"));
            check(negativeField && reviewCount == store.ListAllExperiences().Count && legacyCount + 1 == reviewCount,
                "The explicit manager export covers failure-only fields and keeps the legacy feedback selection intact");
            File.WriteAllText(db, privateText);
            bool error = false;
            try { store.ListAllExperiences(); } catch (SqliteException) { error = true; }
            check(error && File.ReadAllText(db) == privateText && Directory.GetFiles(directory, "*.corrupt.*").Length == 0,
                "Read-only review reports a corrupt store without repair, replacement or backup");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    static void RunDiagnosticsAndTelemetryChecks(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "cheatl-v117-diag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Missing experience DB: read-only diagnostics MUST NOT create file
            string expPath = Path.Combine(dir, "exp.sqlite");
            var expStore = new LocalExperienceStore(expPath);
            var emptyDiag = expStore.GetDiagnosticsSummary();
            check(!emptyDiag.DatabaseExists && !File.Exists(expPath) && emptyDiag.TotalFieldExperiences == 0,
                "v117 GetDiagnosticsSummary on missing store stays read-only and never creates database");

            // 2. Populated experience DB: verify aggregates, current game, keyword/fp filter, motif outcomes
            string oldFp = expStore.TouchGameFingerprint("SecretGameAlpha", 100, 1024, "unity");
            expStore.TryRecordVerifiedField(oldFp, "unity", "health", "PrivateLabelHP", "pointer_chain", "SecretGameAlpha.exe+0x1234", "Float32", "user_manual");
            expStore.TryRecordVerifiedField(oldFp, "unity", "mana", "PrivateLabelMP", "exact_scan_recipe", "secret_recipe_sig", "Int32", "user_manual");
            string curFp = expStore.TouchGameFingerprint("SecretGameAlpha", 200, 2048, "unity");
            expStore.TryRecordVerifiedField(curFp, "unity", "health", "SecretHeroHealth", "engine_field", "Player.Health", "Float32", "user_manual");
            expStore.RecordPatchOutcome(curFp, "op|subss:mem_xmm", "nop_patch", effectConfirmed: false, sharedFuncObserved: true, failureReason: "SecretBossImmortal");
            expStore.RecordPatchOutcome(curFp, "op|subss:mem_xmm", "code_injection_hook", effectConfirmed: true, sharedFuncObserved: false);

            var diag = expStore.GetDiagnosticsSummary(curFp);
            check(diag.DatabaseExists && diag.FingerprintCount == 2 && diag.TotalSessionCount == 2
                && diag.TotalFieldExperiences == 3 && diag.ActiveFieldCount == 1
                && diag.StaleFieldCount == 1 && diag.NeedsReverifyFieldCount == 1
                && diag.TotalPatchOutcomes == 2 && diag.ConfirmedPatchCount == 1 && diag.SideEffectPatchCount == 1
                && diag.AverageFieldConfidence > 0.5 && diag.ByLocatorKind.Count == 3
                && diag.CurrentGame is { ActiveFields: 1, SideEffectPatches: 1, EngineFamily: "unity" },
                "v117 LocalExperienceStore.GetDiagnosticsSummary computes exact aggregates and current-game breakdown");

            var kwRows = expStore.ListAllExperiences("all", 50, 0, "SecretHero", null);
            var fpRows = expStore.ListAllExperiences("all", 50, 0, null, curFp);
            var motifOut = expStore.GetPatchOutcomeSummaryForMotif("op|subss:mem_xmm", curFp);
            check(kwRows.Count == 1 && kwRows[0].Label == "SecretHeroHealth"
                && fpRows.Count == 3
                && motifOut is { TotalOutcomes: 2, ConfirmedCount: 1, SideEffectCount: 1, CurrentGameSideEffectCount: 1 },
                "v117 LocalExperienceStore supports keyword filter, current-game filter, and per-motif outcome lookup");

            // 3. DecisionIndexStore diagnostics: missing, unverified, and valid
            var missingIdx = new DecisionIndexStore(Path.Combine(dir, "missing.sqlite")).GetDiagnosticsSummary();
            check(!missingIdx.FileExists && !missingIdx.IsValidated && missingIdx.FailureReason == "missing_file",
                "v117 DecisionIndexStore reports missing_file cleanly");

            string badIdxPath = Path.Combine(dir, "unverified.sqlite");
            CreateFixtureDecisionDb(badIdxPath, zeroGameNamesVerified: false);
            var badIdx = new DecisionIndexStore(badIdxPath).GetDiagnosticsSummary();
            check(badIdx.FileExists && !badIdx.IsValidated && badIdx.FailureReason == "unverified_zero_game_names",
                "v117 DecisionIndexStore reports unverified_zero_game_names fail-closed");

            string okIdxPath = Path.Combine(dir, "decision-index.sqlite");
            CreateFixtureDecisionDb(okIdxPath, zeroGameNamesVerified: true);
            var okStore = new DecisionIndexStore(okIdxPath);
            var okIdx = okStore.GetDiagnosticsSummary();
            var detailed = okStore.QueryOpcodeMotifDetailed(["subss [rcx+0x10], xmm0"]);
            check(okIdx.FileExists && okIdx.IsValidated && okIdx.FailureReason == ""
                && okIdx.DominantMethods.Count >= 1 && okIdx.TopAnchors.Count >= 1 && okIdx.EngineCoverage.Count >= 1
                && detailed.LookupKeys.Count >= 2 && detailed.Match is not null && detailed.MatchedKey is not null
                && okStore.ListAvailableAnchorConcepts().Contains("health")
                && okStore.ListAvailableEngineClasses().Contains("generic")
                && okStore.ListAvailableDiscoveryConcepts().Contains("currency"),
                "v117 DecisionIndexStore diagnostics, detailed motif cascade, and dynamic option lists work end-to-end");

            // 4. Telemetry & strictly redacted summary
            var tel = new DecisionLayerTelemetry();
            tel.RecordExperienceQuery(true);
            tel.RecordExperienceQuery(false);
            tel.RecordMotifQuery(true, highRiskWarning: true);
            tel.RecordNeighborQuery(true);
            tel.RecordDiscoveryQuery(false);
            var snap = tel.Snapshot();
            check(snap.TotalQueries == 5 && snap.TotalHits == 3 && Math.Abs(snap.OverallHitRate - 0.6) < 0.001 && snap.HighRiskWarningsShown == 1,
                "v117 DecisionLayerTelemetry tracks lock-free query/hit/warning counts accurately");

            string redacted = LocalExperienceStore.BuildRedactedDiagnosticsText(diag, okIdx, snap);
            check(redacted.Contains("fingerprints=2", StringComparison.Ordinal)
                && redacted.Contains("catalog=v1.0.0-test", StringComparison.Ordinal)
                && redacted.Contains("total_hits=3", StringComparison.Ordinal)
                && !redacted.Contains("SecretGameAlpha", StringComparison.OrdinalIgnoreCase)
                && !redacted.Contains("PrivateLabelHP", StringComparison.OrdinalIgnoreCase)
                && !redacted.Contains("SecretHeroHealth", StringComparison.OrdinalIgnoreCase)
                && !redacted.Contains("SecretBossImmortal", StringComparison.OrdinalIgnoreCase)
                && !redacted.Contains(dir, StringComparison.OrdinalIgnoreCase),
                "v117 BuildRedactedDiagnosticsText contains aggregate diagnostics and zero private game/path/label leakage");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    static void VerifyMethodology(Action<bool,string> check)
    {
        int calls = 0;
        var tools = new TtcToolDispatcher();
        tools.RegisterMethodology(slug =>
        {
            calls++;
            return slug == "money"
                ? new([new("open_inventory_or_menu", 8, "Open the shop.")], new(15,9,4,2,"core"))
                : new([],null);
        });
        JsonElement Query(string json)
        {
            tools.ResetTurnBudget();
            var result = tools.DispatchFromModelAsync(new("r","ttc_query_methodology",json)).GetAwaiter().GetResult();
            var answer = JsonSerializer.Deserialize<JsonElement>(result.PayloadJson);
            check(result.PendingProposal == null && tools.ReadOnlyStepsUsed == 1 &&
                !answer.GetProperty("runtime_verified").GetBoolean(), "methodology consumes one read, never verified");
            return answer;
        }
        int diagnoses = 0;
        tools.RegisterDiscoveryGap((slug, _) =>
        {
            diagnoses++;
            return Task.FromResult(new TtcToolDispatcher.GapState(1, 2, "sparse",
                [new("scan", "Check value", slug == "money" ? "Int32" : "auto")]));
        });
        foreach (var input in new[] { "{}", """{"concept_slug":"money"}""", """{"write":1}""",
            """{"runtime_verified":true}""", """{"concept_slug":"../file"}""", "[]" })
        {
            tools.ResetTurnBudget();
            var reply = tools.DispatchFromModelAsync(new("g", "diagnose_discovery_gap", input)).GetAwaiter().GetResult();
            var data = JsonSerializer.Deserialize<JsonElement>(reply.PayloadJson);
            check(!data.GetProperty("runtime_verified").GetBoolean() && reply.PendingProposal == null &&
                tools.ReadOnlyStepsUsed == 1, "discovery diagnosis is read only");
            check(data.TryGetProperty("cards", out _) == (input == "{}" || input.Contains("money")), "gap inputs constrained");
        }
        check(diagnoses == 2, "untrusted arguments never trigger diagnosis");
        var actual = Query("""{"concept_slug":"MONEY"}""");
        check(actual.GetProperty("activation_hints")[0].GetProperty("mentions").GetInt32() == 8 &&
            actual.GetProperty("feature_demand").GetProperty("fling").GetInt32() == 4, "concept demand and activation");
        var absent = Query("""{"concept_slug":"unknown"}""");
        check(absent.GetProperty("activation_hints").GetArrayLength() == 0 &&
            absent.GetProperty("feature_demand").ValueKind == JsonValueKind.Null, "no local evidence");
        foreach (string bad in new[] { "{}", "[", "null", """{"concept_slug":0}""",
            """{"concept_slug":"../file"}""", """{"concept_slug":"money","concept_slug":"health"}""",
            """{"concept_slug":"money","runtime_verified":true}""" })
            check(Query(bad).TryGetProperty("error",out _) && calls == 2, "invalid hint arguments rejected");
        check(TtcToolDispatcher.BuildCompactToolProtocolGuide().Contains("ttc_query_methodology"),"read-only guide");
    }

    static void RunToolCatalogBoundaryChecks(Action<bool, string> check)
    {
        string[] readOnly = ["ttc_get_session_overview", "ttc_query_decision_index", "ttc_query_experience_store", "ttc_query_methodology", "diagnose_discovery_gap",
            "ttc_scan_exact", "ttc_scan_grouped", "ttc_read_neighborhood", "ttc_capture_dr0_writer",
            "ttc_list_engine_fields", "ttc_get_ranked_player_fields", "ttc_advise_r04_route", "ttc_list_scan_candidates", "ttc_read_memory_preview",
            "ttc_pointer_scan_readonly", "ttc_inspect_save_summary",
            "ttc_inspect_game_capabilities", "ttc_list_pack_entries", "ttc_read_pack_entry",
            "ttc_search_static_symbols", "ttc_inspect_binary_structure", "ttc_find_string_xrefs",
            "ttc_decompile_managed_method", "ttc_generate_aob_signature",
            "ttc_inspect_save_checksum", "ttc_lookup_game_dictionary", "ttc_relocate_static_anchor"];
        string[] confirm = ["ttc_propose_scalar_write", "ttc_verify_field_effect", "ttc_propose_code_patch", "ttc_propose_add_to_ttc_table", "ttc_propose_restore_all"];
        string[] rollback = ["ttc_propose_scalar_write", "ttc_verify_field_effect", "ttc_propose_code_patch"];
        var catalog = TtcToolDispatcher.Catalog.ToDictionary(t => t.Name, StringComparer.Ordinal);
        check(catalog.Keys.ToHashSet().SetEquals(readOnly.Concat(confirm)), "all tool identities have reviewed risk metadata");
        foreach (var name in readOnly.Concat(confirm))
        {
            var def = catalog[name];
            var risk = readOnly.Contains(name) ? TtcToolRiskLevel.ReadOnly : TtcToolRiskLevel.Mutating;
            check(def.RiskLevel == risk && def.RequiresRollbackPlan == rollback.Contains(name)
                && !string.IsNullOrWhiteSpace(def.DescriptionZh), "risk and rollback classification: " + name);
        }
        var gate = new TtcToolDispatcher();
        check(gate.MaxReadOnlySteps == 8 && new TtcToolDispatcher(0).MaxReadOnlySteps == 1
            && new TtcToolDispatcher(99).MaxReadOnlySteps == 32, "read-only default and inclusive budget clamps");
        var unbound = gate.DispatchFromModelAsync(new("u", readOnly[0], "{}")).GetAwaiter().GetResult();
        var unknown = gate.DispatchFromModelAsync(new("x", "unregistered", "{}")).GetAwaiter().GetResult();
        check(unbound.Status == TtcToolExecutionStatus.Rejected && unknown.Status == TtcToolExecutionStatus.UnknownTool
            && gate.ReadOnlyStepsUsed == 0, "unbound and unknown tools execute nothing and reserve no step");
        int reads = 0, writes = 0;
        foreach (var name in readOnly)
            gate.RegisterReadOnlyHandler(name, (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult("{}");
            });
        var responses = new TtcToolExecutionStatus[64];
        Parallel.For(0, responses.Length, i => responses[i] = gate.DispatchFromModelAsync(
            new(i.ToString(), readOnly[i % readOnly.Length], "{}")).GetAwaiter().GetResult().Status);
        check(responses.Count(r => r == TtcToolExecutionStatus.Succeeded) == 8 &&
            responses.Count(r => r == TtcToolExecutionStatus.BudgetExceeded) == 56 && gate.ReadOnlyStepsUsed == 8 && reads == 8,
            "64 concurrent read requests share exactly eight reservations");
        foreach (var name in confirm)
        {
            gate.RegisterMutatingHandler(name, a => new(name, name, "fixture", "preview", "undo fixture", a),
                (_, _) => { Interlocked.Increment(ref writes); return Task.FromResult("{}"); });
            var prior = writes;
            var proposal = gate.DispatchFromModelAsync(new("p-"+name, name, "{}")).GetAwaiter().GetResult();
            var duplicate = gate.DispatchFromModelAsync(new("q-"+name, name, "{}")).GetAwaiter().GetResult();
            check(proposal.Status == TtcToolExecutionStatus.RequiresExplicitUserConfirmation &&
                duplicate.Status == TtcToolExecutionStatus.Rejected && writes == prior, "explicit one-use proposal: " + name);
            Parallel.For(0, 8, _ => gate.ExecuteApprovedProposalAsync(name, true).GetAwaiter().GetResult());
            check(writes == prior + 1, "concurrent confirmations execute once: " + name);
        }
        gate.RegisterMutatingHandler(confirm[0], a => new("invalid", confirm[1], "", "", "", a), (_, _) => Task.FromResult("{}"));
        check(gate.DispatchFromModelAsync(new("swap", confirm[0], "{}")).GetAwaiter().GetResult().Status
            == TtcToolExecutionStatus.Rejected, "reject a builder that redirects to another tool");
        gate.RegisterMutatingHandler(confirm[0], args => new("invalid", confirm[0], "fixture", "preview", "", args),
            (_, _) => Task.FromResult("{}"));
        check(gate.DispatchFromModelAsync(new("missing-rollback", confirm[0], "{}")).GetAwaiter().GetResult().Status
            == TtcToolExecutionStatus.Rejected, "required rollback summary cannot be empty");
        using var building = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        gate.RegisterMutatingHandler(confirm[0], args =>
        {
            building.Set();
            if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("fixture builder timed out");
            return new("old-turn", confirm[0], "fixture", "preview", "undo fixture", args);
        }, (_, _) => Task.FromResult("{}"));
        var old = Task.Run(() => gate.DispatchFromModelAsync(new("old", confirm[0], "{}")));
        try
        {
            if (!building.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("fixture builder did not start");
            gate.ResetTurnBudget();
        }
        finally { resume.Set(); }
        check(old.GetAwaiter().GetResult().Status == TtcToolExecutionStatus.Rejected,
            "a proposal finishing after a turn reset is never installed");
        gate.DispatchFromModelAsync(new("pending", confirm[1], "{}")).GetAwaiter().GetResult();
        gate.ResetTurnBudget();
        check(gate.ReadOnlyStepsUsed == 0 && gate.ExecuteApprovedProposalAsync(confirm[1], true).GetAwaiter().GetResult().Status
            == TtcToolExecutionStatus.Rejected, "new turn resets reads and invalidates pending proposals");
    }

    static void RunAgentToolDispatcherChecks(Action<bool, string> check)
    {
        var dispatcher = new TtcToolDispatcher(maxReadOnlyStepsPerTurn: 2);
        int mutationExecuted = 0;

        dispatcher.RegisterReadOnlyHandler("ttc_get_session_overview", (_, _) => Task.FromResult("""{"engine":"native_x64"}"""));
        dispatcher.RegisterMutatingHandler(
            "ttc_propose_code_patch",
            args => new TtcPendingMutationProposal("prop-1", "ttc_propose_code_patch", "0x14001234", "NOP 5B", "退出还原原字节", args),
            (_, _) => { mutationExecuted++; return Task.FromResult("""{"applied":true}"""); });

        // ReadOnly succeeds within budget, then blocks at step 3
        var r1 = dispatcher.DispatchFromModelAsync(new("c1", "ttc_get_session_overview", "{}")).GetAwaiter().GetResult();
        var r2 = dispatcher.DispatchFromModelAsync(new("c2", "ttc_get_session_overview", "{}")).GetAwaiter().GetResult();
        var r3 = dispatcher.DispatchFromModelAsync(new("c3", "ttc_get_session_overview", "{}")).GetAwaiter().GetResult();
        check(r1.Status == TtcToolExecutionStatus.Succeeded && r2.Status == TtcToolExecutionStatus.Succeeded
            && r3.Status == TtcToolExecutionStatus.BudgetExceeded,
            "TtcToolDispatcher enforces ReadOnly per-turn step budget");

        // Mutating tool NEVER runs directly from model dispatch
        var mReq = dispatcher.DispatchFromModelAsync(new("c4", "ttc_propose_code_patch", """{"rip":"0x14001234"}""")).GetAwaiter().GetResult();
        check(mReq.Status == TtcToolExecutionStatus.RequiresExplicitUserConfirmation
            && mReq.PendingProposal is { ProposalId: "prop-1" } && mutationExecuted == 0,
            "TtcToolDispatcher blocks direct LLM mutation and creates explicit confirmation proposal");

        // User rejection cancels proposal without invoking executor
        var rej = dispatcher.ExecuteApprovedProposalAsync("prop-1", explicitUserApproved: false).GetAwaiter().GetResult();
        check(rej.Status == TtcToolExecutionStatus.Rejected && mutationExecuted == 0,
            "TtcToolDispatcher honors user rejection without executing mutation");

        // A new turn needs a fresh proposal ID, even after an explicit decline.
        dispatcher.ResetTurnBudget();
        dispatcher.RegisterMutatingHandler("ttc_propose_code_patch",
            args => new("prop-2", "ttc_propose_code_patch", "fixture", "preview", "undo", args),
            (_, _) => { mutationExecuted++; return Task.FromResult("{}"); });
        var mReq2 = dispatcher.DispatchFromModelAsync(new("c5", "ttc_propose_code_patch", """{"rip":"0x14001234"}""")).GetAwaiter().GetResult();
        var ok = dispatcher.ExecuteApprovedProposalAsync(mReq2.PendingProposal!.ProposalId, explicitUserApproved: true).GetAwaiter().GetResult();
        check(ok.Status == TtcToolExecutionStatus.Succeeded && mutationExecuted == 1,
            "TtcToolDispatcher executes mutation only after explicit user approval");

        // v116 expanded catalog: ttc_list_scan_candidates is ReadOnly, ttc_propose_scalar_write requires approval, protocol guide lists both
        dispatcher.ResetTurnBudget();
        dispatcher.RegisterReadOnlyHandler("ttc_list_scan_candidates", (_, _) => Task.FromResult("""{"count":1,"candidates":[]}"""));
        var scanRes = dispatcher.DispatchFromModelAsync(new("c6", "ttc_list_scan_candidates", "{}")).GetAwaiter().GetResult();
        var writeProp = dispatcher.DispatchFromModelAsync(new("c7", "ttc_propose_scalar_write", """{"scope":"scan","target":"1000:Int32","new_value":"999"}""")).GetAwaiter().GetResult();
        string guide = TtcToolDispatcher.BuildCompactToolProtocolGuide();
        check(scanRes.Status == TtcToolExecutionStatus.Succeeded
            && writeProp.Status == TtcToolExecutionStatus.RequiresExplicitUserConfirmation
            && guide.Contains("ttc_list_scan_candidates", StringComparison.Ordinal)
            && guide.Contains("ttc_propose_scalar_write", StringComparison.Ordinal),
            "v116 expanded Page 4 tool suite supports scan candidate readout, gated scalar write proposal, and compact protocol guide");

        // v175-w11 P2-8: Throwing ReadOnly & mutation handlers must return structured Rejected JSON without aborting batch
        dispatcher.ResetTurnBudget();
        dispatcher.RegisterReadOnlyHandler("ttc_list_engine_fields", (_, _) => throw new IOException("simulated_read_fail"));
        var errRo = dispatcher.DispatchFromModelAsync(new("err-ro", "ttc_list_engine_fields", "{}")).GetAwaiter().GetResult();
        var nextOk = dispatcher.DispatchFromModelAsync(new("after-err", "ttc_list_scan_candidates", "{}")).GetAwaiter().GetResult();
        dispatcher.RegisterMutatingHandler(
            "ttc_propose_restore_all",
            args => new TtcPendingMutationProposal("prop-err", "ttc_propose_restore_all", "PID 1", "restore", "idempotent", args),
            (_, _) => throw new InvalidOperationException("simulated_mut_fail"));
        var mutProp = dispatcher.DispatchFromModelAsync(new("err-mut-p", "ttc_propose_restore_all", "{}")).GetAwaiter().GetResult();
        var errMut = dispatcher.ExecuteApprovedProposalAsync("prop-err", explicitUserApproved: true).GetAwaiter().GetResult();
        check(errRo.Status == TtcToolExecutionStatus.Rejected && errRo.PayloadJson.Contains("tool_handler_exception", StringComparison.Ordinal)
            && nextOk.Status == TtcToolExecutionStatus.Succeeded
            && mutProp.Status == TtcToolExecutionStatus.RequiresExplicitUserConfirmation
            && errMut.Status == TtcToolExecutionStatus.Rejected && errMut.PayloadJson.Contains("mutation_executor_exception", StringComparison.Ordinal),
            "v175-w11: P2-8 TtcToolDispatcher isolates handler & executor exceptions into structured Rejected JSON without aborting batch");

        // v128 old-game ReadOnly tools: Hex/Disasm preview, 1-3 level pointer scan, and Save summary
        var v128Dispatcher = new TtcToolDispatcher(maxReadOnlyStepsPerTurn: 4);
        v128Dispatcher.RegisterReadOnlyHandler("ttc_read_memory_preview", (_, _) => Task.FromResult("""{"readable":true,"hex":[],"disasm":[]}"""));
        v128Dispatcher.RegisterReadOnlyHandler("ttc_pointer_scan_readonly", (_, _) => Task.FromResult("""{"count":1,"chains":[]}"""));
        v128Dispatcher.RegisterReadOnlyHandler("ttc_inspect_save_summary", (_, _) => Task.FromResult("""{"opened":true,"format":"Unknown"}"""));
        var memRes = v128Dispatcher.DispatchFromModelAsync(new("v128-1", "ttc_read_memory_preview", """{"address":"0x4B077C"}""")).GetAwaiter().GetResult();
        var ptrRes = v128Dispatcher.DispatchFromModelAsync(new("v128-2", "ttc_pointer_scan_readonly", """{"target_address":"0x2C8001C"}""")).GetAwaiter().GetResult();
        var saveRes = v128Dispatcher.DispatchFromModelAsync(new("v128-3", "ttc_inspect_save_summary", "{}")).GetAwaiter().GetResult();
        check(memRes.Status == TtcToolExecutionStatus.Succeeded
            && ptrRes.Status == TtcToolExecutionStatus.Succeeded
            && saveRes.Status == TtcToolExecutionStatus.Succeeded
            && v128Dispatcher.ReadOnlyStepsUsed == 3
            && guide.Contains("ttc_read_memory_preview", StringComparison.Ordinal)
            && guide.Contains("ttc_pointer_scan_readonly", StringComparison.Ordinal)
            && guide.Contains("ttc_inspect_save_summary", StringComparison.Ordinal)
            && guide.Contains("ttc_inspect_game_capabilities", StringComparison.Ordinal)
            && guide.Contains("ttc_find_string_xrefs", StringComparison.Ordinal)
            && guide.Contains("ttc_decompile_managed_method", StringComparison.Ordinal)
            && guide.Contains("ttc_generate_aob_signature", StringComparison.Ordinal)
            && guide.Contains("ttc_inspect_save_checksum", StringComparison.Ordinal)
            && guide.Contains("ttc_lookup_game_dictionary", StringComparison.Ordinal)
            && guide.Contains("ttc_relocate_static_anchor", StringComparison.Ordinal),
            "v128/v164/v165/v167/v171 Page 4 read-only tools (Hex/Disasm, PointerScan, SaveSummary + 11 static reverse-recon/decompiler/AOB/dictionary/relocator tools) dispatch safely and appear in protocol guide");

        // v164/v165/v167/v171: verify all 11 static reverse-recon tools enforce ReadOnly contract & turn budget
        var v164Dispatcher = new TtcToolDispatcher(maxReadOnlyStepsPerTurn: 11);
        string[] v164Tools =
        [
            "ttc_inspect_game_capabilities", "ttc_list_pack_entries", "ttc_read_pack_entry",
            "ttc_search_static_symbols", "ttc_inspect_binary_structure", "ttc_find_string_xrefs",
            "ttc_decompile_managed_method", "ttc_generate_aob_signature",
            "ttc_inspect_save_checksum", "ttc_lookup_game_dictionary", "ttc_relocate_static_anchor"
        ];
        foreach (string tool in v164Tools)
            v164Dispatcher.RegisterReadOnlyHandler(tool, (_, _) => Task.FromResult("""{"ok":true}"""));
        bool allElevenOk = true;
        foreach (string tool in v164Tools)
        {
            var r = v164Dispatcher.DispatchFromModelAsync(new("v171-" + tool, tool, "{}")).GetAwaiter().GetResult();
            if (r.Status != TtcToolExecutionStatus.Succeeded) allElevenOk = false;
        }
        var overBudget = v164Dispatcher.DispatchFromModelAsync(new("v171-over", "ttc_relocate_static_anchor", "{}")).GetAwaiter().GetResult();
        check(allElevenOk && v164Dispatcher.ReadOnlyStepsUsed == 11 && overBudget.Status == TtcToolExecutionStatus.BudgetExceeded
            && guide.Contains("ttc_propose_add_to_ttc_table", StringComparison.Ordinal),
            "v171/v172 all 11 static reverse-recon AI tools + ttc_propose_add_to_ttc_table protocol guide verified");
    }

    static void CreateFixtureDecisionDb(string path, bool zeroGameNamesVerified)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $$"""
            CREATE TABLE index_metadata (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE opcode_motifs (
                motif_key TEXT PRIMARY KEY, motif_level TEXT NOT NULL, primary_op TEXT NOT NULL,
                dominant_method TEXT NOT NULL, method_probs_json TEXT NOT NULL,
                shared_func_risk_rate REAL NOT NULL, faction_guard_rate REAL NOT NULL,
                revert_required_rate REAL NOT NULL, distinct_game_count INTEGER NOT NULL,
                support_count INTEGER NOT NULL, guidance_zh TEXT NOT NULL
            );
            CREATE TABLE struct_cooccurrence (
                anchor_concept TEXT NOT NULL, neighbor_concept TEXT NOT NULL,
                offset_bucket TEXT NOT NULL, value_type TEXT NOT NULL,
                support_count INTEGER NOT NULL, distinct_game_count INTEGER NOT NULL,
                conditional_prob REAL NOT NULL,
                PRIMARY KEY (anchor_concept, neighbor_concept, offset_bucket, value_type)
            );
            CREATE TABLE discovery_archetype_priors (
                engine_class TEXT NOT NULL, concept_key TEXT NOT NULL, discovery_method TEXT NOT NULL,
                storage_width_hint TEXT NOT NULL, anti_snapback_method TEXT NOT NULL,
                recommended_contract TEXT NOT NULL, slg_multi_unit_rate REAL NOT NULL,
                support_count INTEGER NOT NULL, distinct_game_count INTEGER NOT NULL, confidence REAL NOT NULL,
                PRIMARY KEY (engine_class, concept_key, discovery_method, anti_snapback_method)
            );
            INSERT INTO index_metadata VALUES
                ('schema_version', 'decision_index/1'),
                ('catalog_version', 'v1.0.0-test'),
                ('opcode_motif_rows', '1'),
                ('struct_cooccurrence_rows', '1'),
                ('discovery_prior_rows', '1'),
                ('zero_game_names_verified', '{{(zeroGameNamesVerified ? "true" : "false")}}');
            INSERT INTO opcode_motifs VALUES
                ('op|subss:mem_xmm', 'primary_op', 'subss', 'code_injection_hook', '{"code_injection_hook":0.82}',
                 0.74, 0.41, 0.99, 42, 310, '跨42款游戏统计：高共享风险，首选代码洞守卫。');
            INSERT INTO struct_cooccurrence VALUES
                ('health', 'max_health', 'near_pos_4_16', 'Any', 240, 38, 0.62);
            INSERT INTO discovery_archetype_priors VALUES
                ('generic', 'currency', 'exact_scan', 'Int32', 'none', 'apply_and_lock', 0.05, 500, 60, 0.78);
            """;
        cmd.ExecuteNonQuery();
    }

    static void RunHelpLanguageChecks(Action<bool, string> verify)
    {
        string[] locales = ["zh-CN", "zh-TW", "en-US", "ru-RU", "ja-JP", "ko-KR", "es-ES"];
        string[] newHelpKeys = ["Guide.TroubleshootSteps", "Guide.ToolProbeSteps", "Guide.ToolConfirmSteps", "Guide.ToolExperienceSteps"];
        var assembly = typeof(DecisionAndExperienceChecks).Assembly;
        using var markup = assembly.GetManifestResourceStream("HelpContract.HelpGuidePanel.xaml")
            ?? throw new InvalidDataException("Missing help markup");
        var references = XDocument.Load(markup).Descendants().Attributes()
            .Select(a => Regex.Match(a.Value, @"^\{local:UiText ([\w.]+)\}$"))
            .Where(m => m.Success).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        verify(newHelpKeys.All(references.Contains) && references.Contains("Trouble.Entry")
            && references.Contains("Assistant.ApproveMutation") && references.Contains("Assistant.SaveExperience"),
            "The help page binds the troubleshooting and external-tool guidance to production resources");
        // PanelLanguage adds these nine shell captions after loading the JSON catalog.
        string[] shellKeys = ["Guide.QuickTitle", "Guide.TrainerExportTitle", "Guide.CePatchTitle", "Guide.ApiTitle",
            "Guide.SaveTitle", "Guide.FeedbackTitle", "Guide.CopyDiag", "Guide.ExportDiag", "Guide.TutorialBtn"];
        var reference = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            using var stream = assembly.GetManifestResourceStream($"HelpContract.{locale}.json")
                ?? throw new InvalidDataException($"Missing language resource {locale}");
            using var document = JsonDocument.Parse(stream);
            var strings = document.RootElement.EnumerateObject().ToDictionary(p => p.Name,
                p => p.Value.GetString() ?? string.Empty, StringComparer.Ordinal);
            if (locale == "zh-CN") reference = strings;
            verify(strings.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(reference.Keys)
                && strings.Values.All(s => !string.IsNullOrWhiteSpace(s)), $"{locale} static key parity and nonblank values");
            verify(references.Except(strings.Keys).ToHashSet(StringComparer.Ordinal).SetEquals(shellKeys)
                && strings["Guide.TroubleshootSteps"].Contains("3B Q10", StringComparison.Ordinal)
                && strings["Guide.TroubleshootSteps"].Contains("7B Q28", StringComparison.Ordinal)
                && strings["Guide.ToolProbeSteps"].Contains("8", StringComparison.Ordinal)
                && strings["Guide.ToolConfirmSteps"].Contains("100%", StringComparison.Ordinal),
                $"{locale} resolves every JSON-backed help binding and documents both tiers, the probe budget and byte rollback");
            string[] basics = ["Guide.Recommended", "Guide.Scanner", "Guide.Save", "Guide.Assistant",
                "Guide.Bounce", "Guide.Scene", "Guide.Reload", "Guide.Restore"];
            verify(basics.SelectMany(key => new[] {key, key+"Body"}).Append("Ux.EmptyOnboarding").All(key =>
                (key.StartsWith("Ux.", StringComparison.Ordinal) || references.Contains(key)) &&
                !Regex.IsMatch(strings[key], "IL2CPP|RTTI|Singleton|Int32|偏移|DR0|SIMD", RegexOptions.IgnoreCase)),
                $"{locale} four steps and FAQ use player language");
            verify(reference.All(pair => strings.TryGetValue(pair.Key, out var value)
                && FormatSlots(pair.Value).SequenceEqual(FormatSlots(value))), $"{locale} format placeholder parity");
        }

        static string[] FormatSlots(string text)
        {
            // Escaped literal braces are not arguments. Include repeated arguments, their alignment and format.
            if (!text.Contains('{') && !text.Contains('}')) return [];
            _ = CompositeFormat.Parse(text);
            return Regex.Matches(text.Replace("{{", string.Empty).Replace("}}", string.Empty), @"\{\d+(?:,-?\d+)?(?::[^{}]+)?\}")
                .Select(m => m.Value).Order(StringComparer.Ordinal).ToArray();
        }
    }

    static void RunTroubleshootExperienceLoop(Action<bool, string> verify)
    {
        var dir = Directory.CreateTempSubdirectory("cheatl-advisor-loop-");
        try
        {
            string decisionPath = Path.Combine(dir.FullName, "index.sqlite");
            string experiencePath = Path.Combine(dir.FullName, "experience.sqlite");
            CreateFixtureDecisionDb(decisionPath, zeroGameNamesVerified: true);
            var index = new DecisionIndexStore(decisionPath);
            var prior = index.QueryDiscoveryPriors("godot", "currency", 1).Single();
            var store = new LocalExperienceStore(experiencePath);
            string before = store.TouchGameFingerprint("FixtureGame", 1, 200, "godot");
            var ctx = new TroubleshootLiveContext("godot", prior.ConceptKey, 2, false, false, "",
                store.QueryFieldExperiences(before).Count, prior.DistinctGameCount, 0, prior.DiscoveryMethod);
            var advisor = new LocalTroubleshootAdvisor();
            var reply = advisor.AdviseAsync("Q3", ctx, null, null).GetAwaiter().GetResult();
            verify(!reply.UsedLocalModel && reply.Confidence == "high" && ctx.LocalExperienceHits == 0
                && reply.EvidenceUsed.Any(s => s.Contains(prior.DiscoveryMethod) && s.Contains(prior.DistinctGameCount.ToString()))
                && store.QueryFieldExperiences(before).Count == 0, "A real index hit informs the offline reply without persisting an unconfirmed suggestion");

            // This user-confirmed fixture locator belongs to the old build. The recipe is tracked separately.
            bool saved = store.TryRecordVerifiedField(before, ctx.EngineClass, ctx.FocusConcept, reply.Diagnosis,
                "pointer_chain", "fixture-wallet-slot", "Int32", "user_manual");
            bool savedRecipe = store.TryRecordVerifiedField(before, ctx.EngineClass, ctx.FocusConcept, reply.Diagnosis,
                "exact_scan_recipe", "fixture-recipe:" + reply.RecommendedAction, "Int32", "external_api_confirmed");
            var reopened = new LocalExperienceStore(experiencePath);
            var known = reopened.QueryFieldExperiences(before);
            var second = advisor.AdviseAsync("Q3", ctx with { LocalExperienceHits = known.Count }, null, null).GetAwaiter().GetResult();
            verify(saved && savedRecipe && known.Count == 2 && known.All(x => x.DisplayLabel == reply.Diagnosis)
                && second.EvidenceUsed.Any(s => s.Contains("2 条同游戏")), "Confirmed diagnosis is read from SQLite and used by the next offline consultation");

            string after = reopened.TouchGameFingerprint("FixtureGame", 2, 240, "godot");
            var old = reopened.QueryFieldExperiences(before, includeStale: true);
            verify(after != before && reopened.QueryFieldExperiences(before).Count == 0 && reopened.QueryFieldExperiences(after).Count == 0
                && old.Any(x => x.LocatorKind == "pointer_chain" && x.VersionStatus == "stale_version")
                && old.Any(x => x.LocatorKind == "exact_scan_recipe" && x.VersionStatus == "needs_reverify"),
                "Fingerprint update excludes both old results and distinguishes stale locators from recipes awaiting verification");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    static void RunTroubleshootAdvisorChecks(Action<bool, string> verify)
    {
        var q3b = LocalTroubleshootAdvisor.GetQuestionsForTier(use7BTier: false);
        var q7b = LocalTroubleshootAdvisor.GetQuestionsForTier(use7BTier: true);
        verify(q3b.Count == 10 && q7b.Count == 28,
            "LocalTroubleshootAdvisor exposes exactly Q10 for 3B and Q28 for 7B");

        verify(q7b.Select(q => q.Id).Distinct(StringComparer.Ordinal).Count() == 28
            && q7b.All(q => LocalTroubleshootAdvisor.ValidActions.Contains(q.DefaultAction) && q.DefaultSteps.Count >= 2),
            "All 28 troubleshoot questions have unique IDs, valid actions, and concrete steps");

        var ctx = new TroubleshootLiveContext("unity_il2cpp", "health", 42, true, true, "subss xmm0,[rax+0x18]", 2, 128, 0.76, "code_injection_hook");
        var advisor = new LocalTroubleshootAdvisor();
        var offline = advisor.AdviseAsync("Q4", ctx, null, null).GetAwaiter().GetResult();
        verify(!offline.UsedLocalModel && offline.QuestionId == "Q4" && offline.Confidence == "high" && offline.EvidenceUsed.Count >= 2,
            "LocalTroubleshootAdvisor produces enriched zero-VRAM offline diagnosis without Ollama");

        string[] actions =
        [
            "open_dr0", "switch_unknown_scan", "run_disambiguation", "open_dr0",
            "expand_struct_neighbors", "open_dr0", "switch_lock_verify", "switch_lock_verify",
            "open_dr0", "open_standalone_export", "open_dr0", "switch_unknown_scan",
            "switch_unknown_scan", "expand_struct_neighbors", "open_multi_scan", "open_dr0",
            "open_dr0", "expand_struct_neighbors", "open_dr0", "restore_all_patches",
            "open_dr0", "switch_lock_verify", "switch_lock_verify", "switch_lock_verify",
            "open_save_backup", "none", "switch_unknown_scan", "handoff_external_ai",
        ];
        for (int i = 0; i < actions.Length; i++)
        {
            string id = $"Q{i + 1}";
            string tier = i < 10 ? "3b_q10" : "7b_q28";
            var spec = q7b[i];
            var result = advisor.AdviseAsync(id, ctx, null, null).GetAwaiter().GetResult();
            verify(spec.Id == id && spec.Tier == tier && (i >= 10 || q3b[i].Id == id)
                && result is { UsedLocalModel: false } && result.QuestionId == id && result.Tier == tier
                && result.RecommendedAction == actions[i] && result.Steps.Count >= 2 && result.EvidenceUsed.Count > 0
                && !string.IsNullOrWhiteSpace(result.Diagnosis), $"{id} offline tier, evidence and pinned action");
            verify(spec.DefaultDiagnosis.Length is > 0 and <= 48 && spec.RiskWarning.Length <= 36
                && result.Diagnosis == spec.DefaultDiagnosis && result.RiskWarning == spec.RiskWarning,
                $"{id} catalog defaults satisfy the production UTF-16 limits");
            string valid = JsonSerializer.Serialize(new { question_id = id, tier, diagnosis = spec.DefaultDiagnosis,
                confidence = result.Confidence, evidence_used = new[] { "本地样本" }, steps = spec.DefaultSteps,
                recommended_action = actions[i], risk_warning = spec.RiskWarning });
            verify(LocalTroubleshootAdvisor.TryParseModelReply(valid, spec, "fixture", out var parsed)
                && parsed is { UsedLocalModel: true } && parsed.QuestionId == id && parsed.RecommendedAction == actions[i],
                $"{id} valid closed reply accepted");
        }

        var q4 = q7b[3];
        const string validJson = """{"question_id":"Q4","tier":"3b_q10","diagnosis":"诊断","confidence":"high","evidence_used":["观察"],"steps":["核对","复查"],"recommended_action":"open_dr0","risk_warning":""}""";
        static string Change(string key, JsonNode? value)
        {
            var json = JsonNode.Parse(validJson)!.AsObject();
            if (value is null) json.Remove(key); else json[key] = value;
            return json.ToJsonString();
        }
        var exactBounds = JsonNode.Parse(validJson)!.AsObject();
        exactBounds["diagnosis"] = new string('a', 46) + "🙂";
        exactBounds["risk_warning"] = new string('b', 34) + "🙂";
        verify(LocalTroubleshootAdvisor.TryParseModelReply(exactBounds.ToJsonString(), q4, "boundary", out _),
            "Both exact UTF-16 boundaries accept a two-unit character");
        exactBounds["diagnosis"] = new string('a', 47) + "🙂";
        verify(!LocalTroubleshootAdvisor.TryParseModelReply(exactBounds.ToJsonString(), q4, "boundary", out _),
            "A two-unit character over the diagnosis limit is rejected");
        var invalid = new Dictionary<string, string>
        {
            ["markdown fence"] = "```json\n" + validJson + "\n```",
            ["truncated JSON"] = validJson[..^1],
            ["diagnosis over 48"] = Change("diagnosis", new string('x', 49)),
            ["missing steps"] = Change("steps", null),
            ["wrong step type"] = Change("steps", new JsonArray("核对", 1)),
            ["empty evidence"] = Change("evidence_used", new JsonArray()),
            ["unknown question"] = Change("question_id", "Q29"),
            ["different question"] = Change("question_id", "Q5"),
            ["wrong tier"] = Change("tier", "7b_q28"),
            ["unknown action"] = Change("recommended_action", "unlisted_action"),
            ["other question's action"] = Change("recommended_action", "open_save_backup"),
            ["invalid confidence"] = Change("confidence", "certain"),
            ["missing risk"] = Change("risk_warning", null),
            ["long risk"] = Change("risk_warning", new string('x', 37)),
            ["extra field"] = Change("extra", "text"),
            ["duplicate key"] = validJson.Insert(1, "\"question_id\":\"Q4\",")
        };
        foreach (var (name, payload) in invalid)
        {
            verify(!LocalTroubleshootAdvisor.TryParseModelReply(payload, q4, "fixture", out var rejected) && rejected is null,
                $"Malformed reply rejected: {name}");
            using var handler = new StaticReplyHandler(payload);
            using var client = new HttpClient(handler);
            var fallback = advisor.AdviseAsync("Q4", ctx, "http://127.0.0.1", "fixture", client).GetAwaiter().GetResult();
            verify(handler.Calls == 1 && !fallback.UsedLocalModel && fallback.QuestionId == offline.QuestionId
                && fallback.RecommendedAction == offline.RecommendedAction && fallback.Diagnosis == offline.Diagnosis
                && fallback.Steps.SequenceEqual(offline.Steps) && fallback.EvidenceUsed.SequenceEqual(offline.EvidenceUsed),
                $"Malformed reply returns the offline result: {name}");
        }

        var remoteFallback = advisor.AdviseAsync("Q18", ctx, "https://example.com/v1", "fake-model").GetAwaiter().GetResult();
        verify(!remoteFallback.UsedLocalModel && remoteFallback.QuestionId == "Q18",
            "LocalTroubleshootAdvisor refuses non-loopback endpoints and safely degrades offline");

        // v193 Wave #33: TtcToolDispatcher protocol guide and handler coverage helpers
        var disp = new CheatL.Assistant.AgentTools.TtcToolDispatcher();
        string guide = CheatL.Assistant.AgentTools.TtcToolDispatcher.BuildCompactToolProtocolGuide();
        verify(guide.Contains("ttc_inspect_game_capabilities", StringComparison.Ordinal)
            && guide.Contains("apply_fixed_value", StringComparison.Ordinal)
            && disp.ListUnregisteredTools().Count == CheatL.Assistant.AgentTools.TtcToolDispatcher.Catalog.Count,
            "v193-w33: TtcToolDispatcher advertises static capabilities & apply_fixed_value and tracks handler coverage");
        disp.RegisterReadOnlyHandler("ttc_inspect_game_capabilities", (_, _) => Task.FromResult("{}"));
        verify(disp.HasHandler("ttc_inspect_game_capabilities")
            && !disp.HasHandler("ttc_get_session_overview")
            && disp.ListUnregisteredTools().Count == CheatL.Assistant.AgentTools.TtcToolDispatcher.Catalog.Count - 1,
            "v193-w33: TtcToolDispatcher.HasHandler and ListUnregisteredTools accurately track registered handlers");
    }

    sealed class StaticReplyHandler(string payload) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { message = new { content = payload } }))
            });
        }
    }
}
