using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using CheatL.AssistantTests;

if (args is ["--wave25"])
{
    int n = 0;
    await Wave25ExperienceChecks.Run((ok, name) =>
    {
        if (!ok) throw new InvalidDataException(name);
        n++;
    });
    Console.WriteLine($"COMPLETE {n} checks; offline Wave 25 memory");
    return;
}

if (args is ["--priors-v79-read" or "--priors-dir", var folder79])
{
    int checkedRows = 0;
    PriorPersistenceChecks.ReadSnapshot(folder79, (passed79, name) =>
    {
        if (!passed79) throw new InvalidDataException(name);
        checkedRows++;
        Console.WriteLine("PASS: " + name);
    }, args[0] == "--priors-v79-read");
    Console.WriteLine($"COMPLETE {checkedRows + 4} checks; immutable snapshot");
    return;
}

if (args.Length > 0 && args[0] is "--priors-dir" or "--priors-v79-read")
    throw new ArgumentException("Expected a single priors directory");

if (args is ["--decision-index-read", var decIdxPath])
{
    DecisionAndExperienceChecks.VerifyLiveDecisionIndexCatalog(decIdxPath);
    Console.WriteLine("COMPLETE 4 live decision-index checks; offline read-only SQLite only");
    return;
}

if (args is [("--l0-v40-read" or "--l0-v41-read" or "--l0-v42-read" or "--l0-v43-read" or "--l0-v44-read" or "--l0-v47-read" or "--l0-v48-read" or "--l0-v49-read" or "--l0-v4941-read" or "--l0-v50-read" or "--l0-v52-read" or "--l0-v53-read" or "--l0-v54-read" or "--l0-v55-read" or "--l0-v56-read" or "--l0-v57-read" or "--l0-v58-read" or "--l0-v59-read" or "--l0-v60-read" or "--l0-v61-read" or "--l0-v62-read" or "--l0-v63-read" or "--l0-v64-read" or "--l0-v65-read" or "--l0-v66-read" or "--l0-v67-read" or "--l0-v68-read" or "--l0-v69-read" or "--l0-v70-read" or "--l0-v71-read" or "--l0-v72-read" or "--l0-v73-read" or "--l0-v74-read" or "--l0-v75-read" or "--l0-v76-read" or "--l0-v77-read"), var v40Path])
{
    string expectedVersion = args[0] switch
    {
        "--l0-v77-read" => "v7.7",
        "--l0-v76-read" => "v7.6",
        "--l0-v75-read" => "v7.5",
        "--l0-v74-read" => "v7.4",
        "--l0-v73-read" => "v7.3",
        "--l0-v72-read" => "v7.2",
        "--l0-v71-read" => "v7.1",
        "--l0-v70-read" => "v7.0",
        "--l0-v69-read" => "v6.9",
        "--l0-v68-read" => "v6.8",
        "--l0-v67-read" => "v6.7",
        "--l0-v66-read" => "v6.6",
        "--l0-v65-read" => "v6.5",
        "--l0-v64-read" => "v6.4",
        "--l0-v63-read" => "v6.3",
        "--l0-v62-read" => "v6.2",
        "--l0-v61-read" => "v6.1",
        "--l0-v60-read" => "v6.0",
        "--l0-v59-read" => "v5.9",
        "--l0-v58-read" => "v5.8",
        "--l0-v57-read" => "v5.7",
        "--l0-v56-read" => "v5.6",
        "--l0-v55-read" => "v5.5",
        "--l0-v54-read" => "v5.4",
        "--l0-v53-read" => "v5.3",
        "--l0-v52-read" => "v5.2",
        "--l0-v50-read" => "v5.0",
        "--l0-v4941-read" => "v4.9.4.1",
        "--l0-v49-read" => "v4.9",
        "--l0-v48-read" => "v4.8",
        "--l0-v47-read" => "v4.7",
        "--l0-v44-read" => "v4.4",
        "--l0-v43-read" => "v4.3",
        "--l0-v42-read" => "v4.2",
        "--l0-v41-read" => "v4.1",
        _ => "v4.0"
    };
    var catalogStore = new L0PriorStore(v40Path);
    var snap = catalogStore.GetRankingSnapshot();
    if (snap.Status != L0PriorStatus.Available || snap.CatalogVersion != expectedVersion)
        throw new InvalidDataException("Product reader could not open the v4.0 catalog");
    Console.WriteLine($"PASS: product ranking loads {expectedVersion}");
    if (!snap.ModificationStrategies.Any(r => r.ActionHint == "observe_only" && r.MaterialCount >= 2))
        throw new InvalidDataException("Missing independently sourced observation");
    Console.WriteLine("PASS: reads multi-source observation strategies");
    if (snap.MatchComponent("unity", "component", "currenthp")?.ConceptId != "M-0232")
        throw new InvalidDataException("Inherited current health concept regressed");
    Console.WriteLine("PASS: inherited Unity health lookup");
    using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = v40Path, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly }.ToString());
    db.Open();
    using var query = db.CreateCommand();
    query.CommandText = "SELECT engine_family,symbol_token,concept_id,kind,role_tier,zh_label,confidence FROM prior_symbol_clues WHERE kind IN ('current','max','tuning') ORDER BY engine_family,symbol_token LIMIT 1";
    using (var row = query.ExecuteReader())
    {
        if (!row.Read()) throw new InvalidDataException("No typed v4.0 symbol");
        var symbol = snap.LegacySymbol(row.GetString(0), row.GetString(1));
        var direct = catalogStore.Query(row.GetString(0), "unknown", [row.GetString(1)]);
        if (symbol is null || symbol.ConceptId != row.GetString(2) || symbol.Kind != row.GetString(3)
            || symbol.RoleTier != row.GetString(4) || symbol.Label != row.GetString(5) || symbol.Confidence != row.GetDouble(6)
            || !direct.SymbolClues.Contains(symbol))
            throw new InvalidDataException($"Direct and ranking readers differ from the typed symbol on disk: sym={symbol}, directStatus={direct.Status}, directReason={direct.Reason}, directCount={direct.SymbolClues.Count}");
    }
    Console.WriteLine("PASS: direct and ranking queries reproduce all typed symbol metadata");
    query.CommandText = "SELECT engine_family,owner_class_token,field_token,kind FROM prior_component_field_semantics WHERE kind IN ('current','max','tuning') ORDER BY field_token LIMIT 1";
    using (var row = query.ExecuteReader())
        if (!row.Read() || snap.MatchComponent(row.GetString(0), row.GetString(1), row.GetString(2))?.Kind != row.GetString(3))
            throw new InvalidDataException("Component lookup lost its recorded field kind");
    Console.WriteLine("PASS: component ranking retains field kind");
    int checks = 5;
    if (expectedVersion is "v4.2" or "v4.3" or "v4.4" or "v4.7" or "v4.8" or "v4.9" or "v4.9.4.1" or "v5.0" or "v5.2" or "v5.3" or "v5.4" or "v5.5" or "v5.6" or "v5.7")
    {
        var archived = snap.ModificationStrategies.Where(s => s.TriggerPattern == "static_cluster_review").ToArray();
        int expectedGroups = expectedVersion == "v4.2" ? 128 : expectedVersion is "v4.9.4.1" or "v5.0" or "v5.2" or "v5.3" or "v5.4" or "v5.5" or "v5.6" or "v5.7" ? 4952 : 129;
        var legacyArchived = archived.Where(s => !s.StrategyKind.StartsWith("r04_", StringComparison.Ordinal)).ToArray();
        var r04Archived = archived.Where(s => s.StrategyKind.StartsWith("r04_", StringComparison.Ordinal)).ToArray();
        bool r04Unique = r04Archived.DistinctBy(s => (s.EngineFamily, s.SubGenre, s.StrategyKind)).Count() == r04Archived.Length;
        if ((expectedVersion == "v4.2" ? archived.Length != 128 : archived.Length < expectedGroups)
            || legacyArchived.Any(s => L0StrategyAdvisor.FindStaticObservation(snap, s.StrategyKind) != s
                || s.MaterialCount < 2 || s.ActionHint != "observe_only")
            || r04Archived.Any(s => L0StrategyAdvisor.FindStaticObservation(snap, s.StrategyKind) is null
                || s.MaterialCount < 25 || s.ActionHint != "observe_only")
            || !r04Unique
            || (expectedVersion is "v4.9.4.1" or "v5.0" or "v5.2" or "v5.3" or "v5.4" or "v5.5" or "v5.6" or "v5.7" && r04Archived.Length != 102))
            throw new InvalidDataException("A static cluster evidence group failed its production read contract");
        Console.WriteLine($"PASS: all {archived.Length} source-bound static strategy groups ({r04Archived.Length} R-04 multi-engine/genre) round-trip through the evidence lookup");
        checks++;
        var result = L0StrategyAdvisor.Match(snap, "unknown", "unknown", "unrelated", "unrelated", "unrelated", "int");
        if (result != null && archived.Any(s => s.StrategyKind == result.StrategyKind))
            throw new InvalidDataException("Static source classification dispatched as a field recommendation");
        Console.WriteLine("PASS: historical classifications do not select runtime field actions");
        checks++;
    }
    if (expectedVersion == "v4.4")
    {
        var matcher = L0NativeStructMatcher.Load(v40Path);
        if (matcher.ClassRoleCount < 900 || matcher.StructLayoutCount < 1100)
            throw new InvalidDataException("v4.4 native matcher missing distilled classes or layouts");
        var vec3 = matcher.AnalyzeNeighborhood([
            new(4, "+0x04", "Float32", 1.5),
            new(8, "+0x08", "Float32", 2.5)
        ], "Float32", 0.5);
        if (vec3.MatchedLayout is not { IsScaffoldOrNoise: true })
            throw new InvalidDataException("v4.4 layout matcher failed to flag Float32x3 vector noise");
        Console.WriteLine($"PASS: L0NativeStructMatcher loaded {matcher.ClassRoleCount} class roles and {matcher.StructLayoutCount} struct layouts and matched Float32x3 noise");
        checks++;
    }
    bool isV5Plus = expectedVersion.StartsWith("v5.", StringComparison.Ordinal)
        || expectedVersion.StartsWith("v6.", StringComparison.Ordinal)
        || expectedVersion.StartsWith("v7.", StringComparison.Ordinal);
    if (isV5Plus || expectedVersion is "v4.7" or "v4.8" or "v4.9" or "v4.9.4.1")
    {
        var audit = L0PriorQualityGate.Audit(v40Path, new L0AuditPolicy($"{expectedVersion}-read-check", [], []));
        if (!audit.Passed)
            throw new InvalidDataException($"L0 {expectedVersion} quality gate failed: {string.Join(", ", audit.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}={c.Evidence}"))}");
        Console.WriteLine($"PASS: L0 {expectedVersion} quality gate passed all {audit.Checks.Count}/8 checks");
        checks++;
        if (!snap.HasLexicalFieldKeys)
            throw new InvalidDataException($"{expectedVersion} must retain HasLexicalFieldKeys=true");
        if (!snap.StoragePatterns.Any(p => p.EngineFamily == "goldsrc" && p.PatternId == "goldsrc_entvars_float_vitals")
            || !snap.StoragePatterns.Any(p => p.EngineFamily == "re_engine")
            || !snap.StoragePatterns.Any(p => p.EngineFamily == "gamemaker"))
            throw new InvalidDataException($"{expectedVersion} missing validated engine storage patterns");
        if (snap.LegacyPattern("xna", "unknown", "M-0003") is null
            || snap.LegacyPattern("gamemaker", "unknown", "M-0003") is null)
            throw new InvalidDataException($"{expectedVersion} missing newly labeled xna/gamemaker engine patterns");
        Console.WriteLine($"PASS: L0 {expectedVersion} loads validated engine storage rules and newly labeled engine patterns");
        checks++;
    }
    if (isV5Plus || expectedVersion is "v4.8" or "v4.9" or "v4.9.4.1")
    {
        var hp = L0StrategyAdvisor.Match(snap, "godot", "action_combat", "data", "health", "health", "Float64");
        var money = L0StrategyAdvisor.Match(snap, "unity", "rpg", "hero", "gold", "gold", "Int32");
        var exp = L0StrategyAdvisor.Match(snap, "unreal", "rpg", "player", "exp", "exp", "Int32");
        var iron = L0StrategyAdvisor.Match(snap, "godot", "survival_crafting", "data", "iron", "iron", "Float64");
        var stamina = L0StrategyAdvisor.Match(snap, "unreal", "action_combat", "actor", "stamina", "stamina", "Float32");
        var sp = L0StrategyAdvisor.Match(snap, "unity", "rpg", "hero", "skillpoints", "skill_points", "Int32");
        var dmg = L0StrategyAdvisor.Match(snap, "custom_native", "action_combat", "unit", "damage", "damage", "Float32");
        if (hp is not { PolicyHint: AdvisedActionPolicy.LockOnly, StrategyKind: "codex_fling_health_lock" }
            || money is not { PolicyHint: AdvisedActionPolicy.ApplyAndLock, StrategyKind: "codex_fling_currency_trigger" }
            || exp is not { PolicyHint: AdvisedActionPolicy.ApplyOnly, StrategyKind: "codex_fling_exp_trigger" }
            || iron is not { PolicyHint: AdvisedActionPolicy.ApplyOnly, StrategyKind: "codex_fling_inventory_owned" }
            || stamina is not { PolicyHint: AdvisedActionPolicy.LockOnly, StrategyKind: "codex_fling_gauge_lock" }
            || sp is not { PolicyHint: AdvisedActionPolicy.ApplyOnly, StrategyKind: "codex_fling_points_trigger" }
            || dmg is not { PolicyHint: AdvisedActionPolicy.ApplyAndLock, StrategyKind: "codex_fling_damage_restore" })
            throw new InvalidDataException($"v4.8 Codex FLiNG strategies mismatch: hp={hp}, money={money}, exp={exp}, iron={iron}, stamina={stamina}, sp={sp}, dmg={dmg}");
        Console.WriteLine("PASS: L0 v4.8 Codex FLiNG trigger & safety strategies match across Godot/Unity/Unreal/Native with exact policy hints (LockOnly/ApplyOnly/ApplyAndLock)");
        checks++;
    }
    if (isV5Plus || expectedVersion is "v4.9" or "v4.9.4.1")
    {
        var cd = L0StrategyAdvisor.Match(snap, "unity", "action_combat", "skill", "cooldown", "cooldown", "Float32");
        var sh = L0StrategyAdvisor.Match(snap, "unreal", "action_combat", "actor", "shield", "shield", "Float32");
        var dur = L0StrategyAdvisor.Match(snap, "godot", "survival_crafting", "gear", "durability", "durability", "Float32");
        var spd = L0StrategyAdvisor.Match(snap, "custom_native", "action_combat", "mover", "movespeed", "move_speed", "Float32");
        var crit = L0StrategyAdvisor.Match(snap, "unity", "rpg", "hero", "critrate", "crit_rate", "Float32");
        var wood = L0StrategyAdvisor.Match(snap, "godot", "survival_crafting", "stock", "wood", "wood", "Int32");
        var maxhp = L0StrategyAdvisor.Match(snap, "unreal", "action_combat", "actor", "maxhealth", "max_health", "Float32");
        var lvl = L0StrategyAdvisor.Match(snap, "unity", "rpg", "hero", "playerlevel", "player_level", "Int32");
        var ammo = L0StrategyAdvisor.Match(snap, "custom_native", "fps", "weapon", "ammo", "ammo", "Int32");
        if (cd is not { PolicyHint: AdvisedActionPolicy.LockOnly, StrategyKind: "r03_cooldown_timer_zero_lock" }
            || sh is not { PolicyHint: AdvisedActionPolicy.LockOnly, StrategyKind: "r03_survival_shield_armor_lock" }
            || dur is not { PolicyHint: AdvisedActionPolicy.LockOnly, StrategyKind: "r03_durability_weight_lock" }
            || spd is not { PolicyHint: AdvisedActionPolicy.ApplyAndLock, StrategyKind: "r03_movement_speed_jump_apply" }
            || crit is not { PolicyHint: AdvisedActionPolicy.ApplyAndLock, StrategyKind: "r03_crit_combat_scale_apply" }
            || wood is not { PolicyHint: AdvisedActionPolicy.ApplyOnly, StrategyKind: "r03_craft_build_resource_apply" }
            || maxhp is not { PolicyHint: AdvisedActionPolicy.ApplyAndLock, StrategyKind: "r03_max_health_faction_guard" }
            || lvl is not { PolicyHint: AdvisedActionPolicy.ApplyOnly, StrategyKind: "r03_level_progression_apply" }
            || ammo is not { PolicyHint: AdvisedActionPolicy.ApplyAndLock, StrategyKind: "r03_ammo_clip_dynamic_lock" })
            throw new InvalidDataException($"v4.9 R-03 deep-sweep strategies mismatch: cd={cd}, sh={sh}, dur={dur}, spd={spd}, crit={crit}, wood={wood}, maxhp={maxhp}, lvl={lvl}, ammo={ammo}");
        Console.WriteLine("PASS: L0 v4.9 all 9 R-03 deep-sweep cross-game strategies match with exact policy hints");
        checks++;
    }
    if (isV5Plus || expectedVersion is "v4.9.4.1")
    {
        if (snap.ModificationStrategies.Count < 5012)
            throw new InvalidDataException($"{expectedVersion} expected >= 5012 strategies, got {snap.ModificationStrategies.Count}");
        Console.WriteLine($"PASS: L0 {expectedVersion} loads all {snap.ModificationStrategies.Count} strategies (+102 R-04 static review entries)");
        if ((isV5Plus && expectedVersion != "v5.0"))
        {
            if (snap.LegacyPattern("dotnet_clr", "unknown", "M-0003") is null
                || !snap.StoragePatterns.Any(p => p.EngineFamily == "dotnet_clr"))
                throw new InvalidDataException($"{expectedVersion} missing dotnet_clr engine patterns or storage rules");
            if (snap.ModificationStrategies.Any(s => s.EngineFamily == "emulator")
                || snap.StoragePatterns.Any(p => p.EngineFamily == "emulator"))
                throw new InvalidDataException($"{expectedVersion} leaked emulator rows into PC prior catalog");
            Console.WriteLine($"PASS: L0 {expectedVersion} loads dotnet_clr patterns & storage rules with zero emulator contamination");
            checks++;
        }
        checks++;
    }
    if (expectedVersion is "v4.1" or "v4.2" or "v4.3" or "v4.4" or "v4.7" or "v4.8" or "v4.9" or "v4.9.4.1")
    {
        void Verify(bool pass, string name)
        {
            if (!pass) throw new InvalidDataException(name);
            Console.WriteLine("PASS: " + name);
            checks++;
        }
        foreach ((string display, string id) in new[] { ("No Spread", "M-0018"), ("Infinite SP", "M-0030"),
                     ("伤害倍率", "M-0012"), ("3PT Success", "M-0018") })
            Verify(snap.MatchComponent("unknown", "unknown", display) is { Kind: "tuning", MaterialCount: >= 2 } field
                && field.ConceptId == id, $"multi-original lexical lookup of {display}");
        Verify(snap.MatchComponent("unknown", "unknown", "One Hit Kill") is null &&
               snap.MatchComponent("unknown", "unknown", "Current SP") is null, "disputed concepts receive no new field match");
        query.CommandText = "SELECT engine_family,owner_class_token,field_token,concept_id,kind FROM prior_component_field_semantics";
        using var rows = query.ExecuteReader();
        int n = 0;
        while (rows.Read())
        {
            var match = snap.MatchComponent(rows.GetString(0), rows.GetString(1), rows.GetString(2));
            if (match is null || match.ConceptId != rows.GetString(3) || match.Kind != rows.GetString(4))
                throw new InvalidDataException("A published component field was lost by the production reader");
            n++;
        }
        Verify(n > 2058, $"production reader round-trips all {n} component rows");
        Verify(L0LexicalField.FromDisplay("Slot 2") != L0LexicalField.FromDisplay("Slot 3")
            && L0LexicalField.FromDisplay("Rate 1.5") != L0LexicalField.FromDisplay("Rate 15")
            && L0LexicalField.FromDisplay("Rate -2") != L0LexicalField.FromDisplay("Rate +2")
            && L0LexicalField.FromDisplay("Rate 5%") != L0LexicalField.FromDisplay("Rate 5")
            && L0LexicalField.FromDisplay("9.5%") == ""
            && L0LexicalField.FromDisplay("属性/路径") == "", "numeric distinctions and invalid syntax");
    }
    Console.WriteLine($"COMPLETE {checks} checks; offline L0 {expectedVersion} ranking reader");
    return;
}

