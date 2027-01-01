using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using CheatL.Assistant;
using CheatL.Assistant.AgentTools;
using CheatL.Core;
using CheatL.Core.ReverseRecon;

namespace CheatL.Desktop;

public partial class MainWindow
{
    sealed record BoundProposalContext(
        int ProcessId,
        long StartTicks,
        string Scope = "",
        string Identity = "",
        string Target = "",
        string? StorageBinding = null,
        string? WriterModule = null,
        ulong WriterRva = 0,
        ulong WriterAddress = 0,
        string? WriterOriginalHex = null,
        string? OriginalValue = null);

    readonly DecisionIndexStore decisionIndexStore = new();
    readonly DecisionLayerTelemetry decisionLayerTelemetry = new();
    readonly LiveLabelSnapshotStore liveLabelSnapshotStore = new();
    internal LiveLabelSnapshotStore? LiveLabelSnapshotOverride { get; set; }
    readonly LocalExperienceStore localExperienceStore;
    readonly TtcToolDispatcher assistantToolDispatcher = new();
    readonly StaticReverseInspector staticReverseInspector = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, BoundProposalContext> boundProposalContexts = new(StringComparer.Ordinal);
    ExperienceManagerWindow? experienceManager;

    (int Pid, long StartTicks) CurrentLiveProcessIdentity()
    {
        if (scanner is { Memory.IsAlive: true } s)
            return (s.Memory.ProcessId, s.Memory.StartTicks);
        if (engineSnapshot is { ProcessId: > 0, StartTicks: > 0 } snap)
            return (snap.ProcessId, snap.StartTicks);
        return (0, 0);
    }

    void ToolsMenu_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (BtnToolsMenu.ContextMenu is not { } menu) return;
        menu.PlacementTarget = BtnToolsMenu;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    void ExperienceManagerClick(object sender, System.Windows.RoutedEventArgs e)
    {
        if (experienceManager == null)
        {
            experienceManager = new(
                localExperienceStore,
                pickExport: null,
                decisionIndex: decisionIndexStore,
                telemetry: decisionLayerTelemetry,
                currentGameProvider: () => (currentGameFingerprintId, currentGameEngineFamily)) { Owner = this };
            experienceManager.Closed += (_, _) => experienceManager = null;
            experienceManager.Show();
        }
        else experienceManager.Activate();
    }

    string? currentGameFingerprintId;
    string currentGameEngineFamily = "generic";

    static readonly (string Concept, Regex Pattern)[] DecisionConceptRules =
    [
        ("max_health", new Regex(@"(?i)\b(max[_\s-]?hp|max[_\s-]?health|hp[_\s-]?max)\b|最大生命|血量上限", RegexOptions.CultureInvariant)),
        ("health", new Regex(@"(?i)\b(hp|health|life|vitality|hitpoints?)\b|生命|血量|体力", RegexOptions.CultureInvariant)),
        ("mana", new Regex(@"(?i)\b(mp|mana|magic|spirit|focus|spell)\b|魔力|蓝量|法力", RegexOptions.CultureInvariant)),
        ("stamina", new Regex(@"(?i)\b(stamina|endurance|fatigue|vigor)\b|耐力|精力|气力", RegexOptions.CultureInvariant)),
        ("shield", new Regex(@"(?i)\b(shield|armor|armour|barrier|poise)\b|护盾|护甲", RegexOptions.CultureInvariant)),
        ("currency", new Regex(@"(?i)\b(gold|money|coin|cash|credit|silver|soul|currency|gem|crystal)\b|金钱|金币|货币|钱|银两", RegexOptions.CultureInvariant)),
        ("ammo", new Regex(@"(?i)\b(ammo|clip|magazine|bullet|arrow|bolt)\b|弹药|子弹|箭", RegexOptions.CultureInvariant)),
        ("xp", new Regex(@"(?i)\b(xp|exp|experience)\b|经验", RegexOptions.CultureInvariant)),
        ("level", new Regex(@"(?i)\b(level|lvl|rank)\b|等级", RegexOptions.CultureInvariant)),
        ("attack", new Regex(@"(?i)\b(atk|attack|damage|dmg|power|strength|str)\b|攻击|伤害|力量", RegexOptions.CultureInvariant)),
        ("defense", new Regex(@"(?i)\b(def|defense|defence|resist)\b|防御|抗性", RegexOptions.CultureInvariant)),
        ("speed", new Regex(@"(?i)\b(speed|spd|agility|agi|velocity)\b|速度|敏捷|移速", RegexOptions.CultureInvariant)),
        ("energy", new Regex(@"(?i)\b(energy|fuel|battery|charge|boost)\b|能量|燃料|电量", RegexOptions.CultureInvariant)),
        ("cooldown", new Regex(@"(?i)\b(cooldown|cd|timer|delay)\b|冷却|倒计时", RegexOptions.CultureInvariant)),
        ("resource", new Regex(@"(?i)\b(wood|iron|stone|ore|steel|coal|carbon|material|supply|count|qty|amount)\b|木材|铁|碳|材料|资源|数量", RegexOptions.CultureInvariant)),
    ];