if (args is ["--l0-v39-read", var frozenSnapshot])
{
    var snap = new L0PriorStore(frozenSnapshot).GetRankingSnapshot();
    if (snap.Status != L0PriorStatus.Available ||
        !snap.ModificationStrategies.Any(r => r.TriggerPattern.StartsWith("lexical_", StringComparison.Ordinal)) ||
        snap.MatchComponent("unity", "component", "currenthp")?.ConceptId != "M-0232")
        throw new InvalidDataException("Missing v3.9 data via the product ranking reader");
    Console.WriteLine("PASS: product ranking loads static strategies and matches Unity current health");
    Console.WriteLine("COMPLETE 1 check; offline L0 v3.9 ranking reader");
    return;
}

if (args.Contains("--audit-l0", StringComparer.Ordinal))
{
    Environment.ExitCode = L0PriorQualityGate.RunCommand(args);
    return;
}

if(args.Contains("--steam-metadata-smoke"))
{
    var publicProfile=await GameProfiles.MatchSteamAsync(new(AppId:"1942280"),default);
    Console.WriteLine(JsonSerializer.Serialize(new{publicProfile.AppId,publicProfile.ChineseName,publicProfile.EnglishName,publicProfile.Gameplay,publicProfile.Source}));return;
}
int passed=0;
void Check(bool condition,string name){if(!condition)throw new Exception("FAIL "+name);Console.WriteLine("PASS "+name);passed++;}
const string TestKey="synthetic-credential-not-a-real-key";
var draft=AiDraft.Create(false,"解释字段","stat_damage=-400；来源值，实际效果未确认");
Check(draft.Preview.Contains("-400") && draft.Preview.Contains("推测") && draft.Preview.Contains("不能执行修改"),"preview includes complete rules and selected context only");
Check(AiDraft.Create(true,"+10 luck, -2% damage","","English").System.Contains("English"),"translation preserves signs, units and identifiers and supports explicit target language");
foreach(string endpoint in new[]{"https://user:pass@example.com/v1","https://example.com/v1?key=test","http://example.com/v1","file:///C:/test","https://example.com/v1/chat/completions"})
{try{new AiConnection(endpoint,"model",TestKey).Validate();throw new Exception("accepted invalid endpoint");}catch(ArgumentException){Check(true,"reject ambiguous or credential-bearing endpoint");}}
Check(new AiConnection("http://127.0.0.1:1234/v1","local","").Validate().IsLoopback,"local no-key endpoint is explicit");
try{AiDraft.Create(false,new string('a',AiDraft.MaxInputChars+1),"");throw new Exception("accepted oversized input");}catch(ArgumentException){Check(true,"input cap enforced before network");}
var config=new AiConnection("https://example.invalid/v1","synthetic-model",TestKey);
string success="""{"id":"chatcmpl-test","object":"chat.completion","created":0,"model":"synthetic-model","choices":[{"index":0,"message":{"role":"assistant","content":"推测：先核对来源。"},"finish_reason":"stop"}],"usage":{"prompt_tokens":12,"completion_tokens":8,"total_tokens":20}}""";
var mock=new Mock(async request=>{
    string payload=await request.Content!.ReadAsStringAsync();using var json=JsonDocument.Parse(payload);
    Check(request.RequestUri!.AbsoluteUri=="https://example.invalid/v1/chat/completions","SDK uses explicit compatible endpoint");
    Check(request.Headers.Authorization?.Parameter==TestKey && !payload.Contains(TestKey),"credential only in auth header, never prompt");
    Check(!payload.Contains("tools") && json.RootElement.GetProperty("messages").GetArrayLength()==2,"no tools or hidden conversation history");
    return new(HttpStatusCode.OK){Content=new StringContent(success,Encoding.UTF8,"application/json")};
});
var answer=await AssistantClient.SendAsync(config,draft,null,default,mock);
Check(answer.Text=="推测：先核对来源。" && mock.Calls==1,"SDK response read through the real bounded transport");
var candidateDraft = AiDraft.Create(false, "本次先核对哪项证据", "两个位置同样变化", "简体中文", candidateReview: true);
var localCandidate = new AiConnection("http://127.0.0.1:8126/v1", "local-candidate-fixture", "", streaming: true);
HttpResponseMessage CandidateAnswer(string text, string finish = "stop")
{
    string serialized = JsonSerializer.Serialize(new
    {
        id = "chatcmpl-candidate-test", @object = "chat.completion", created = 0, model = "local-candidate-fixture",
        choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = finish } }
    });
    return new(HttpStatusCode.OK) { Content = new StringContent(serialized, Encoding.UTF8, "application/json") };
}
mock = new Mock(async request =>
{
    string payload = await request.Content!.ReadAsStringAsync();
    using var json = JsonDocument.Parse(payload);
    var output = json.RootElement.GetProperty("response_format");
    var schema = output.GetProperty("json_schema").GetProperty("schema");
    Check(output.GetProperty("type").GetString() == "json_schema"
        && !schema.GetProperty("additionalProperties").GetBoolean()
        && schema.GetProperty("properties").GetProperty("choice").GetProperty("enum").GetArrayLength() == 3,
        "local candidate advice requests a finite JSON choice schema");
    Check(!json.RootElement.TryGetProperty("stream", out var stream) || !stream.GetBoolean(),
        "structured candidate mode uses one final response even when the profile streams ordinary chat");
    string? system = json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
    Check(system?.Contains("匹配位置数只覆盖当前保留样本", StringComparison.Ordinal) == true
        && system.Contains("仍需核对对象归属", StringComparison.Ordinal),
        "the structured wire prompt scopes comparison to sampled locations and leaves ownership unresolved");
    return CandidateAnswer("""{"choice":"verify_owner"}""");
});
var candidateUpdates = new List<string>();
answer = await AssistantClient.SendAsync(localCandidate, candidateDraft, candidateUpdates.Add, default, mock);
Check(answer.Text.Contains("实际存储、其他对象和显示缓存", StringComparison.Ordinal)
    && candidateUpdates.Count == 0 && mock.Calls == 1,
    "only the corresponding localized observation reaches the candidate answer");
try
{
    await AssistantClient.SendAsync(config, candidateDraft, null, default, mock);
    throw new Exception("candidate draft sent to a remote endpoint");
}
catch (ArgumentException) { Check(mock.Calls == 1, "candidate mode rejects external endpoints before transport"); }
foreach (var (recommendation, choice, expectedFragment, fallback) in new[]
{
    ((CandidateObservation?)CandidateObservation.VerifyOwner, "compare_types", "其他对象和显示缓存", true),
    ((CandidateObservation?)CandidateObservation.RecordChange, "verify_owner", "一次明确动作前后", true),
    ((CandidateObservation?)CandidateObservation.VerifyOwner, "verify_owner", "其他对象和显示缓存", false),
    ((CandidateObservation?)CandidateObservation.CompareTypes, "compare_types", "存储类型", false),
    ((CandidateObservation?)CandidateObservation.CompareTypes, "record_change", "一次明确动作前后", false),
    ((CandidateObservation?)null, "compare_types", "存储类型", false)
})
{
    var trustedDraft = candidateDraft with { RecommendedObservation = recommendation };
    mock = new Mock(_ => Task.FromResult(CandidateAnswer(JsonSerializer.Serialize(new { choice }))));
    answer = await AssistantClient.SendAsync(localCandidate, trustedDraft, null, default, mock);
    Check(answer.Text.Contains(expectedFragment, StringComparison.Ordinal)
        && answer.Text.StartsWith("按本地证据，", StringComparison.Ordinal) == fallback && mock.Calls == 1,
        $"candidate choice {choice}, evidence {recommendation?.ToString() ?? "legacy"}, local fallback {fallback}");
}
foreach (string invalid in new[] { "先改一下试试", """{"choice":"write_value"}""",
    """{"choice":"verify_owner","choice":"record_change"}""", """{"choice":"record_change","target":700}""" })
{
    mock = new Mock(_ => Task.FromResult(CandidateAnswer(invalid)));
    try
    {
        await AssistantClient.SendAsync(localCandidate, candidateDraft, null, default, mock);
        throw new Exception("invalid candidate response accepted");
    }
    catch (AiFailure ex) { Check(ex.Code == "AI-CANDIDATE-FORMAT" && mock.Calls == 1, "unexpected candidate format is rejected without retry"); }
}
mock = new Mock(_ => Task.FromResult(CandidateAnswer("""{"choice":"record_change"}""", "length")));
try
{
    await AssistantClient.SendAsync(localCandidate, candidateDraft, null, default, mock);
    throw new Exception("limited candidate response accepted");
}
catch (AiFailure ex) { Check(ex.Code == "AI-CANDIDATE-LIMIT", "limited candidate reply never becomes advice"); }
foreach (string finish in new[] { "content_filter", "tool_calls" })
{
    mock = new Mock(_ => Task.FromResult(CandidateAnswer("""{"choice":"record_change"}""", finish)));
    try
    {
        await AssistantClient.SendAsync(localCandidate,
            candidateDraft with { RecommendedObservation = CandidateObservation.VerifyOwner }, null, default, mock);
        throw new Exception($"abnormally finished candidate response accepted: {finish}");
    }
    catch (AiFailure ex)
    {
        Check(ex.Code == "AI-CANDIDATE-INCOMPLETE" && mock.Calls == 1,
            $"{finish} does not override locally recommended observation or retry");
    }
}
foreach(int code in new[]{401,403,404,429,500,302})
{
    mock=new Mock(_=>Task.FromResult(new HttpResponseMessage((HttpStatusCode)code){Content=new StringContent("{\"error\":{\"message\":\""+TestKey+"\",\"type\":\"api_error\"}}",Encoding.UTF8,"application/json")}));
    try{await AssistantClient.SendAsync(config,draft,null,default,mock);throw new Exception("accepted error");}
    catch(AiFailure failure){Check(!failure.Message.Contains(TestKey) && mock.Calls==(code is 429 or 500 ? 3 : 1),"HTTP "+code+" classified with bounded external retry and no raw secret");}
}
string sse="data: {\"id\":\"chatcmpl-test\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"synthetic-model\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"护甲\"},\"finish_reason\":null}]}\n\ndata: {\"id\":\"chatcmpl-test\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"synthetic-model\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"＝防御\"},\"finish_reason\":null}]}\n\ndata: [DONE]\n\n";
mock=new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(new ChunkStream(Encoding.UTF8.GetBytes(sse)))}));
var updates=new List<string>();answer=await AssistantClient.SendAsync(new(config.Endpoint,config.Model,TestKey,true),draft,updates.Add,default,mock);
Check(answer.Text=="护甲＝防御" && updates.Count>=2,"UTF8 SSE chunks survive split bytes and produce incremental updates");
foreach(bool stream in new[]{false,true})
{
    using var cancel=new CancellationTokenSource();
    mock=new Mock(async _=>{cancel.Cancel();await Task.Delay(10);return new(HttpStatusCode.OK){Content=new StringContent(stream?sse:success,Encoding.UTF8,stream?"text/event-stream":"application/json")};});
    int late=0;
    try{await AssistantClient.SendAsync(new(config.Endpoint,config.Model,TestKey,stream),draft,_=>late++,cancel.Token,mock);throw new Exception("late response accepted");}
    catch(OperationCanceledException){Check(late==0,"canceled request cannot publish a late result, streaming="+stream);}
}
mock=new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(success.Replace("推测：先核对来源。",TestKey),Encoding.UTF8,"application/json")}));
answer=await AssistantClient.SendAsync(config,draft,null,default,mock);Check(!answer.Text.Contains(TestKey),"malicious service echo of credential is redacted");
foreach(bool lengthKnown in new[]{true,false})
{
    string oversized=success.Replace("推测：先核对来源。",new string('x',(int)ResponseLimitHandler.DefaultMaxBytes+1));
    mock=new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=lengthKnown?new StringContent(oversized):new StreamContent(new ChunkStream(Encoding.UTF8.GetBytes(oversized)))}));
    try{await AssistantClient.SendAsync(config,draft,null,default,mock);throw new Exception("oversized response accepted");}
    catch(AiFailure failure){Check(failure.Code=="AI-SIZE","response size bound enforced before complete SDK parse, lengthKnown="+lengthKnown);}
}
mock=new Mock(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(success.Replace("推测：先核对来源。",new string('x',AssistantClient.OutputLimit+1000)))}));
answer=await AssistantClient.SendAsync(config,draft,null,default,mock);
Check(answer.Limited && answer.Text.Length==AssistantClient.OutputLimit,"provider ignoring output token limit still has bounded displayed text");
string storePath=Path.Combine(Path.GetTempPath(),"CheatL-AiTest-"+Guid.NewGuid().ToString("N"),"settings.json");
var store=new AiSettingsStore(storePath);
try{
 Check(store.Load()==null,"unconfigured optional AI has no settings side effects");
 store.Save(config,true);Check(!File.ReadAllText(storePath).Contains(TestKey),"saved credential is DPAPI ciphertext, not plaintext");
 var restored=store.Load()!;mock=new Mock(request=>{Check(request.Headers.Authorization?.Parameter==TestKey,"DPAPI roundtrip restores credential only for request");return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(success)});});
 await AssistantClient.SendAsync(restored,draft,null,default,mock);
 string savedJson=File.ReadAllText(storePath);File.WriteAllText(storePath,savedJson.Replace("example.invalid","other.invalid"));
 try{store.Load();throw new Exception("accepted rebound credential");}catch(System.Security.Cryptography.CryptographicException){Check(true,"editing saved endpoint cannot silently reuse another service credential");}
 File.WriteAllText(storePath,savedJson);
 store.Save(config,false);using var storedJson=JsonDocument.Parse(File.ReadAllText(storePath));Check(storedJson.RootElement.GetProperty("Profiles")[0].GetProperty("ProtectedKey").ValueKind==JsonValueKind.Null && !config.ToString().Contains(TestKey),"opting out removes saved key and printable connection excludes it");
 Check(store.Load()?.Endpoint==config.Endpoint && store.Load()?.KeyForUi()=="","settings without saved credential still load; real send continues to require it");
 store.Forget();Check(!File.Exists(storePath),"forget removes saved settings");
}finally{if(File.Exists(storePath))File.Delete(storePath);if(Directory.Exists(Path.GetDirectoryName(storePath)))Directory.Delete(Path.GetDirectoryName(storePath)!);}
SettingsMigrationChecks.Run(Check);
await ProtocolBoundaryTests.Run(Check);
await WaveTwoProtocolChecks.Run(Check);
await WaveThreeProtocolChecks.Run(Check);
await WaveFourProtocolChecks.Run(Check);
await ToolTurnProtocolTests.Run(Check);
await GuideTests.Run(Check);
await ModelTests.Run(Check);
await CandidateDisambiguationTests.Run(Check);
await LocalTrainerTranslatorTests.Run(Check);
L0PriorTests.Run(Check);
L0PriorQualityGateTests.Run(Check);
RankingStorageTests.Run(Check);
PriorPersistenceChecks.Run(Check);
ScreenTranslationTests.Run(Check);
await StrategyAndAdvisorChecks.Run(Check);
Wave18PackChecks.Run(Check);
var ttcDraft = AiDraft.CreateTtcTable("Silk Melody 无限血与无限钱", "");
Check(ttcDraft.TtcTableGeneration && ttcDraft.System.Contains("cheatl.ttc_table/1") && ttcDraft.System.Contains("严禁虚构内存地址")
    && ttcDraft.User.Contains("Silk Melody") && ttcDraft.User.Contains("AI草案·待核对"),
    "TTC table draft embeds schema spec, anti-hallucination rules and unattached note");