    void InitializeDecisionLayer()
    {
        assistantToolDispatcher.ProposalDiscarded += id => boundProposalContexts.TryRemove(id, out _);
        assistantToolDispatcher.RegisterDiscoveryGap((slug, ct) => Dispatcher.InvokeAsync(() =>
        {
            var result = DescribeGap(engineSnapshot, slug);
            return new TtcToolDispatcher.GapState(result.Objects, result.Fields, result.State,
                result.Cards.Select(c => new TtcToolDispatcher.GapAction(c.Action, PanelLanguage.Current[c.TextKey], c.NumberType)).ToArray());
        }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task);
        assistantToolDispatcher.RegisterMethodology(slug =>
        {
            var guide = RuntimePriorGuide.Default;
            var demand = guide.QueryConceptDemand(slug);
            var hints = guide.QueryActivationHints(slug)
                .Where(h => OfflineAdvice.Key(h.TriggerPattern) != null)
                .Select(h => new TtcToolDispatcher.Activation(h.TriggerPattern, h.DistinctGames,
                    PanelLanguage.Current[OfflineAdvice.Key(h.TriggerPattern)!])).ToArray();
            return new(hints, demand is not { DemandTier: "core" or "primary" or "secondary", WandGames: >= 0, FlingGames: >= 0, XiuMasterGames: >= 0 } ? null : new(demand.TotalGames, demand.WandGames,
                demand.FlingGames, demand.XiuMasterGames, demand.DemandTier));
        });
        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_get_session_overview", (_, _) =>
        {
            var payload = new
            {
                connected = scanner is { Memory.IsAlive: true },
                engine = currentGameEngineFamily,
                has_fingerprint = !string.IsNullOrWhiteSpace(currentGameFingerprintId),
                active_code_patches = lastCodePatchStatus?.ActivePatches?.Count ?? 0,
                decision_index = decisionIndexStore.TryReadMetadata()
            };
            return Task.FromResult(JsonSerializer.Serialize(payload));
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_query_decision_index", (argsJson, _) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
                var root = doc.RootElement;
                DecisionMotifMatch? motif = null;
                if (root.TryGetProperty("opcodes", out var ops) && ops.ValueKind == JsonValueKind.Array)
                {
                    var lines = ops.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!).ToArray();
                    motif = decisionIndexStore.QueryOpcodeMotif(lines);
                    decisionLayerTelemetry.RecordMotifQuery(motif is not null, motif is { SharedFuncRiskRate: >= 0.5 });
                }
                IReadOnlyList<DecisionNeighborSuggestion> neighbors = [];
                if (root.TryGetProperty("anchor_concept", out var ac) && ac.ValueKind == JsonValueKind.String
                    && root.TryGetProperty("offset_delta", out var od) && od.TryGetInt32(out int delta))
                {
                    string vt = root.TryGetProperty("value_type", out var vte) && vte.ValueKind == JsonValueKind.String
                        ? vte.GetString() ?? "Any" : "Any";
                    neighbors = decisionIndexStore.QueryStructNeighbors(ac.GetString() ?? "", delta, vt, 5);
                    decisionLayerTelemetry.RecordNeighborQuery(neighbors.Count > 0);
                }
                IReadOnlyList<DecisionDiscoveryPrior> priors = [];
                if (root.TryGetProperty("concept_key", out var ck) && ck.ValueKind == JsonValueKind.String)
                {
                    string eng = root.TryGetProperty("engine", out var ee) && ee.ValueKind == JsonValueKind.String
                        ? ee.GetString() ?? currentGameEngineFamily : currentGameEngineFamily;
                    priors = decisionIndexStore.QueryDiscoveryPriors(eng, ck.GetString() ?? "", 4);
                    decisionLayerTelemetry.RecordDiscoveryQuery(priors.Count > 0);
                }
                return Task.FromResult(JsonSerializer.Serialize(new { motif, neighbors, priors }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonSerializer.Serialize(new { error = ex.Message }));
            }
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_query_experience_store", (argsJson, _) =>
        {
            string? fp = currentGameFingerprintId;
            if (string.IsNullOrWhiteSpace(fp))
                return Task.FromResult(JsonSerializer.Serialize(new { experiences = Array.Empty<object>(), note = "no_live_game_connected" }));
            try
            {
                var items = localExperienceStore.QueryFieldExperiences(fp, limit: 16);
                decisionLayerTelemetry.RecordExperienceQuery(items.Count > 0);
                return Task.FromResult(JsonSerializer.Serialize(new { experiences = items }));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                return Task.FromResult(JsonSerializer.Serialize(new { experiences = Array.Empty<object>(), error = ex.Message }));
            }
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_list_engine_fields", async (argsJson, _) =>
        {
            string filter = ExtractJsonStringArg(argsJson, "filter");
            return await Dispatcher.InvokeAsync(() =>
            {
                var snap = engineSnapshot;
                if (snap == null)
                    return JsonSerializer.Serialize(new { fields = Array.Empty<object>(), note = "no_engine_snapshot" });
                var player = snap.Players.FirstOrDefault(p => p.Identity == displayedIdentity) ?? snap.Players.FirstOrDefault();
                if (player == null)
                    return JsonSerializer.Serialize(new { fields = Array.Empty<object>(), note = "no_player_object" });
                var list = player.Fields
                    .Where(f => string.IsNullOrWhiteSpace(filter)
                        || f.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || f.Note.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .Take(32)
                    .Select(f => new
                    {
                        name = f.Name,
                        type = f.Type,
                        value = f.Value,
                        can_apply = TrainerCatalog.CanApply(snap, f),
                        note = f.Note.Length > 60 ? f.Note[..60] : f.Note
                    })
                    .ToArray();
                return JsonSerializer.Serialize(new { engine = snap.Engine, identity = player.Identity, total = player.Fields.Count, fields = list });
            }).Task;
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_scan_exact", async (argsJson, ct) =>
        {
            string valueText = ExtractJsonStringArg(argsJson, "value");
            string typeText = ExtractJsonStringArg(argsJson, "type");
            int maxResults = Math.Clamp(ExtractJsonIntArg(argsJson, "max_results", 30), 1, 60);
            NumberKind? forcedKind = ParseOptionalNumberKind(typeText);

            var active = await Dispatcher.InvokeAsync(() => scanner is { Memory.IsAlive: true } s ? s : null).Task;
            if (active is null)
                return JsonSerializer.Serialize(new { count = 0, error = "no_live_scanner" });
            if (string.IsNullOrWhiteSpace(valueText))
                return JsonSerializer.Serialize(new { count = 0, error = "missing_value" });

            var narrowList = ExtractAddressCandidates(argsJson, forcedKind ?? NumberKind.Int32);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var res = await Task.Run(() => narrowList.Count > 0
                    ? NativeGroupedScanner.NarrowExact(active.Memory, narrowList, valueText, maxResults, timeoutCts.Token)
                    : NativeGroupedScanner.ScanExact(active.Memory, valueText, forcedKind, maxResults, cancellation: timeoutCts.Token),
                    timeoutCts.Token).ConfigureAwait(false);

                return JsonSerializer.Serialize(new
                {
                    mode = narrowList.Count > 0 ? "narrow" : "fresh",
                    value = res.QueryValue,
                    count = res.Hits.Count,
                    truncated = res.Truncated,
                    scanned_bytes = res.ScannedBytes,
                    summary = res.Summary,
                    hits = res.Hits.Take(maxResults).Select(h => new
                    {
                        address = $"0x{h.Address:X}",
                        kind = h.Kind.ToString(),
                        value = h.Value
                    }).ToArray()
                });
            }
            catch (OperationCanceledException)
            {
                return JsonSerializer.Serialize(new { count = 0, error = "exact_scan_timeout_4s" });
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or ObjectDisposedException)
            {
                return JsonSerializer.Serialize(new { count = 0, error = ex.Message });
            }
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_scan_grouped", async (argsJson, ct) =>
        {
            string valuesText = ExtractJsonStringArg(argsJson, "values");
            string typeText = ExtractJsonStringArg(argsJson, "type");
            int windowBytes = Math.Clamp(ExtractJsonIntArg(argsJson, "window_bytes", 256), NativeGroupedScanner.MinWindowBytes, NativeGroupedScanner.MaxWindowBytes);
            int minMatched = ExtractJsonIntArg(argsJson, "min_matched", 0);
            int maxResults = Math.Clamp(ExtractJsonIntArg(argsJson, "max_results", 16), 1, 32);
            NumberKind? forcedKind = ParseOptionalNumberKind(typeText);

            var active = await Dispatcher.InvokeAsync(() => scanner is { Memory.IsAlive: true } s ? s : null).Task;
            if (active is null)
                return JsonSerializer.Serialize(new { count = 0, error = "no_live_scanner" });
            if (string.IsNullOrWhiteSpace(valuesText))
                return JsonSerializer.Serialize(new { count = 0, error = "missing_values" });

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var tokens = NativeGroupedScanner.ParseQueryTokens(valuesText);
                var res = await Task.Run(() => minMatched >= NativeGroupedScanner.MinValues && minMatched < tokens.Count
                    ? NativeGroupedScanner.ScanQuorum(active.Memory, tokens, minMatched, windowBytes, forcedKind, maxResults, cancellation: timeoutCts.Token)
                    : NativeGroupedScanner.Scan(active.Memory, valuesText, windowBytes, forcedKind, maxResults, cancellation: timeoutCts.Token),
                    timeoutCts.Token).ConfigureAwait(false);

                return JsonSerializer.Serialize(new
                {
                    query_values = res.QueryValues,
                    window_bytes = res.WindowBytes,
                    scanned_bytes = res.ScannedBytes,
                    count = res.Matches.Count,
                    summary = res.Summary,
                    matches = res.Matches.Take(maxResults).Select(m => new
                    {
                        base_address = $"0x{m.BaseAddress:X}",
                        span_bytes = m.SpanBytes,
                        uniform_width = m.UniformWidth,
                        slots = m.Slots.Select(s => new
                        {
                            offset = s.RelativeOffset,
                            address = $"0x{s.Address:X}",
                            kind = s.Kind.ToString(),
                            value = s.Value
                        }).ToArray()
                    }).ToArray()
                });
            }
            catch (OperationCanceledException)
            {
                return JsonSerializer.Serialize(new { count = 0, error = "grouped_scan_timeout_4s" });
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or ObjectDisposedException)
            {
                return JsonSerializer.Serialize(new { count = 0, error = ex.Message });
            }
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_list_scan_candidates", async (argsJson, _) =>
        {
            string filter = ExtractJsonStringArg(argsJson, "filter");
            return await Dispatcher.InvokeAsync(() =>
            {
                if (scanner is not { Memory.IsAlive: true } active)
                    return JsonSerializer.Serialize(new { candidates = Array.Empty<object>(), note = "no_live_scanner" });
                var views = active.Views(includeLowPriority: false)
                    .Where(c => string.IsNullOrWhiteSpace(filter)
                        || c.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || c.Current.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || c.Storage.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .Take(32)
                    .Select(c => new
                    {
                        id = c.Id,
                        name = c.DisplayName,
                        current = c.Current,
                        one_sec_ago = c.OneSecond,
                        last_change = c.LastChange,
                        storage = c.Storage,
                        state = c.State
                    })
                    .ToArray();
                return JsonSerializer.Serialize(new { count = views.Length, candidates = views });
            }).Task;
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_read_neighborhood", async (_, _) =>
        {
            return await Dispatcher.InvokeAsync(() =>
            {
                var structure = CurrentObservationStructure(scanner);
                var summary = CurrentNeighborhood(scanner);
                if (structure == null || summary == null)
                    return JsonSerializer.Serialize(new { available = false, note = "select_candidate_and_inspect_neighbors_first" });
                var slots = structure.Neighbors.Take(24).Select(s => new
                {
                    offset = s.RelativeOffset,
                    kind = s.Kind.ToString(),
                    value = s.Value
                }).ToArray();
                return JsonSerializer.Serialize(new
                {
                    available = true,
                    sampled_slots = summary.SampledSlots,
                    distinct_values = summary.DistinctValues,
                    pointer_leads = summary.ObservedLeads,
                    slots
                });
            }).Task;
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_capture_dr0_writer", async (_, _) =>
        {
            return await Dispatcher.InvokeAsync(() =>
            {
                var st = lastCodePatchStatus;
                if (st?.CapturedWriter is not { } w)
                    return JsonSerializer.Serialize(new { captured = false, active_patches = st?.ActivePatches?.Count ?? 0, note = "click_capture_writer_on_page2_first" });
                var plain = DisassemblyPlainAdvisor.Explain(
                    w.Summary, w.CanSafeNop, w.CanNonDecreasingDetour, w.CanFixedValueDetour,
                    decisionIndex: decisionIndexStore);
                return JsonSerializer.Serialize(new
                {
                    captured = true,
                    module = w.ModuleName,
                    rva = $"0x{w.Rva:X}",
                    original_hex = w.OriginalHex,
                    summary = w.Summary,
                    can_nop = w.CanSafeNop,
                    can_non_decreasing = w.CanNonDecreasingDetour,
                    can_fixed = w.CanFixedValueDetour,
                    recommended_action = plain.RecommendedAction,
                    plain_summary = plain.PlainSummary,
                    caution = plain.Caution,
                    active_patches = st.ActivePatches?.Count ?? 0
                });
            }).Task;
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_read_memory_preview", async (argsJson, _) =>
        {
            string addrExpr = ExtractJsonStringArg(argsJson, "address");
            string mode = ExtractJsonStringArg(argsJson, "mode");
            if (string.IsNullOrWhiteSpace(mode)) mode = "both";
            int before = Math.Clamp(ExtractJsonIntArg(argsJson, "bytes_before", 32), 0, 128);
            int after = Math.Clamp(ExtractJsonIntArg(argsJson, "bytes_after", 96), 16, 256);

            return await Dispatcher.InvokeAsync(() =>
            {
                if (scanner is not { Memory.IsAlive: true } active)
                    return JsonSerializer.Serialize(new { readable = false, error = "no_live_scanner" });
                if (string.IsNullOrWhiteSpace(addrExpr))
                    return JsonSerializer.Serialize(new { readable = false, error = "missing_address" });

                var resolved = active.ResolveManualAddress(addrExpr.Trim(), null, NumberKind.Byte);
                if (!resolved.Valid)
                    return JsonSerializer.Serialize(new { readable = false, error = resolved.Error, expression = addrExpr });

                var snap = MemoryContextInspector.Inspect(active.Memory, resolved.ResolvedAddress, before, after);
                bool wantHex = !mode.Equals("disasm", StringComparison.OrdinalIgnoreCase);
                bool wantDisasm = !mode.Equals("hex", StringComparison.OrdinalIgnoreCase);
                return JsonSerializer.Serialize(new
                {
                    readable = snap.Readable,
                    location = snap.LocationLabel,
                    address = $"0x{snap.TargetAddress:X}",
                    summary = snap.Summary,
                    hex = wantHex ? snap.HexLines.Take(16).Select(h => $"{h.AddressHex}: {h.HexBytes} | {h.Ascii}").ToArray() : Array.Empty<string>(),
                    disasm = wantDisasm ? snap.DisasmLines.Take(24).Select(d => $"{(d.IsTargetInstruction ? ">> " : "   ")}{d.AddressLabel}: {d.Instruction}").ToArray() : Array.Empty<string>()
                });
            }).Task;
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_pointer_scan_readonly", async (argsJson, ct) =>
        {
            string targetExpr = ExtractJsonStringArg(argsJson, "target_address");
            if (string.IsNullOrWhiteSpace(targetExpr))
                targetExpr = ExtractJsonStringArg(argsJson, "address");
            int maxDepth = Math.Clamp(ExtractJsonIntArg(argsJson, "max_depth", 2), 1, 3);
            int maxOffset = Math.Clamp(ExtractJsonIntArg(argsJson, "max_offset", 0x200), 0, 0x2000);
            int maxResults = Math.Clamp(ExtractJsonIntArg(argsJson, "max_results", 20), 1, 30);

            var prep = await Dispatcher.InvokeAsync(() =>
            {
                if (scanner is not { Memory.IsAlive: true } active)
                    return (Scanner: (Scanner?)null, Address: 0UL, Error: "no_live_scanner");
                if (string.IsNullOrWhiteSpace(targetExpr))
                    return (Scanner: (Scanner?)null, Address: 0UL, Error: "missing_target_address");
                var resolved = active.ResolveManualAddress(targetExpr.Trim(), null, NumberKind.Byte);
                return resolved.Valid
                    ? (Scanner: (Scanner?)active, Address: resolved.ResolvedAddress, Error: "")
                    : (Scanner: (Scanner?)null, Address: 0UL, Error: resolved.Error);
            }).Task;

            if (prep.Scanner is null)
                return JsonSerializer.Serialize(new { count = 0, error = prep.Error });

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var opt = new PointerScanOptions(MaxDepth: maxDepth, MaxOffset: maxOffset, MaxResults: maxResults);
                var chains = await Task.Run(
                    () => PointerScanner.Scan(prep.Scanner.Memory, prep.Address, opt, cancellationToken: timeoutCts.Token),
                    timeoutCts.Token).ConfigureAwait(false);
                return JsonSerializer.Serialize(new
                {
                    target = $"0x{prep.Address:X}",
                    max_depth = maxDepth,
                    max_offset = $"0x{maxOffset:X}",
                    count = chains.Count,
                    chains = chains.Take(maxResults).Select(c => new
                    {
                        expression = c.FullExpression,
                        module = c.ModuleName,
                        rva = $"0x{c.ModuleRva:X}",
                        offsets = c.Offsets.Select(o => o >= 0 ? $"+0x{o:X}" : $"-0x{-o:X}").ToArray()
                    }).ToArray()
                });
            }
            catch (OperationCanceledException)
            {
                return JsonSerializer.Serialize(new { target = $"0x{prep.Address:X}", count = 0, note = "pointer_scan_timeout_4s_try_smaller_depth_or_offset" });
            }
            catch (ObjectDisposedException)
            {
                return JsonSerializer.Serialize(new { target = $"0x{prep.Address:X}", count = 0, error = "scanner_disconnected" });
            }
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_inspect_save_summary", async (argsJson, _) =>
        {
            int maxFields = Math.Clamp(ExtractJsonIntArg(argsJson, "max_fields", 24), 4, 48);
            string requestedPeer = ExtractJsonStringArg(argsJson, "compare_path");

            var state = await Dispatcher.InvokeAsync(() =>
            {
                var doc = saveDocument;
                var candidates = (SaveEditor?.SaveCandidates?.ItemsSource as IEnumerable<SaveCandidateChoice>)
                    ?.Select(c => c.Path).Take(12).ToArray() ?? [];
                var rowsSnapshot = saveRows.Select(r => (r.Label, r.Path, r.ValueType, r.RawValue, r.CanEdit)).ToArray();
                return (Doc: doc, Candidates: candidates.Select(Path.GetFileName).ToArray(), Rows: rowsSnapshot,
                    ComparePath: ResolveSaveSummaryPeer(requestedPeer, candidates));
            }).Task;

            if (state.Doc is null)
            {
                return JsonSerializer.Serialize(new
                {
                    opened = false,
                    discovered_candidates = state.Candidates,
                    note = state.Candidates.Length > 0
                        ? "open_a_save_file_on_page3_for_details"
                        : "no_save_opened_or_discovered_yet"
                });
            }

            var doc = state.Doc;
            int editableCount = state.Rows.Count(r => r.CanEdit);
            var shownFields = state.Rows
                .Where(r => r.CanEdit || (!r.Path.StartsWith("/raw/", StringComparison.Ordinal) && r.ValueType != "相邻数值候选"))
                .Take(maxFields)
                .Select(r => new { label = r.Label, path = r.Path, type = r.ValueType, value = r.RawValue, editable = r.CanEdit })
                .ToArray();

            object? diffSummary = null;
            if (state.ComparePath is string comparePath)
            {
                try
                {
                    var diff = await Task.Run(() => CheatL.Core.SaveFiles.SaveFileBinaryDiff.Compare(
                        doc, comparePath, CheatL.Core.SaveFiles.SaveScalarType.Int32,
                        CheatL.Core.SaveFiles.SaveByteOrder.Little, "", "")).ConfigureAwait(false);
                    diffSummary = new
                    {
                        status = diff.Status,
                        bytes_a = diff.BytesA,
                        bytes_b = diff.BytesB,
                        changed_bytes = diff.ChangedBytes,
                        top_changes = diff.Changes.Take(24).Select(c => new
                        {
                            offset = $"0x{c.FileOffset:X}",
                            before = c.Before,
                            after = c.After
                        }).ToArray()
                    };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    diffSummary = new { error = ex.Message };
                }
            }

            if (!string.IsNullOrWhiteSpace(requestedPeer) && state.ComparePath is null)
                diffSummary = new { error = "compare_file_not_in_displayed_candidates" };

            return JsonSerializer.Serialize(new
            {
                opened = true,
                file_name = Path.GetFileName(doc.FilePath),
                format = doc.Format.ToString(),
                header_hex = CheatL.Core.SaveFiles.SaveFileBinaryDiff.LocalHeaderHex(doc),
                editable_count = editableCount,
                readonly_count = state.Rows.Length - editableCount,
                readonly_reason = doc.ReadOnlyReason,
                discovered_candidates = state.Candidates,
                fields = shownFields,
                binary_diff = diffSummary
            });
        });

        RegisterStaticReverseReconTools();

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_advise_r04_route", async (argsJson, ct) =>
        {
            string evidence = ExtractJsonStringArg(argsJson, "evidence");
            string opcode = ExtractJsonStringArg(argsJson, "opcode");
            string fieldHint = ExtractJsonStringArg(argsJson, "field_hint");
            string engineName = await Dispatcher.InvokeAsync(() =>
                engineSnapshot?.Engine ?? connectionInspection?.Engine ?? "unknown");
            string fallbackEvidence = await Dispatcher.InvokeAsync(() =>
            {
                if (!string.IsNullOrWhiteSpace(evidence)) return evidence;
                return CodePatchSummaryText?.Text ?? "";
            });
            var clues = new List<string>();
            string combined = $"{fallbackEvidence} {opcode}".ToLowerInvariant();
            if (combined.Contains("cmp") || combined.Contains("test") || combined.Contains("jne") || combined.Contains("je ") || combined.Contains("分支")) clues.Add("比较与分支");
            if (combined.Contains("mul") || combined.Contains("倍率")) clues.Add("乘法");
            if (combined.Contains("sub") || combined.Contains("dec") || combined.Contains("减法")) clues.Add("恢复片段有减法");
            if (combined.Contains("nop") || combined.Contains("空操作")) clues.Add("空操作");
            if (combined.Contains("mov") || combined.Contains("写入")) clues.Add("写入");
            if (clues.Count == 0) clues.Add("静态写入");

            var advisor = new LocalR04Advisor();
            var res = await advisor.AdviseAsync(new R04ClueContext(
                engineName,
                "模块扫描",
                clues,
                string.IsNullOrWhiteSpace(fallbackEvidence) ? "指令向内存写入数值" : fallbackEvidence,
                string.IsNullOrWhiteSpace(fieldHint) ? "未知" : fieldHint,
                opcode), ct);
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                source = res.SourceBadge,
                used_local_model = res.UsedLocalModel,
                basis_code = res.Decision.BasisCode,
                route_code = res.Decision.RouteCode,
                runtime_verified = res.Decision.RuntimeVerified,
                route = res.Decision.Projection.RouteZh,
                check = res.Decision.Projection.CheckZh,
                risk = res.Decision.Projection.RiskZh
            });
        });

        assistantToolDispatcher.RegisterReadOnlyHandler("ttc_get_ranked_player_fields", async (argsJson, _) =>
        {
            string filter = ExtractJsonStringArg(argsJson, "filter");
            int limit = Math.Clamp(ExtractJsonIntArg(argsJson, "limit", 30), 1, 80);
            bool writableOnly = ExtractJsonBoolArg(argsJson, "writable_only", false);
            return await Dispatcher.InvokeAsync(() =>
            {
                var snap = engineSnapshot;
                if (snap is null || snap.Players.Count == 0)
                    return JsonSerializer.Serialize(new { available = false, error = "no_engine_snapshot" });
                var player = snap.Players.FirstOrDefault(p => p.Identity == displayedIdentity) ?? snap.Players[0];
                var ranked = RankTrainerFields(snap, player);
                var ordered = player.Fields
                    .Select(f =>
                    {
                        ranked.Fields.TryGetValue(f.Name, out var detail);
                        bool canApply = TrainerCatalog.CanApply(snap, f);
                        return (Field: f, Detail: detail, CanApply: canApply, Score: detail?.Score ?? 0);
                    })
                    .OrderByDescending(x => x.CanApply ? 1 : 0)
                    .ThenByDescending(x => x.Score)
                    .ThenBy(x => x.Field.Name, StringComparer.Ordinal)
                    .ToArray();

                var items = ordered
                    .Select((x, idx) => (Rank: idx + 1, x.Field, x.Detail, x.CanApply, x.Score))
                    .Where(x => (!writableOnly || x.CanApply)
                        && (string.IsNullOrWhiteSpace(filter)
                            || x.Field.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                            || (x.Detail?.Label ?? x.Field.Label).Contains(filter, StringComparison.OrdinalIgnoreCase)))
                    .Take(limit)
                    .Select(x => new
                    {
                        rank = x.Rank,
                        name = x.Field.Name,
                        label = x.Detail?.Label ?? x.Field.Label,
                        type = x.Field.Type,
                        value = x.Field.Value,
                        can_apply = x.CanApply,
                        score = x.Score,
                        group = x.Detail?.SuggestedGroup,
                        policy = x.Detail?.SuggestedPolicy?.ToString(),
                        changed = x.Detail?.Changed ?? false,
                        explanation = x.Detail?.Explanation ?? ""
                    })
                    .ToArray();

                return JsonSerializer.Serialize(new
                {
                    available = true,
                    engine = snap.Engine,
                    player_identity = player.Identity,
                    player_name = player.DisplayName,
                    genre = ranked.GenreLabel,
                    total_fields = player.Fields.Count,
                    writable_count = ordered.Count(x => x.CanApply),
                    returned_count = items.Length,
                    fields = items
                });
            }).Task;
        });

        assistantToolDispatcher.RegisterMutatingHandler(
            "ttc_verify_field_effect",
            argsJson =>
            {
                string scope = ExtractJsonStringArg(argsJson, "scope");
                string target = ExtractJsonStringArg(argsJson, "target");
                string trialValue = ExtractJsonStringArg(argsJson, "trial_value");
                if (string.IsNullOrWhiteSpace(trialValue))
                    trialValue = ExtractJsonStringArg(argsJson, "new_value");
                int observeMs = Math.Clamp(ExtractJsonIntArg(argsJson, "observe_ms", 1200), 200, 3000);
                bool autoRevert = ExtractJsonBoolArg(argsJson, "auto_revert", true);
                string proposalId = Guid.NewGuid().ToString("N")[..10];
                var (pid, ticks) = CurrentLiveProcessIdentity();
                string boundId = "";
                string? boundStorage = null;
                string? origValue = null;
                if (scope.Equals("engine", StringComparison.OrdinalIgnoreCase))
                {
                    var snap = engineSnapshot;
                    var player = snap?.Players.FirstOrDefault(p => p.Identity == displayedIdentity) ?? snap?.Players.FirstOrDefault();
                    var field = player?.Fields.FirstOrDefault(f => f.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
                    boundId = player?.Identity ?? "";
                    boundStorage = field?.StorageBinding;
                    origValue = field?.Value;
                }
                else if (scanner is { Memory.IsAlive: true } liveScanner)
                {
                    var match = liveScanner.Views().FirstOrDefault(v => v.Id.Equals(target, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        boundStorage = match.Storage;
                        origValue = match.Current;
                    }
                }
                boundProposalContexts[proposalId] = new BoundProposalContext(pid, ticks, scope, boundId, target, boundStorage, OriginalValue: origValue);
                string changeDesc = $"试写 {trialValue}（原值 {(string.IsNullOrWhiteSpace(origValue) ? "未知" : origValue)}），观察 {observeMs}ms 回弹" + (autoRevert ? "并自动还原" : "不自动还原");
                return new TtcPendingMutationProposal(
                    proposalId,
                    "ttc_verify_field_effect",
                    $"{(string.IsNullOrWhiteSpace(scope) ? "scan" : scope)} · {(string.IsNullOrWhiteSpace(target) ? "未指定目标" : target)}",
                    changeDesc,
                    autoRevert ? "观察结束后自动写回原值；若原值已漂移请手动核对" : "观察结束后保留试写值，可随时写回原值",
                    argsJson);
            },
            async (prop, ct) =>
            {
                string scope = ExtractJsonStringArg(prop.ArgumentsJson, "scope");
                string target = ExtractJsonStringArg(prop.ArgumentsJson, "target");
                string trialValue = ExtractJsonStringArg(prop.ArgumentsJson, "trial_value");
                if (string.IsNullOrWhiteSpace(trialValue))
                    trialValue = ExtractJsonStringArg(prop.ArgumentsJson, "new_value");
                int observeMs = Math.Clamp(ExtractJsonIntArg(prop.ArgumentsJson, "observe_ms", 1200), 200, 3000);
                bool autoRevert = ExtractJsonBoolArg(prop.ArgumentsJson, "auto_revert", true);
                if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(trialValue))
                {
                    boundProposalContexts.TryRemove(prop.ProposalId, out _);
                    return JsonSerializer.Serialize(new { applied = false, error = "missing_target_or_trial_value" });
                }

                var start = await Dispatcher.InvokeAsync(() =>
                {
                    if (!boundProposalContexts.TryRemove(prop.ProposalId, out var boundCtx))
                        return (Ok: false, Error: "proposal_context_expired", Ctx: (BoundProposalContext?)null, ImmediateReadback: "", ImmediateMatch: false);
                    if (busy || closing || handlingProcessExit)
                        return (Ok: false, Error: "workbench_busy", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                    var (livePid, liveTicks) = CurrentLiveProcessIdentity();
                    if (boundCtx.ProcessId <= 0 || livePid != boundCtx.ProcessId || liveTicks != boundCtx.StartTicks)
                        return (Ok: false, Error: "proposal_process_changed", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                    if (string.IsNullOrEmpty(boundCtx.OriginalValue))
                        return (Ok: false, Error: "proposal_target_unbound", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);

                    if (scope.Equals("engine", StringComparison.OrdinalIgnoreCase))
                    {
                        var snap = engineSnapshot;
                        if (snap == null || snap.ProcessId != boundCtx.ProcessId || snap.StartTicks != boundCtx.StartTicks)
                            return (Ok: false, Error: "proposal_process_changed", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                        var player = snap.Players.FirstOrDefault(p => p.Identity == boundCtx.Identity);
                        var field = player?.Fields.FirstOrDefault(f => f.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
                        if (player == null || field == null)
                            return (Ok: false, Error: "engine_field_not_found", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                        if (!string.IsNullOrEmpty(boundCtx.StorageBinding) && !string.Equals(field.StorageBinding, boundCtx.StorageBinding, StringComparison.Ordinal))
                            return (Ok: false, Error: "engine_storage_binding_changed", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                        if (!string.Equals(field.Value, boundCtx.OriginalValue, StringComparison.Ordinal))
                            return (Ok: false, Error: "engine_original_value_drifted", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                        var priorPending = pendingEngineWrite;
                        QueueEngineWrite(player.Identity, field, trialValue, prepareLock: false);
                        bool queued = pendingEngineWrite != null && !ReferenceEquals(pendingEngineWrite, priorPending);
                        return queued
                            ? (Ok: true, Error: "", Ctx: boundCtx, ImmediateReadback: trialValue, ImmediateMatch: true)
                            : (Ok: false, Error: EngineWriteStatus.Text, Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                    }

                    if (scanner is not { Memory.IsAlive: true } active)
                        return (Ok: false, Error: "no_live_scanner", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                    var liveCandidate = active.Views().FirstOrDefault(v => v.Id.Equals(target, StringComparison.OrdinalIgnoreCase));
                    if (liveCandidate == null)
                        return (Ok: false, Error: "scan_candidate_not_found", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                    if (!string.IsNullOrEmpty(boundCtx.StorageBinding) && !string.Equals(liveCandidate.Storage, boundCtx.StorageBinding, StringComparison.Ordinal))
                        return (Ok: false, Error: "scan_storage_binding_changed", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                    if (!string.Equals(liveCandidate.Current, boundCtx.OriginalValue, StringComparison.Ordinal))
                        return (Ok: false, Error: "scan_original_value_drifted", Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                    try
                    {
                        var outcome = active.ProbeWriteCandidate(target, trialValue);
                        lastScanProbe = new(active, target, outcome.OriginalValue, outcome.TargetValue);
                        UpdateScanProbeRevertButton();
                        RefreshView();
                        return (Ok: outcome.StorageAccepted, Error: outcome.StorageAccepted ? "" : outcome.Summary, Ctx: boundCtx, ImmediateReadback: outcome.ReadbackValue ?? "", ImmediateMatch: outcome.StorageAccepted);
                    }
                    catch (Exception ex)
                    {
                        return (Ok: false, Error: ex.Message, Ctx: boundCtx, ImmediateReadback: "", ImmediateMatch: false);
                    }
                }).Task;

                if (!start.Ok || start.Ctx is null)
                    return JsonSerializer.Serialize(new { applied = false, error = start.Error, target });

                await Task.Delay(observeMs, ct);

                return await Dispatcher.InvokeAsync(() =>
                {
                    var boundCtx = start.Ctx;
                    var (livePid, liveTicks) = CurrentLiveProcessIdentity();
                    if (livePid != boundCtx.ProcessId || liveTicks != boundCtx.StartTicks)
                        return JsonSerializer.Serialize(new { applied = true, error = "process_changed_during_observe", target });

                    string afterValue = "";
                    bool reverted = false;
                    if (scope.Equals("engine", StringComparison.OrdinalIgnoreCase))
                    {
                        var player = engineSnapshot?.Players.FirstOrDefault(p => p.Identity == boundCtx.Identity);
                        var field = player?.Fields.FirstOrDefault(f => f.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
                        afterValue = field?.Value ?? "";
                        if (autoRevert && player != null && field != null && !string.IsNullOrEmpty(boundCtx.OriginalValue))
                        {
                            var prior = pendingEngineWrite;
                            QueueEngineWrite(player.Identity, field, boundCtx.OriginalValue, prepareLock: false);
                            reverted = pendingEngineWrite != null && !ReferenceEquals(pendingEngineWrite, prior);
                        }
                    }
                    else if (scanner is { Memory.IsAlive: true } active)
                    {
                        var afterCandidate = active.Views().FirstOrDefault(v => v.Id.Equals(target, StringComparison.OrdinalIgnoreCase));
                        afterValue = afterCandidate?.Current ?? "";
                        if (autoRevert && !string.IsNullOrEmpty(boundCtx.OriginalValue))
                        {
                            try
                            {
                                var rev = active.ProbeWriteCandidate(target, boundCtx.OriginalValue);
                                reverted = rev.StorageAccepted;
                                RefreshView();
                            }
                            catch { reverted = false; }
                        }
                    }

                    bool snapback = !string.IsNullOrEmpty(afterValue)
                        && !string.Equals(afterValue, trialValue, StringComparison.OrdinalIgnoreCase);
                    string recommendedPolicy = snapback ? "lock_only_or_dr0_patch" : "apply_and_lock";
                    return JsonSerializer.Serialize(new
                    {
                        applied = true,
                        scope = string.IsNullOrWhiteSpace(scope) ? "scan" : scope,
                        target,
                        before_value = boundCtx.OriginalValue,
                        trial_value = trialValue,
                        immediate_readback = start.ImmediateReadback,
                        immediate_readback_matches = start.ImmediateMatch,
                        observe_ms = observeMs,
                        after_observe_value = afterValue,
                        snapback_detected = snapback,
                        reverted,
                        recommended_policy = recommendedPolicy
                    });
                }).Task;
            });

        assistantToolDispatcher.RegisterMutatingHandler(
            "ttc_propose_scalar_write",
            argsJson =>
            {
                string scope = ExtractJsonStringArg(argsJson, "scope");
                string target = ExtractJsonStringArg(argsJson, "target");
                string newValue = ExtractJsonStringArg(argsJson, "new_value");
                string proposalId = Guid.NewGuid().ToString("N")[..10];
                var (pid, ticks) = CurrentLiveProcessIdentity();
                string boundId = "";
                string? boundStorage = null;
                string? origValue = null;
                if (scope.Equals("engine", StringComparison.OrdinalIgnoreCase))
                {
                    var snap = engineSnapshot;
                    var player = snap?.Players.FirstOrDefault(p => p.Identity == displayedIdentity) ?? snap?.Players.FirstOrDefault();
                    var field = player?.Fields.FirstOrDefault(f => f.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
                    boundId = player?.Identity ?? "";
                    boundStorage = field?.StorageBinding;
                    origValue = field?.Value;
                }
                else if (scanner is { Memory.IsAlive: true } liveScanner)
                {
                    var match = liveScanner.Views().FirstOrDefault(v => v.Id.Equals(target, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        boundStorage = match.Storage;
                        origValue = match.Current;
                    }
                }
                boundProposalContexts[proposalId] = new BoundProposalContext(pid, ticks, scope, boundId, target, boundStorage, OriginalValue: origValue);
                string changeDesc = string.IsNullOrWhiteSpace(origValue)
                    ? $"将目标写入新值：{newValue}"
                    : $"将目标由 {origValue} 写入新值：{newValue}";
                return new TtcPendingMutationProposal(
                    proposalId,
                    "ttc_propose_scalar_write",
                    $"{(string.IsNullOrWhiteSpace(scope) ? "scan" : scope)} · {(string.IsNullOrWhiteSpace(target) ? "未指定目标" : target)}",
                    changeDesc,
                    "显式单次写入并立即回读校验；若需恢复可在对应页签使用「撤回原值」或重新写回原值",
                    argsJson);
            },
            async (prop, _) =>
            {
                string scope = ExtractJsonStringArg(prop.ArgumentsJson, "scope");
                string target = ExtractJsonStringArg(prop.ArgumentsJson, "target");
                string newValue = ExtractJsonStringArg(prop.ArgumentsJson, "new_value");
                if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(newValue))
                {
                    boundProposalContexts.TryRemove(prop.ProposalId, out var _);
                    return JsonSerializer.Serialize(new { applied = false, error = "missing_target_or_new_value" });
                }

                return await Dispatcher.InvokeAsync(() =>
                {
                    if (!boundProposalContexts.TryRemove(prop.ProposalId, out var boundCtx))
                        return JsonSerializer.Serialize(new { applied = false, error = "proposal_context_expired" });
                    if (busy || closing || handlingProcessExit)
                        return JsonSerializer.Serialize(new { applied = false, error = "workbench_busy" });
                    var (livePid, liveTicks) = CurrentLiveProcessIdentity();
                    if (boundCtx.ProcessId <= 0 || livePid != boundCtx.ProcessId || liveTicks != boundCtx.StartTicks)
                        return JsonSerializer.Serialize(new { applied = false, error = "proposal_process_changed" });

                    if (scope.Equals("engine", StringComparison.OrdinalIgnoreCase))
                    {
                        var snap = engineSnapshot;
                        if (snap == null || snap.ProcessId != boundCtx.ProcessId || snap.StartTicks != boundCtx.StartTicks)
                            return JsonSerializer.Serialize(new { applied = false, error = "proposal_process_changed" });
                        if (string.IsNullOrEmpty(boundCtx.Identity) || string.IsNullOrEmpty(boundCtx.OriginalValue))
                            return JsonSerializer.Serialize(new { applied = false, error = "proposal_target_unbound", target });
                        var player = snap.Players.FirstOrDefault(p => p.Identity == boundCtx.Identity);
                        var field = player?.Fields.FirstOrDefault(f => f.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
                        if (player == null || field == null)
                            return JsonSerializer.Serialize(new { applied = false, error = "engine_field_not_found", target });
                        if (!string.IsNullOrEmpty(boundCtx.StorageBinding)
                            && !string.Equals(field.StorageBinding, boundCtx.StorageBinding, StringComparison.Ordinal))
                            return JsonSerializer.Serialize(new { applied = false, error = "engine_storage_binding_changed", target });
                        if (!string.Equals(field.Value, boundCtx.OriginalValue, StringComparison.Ordinal))
                            return JsonSerializer.Serialize(new { applied = false, error = "engine_original_value_drifted", target, expected = boundCtx.OriginalValue, current = field.Value });
                        var priorPending = pendingEngineWrite;
                        QueueEngineWrite(player.Identity, field, newValue, prepareLock: false);
                        bool queued = pendingEngineWrite != null && !ReferenceEquals(pendingEngineWrite, priorPending);
                        if (!queued)
                            return JsonSerializer.Serialize(new { applied = false, queued = false, scope = "engine", field = field.Name, error = EngineWriteStatus.Text });
                        return JsonSerializer.Serialize(new { applied = false, queued = true, scope = "engine", field = field.Name, original = field.Value, target_value = newValue, note = "queued_awaiting_probe_readback" });
                    }
                    if (scanner is not { Memory.IsAlive: true } active)
                        return JsonSerializer.Serialize(new { applied = false, error = "no_live_scanner" });
                    if (string.IsNullOrEmpty(boundCtx.StorageBinding) || string.IsNullOrEmpty(boundCtx.OriginalValue))
                        return JsonSerializer.Serialize(new { applied = false, error = "proposal_target_unbound", target });
                    var liveCandidate = active.Views().FirstOrDefault(v => v.Id.Equals(target, StringComparison.OrdinalIgnoreCase));
                    if (liveCandidate == null)
                        return JsonSerializer.Serialize(new { applied = false, error = "scan_candidate_not_found", target });
                    if (!string.Equals(liveCandidate.Storage, boundCtx.StorageBinding, StringComparison.Ordinal))
                        return JsonSerializer.Serialize(new { applied = false, error = "scan_storage_binding_changed", target });
                    if (!string.Equals(liveCandidate.Current, boundCtx.OriginalValue, StringComparison.Ordinal))
                        return JsonSerializer.Serialize(new { applied = false, error = "scan_original_value_drifted", target, expected = boundCtx.OriginalValue, current = liveCandidate.Current });
                    try
                    {
                        var outcome = active.ProbeWriteCandidate(target, newValue);
                        lastScanProbe = new(active, target, outcome.OriginalValue, outcome.TargetValue);
                        UpdateScanProbeRevertButton();
                        RefreshView();
                        return JsonSerializer.Serialize(new { applied = outcome.StorageAccepted, scope = "scan", target, original = outcome.OriginalValue, readback = outcome.ReadbackValue, summary = outcome.Summary });
                    }
                    catch (Exception ex)
                    {
                        return JsonSerializer.Serialize(new { applied = false, error = ex.Message });
                    }
                }).Task;
            });

        assistantToolDispatcher.RegisterMutatingHandler(
            "ttc_propose_restore_all",
            argsJson =>
            {
                string proposalId = Guid.NewGuid().ToString("N")[..10];
                var (pid, ticks) = CurrentLiveProcessIdentity();
                boundProposalContexts[proposalId] = new BoundProposalContext(pid, ticks, Scope: "restore_all");
                return new TtcPendingMutationProposal(
                    proposalId,
                    "ttc_propose_restore_all",
                    pid > 0 ? $"PID {pid}" : "当前会话",
                    "立即无损还原全部已部署代码补丁、三方补丁并解除所有锁定",
                    "操作本身即 100% 恢复原指令字节并解除锁定",
                    argsJson);
            },
            async (prop, _) =>
            {
                return await Dispatcher.InvokeAsync(async () =>
                {
                    if (!boundProposalContexts.TryRemove(prop.ProposalId, out var boundCtx))
                        return JsonSerializer.Serialize(new { restored = false, error = "proposal_context_expired" });
                    if (busy || closing || handlingProcessExit)
                        return JsonSerializer.Serialize(new { restored = false, error = "workbench_busy" });
                    var (livePid, liveTicks) = CurrentLiveProcessIdentity();
                    if (boundCtx.ProcessId > 0 && (livePid != boundCtx.ProcessId || liveTicks != boundCtx.StartTicks))
                        return JsonSerializer.Serialize(new { restored = false, error = "proposal_process_changed" });

                    int tpBefore = thirdPartyRuntime.ActiveCount;
                    await RestoreAllCodePatchesAsync();
                    CancelTrainerLocks();
                    scanner?.Unlock();
                    await RestoreAllThirdPartySerializedAsync(clearImportedAfterRestore: false);
                    int remainingCode = lastCodePatchStatus?.ActivePatches?.Count ?? 0;
                    int remainingTp = thirdPartyRuntime.ActiveCount;
                    int tpRestored = Math.Max(0, tpBefore - remainingTp);
                    bool allRestored = remainingCode == 0 && remainingTp == 0;
                    RefreshView();
                    RefreshTrainer(false);
                    return JsonSerializer.Serialize(new
                    {
                        restored = allRestored,
                        third_party_restored = tpRestored,
                        remaining_code_patches = remainingCode,
                        remaining_third_party_patches = remainingTp
                    });
                }).Task.Unwrap();
            });

        assistantToolDispatcher.RegisterMutatingHandler(
            "ttc_propose_add_to_ttc_table",
            argsJson =>
            {
                string scope = ExtractJsonStringArg(argsJson, "scope");
                string target = ExtractJsonStringArg(argsJson, "target");
                string label = ExtractJsonStringArg(argsJson, "label");
                string shown = string.IsNullOrWhiteSpace(label) ? target : $"{label} ({target})";
                string proposalId = Guid.NewGuid().ToString("N")[..10];
                var (pid, ticks) = CurrentLiveProcessIdentity();
                boundProposalContexts[proposalId] = new BoundProposalContext(pid, ticks, scope, displayedIdentity ?? "", target);
                return new TtcPendingMutationProposal(
                    proposalId,
                    "ttc_propose_add_to_ttc_table",
                    $"{(string.IsNullOrWhiteSpace(scope) ? "scan" : scope)} · {(string.IsNullOrWhiteSpace(shown) ? "未指定条目" : shown)}",
                    "将目标条目收录至「我的修改项」（仅界面收录，不改游戏内存）",
                    "可在「我的修改项」中随时移除",
                    argsJson);
            },
            async (prop, _) =>
            {
                string scope = ExtractJsonStringArg(prop.ArgumentsJson, "scope");
                string target = ExtractJsonStringArg(prop.ArgumentsJson, "target");
                string label = ExtractJsonStringArg(prop.ArgumentsJson, "label");
                if (string.IsNullOrWhiteSpace(target))
                {
                    boundProposalContexts.TryRemove(prop.ProposalId, out var _);
                    return JsonSerializer.Serialize(new { added = false, error = "missing_target" });
                }

                return await Dispatcher.InvokeAsync(() =>
                {
                    if (!boundProposalContexts.TryRemove(prop.ProposalId, out var boundCtx))
                        return JsonSerializer.Serialize(new { added = false, error = "proposal_context_expired" });
                    var (livePid, liveTicks) = CurrentLiveProcessIdentity();
                    if (boundCtx.ProcessId <= 0 || livePid != boundCtx.ProcessId || liveTicks != boundCtx.StartTicks)
                        return JsonSerializer.Serialize(new { added = false, error = "proposal_process_changed" });
                    if (customTableRows.Count >= CustomTablePack.MaximumEntries)
                        return JsonSerializer.Serialize(new { added = false, error = "ttc_table_full" });

                    if (scope.Equals("engine", StringComparison.OrdinalIgnoreCase))
                    {
                        var sample = ReadTableEngine();
                        var snap = sample?.Snapshot ?? engineSnapshot;
                        var player = sample?.Player
                            ?? (!string.IsNullOrEmpty(boundCtx.Identity) ? snap?.Players.FirstOrDefault(p => p.Identity == boundCtx.Identity) : null)
                            ?? snap?.Players.FirstOrDefault(p => p.Identity == displayedIdentity)
                            ?? snap?.Players.FirstOrDefault();
                        var field = player?.Fields.FirstOrDefault(f => f.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
                        if (snap == null || player == null || field == null)
                            return JsonSerializer.Serialize(new { added = false, error = "engine_field_not_found", target });
                        string title = string.IsNullOrWhiteSpace(label) ? field.Name : label;
                        var gameHint = sample?.Game ?? new CustomTableGameHint();
                        var row = NewCustomTableRow(new(
                            Guid.NewGuid().ToString("N"),
                            title,
                            CustomTableBindingKind.EngineField,
                            field.Type,
                            field.Value,
                            EngineField: field.Name,
                            LastObserved: field.Value), gameHint);
                        if (sample != null && !string.IsNullOrEmpty(field.StorageBinding))
                            row.EngineLink = new EngineTableLink(sample.Snapshot.ProcessId, sample.Snapshot.StartTicks, player.Identity, field.StorageBinding);
                        RecordTableEdit();
                        customTableRows.Add(row);
                        customTablePanel.CustomTableGrid.SelectedItem = row;
                        RefreshCustomTable();
                        return JsonSerializer.Serialize(new { added = true, scope = "engine", label = row.Label, field = field.Name, value = field.Value, linked = row.EngineLink != null });
                    }

                    if (scanner is not { Memory.IsAlive: true } active)
                        return JsonSerializer.Serialize(new { added = false, error = "no_live_scanner" });
                    var (_, numbers) = active.ReadConfirmedNumbers();
                    var number = numbers.FirstOrDefault(n => n.Id.Equals(target, StringComparison.OrdinalIgnoreCase));
                    if (number == null)
                        return JsonSerializer.Serialize(new { added = false, error = "confirmed_candidate_not_found", target });
                    var existing = FindNumericTableRow(active, number.Id);
                    var numRow = existing ?? NewCustomTableRow(new(
                        Guid.NewGuid().ToString("N"),
                        string.IsNullOrWhiteSpace(label) ? number.Name : label,
                        CustomTableBindingKind.SessionAddress,
                        number.Kind.ToString(),
                        number.Value,
                        LastObserved: number.Value), new());
                    numRow.NumericLink = new(active, number.Id, number.StorageBinding);
                    if (existing == null)
                    {
                        RecordTableEdit();
                        customTableRows.Add(numRow);
                    }
                    customTablePanel.CustomTableGrid.SelectedItem = numRow;
                    RefreshCustomTable();
                    return JsonSerializer.Serialize(new { added = true, scope = "scan", label = numRow.Label, id = number.Id, value = number.Value });
                }).Task;
            });

        assistantToolDispatcher.RegisterMutatingHandler(
            "ttc_propose_code_patch",
            argsJson =>
            {
                string proposalId = Guid.NewGuid().ToString("N")[..10];
                var (pid, ticks) = CurrentLiveProcessIdentity();
                var w = lastCodePatchStatus?.CapturedWriter;
                boundProposalContexts[proposalId] = new BoundProposalContext(
                    pid, ticks, Scope: "code_patch",
                    WriterModule: w?.ModuleName, WriterRva: w?.Rva ?? 0,
                    WriterAddress: w?.InstructionAddress ?? 0, WriterOriginalHex: w?.OriginalHex);
                return new TtcPendingMutationProposal(
                    proposalId,
                    "ttc_propose_code_patch",
                    w != null ? $"{w.ModuleName}+0x{w.Rva:X} ({w.Summary})" : "需先在第 2 页捕获写入指令",
                    $"按提案参数部署可回滚代码补丁：{argsJson}",
                    "关闭窗口、切换进程或点「全部还原」时 100% 逆序还原原字节并释放跳板",
                    argsJson);
            },
            async (prop, _) =>
            {
                string requestedAction = ExtractJsonStringArg(prop.ArgumentsJson, "action").Trim().ToLowerInvariant();
                string action = requestedAction switch
                {
                    "apply_nop" or "nop" => "apply_nop",
                    "apply_fixed_value" or "fixed" => "apply_fixed_value",
                    "apply_non_decreasing" or "non_decreasing" or "" => "apply_non_decreasing",
                    _ => ""
                };
                if (string.IsNullOrEmpty(action))
                {
                    boundProposalContexts.TryRemove(prop.ProposalId, out var _);
                    return JsonSerializer.Serialize(new { applied = false, error = $"unsupported_code_patch_action:{requestedAction}" });
                }
                string fixedVal = ExtractJsonStringArg(prop.ArgumentsJson, "fixed_value");

                return await Dispatcher.InvokeAsync(async () =>
                {
                    if (!boundProposalContexts.TryRemove(prop.ProposalId, out var boundCtx))
                        return JsonSerializer.Serialize(new { applied = false, error = "proposal_context_expired" });
                    if (busy || closing || handlingProcessExit)
                        return JsonSerializer.Serialize(new { applied = false, error = "workbench_busy" });
                    var (livePid, liveTicks) = CurrentLiveProcessIdentity();
                    if (boundCtx.ProcessId <= 0 || livePid != boundCtx.ProcessId || liveTicks != boundCtx.StartTicks)
                        return JsonSerializer.Serialize(new { applied = false, error = "proposal_process_changed" });
                    if (lastCodePatchStatus?.CapturedWriter is not { } liveWriter)
                        return JsonSerializer.Serialize(new { applied = false, error = "no_captured_writer_yet" });
                    if (boundCtx.WriterAddress == 0
                        || liveWriter.InstructionAddress != boundCtx.WriterAddress
                        || liveWriter.Rva != boundCtx.WriterRva
                        || !string.Equals(liveWriter.ModuleName, boundCtx.WriterModule, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(liveWriter.OriginalHex, boundCtx.WriterOriginalHex, StringComparison.OrdinalIgnoreCase))
                        return JsonSerializer.Serialize(new { applied = false, error = "captured_writer_changed" });
                    var (ok, msg) = await ApplyCapturedCodePatchAsync(action, fixedVal);
                    return JsonSerializer.Serialize(new { applied = ok, action, message = msg });
                }).Task.Unwrap();
            });
    }

    void RecordVerifiedEngineFieldExperience(EngineWriteRequest write, EngineSnapshot result, bool fromLockActive = false)
    {
        if (trainerOffline || string.IsNullOrWhiteSpace(currentGameFingerprintId)) return;
        try
        {
            var player = result.Players.FirstOrDefault(p => p.Identity == write.Identity);
            var field = player?.Fields.FirstOrDefault(f => f.Name == write.Field);
            if (field == null) return;
            string engine = PriorContext(result.Engine, "").EngineFamily;
            var described = DescribeTrainerField(field, engine, trainerRankingPriors);
            string owner = described.OwnerToken;
            string member = described.FieldToken;
            if (!LocalTrainerTranslator.IsSymbol(owner) || !LocalTrainerTranslator.IsSymbol(member)) return;
            string signature = $"{owner}.{member}";
            string rawLabel = trainer?.AttributeRanks?.Fields.TryGetValue(field.Name, out var rk) == true
                ? rk.Label : field.Label;
            string cleanLabel = rawLabel.StartsWith("推测：", StringComparison.Ordinal) ? rawLabel[3..].Trim() : rawLabel.Trim();
            if (cleanLabel.Length > 36) cleanLabel = cleanLabel[..36];
            string concept = !string.IsNullOrWhiteSpace(described.ConceptId)
                ? described.ConceptId
                : InferDecisionConcept($"{field.Name} {cleanLabel}") ?? "generic_scalar";
            string snapbackMethod = fromLockActive ? "lock" : (field.ObservedSnapback ? "snapback_observed" : "none");
            bool ok = localExperienceStore.TryRecordVerifiedField(
                currentGameFingerprintId,
                engine,
                concept,
                cleanLabel.Length > 0 ? cleanLabel : member,
                "engine_field",
                signature,
                field.Type,
                fromLockActive ? "user_lock_confirmed" : "user_apply_confirmed",
                antiSnapbackMethod: snapbackMethod,
                succeeded: true);
            if (ok)
                InvalidateLocalExperienceBoostCache();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
    }

    void RecordLiveRankingLabelSnapshot(EngineWriteRequest write, EngineSnapshot result)
    {
        var store = LiveLabelSnapshotOverride ?? (trainerOffline ? null : liveLabelSnapshotStore);
        if (store is null) return;
        try
        {
            var player = result.Players.FirstOrDefault(p => p.Identity == write.Identity);
            if (player is null || player.Fields.Count == 0) return;
            var ranked = RankTrainerFields(result, player);
            var ordered = player.Fields
                .Select(f =>
                {
                    ranked.Fields.TryGetValue(f.Name, out var detail);
                    bool canApply = TrainerCatalog.CanApply(result, f);
                    return (Field: f, Detail: detail, CanApply: canApply, Score: detail?.Score ?? 0);
                })
                .OrderByDescending(x => x.CanApply ? 1 : 0)
                .ThenByDescending(x => x.Score)
                .ThenBy(x => x.Field.Name, StringComparer.Ordinal)
                .ToArray();

            int chosenRank = 0;
            var items = new List<LiveLabelCandidateItem>(Math.Min(ordered.Length, 120));
            for (int i = 0; i < ordered.Length; i++)
            {
                var x = ordered[i];
                int rank = i + 1;
                if (x.Field.Name.Equals(write.Field, StringComparison.Ordinal))
                    chosenRank = rank;
                if (items.Count < 120)
                {
                    items.Add(new LiveLabelCandidateItem(
                        rank,
                        x.Field.Name,
                        x.Detail?.Label ?? x.Field.Label,
                        x.Field.Type,
                        x.Field.Value,
                        x.CanApply,
                        x.Score,
                        x.Detail?.SuggestedGroup,
                        x.Detail?.SuggestedPolicy?.ToString(),
                        x.Detail?.Changed ?? false,
                        (x.Detail?.Verdict ?? default).ToString()));
                }
            }

            bool localModelActive = trainerFieldAdvisor != null
                && !string.IsNullOrWhiteSpace(LocalTrainerTranslator.ActiveModel);
            string fp = currentGameFingerprintId ?? "";
            var record = new LiveLabelSnapshotRecord(
                LiveLabelSnapshotStore.SchemaVersion,
                DateTime.UtcNow.ToString("O"),
                NormalizeDecisionEngineFamily(result.Engine),
                fp,
                player.Identity,
                write.PreparingLock ? "lock_prepare" : "apply",
                write.Field,
                write.ExpectedValue,
                write.NewValue,
                result.WriteResult?.ObservedValue ?? "",
                result.WriteResult?.ReadBackMatches == true,
                chosenRank,
                localModelActive,
                items);
            store.TryAppend(record);
        }
        catch
        {
            // Never disrupt gameplay apply/lock flow on live-label export failure.
        }
    }

    (bool Saved, string Message) RecordAssistantConfirmedExperience(string question, string confirmedSummary)
    {
        if (trainerOffline)
            return (false, "离线测试模式下不写入本机经验库。");
        string fp = currentGameFingerprintId
            ?? LocalExperienceStore.ComputeFingerprintId(
                string.IsNullOrWhiteSpace(gameProfile.EnglishName) ? "general_session" : gameProfile.EnglishName,
                0, 0, currentGameEngineFamily);
        string concept = InferDecisionConcept(question + " " + confirmedSummary) ?? "generic_scalar";
        string label = string.IsNullOrWhiteSpace(question)
            ? $"外接AI核验方案({FormatDecisionConceptZh(concept)})"
            : question.Length > 36 ? question[..36] : question;
        string hashHex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(confirmedSummary)))[..12];
        string signature = $"ai_recipe:{concept}:{hashHex}";
        bool ok;
        try
        {
            ok = localExperienceStore.TryRecordVerifiedField(
                fp,
                currentGameEngineFamily,
                concept,
                label,
                "exact_scan_recipe",
                signature,
                "Mixed",
                "external_api_confirmed",
                antiSnapbackMethod: confirmedSummary.Contains("只增不减") || confirmedSummary.Contains("hook", StringComparison.OrdinalIgnoreCase)
                    ? "veh_guard" : "none");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return (false, $"沉淀失败：本机经验库暂不可写（{ex.Message}）。");
        }
        return ok
            ? (true, $"已将「{label}」沉淀至本机经验库（{localExperienceStore.DatabasePath}），下次离线零费用秒用。")
            : (false, "沉淀失败：定位签名未通过反污染校检。");
    }

    void TouchCurrentGameExperience(IMemorySource source, string engine)
    {
        currentGameEngineFamily = NormalizeDecisionEngineFamily(engine);
        if (trainerOffline || source is not NativeMemorySource || string.IsNullOrWhiteSpace(source.ExecutablePath))
        {
            currentGameFingerprintId = null;
            return;
        }
        try
        {
            string exePath = source.ExecutablePath;
            string stem = Path.GetFileNameWithoutExtension(exePath);
            if (string.IsNullOrWhiteSpace(stem))
            {
                currentGameFingerprintId = null;
                return;
            }
            var (peTimestamp, imageSize) = TryReadPeHeaderSignature(exePath);
            currentGameFingerprintId = localExperienceStore.TouchGameFingerprint(stem, peTimestamp, imageSize, currentGameEngineFamily);
        }
        catch
        {
            currentGameFingerprintId = null;
        }
    }

    string EnrichNeighborhoodSlotHint(string anchorLabel, string relativeOffsetText, string valueType, string existingL0Hint)
    {
        if (!TryParseSignedHexOffset(relativeOffsetText, out int relativeOffset))
            return existingL0Hint;
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(existingL0Hint))
            parts.Add(existingL0Hint);

        string? concept = InferDecisionConcept(anchorLabel);
        if (!string.IsNullOrWhiteSpace(concept))
        {
            // 1. Check user's own local verified experiences for this game first
            if (!string.IsNullOrWhiteSpace(currentGameFingerprintId))
            {
                try
                {
                    var localMatches = localExperienceStore.QueryFieldExperiences(currentGameFingerprintId, anchorConcept: concept, limit: 8);
                    var hit = localMatches.FirstOrDefault(e => e.RelativeOffset == relativeOffset);
                    if (hit != null)
                        parts.Add($"本机已验：{hit.DisplayLabel}（成功 {hit.SuccessCount} 次）");
                }
                catch { }
            }

            // 2. Enrich with zero-VRAM cross-game decision-index.sqlite co-occurrence
            var neighbors = decisionIndexStore.QueryStructNeighbors(concept, relativeOffset, valueType, limit: 2);
            decisionLayerTelemetry.RecordNeighborQuery(neighbors.Count > 0);
            if (neighbors.Count > 0)
            {
                var top = neighbors[0];
                if (top.ConditionalProb >= 0.15)
                    parts.Add($"跨{top.DistinctGameCount}款游戏共现：{FormatDecisionConceptZh(top.NeighborConcept)} ({top.ConditionalProb:P0})");
            }
        }
        return string.Join(" · ", parts);
    }

    string? GetLocalPatchSideEffectWarning(string? instructionSummary)
    {
        if (string.IsNullOrWhiteSpace(currentGameFingerprintId) || string.IsNullOrWhiteSpace(instructionSummary))
            return null;
        try
        {
            var keys = DecisionIndexStore.BuildMotifLookupKeys([instructionSummary]);
            string? key = keys.LastOrDefault();
            if (string.IsNullOrWhiteSpace(key)) return null;
            var risk = localExperienceStore.GetPatchRiskAssessment(currentGameFingerprintId, key, "nop_patch");
            decisionLayerTelemetry.RecordExperienceQuery(risk is not null);
            if (risk is { HasSideEffectHistory: true })
            {
                decisionLayerTelemetry.RecordMotifQuery(true, highRiskWarning: true);
                return $"⚠ 本机历史提示：该指令骨架曾记录副作用（{risk.LastFailureReason ?? "共享函数"}），优先使用「只增不减跳板」";
            }
        }
        catch { }
        return null;
    }

    void RecordAppliedCodePatchExperience(string? instructionSummary, string action, bool succeeded)
    {
        if (trainerOffline || string.IsNullOrWhiteSpace(currentGameFingerprintId) || string.IsNullOrWhiteSpace(instructionSummary))
            return;
        try
        {
            var keys = DecisionIndexStore.BuildMotifLookupKeys([instructionSummary]);
            string? key = keys.LastOrDefault();
            if (string.IsNullOrWhiteSpace(key)) return;
            string strategy = action switch
            {
                "apply_non_decreasing" => "non_decreasing_detour",
                "apply_fixed_value" => "fixed_value_detour",
                _ => "nop_patch"
            };
            localExperienceStore.RecordPatchOutcome(currentGameFingerprintId, key, strategy, succeeded);
        }
        catch { }
    }

    static bool TryParseSignedHexOffset(string? text, out int offset)
    {
        offset = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        int sign = 1;
        if (s.StartsWith('-')) { sign = -1; s = s[1..].Trim(); }
        else if (s.StartsWith('+')) { s = s[1..].Trim(); }
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int v))
            {
                offset = sign * v;
                return true;
            }
            return false;
        }
        if (int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int dec))
        {
            offset = sign * dec;
            return true;
        }
        return false;
    }

    static string? InferDecisionConcept(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        foreach (var (cid, pat) in DecisionConceptRules)
            if (pat.IsMatch(label)) return cid;
        return null;
    }

    static string FormatDecisionConceptZh(string concept) => concept switch
    {
        "max_health" => "最大生命",
        "health" => "生命",
        "mana" => "魔力/蓝量",
        "stamina" => "耐力/精力",
        "shield" => "护盾/护甲",
        "currency" => "金钱/货币",
        "ammo" => "弹药",
        "xp" => "经验",
        "level" => "等级",
        "attack" => "攻击/伤害",
        "defense" => "防御",
        "speed" => "速度",
        "crit" => "暴击",
        "cooldown" => "冷却",
        "skill_point" => "技能点",
        "hunger" => "饥饿/状态",
        "durability" => "耐久",
        "weight" => "负重",
        "energy" => "能量/燃料",
        "resource" => "资源/数量",
        _ => concept
    };

    // Only the files shown on the save page are in scope. Never resolve a model-supplied path on disk.
    internal static string? ResolveSaveSummaryPeer(string requested, IEnumerable<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(requested)) return null;
        var matches = candidates.Where(path => path.Equals(requested, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(path), requested, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    static NumberKind? ParseOptionalNumberKind(string? typeText)
    {
        if (string.IsNullOrWhiteSpace(typeText)) return null;
        return typeText.Trim().ToLowerInvariant() switch
        {
            "byte" or "uint8" or "u8" => NumberKind.Byte,
            "int16" or "short" or "i16" => NumberKind.Int16,
            "uint16" or "ushort" or "u16" => NumberKind.UInt16,
            "int32" or "int" or "i32" or "4bytes" => NumberKind.Int32,
            "int64" or "long" or "i64" or "8bytes" => NumberKind.Int64,
            "float" or "float32" or "single" or "f32" => NumberKind.Float32,
            "double" or "float64" or "f64" => NumberKind.Float64,
            _ => null
        };
    }

    static List<(ulong Address, NumberKind Kind)> ExtractAddressCandidates(string? argsJson, NumberKind defaultKind)
    {
        var list = new List<(ulong, NumberKind)>();
        if (string.IsNullOrWhiteSpace(argsJson)) return list;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("addresses", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray().Take(256))
            {
                string? addrStr = null;
                NumberKind kind = defaultKind;
                if (item.ValueKind == JsonValueKind.String)
                {
                    addrStr = item.GetString();
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    if (item.TryGetProperty("address", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                        addrStr = aEl.GetString();
                    if (item.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String)
                        kind = ParseOptionalNumberKind(kEl.GetString()) ?? defaultKind;
                }
                if (string.IsNullOrWhiteSpace(addrStr)) continue;
                string raw = addrStr.Trim();
                bool ok = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? ulong.TryParse(raw[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong addr)
                    : ulong.TryParse(raw, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out addr);
                if (ok && addr >= 0x10000UL)
                    list.Add((addr, kind));
            }
        }
        catch { }
        return list;
    }

    static string ExtractJsonStringArg(string? argsJson, string key)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out var val))
                return val.ValueKind == JsonValueKind.String ? (val.GetString() ?? "") : val.GetRawText();
        }
        catch { /* malformed JSON arguments safely yield empty */ }
        return "";
    }

    static int ExtractJsonIntArg(string argsJson, string key, int fallback)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out var val))
            {
                if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int num)) return num;
                if (val.ValueKind == JsonValueKind.String)
                {
                    string s = (val.GetString() ?? "").Trim();
                    if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int hex))
                        return hex;
                    if (int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int dec))
                        return dec;
                }
            }
        }
        catch { /* malformed JSON arguments safely yield fallback */ }
        return fallback;
    }

    static bool ExtractJsonBoolArg(string? argsJson, string key, bool fallback)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out var val))
            {
                if (val.ValueKind == JsonValueKind.True) return true;
                if (val.ValueKind == JsonValueKind.False) return false;
                if (val.ValueKind == JsonValueKind.String && bool.TryParse(val.GetString(), out bool parsed))
                    return parsed;
            }
        }
        catch { /* malformed JSON arguments safely yield fallback */ }
        return fallback;
    }

    static string NormalizeDecisionEngineFamily(string engine)
    {
        string e = (engine ?? "").ToLowerInvariant();
        if (e.Contains("unity")) return "unity";
        if (e.Contains("unreal")) return "unreal";
        if (e.Contains("godot")) return "godot";
        if (e.Contains("x86") || e.Contains("32")) return "native_x86";
        if (e.Contains("原生") || e.Contains("native") || e.Contains("x64")) return "native_x64";
        return "generic";
    }

    static (uint TimeDateStamp, uint SizeOfImage) TryReadPeHeaderSignature(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x100 || br.ReadUInt16() != 0x5A4D) return (0, (uint)Math.Min(fs.Length, uint.MaxValue));
            fs.Seek(0x3C, SeekOrigin.Begin);
            int peOff = br.ReadInt32();
            if (peOff <= 0 || peOff + 0x54 > fs.Length) return (0, (uint)Math.Min(fs.Length, uint.MaxValue));
            fs.Seek(peOff, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x00004550) return (0, (uint)Math.Min(fs.Length, uint.MaxValue));
            fs.Seek(peOff + 8, SeekOrigin.Begin);
            uint ts = br.ReadUInt32();
            fs.Seek(peOff + 0x50, SeekOrigin.Begin);
            uint imgSize = br.ReadUInt32();
            return (ts, imgSize);
        }
        catch
        {
            return (0, 0);
        }
    }
}