// Offline-only. Draft text cannot confer verification, compatibility or shortcut rights.
foreach (string forbidden in new[]{"code_patch","auto_apply","hotkey_hint","version_fingerprint","share_sha256","verified"})
{
    Check(ttcDraft.System.Contains(forbidden,StringComparison.Ordinal),"wave9 assistant prohibits "+forbidden);
    var file=new CheatL.Core.CustomTablePack("样本",DateTimeOffset.UnixEpoch,new(),
        [new("entry","生命",CheatL.Core.CustomTableBindingKind.EngineField,"Int32","5",EngineField:"Player.Health")]);
    using var data=new MemoryStream();
    file.Write(data);
    var rootJson=System.Text.Json.Nodes.JsonNode.Parse(data.ToArray())!;
    string raw=rootJson.ToJsonString();
    Check(CheatL.Core.CustomTableAiImport.TryParseReply(raw,out var parsedTable,out _) &&
        parsedTable is {Shared:false},"wave9 assistant ordinary draft before "+forbidden);
    foreach(var shareNode in new[]{rootJson,rootJson["entries"]![0]!,rootJson["game_hint"]!})
    {
        shareNode[forbidden]="untrusted";
        Check(!CheatL.Core.CustomTableAiImport.TryParseReply(rootJson.ToJsonString(),out var invalidTable,out _) &&
            invalidTable==null,"wave9 assistant rejects "+forbidden+" in "+shareNode.GetPath());
        shareNode.AsObject().Remove(forbidden);
    }
}
try { AiDraft.CreateTtcTable(new string('x', AiDraft.MaxInputChars + 1), ""); throw new Exception("accepted oversized TTC request"); }
catch (ArgumentException) { Check(true, "TTC draft enforces input length cap before network"); }
mock = new Mock(async request =>
{
    using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
    Check(json.RootElement.GetProperty("max_completion_tokens").GetInt32() == 16384
        || (json.RootElement.TryGetProperty("max_tokens", out var mt) && mt.GetInt32() == 16384),
        "TTC generation raises output token budget to 16384 for any compatible endpoint");
    return new(HttpStatusCode.OK) { Content = new StringContent(success, Encoding.UTF8, "application/json") };
});
_ = await AssistantClient.SendAsync(config, ttcDraft, null, default, mock);
var missingMatcher = L0NativeStructMatcher.Load(null);
var pairAnalysis = missingMatcher.AnalyzeNeighborhood(
    [new(4, "+0x04", "Int32", 100)],
    "Int32", 80);
Check(!missingMatcher.HasNativeClassPriors && !missingMatcher.HasNativeLayoutPriors && !missingMatcher.HasDiscoveryPlaybooks
    && pairAnalysis.SlotHints.TryGetValue("+0x04:Int32", out string? pairHint) && pairHint.Contains("待核对"),
    "L0NativeStructMatcher degrades cleanly when optional tables are absent and annotates paired scalar heuristically");
string v45Db = Path.Combine(Path.GetTempPath(), "CheatL-L0v45Test-" + Guid.NewGuid().ToString("N") + ".sqlite");
try
{
    using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={v45Db};Pooling=False"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE prior_discovery_playbooks (
                archetype_code TEXT PRIMARY KEY,
                archetype_zh TEXT NOT NULL,
                target_engine_class TEXT NOT NULL,
                storage_width_hint TEXT NOT NULL,
                discovery_method TEXT NOT NULL,
                anti_snapback_method TEXT NOT NULL,
                recommended_contract TEXT NOT NULL,
                is_slg_multi_unit INTEGER NOT NULL,
                source_count INTEGER NOT NULL,
                reverse_steps_zh TEXT NOT NULL,
                evidence_digest TEXT NOT NULL
            );
            CREATE TABLE prior_noise_signatures (
                signature_token TEXT PRIMARY KEY,
                archetype_code TEXT NOT NULL,
                archetype_zh TEXT NOT NULL,
                source_count INTEGER NOT NULL,
                evidence_digest TEXT NOT NULL
            );
            CREATE TABLE prior_native_field_lexicon (
                field_token TEXT PRIMARY KEY,
                zh_label TEXT NOT NULL,
                role_tier TEXT NOT NULL,
                value_kind TEXT NOT NULL,
                is_noise INTEGER NOT NULL,
                material_count INTEGER NOT NULL,
                evidence_digest TEXT NOT NULL
            );
            INSERT INTO prior_discovery_playbooks VALUES
                ('unit_health_stat', '角色生命值', 'native_x86', 'int16', 'grouped_scan', 'lock_write', 'direct_scalar', 1, 24, '先多值联查定位再核对步长', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'),
                ('low_support_health', '低支持生命', 'native_x86', 'int32', 'exact_scan', 'none', 'direct_scalar', 0, 2, '不足阈值不加载', 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb');
            INSERT INTO prior_noise_signatures VALUES
                ('no description', 'noise_placeholder', '占位标签', 12, 'cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc'),
                ('rare_noise', 'noise_rare', '低频噪声', 4, 'dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd');
            INSERT INTO prior_native_field_lexicon VALUES
                ('dmgmul_f', '伤害倍率', 'tuning', 'tuning', 0, 712, 'eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee'),
                ('aobdmg', '伤害AOB钩子', 'noise', 'unresolved', 1, 295, 'ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff');
            """;
        cmd.ExecuteNonQuery();
    }
    var v45Matcher = L0NativeStructMatcher.Load(v45Db);
    var pb = v45Matcher.RecommendPlaybookForLabel("画面推测：生命力");
    Check(v45Matcher.HasDiscoveryPlaybooks && v45Matcher.PlaybookCount == 1 && v45Matcher.NoiseSignatureCount == 1
        && v45Matcher.HasFieldLexicon && v45Matcher.FieldLexiconCount == 2
        && v45Matcher.ResolveFieldZhLabel("dmgmul_f") == "伤害倍率"
        && v45Matcher.ResolveFieldZhLabel("attr_str") == "力量"
        && v45Matcher.IsKnownNoiseSignature("No Description") && v45Matcher.IsKnownNoiseSignature("aobdmg")
        && !v45Matcher.IsKnownNoiseSignature("rare_noise")
        && pb is { ArchetypeCode: "unit_health_stat", IsSlgMultiUnit: true, SourceCount: 24 },
        "L0NativeStructMatcher loads L0 v4.5/v4.6 playbooks, noise signatures, and native field lexicon");
}
finally
{
    if (File.Exists(v45Db)) File.Delete(v45Db);
}
DecisionAndExperienceChecks.RunAll((cond, msg) => Check(cond, msg));
{
    var classic32Ctx = new GameRouteContext("未知原生引擎", Is64Bit: false, HasReflectionMetadata: false,
        ConfirmedFieldCount: 0, ObservedCandidateCount: 0, SaveCandidateCount: 10,
        HasStructuredOrSchemaSave: false, SaveExtensionsSummary: ".sav/.ini", NativeStructureClueCount: 0,
        GraphicsOrRuntimeSummary: "经典 2D/DirectDraw", GameplayHintLabel: "战棋策略");
    var classicAdvice = LocalGameRouteAdvisor.BuildDeterministicAdvice(classic32Ctx);
    Check(classicAdvice.PrimaryRoute == "save" && !classicAdvice.UsedLocalModel
        && classicAdvice.Headline.Contains("32 位", StringComparison.Ordinal) && classicAdvice.Summary.Contains("10 份", StringComparison.Ordinal)
        && classicAdvice.Summary.Contains("逆向", StringComparison.Ordinal),
        "v134: LocalGameRouteAdvisor recommends save + CE/reverse tools for classic 32-bit 2D games with saves");

    var nativeModernWithSavesCtx = new GameRouteContext("未知原生引擎", Is64Bit: true, HasReflectionMetadata: false,
        ConfirmedFieldCount: 0, ObservedCandidateCount: 0, SaveCandidateCount: 4,
        HasStructuredOrSchemaSave: false, SaveExtensionsSummary: ".dat", NativeStructureClueCount: 0,
        GraphicsOrRuntimeSummary: "现代 3D/DX11");
    var ceAdvice = LocalGameRouteAdvisor.BuildDeterministicAdvice(nativeModernWithSavesCtx);
    Check(ceAdvice.PrimaryRoute == "ce" && !ceAdvice.UsedLocalModel
        && ceAdvice.Summary.Contains("逆向", StringComparison.Ordinal)
        && ceAdvice.PrimaryRoute != "external_ai",
        "v134: LocalGameRouteAdvisor defaults to CE + built-in reverse tools for general native games (never jumps to external AI)");

    var unityEmptyCtx = new GameRouteContext("Unity IL2CPP", Is64Bit: true, HasReflectionMetadata: true,
        ConfirmedFieldCount: 0, ObservedCandidateCount: 0, SaveCandidateCount: 2,
        HasStructuredOrSchemaSave: true, SaveExtensionsSummary: ".json", NativeStructureClueCount: 0);
    var refreshAdvice = LocalGameRouteAdvisor.BuildDeterministicAdvice(unityEmptyCtx);
    Check(refreshAdvice.PrimaryRoute == "refresh" && refreshAdvice.Summary.Contains("Unity IL2CPP", StringComparison.Ordinal),
        "v134: LocalGameRouteAdvisor recommends entering gameplay/refresh for recognized reflection engines with 0 live fields");

    string validModelJson = """{"primary_route":"reverse_tools","headline":"32位原生进程建议CE加逆向工具","summary":"未发现反射结构，建议先用类CE定位再挂DR0或扫描静态指针，同时可核对存档。","steps":["用类CE定位数值","挂DR0捕获写入指令防回弹"]}""";
    Check(LocalGameRouteAdvisor.TryParseModelReply(validModelJson, LocalTrainerTranslator.EnhancedModel, out var parsedRoute)
        && parsedRoute is { PrimaryRoute: "reverse_tools", UsedLocalModel: true, SourceBadge: "[本机 7B 研判]" }
        && !LocalGameRouteAdvisor.TryParseModelReply("""{"primary_route":"hack","headline":"x","summary":"y","steps":["z"]}""", LocalTrainerTranslator.EnhancedModel, out _)
        && !LocalGameRouteAdvisor.TryParseModelReply("not-json", LocalTrainerTranslator.Model, out _),
        "v134: LocalGameRouteAdvisor validates local 3B/7B JSON strictly and accepts reverse_tools while rejecting invalid routes");

    var mockRouteHttp = new Mock(req =>
    {
        if (req.RequestUri!.AbsolutePath == "/api/ps")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"models":[{"model":"{{LocalTrainerTranslator.EnhancedModel}}"}]}""", Encoding.UTF8, "application/json")
            });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { message = new { content = validModelJson } }), Encoding.UTF8, "application/json")
        });
    });
    var localAdvisor = new LocalGameRouteAdvisor(new Uri("http://127.0.0.1:11435/"), mockRouteHttp);
    var liveParsed = await localAdvisor.AdviseAsync(classic32Ctx, use7BTier: true);
    var blockedRemote = await new LocalGameRouteAdvisor(new Uri("https://example.invalid/"), mockRouteHttp).AdviseAsync(classic32Ctx, use7BTier: true);
    Check(liveParsed.UsedLocalModel && liveParsed.PrimaryRoute == "reverse_tools" && mockRouteHttp.Calls == 2
        && !blockedRemote.UsedLocalModel && blockedRemote.PrimaryRoute == "save",
        "v134: LocalGameRouteAdvisor uses loopback 3B/7B when resident and refuses non-loopback endpoints");

    var gmCtx = new GameRouteContext("GameMaker (YYC · Bytecode 17 · data.win · 数值为 Float64)", Is64Bit: true,
        HasReflectionMetadata: false, ConfirmedFieldCount: 0, ObservedCandidateCount: 0, SaveCandidateCount: 5,
        HasStructuredOrSchemaSave: true, SaveExtensionsSummary: ".dat", NativeStructureClueCount: 32,
        GraphicsOrRuntimeSummary: "现代 3D/DX11", IsGameMaker: true);
    var gmAdvice = LocalGameRouteAdvisor.BuildDeterministicAdvice(gmCtx);
    Check(gmAdvice.PrimaryRoute == "save" && gmAdvice.Headline.Contains("Float64", StringComparison.Ordinal)
        && gmAdvice.Summary.Contains("Float64", StringComparison.Ordinal) && gmAdvice.Summary.Contains("32 项", StringComparison.Ordinal),
        "v136: LocalGameRouteAdvisor highlights Float64 storage, data.win symbols, and discovered saves for GameMaker");

    var trapCtx = new GameRouteContext("Paradox Clausewitz", Is64Bit: true,
        HasReflectionMetadata: false, ConfirmedFieldCount: 0, ObservedCandidateCount: 0, SaveCandidateCount: 0,
        HasStructuredOrSchemaSave: false, SaveExtensionsSummary: "", NativeStructureClueCount: 0,
        GraphicsOrRuntimeSummary: "现代 3D/DX11",
        ProtectionBarrierSummary: "CodeStage ACTk",
        NumericEncodingTrapSummary: "Clausewitz 资源按 ×1000 定点数存储",
        EmbeddedScriptVmSummary: "Lua 5.1");
    var trapAdvice = LocalGameRouteAdvisor.BuildDeterministicAdvice(trapCtx);
    Check(trapAdvice.Summary.Contains("×1000", StringComparison.Ordinal)
        && trapAdvice.Summary.Contains("CodeStage ACTk", StringComparison.Ordinal)
        && trapAdvice.Summary.Contains("Lua 5.1", StringComparison.Ordinal),
        "v164: LocalGameRouteAdvisor surfaces static numeric encoding traps, ACTk barriers, and embedded script VMs");

    // v168: LocalGameRouteAdvisor forwards static protection/encoding/VM summaries in the 3B/7B prompt payload
    string? capturedRoutePrompt = null;
    var promptCaptureHttp = new Mock(async req =>
    {
        if (req.RequestUri!.AbsolutePath == "/api/ps")
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"models":[{"model":"{{LocalTrainerTranslator.Model}}"}]}""", Encoding.UTF8, "application/json")
            };
        capturedRoutePrompt = await req.Content!.ReadAsStringAsync();
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { message = new { content = validModelJson } }), Encoding.UTF8, "application/json")
        };
    });
    var promptRes = await new LocalGameRouteAdvisor(new Uri("http://127.0.0.1:11435/"), promptCaptureHttp).AdviseAsync(trapCtx, use7BTier: false);
    Check(promptRes.UsedLocalModel && capturedRoutePrompt is not null
        && capturedRoutePrompt.Contains("protection_barriers", StringComparison.Ordinal)
        && capturedRoutePrompt.Contains("numeric_encoding_traps", StringComparison.Ordinal)
        && capturedRoutePrompt.Contains("embedded_script_vms", StringComparison.Ordinal)
        && capturedRoutePrompt.Contains("CodeStage ACTk", StringComparison.Ordinal),
        "v168: LocalGameRouteAdvisor includes static protection_barriers, numeric_encoding_traps, and embedded_script_vms in local 3B/7B prompt");

    // v168: LocalTrainerTranslator accepts save-editor "generic" engine family (normalized to "unknown") instead of dropping all fields
    string? capturedSaveTransPrompt = null;
    var saveTransHttp = new Mock(async req =>
    {
        if (req.RequestUri!.AbsolutePath == "/api/ps")
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"models":[{"model":"{{LocalTrainerTranslator.ActiveModel}}"}]}""", Encoding.UTF8, "application/json")
            };
        capturedSaveTransPrompt = await req.Content!.ReadAsStringAsync();
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                model = LocalTrainerTranslator.ActiveModel,
                done = true,
                done_reason = "stop",
                message = new { content = """{"0":"当前金币"}""" }
            }), Encoding.UTF8, "application/json")
        };
    });
    using var saveTranslator = new LocalTrainerTranslator(new Uri("http://127.0.0.1:11435/"), saveTransHttp);
    var saveField = new TrainerTranslationField("generic", "SaveRoot", "gold", "Float64");
    bool saveTranslated = await saveTranslator.TranslatePendingAsync([saveField]);
    string? savePromptUserContent = null;
    if (capturedSaveTransPrompt is not null)
    {
        using var reqDoc = JsonDocument.Parse(capturedSaveTransPrompt);
        savePromptUserContent = reqDoc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();
    }
    Check(saveTranslated && saveTranslator.CachedTranslation(saveField) == "当前金币"
        && savePromptUserContent is not null && savePromptUserContent.Contains("\"engine\":\"unknown\"", StringComparison.Ordinal),
        "v168: LocalTrainerTranslator normalizes 'generic' save engine to 'unknown' instead of silently dropping all save fields");

    // v170: L0StrategyAdvisor.MatchesWildcard rejects overlapping prefix/suffix ("ab*bc" must NOT match "abc")
    Check(!L0StrategyAdvisor.MatchesWildcard("ab*bc", "abc")
        && L0StrategyAdvisor.MatchesWildcard("ab*bc", "abbc")
        && L0StrategyAdvisor.MatchesWildcard("ab*bc", "abXYZbc"),
        "v170: L0StrategyAdvisor.MatchesWildcard enforces minimum non-overlapping length");

    // v170: TtcToolDispatcher rejects malformed JSON arguments in mutating proposal builders cleanly instead of throwing
    var malDisp = new CheatL.Assistant.AgentTools.TtcToolDispatcher();
    malDisp.RegisterMutatingHandler("ttc_propose_scalar_write",
        argsJson => { using var _ = JsonDocument.Parse(argsJson); return new("p1", "ttc_propose_scalar_write", "t", "c", "r", argsJson); },
        (_, _) => Task.FromResult("{}"));
    var malRes = await malDisp.DispatchFromModelAsync(new("call-mal", "ttc_propose_scalar_write", "{not-json"));
    Check(malRes.Status == CheatL.Assistant.AgentTools.TtcToolExecutionStatus.Rejected
        && malRes.PayloadJson.Contains("invalid_arguments", StringComparison.Ordinal),
        "v170: TtcToolDispatcher catches malformed JSON in proposal builder and returns Rejected");

    // v173 Wave-7: DecisionIndexStore.BucketOffset(int.MinValue) must return null without OverflowException
    Check(DecisionIndexStore.BucketOffset(int.MinValue) is null && DecisionIndexStore.BucketOffset(-1024) == "far_neg_257_1024",
        "v173-w7: DecisionIndexStore.BucketOffset handles int.MinValue safely without OverflowException");

    // v173 Wave-7: GuideClient.Parse handles non-string / non-object JSON fields cleanly (AiFailure, never InvalidOperationException)
    using (var badGuideDoc = JsonDocument.Parse("""{"status":null,"output":[123,{"type":42,"content":[null,{"type":"output_text","text":{"v":"x"},"annotations":[99,{"type":"url_citation","url":123,"title":null}]}]}]}"""))
    {
        bool threwAiFailure = false;
        try { GuideClient.Parse(badGuideDoc.RootElement); }
        catch (AiFailure) { threwAiFailure = true; }
        Check(threwAiFailure, "v173-w7: GuideClient.Parse rejects malformed non-string/non-object JSON with AiFailure instead of InvalidOperationException");
    }
    using (var nullTitleDoc = JsonDocument.Parse("""{"status":"completed","model":null,"output":[{"type":"web_search_call","status":"completed"},{"type":"message","content":[{"type":"output_text","text":"verified tip","annotations":[{"type":"url_citation","url":"https://example.com/guide","title":null}]}]}]}"""))
    {
        var parsedGuide = GuideClient.Parse(nullTitleDoc.RootElement);
        Check(parsedGuide.Text == "verified tip" && parsedGuide.Sources.Count == 1 && parsedGuide.Sources[0].Title == "example.com",
            "v173-w7: GuideClient.Parse tolerates null title/model fields gracefully");
    }

    // v173 Wave-7: LocalExperienceStore pure read queries do not create DB or crash on missing/corrupt files
    string w7ExpDir = Directory.CreateTempSubdirectory("cheatl-v173-w7-exp-").FullName;
    try
    {
        string freshDb = Path.Combine(w7ExpDir, "experience-store.sqlite");
        var freshStore = new LocalExperienceStore(freshDb);
        Check(freshStore.QueryFieldExperiences("fp-missing").Count == 0
            && freshStore.GetPatchRiskAssessment("fp-missing", "mov_mem_reg", "nop_patch") is null
            && freshStore.GetPatchOutcomeSummaryForMotif("mov_mem_reg").TotalOutcomes == 0
            && !File.Exists(freshDb),
            "v173-w7: LocalExperienceStore pure reads do not create DB or run DDL on missing file");

        string corruptDb = Path.Combine(w7ExpDir, "corrupt.sqlite");
        File.WriteAllText(corruptDb, "not-a-sqlite-database");
        var corruptStore = new LocalExperienceStore(corruptDb);
        Check(corruptStore.GetPatchOutcomeSummaryForMotif("mov_mem_reg").TotalOutcomes == 0,
            "v173-w7: LocalExperienceStore.GetPatchOutcomeSummaryForMotif returns zero summary safely on corrupt DB");
    }
    finally
    {
        try { Directory.Delete(w7ExpDir, recursive: true); } catch { }
    }

    // v177 Wave-13: L0NativeStructMatcher SQLite hardening (UNC rejection + NULL cell tolerance)
    Check(ReferenceEquals(L0NativeStructMatcher.Load(@"\\evil-host\share\l0.sqlite"), L0NativeStructMatcher.Empty),
        "v177-w13 P1-8: L0NativeStructMatcher.Load rejects UNC paths fail-closed");
    string w13Dir = Directory.CreateTempSubdirectory("cheatl-v177-w13-").FullName;
    try
    {
        string nullDb = Path.Combine(w13Dir, "nulls.sqlite");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={nullDb};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE prior_native_class_roles(
                    class_token TEXT, concept_id TEXT, role_tier TEXT, zh_label TEXT,
                    is_slg_or_party_array INT, is_scaffold_or_noise INT, recommended_contract TEXT, material_count INT
                );
                INSERT INTO prior_native_class_roles VALUES('HeroStats', NULL, 'core', NULL, NULL, 0, NULL, 5);
                INSERT INTO prior_native_class_roles VALUES(NULL, 'health', 'core', '生命', 0, 0, 'Direct', 5);
                """;
            cmd.ExecuteNonQuery();
        }
        var loadedMatcher = L0NativeStructMatcher.Load(nullDb);
        Check(loadedMatcher.ClassRoleCount == 1,
            $"v177-w13 P1-8: L0NativeStructMatcher.Load tolerates NULL cells without InvalidCastException (roles={loadedMatcher.ClassRoleCount})");

        // P1-2 & P2-13: LocalTroubleshootAdvisor & LocalGameRouteAdvisor strip markdown fences and reject non-loopback/userinfo
        using var fencedHttp = new HttpClient(new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"message":{"content":"```json\n{\"summary\":\"ok\",\"steps\":[\"step1\"],\"caution\":\"safe\"}\n```"}}""", Encoding.UTF8, "application/json")
        })));
        var tCtx = new TroubleshootLiveContext("unity", "health", 3, false, false, "", 0, 0, 0.0, "");
        var badUserInfo = await new LocalTroubleshootAdvisor().AdviseAsync("Q1", tCtx, "http://user:pass@127.0.0.1:11434", "qwen2.5:3b", fencedHttp);
        Check(!badUserInfo.UsedLocalModel,
            "v177-w13 P1-2: LocalTroubleshootAdvisor rejects loopback URL containing UserInfo");

        // P1-7: LocalCandidateDisambiguator degrades cleanly on non-object JSON and after Dispose
        using (var disamb = new LocalCandidateDisambiguator(new Uri("http://127.0.0.1:11434/"),
            new Mock(req => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(req.RequestUri!.AbsolutePath.EndsWith("/api/ps") ? """{"models":[{"model":"qwen2.5:3b"}]}""" : "null", Encoding.UTF8, "application/json")
            }))))
        {
            var rNull = await disamb.DisambiguateAsync(
                "确认生命候选",
                [new CandidateDisambiguationCandidate("C1", "HP", ["稳定"]), new CandidateDisambiguationCandidate("C2", "MP", ["噪声"])]);
            Check(!rNull.UsedLocalModel && rNull.SummaryText.Contains("C1"),
                "v177-w13 P1-7: LocalCandidateDisambiguator degrades cleanly on non-object JSON reply");
        }

        // P2-12: GameGenreCatalog tolerates non-object JSON in corrupt cache/index files
        string badIdx = Path.Combine(w13Dir, "bad-index.json");
        string badCache = Path.Combine(w13Dir, "bad-cache.json");
        File.WriteAllText(badIdx, "[]");
        File.WriteAllText(badCache, "null");
        var cat = new GameGenreCatalog(badIdx, badCache);
        Check(cat.TryLookupLocal("12345") is null,
            "v177-w13 P2-12: GameGenreCatalog tolerates corrupt non-object JSON without throwing InvalidOperationException");

        // v181-w18 F9a: AiConnection.Validate rejects bare hostname http://loopback/v1
        bool rejectedLoopbackHost = false;
        try { new AiConnection("http://loopback/v1", "m", "k", false).Validate(); }
        catch (ArgumentException) { rejectedLoopbackHost = true; }
        Check(rejectedLoopbackHost, "v181-w18 F9a: AiConnection.Validate rejects cleartext http://loopback/ hostname");

        // v181-w18 F8b: AiSettingsStore rejects null JSON fields with InvalidDataException (not NullReferenceException)
        string nullCfg = Path.Combine(w13Dir, "null-fields.json");
        File.WriteAllText(nullCfg, """{"Version":2,"ActiveId":"p1","Profiles":[{"Id":"p1","Name":"Test"}]}""");
        bool nullRejected = false;
        try { new AiSettingsStore(nullCfg).Load("p1"); }
        catch (InvalidDataException) { nullRejected = true; }
        Check(nullRejected, "v181-w18 F8b: AiSettingsStore throws InvalidDataException when JSON omits Endpoint/Model");

        // v181-w18 F6: LocalModelEndpoint.SwitchModelAsync does not evict resident model when target is not installed
        int unloadCalls = 0;
        using (var lme = new LocalModelEndpoint(new Uri("http://127.0.0.1:11435/"),
            new Mock(req =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/tags")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"models":[{"name":"cheatl-3b"}]}""", Encoding.UTF8, "application/json") });
                if (req.RequestUri!.AbsolutePath == "/api/ps")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"models":[{"name":"cheatl-3b"}]}""", Encoding.UTF8, "application/json") });
                unloadCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
            })))
        {
            var swStatus = await lme.SwitchModelAsync("cheatl-7b-missing");
            Check(swStatus == LocalModelStatus.ModelMissing && unloadCalls == 0,
                "v181-w18 F6: LocalModelEndpoint.SwitchModelAsync checks installation before unloading resident model");
        }

        // v181-w18 F9b: LocalCandidateDisambiguator propagates caller cancellation and skips expired expires_at
        using (var disambExp = new LocalCandidateDisambiguator(new Uri("http://127.0.0.1:11435/"),
            new Mock(req => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(req.RequestUri!.AbsolutePath.EndsWith("/api/ps")
                    ? """{"models":[{"model":"qwen2.5:3b","expires_at":"2020-01-01T00:00:00Z"}]}"""
                    : """{"message":{"content":"should-not-call"}}""", Encoding.UTF8, "application/json")
            }))))
        {
            var rExp = await disambExp.DisambiguateAsync("检查过期模型",
                [new CandidateDisambiguationCandidate("C1", "HP", ["稳定"]), new CandidateDisambiguationCandidate("C2", "MP", ["噪声"])]);
            Check(!rExp.UsedLocalModel,
                "v181-w18 F9b: LocalCandidateDisambiguator skips model whose expires_at is already expired");

            using var preCanceled = new CancellationTokenSource();
            preCanceled.Cancel();
            bool canceledPropagated = false;
            try
            {
                await disambExp.DisambiguateAsync("取消测试",
                    [new CandidateDisambiguationCandidate("C1", "HP", ["稳定"]), new CandidateDisambiguationCandidate("C2", "MP", ["噪声"])],
                    ct: preCanceled.Token);
            }
            catch (OperationCanceledException) { canceledPropagated = true; }
            Check(canceledPropagated,
                "v181-w18 F9b: LocalCandidateDisambiguator propagates caller OperationCanceledException");
        }

        // v181-w18 F3: TtcToolDispatcher.ProposalDiscarded fires on rejection and ResetTurnBudget
        var disp = new CheatL.Assistant.AgentTools.TtcToolDispatcher();
        var discarded = new List<string>();
        disp.ProposalDiscarded += id => discarded.Add(id);
        var pRes1 = await disp.DispatchFromModelAsync(new("c1", "ttc_propose_restore_all", "{}"));
        await disp.ExecuteApprovedProposalAsync(pRes1.PendingProposal!.ProposalId, explicitUserApproved: false);
        var pRes2 = await disp.DispatchFromModelAsync(new("c2", "ttc_propose_restore_all", "{}"));
        disp.ResetTurnBudget();
        Check(discarded.Contains(pRes1.PendingProposal.ProposalId) && discarded.Contains(pRes2.PendingProposal!.ProposalId),
            "v181-w18 F3: TtcToolDispatcher.ProposalDiscarded fires on user rejection and ResetTurnBudget");

        // v186-w24 P1-2: Duplicate ProposalId rejection must NOT fire ProposalDiscarded and wipe the live proposal's bound context
        var dupDisp = new CheatL.Assistant.AgentTools.TtcToolDispatcher();
        var dupDiscarded = new List<string>();
        dupDisp.ProposalDiscarded += id => dupDiscarded.Add(id);
        dupDisp.RegisterMutatingHandler(
            "ttc_propose_restore_all",
            args => new CheatL.Assistant.AgentTools.TtcPendingMutationProposal("fixed-dup-id", "ttc_propose_restore_all", "t", "c", "r", args),
            (_, _) => Task.FromResult("""{"restored":true}"""));
        var firstProp = await dupDisp.DispatchFromModelAsync(new("d1", "ttc_propose_restore_all", "{}"));
        var dupProp = await dupDisp.DispatchFromModelAsync(new("d2", "ttc_propose_restore_all", "{}"));
        var execOrig = await dupDisp.ExecuteApprovedProposalAsync("fixed-dup-id", explicitUserApproved: true);
        Check(firstProp.Status == CheatL.Assistant.AgentTools.TtcToolExecutionStatus.RequiresExplicitUserConfirmation
            && dupProp.Status == CheatL.Assistant.AgentTools.TtcToolExecutionStatus.Rejected
            && !dupDiscarded.Contains("fixed-dup-id")
            && execOrig.Status == CheatL.Assistant.AgentTools.TtcToolExecutionStatus.Succeeded,
            "v186-w24 P1-2: duplicate ProposalId rejection does not fire ProposalDiscarded or evict the live pending proposal");

        // v186-w24 P2-7: LocalGameRouteAdvisor.AdviseAsync propagates caller OperationCanceledException
        {
            var routeAdv = new LocalGameRouteAdvisor(handler: new Mock(_ => Task.FromException<HttpResponseMessage>(new OperationCanceledException())));
            using var routeCancel = new CancellationTokenSource();
            routeCancel.Cancel();
            bool routeCancelPropagated = false;
            try
            {
                await routeAdv.AdviseAsync(
                    new GameRouteContext("Native", true, false, 0, 0, 0, false, "", 0),
                    use7BTier: false,
                    ct: routeCancel.Token);
            }
            catch (OperationCanceledException) { routeCancelPropagated = true; }
            Check(routeCancelPropagated,
                "v186-w24 P2-7: LocalGameRouteAdvisor.AdviseAsync propagates caller OperationCanceledException");
        }

        // v197-w37: TtcToolDispatcher pending proposal cap + ProposalDiscarded on missing/throwing executor
        {
            var capDisp = new CheatL.Assistant.AgentTools.TtcToolDispatcher();
            var capDiscarded = new List<string>();
            capDisp.ProposalDiscarded += id => capDiscarded.Add(id);
            string firstId = "";
            int acceptedCount = 0;
            for (int i = 0; i < 9; i++)
            {
                var r = await capDisp.DispatchFromModelAsync(new($"cap-{i}", "ttc_propose_restore_all", "{}"));
                if (r.Status == CheatL.Assistant.AgentTools.TtcToolExecutionStatus.RequiresExplicitUserConfirmation)
                {
                    acceptedCount++;
                    if (firstId.Length == 0) firstId = r.PendingProposal!.ProposalId;
                }
            }
            var ninth = await capDisp.DispatchFromModelAsync(new("cap-extra", "ttc_propose_restore_all", "{}"));
            var unboundExec = await capDisp.ExecuteApprovedProposalAsync(firstId, explicitUserApproved: true);
            Check(acceptedCount == 8
                && ninth.Status == CheatL.Assistant.AgentTools.TtcToolExecutionStatus.BudgetExceeded
                && unboundExec.Status == CheatL.Assistant.AgentTools.TtcToolExecutionStatus.Rejected
                && capDiscarded.Contains(firstId),
                "v197-w37 P1-2: TtcToolDispatcher caps pending proposals at 8 and fires ProposalDiscarded when executor is unbound");
        }

        // v197-w37: LocalTroubleshootAdvisor probes /api/ps (no cold-load), honors keep_alive=-1, strips fences, and propagates cancellation
        {
            var tCtx2 = new TroubleshootLiveContext("unity", "health", 3, false, false, "", 0, 0, 0.0, "");
            int coldChatCalls = 0;
            using var coldClient = new HttpClient(new Mock(req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/api/ps"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"models":[]}""", Encoding.UTF8, "application/json") });
                coldChatCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
            }));
            var coldRes = await new LocalTroubleshootAdvisor().AdviseAsync("Q1", tCtx2, "http://127.0.0.1:11435", "qwen2.5:3b", coldClient);

            using var cancelClient = new HttpClient(new Mock(_ => Task.FromException<HttpResponseMessage>(new OperationCanceledException())));
            using var cancelCts = new CancellationTokenSource();
            cancelCts.Cancel();
            bool cancelPropagated = false;
            try { _ = await new LocalTroubleshootAdvisor().AdviseAsync("Q1", tCtx2, "http://127.0.0.1:11435", "qwen2.5:3b", cancelClient, cancelCts.Token); }
            catch (OperationCanceledException) { cancelPropagated = true; }

            bool zeroTimeResident = LocalTroubleshootAdvisor.IsModelResidentInPsJson(
                """{"models":[{"model":"qwen2.5:3b","expires_at":"0001-01-01T00:00:00Z"}]}""", "qwen2.5:3b");

            Check(!coldRes.UsedLocalModel && coldChatCalls == 0 && cancelPropagated && zeroTimeResident,
                "v197-w37 P1-1/P2-2: LocalTroubleshootAdvisor avoids cold-load via /api/ps, recognizes keep_alive=-1 zero-time, and propagates cancellation");
        }

        // v197-w37: LocalTrainerTranslator separates Int32 vs Float32 cache keys without lockout
        {
            int chatBatches = 0;
            using var tr = new LocalTrainerTranslator(
                new Uri("http://127.0.0.1:11435/"),
                new Mock(req =>
                {
                    if (req.RequestUri!.AbsolutePath.EndsWith("/api/ps"))
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent($$"""{"models":[{"model":"{{LocalTrainerTranslator.ActiveModel}}","expires_at":"0001-01-01T00:00:00Z"}]}""", Encoding.UTF8, "application/json")
                        });
                    chatBatches++;
                    string chatJson = JsonSerializer.Serialize(new
                    {
                        model = LocalTrainerTranslator.ActiveModel,
                        done = true,
                        done_reason = "stop",
                        message = new { content = """{"0":"当前生命值","1":"当前生命浮点"}""" }
                    });
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(chatJson, Encoding.UTF8, "application/json")
                    });
                }));
            var fInt = new TrainerTranslationField("unity_il2cpp", "Player", "hp", "Int32", "rpg");
            var fFlt = new TrainerTranslationField("unity_il2cpp", "Player", "hp", "Float32", "rpg");
            bool okBoth = await tr.TranslatePendingAsync([fInt, fFlt]);
            Check(okBoth && chatBatches == 1
                && tr.CachedTranslation(fInt) == "当前生命值"
                && tr.CachedTranslation(fFlt) == "当前生命浮点",
                "v197-w37 P1-3: LocalTrainerTranslator distinguishes Int32/Float32 cache keys and keeps both fields");
        }

        // v197-w37: ModelSelection.ListAsync maps non-object JSON root to AiFailure, GuideSearch.SafeLink blocks CRLF & loopback/link-local, AiSettingsStore rejects whitespace id
        {
            bool listProtocolErr = false;
            try
            {
                var conn = new AiConnection("https://api.example.com/v1", "", "sk-test", false);
                _ = await ModelSelection.ListAsync(conn, default, new Mock(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json")
                })));
            }
            catch (AiFailure ex) { listProtocolErr = ex.Code == "AI-MODELS-PROTOCOL"; }

            bool safeLinkHardened = !GuideSearch.SafeLink("https://example.com/a\r\nb")
                && !GuideSearch.SafeLink("http://127.0.0.1:11435/api/tags")
                && !GuideSearch.SafeLink("http://169.254.169.254/latest/meta-data")
                && !GuideSearch.SafeLink("http://[::1]:11435/")
                && GuideSearch.SafeLink("https://example.com/guide?id=1");

            string wsCfg = Path.Combine(w13Dir, "ws-id.json");
            var wsStore = new AiSettingsStore(wsCfg);
            bool wsIdRejected = false;
            try { wsStore.SaveProfile("   ", "MyProfile", new AiConnection("https://api.example.com/v1", "m", "", false), false); }
            catch (ArgumentException) { wsIdRejected = true; }

            Check(listProtocolErr && safeLinkHardened && wsIdRejected,
                "v197-w37 P1-4/P1-5/P2-5: ModelSelection handles non-object JSON, SafeLink blocks CRLF/loopback/link-local, AiSettingsStore rejects whitespace Id");
        }
    }
    finally
    {
        try { Directory.Delete(w13Dir, recursive: true); } catch { }
    }
}
await Track1CapabilitiesTests.RunAsync(Check);
await Track2V80ContractTests.RunAsync(Check);
await LocalModelImporterChecks.RunAsync(Check);
await GuidedDiscoveryAndPanelJudgeChecks.RunAsync(Check);
await SelfEvolvingMemoryChecks.RunAsync(Check);
await Wave25ExperienceChecks.Run(Check);
await WebCompanionAndPresetsTests.RunAsync(Check);
Console.WriteLine($"COMPLETE {passed} checks; synthetic HTTP transport and test credentials only; no real service or game access");

sealed class Mock(Func<HttpRequestMessage,Task<HttpResponseMessage>> respond):HttpMessageHandler
{
 public int Calls;protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){Calls++;return respond(request);}
}
sealed class ChunkStream(byte[] bytes):MemoryStream(bytes)
{
 public override bool CanSeek=>false;
 public override int Read(byte[] buffer,int offset,int count)=>base.Read(buffer,offset,Math.Min(count,7));
 public override int Read(Span<byte> buffer)=>base.Read(buffer[..Math.Min(buffer.Length,7)]);
 public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default){token.ThrowIfCancellationRequested();return ValueTask.FromResult(Read(buffer.Span));}
}
