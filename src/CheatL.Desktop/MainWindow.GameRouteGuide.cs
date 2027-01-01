using System.IO;
using CheatL.Assistant;
using CheatL.Core;
using CheatL.Core.ReverseRecon;
using CheatL.Core.SaveFiles;

namespace CheatL.Desktop;

public partial class MainWindow
{
    readonly LocalGameRouteAdvisor gameRouteAdvisor = new();
    (int ProcessId, long StartTicks)? routeGuideSession;
    (int ProcessId, long StartTicks)? routeGuideLocalAiAttempted;
    (int ProcessId, long StartTicks)? routeGuideSaveProbeAttempted;
    GameRouteAdvice? routeGuideCachedLocalAdvice;
    GameCapabilityReport? routeGuideCapabilityReport;
    long routeGuideGeneration;
    long routeGuideLocalAiRunId;
    bool routeGuideLocalAiBusy;
    bool routeGuideProbingLocalAi;
    bool routeGuideDiscoveryInFlight;
    int routeGuideLastObservedCount;

    IReadOnlyList<GroupedScanMatch> quickGroupedMatches = [];
    IReadOnlyList<GroupedScanMatch> quickGroupedOverflow = [];
    string[] quickGroupedLabels = [];
    int quickGroupedActiveIndex;
    List<string> quickGroupedPromotedIds = [];
    HashSet<string> quickGroupedConfirmedIds = new(StringComparer.Ordinal);
    List<int> quickGroupedExpandedOffsets = [];
    Dictionary<string, int> quickGroupedIdToSlotOffset = new(StringComparer.Ordinal);
    Dictionary<int, string> quickGroupedCustomLabels = new();
    bool quickGroupedBusy;
    bool quickGroupedExpandedCurrent;
    bool quickGroupedFromOcr;
    string quickSmartMode = "grouped";
    IReadOnlyList<RatioPairMatch> quickRatioMatches = [];
    int quickRatioActiveIndex;
    IReadOnlyList<SelectedPointerSlot> quickSelectedStepSlots = [];
    int quickSelectedStep;
    (int ProcessId, long StartTicks)? routeGuideFingerprintAttempted;

    static readonly HashSet<string> StructuredSaveRouteExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".xml", ".tres", ".tscn", ".godot", ".gvas", ".sqlite", ".sqlite3", ".db", ".rpgsave", ".rmmzsave", ".plist"
    };

    void UpdateTrainerGameRouteGuideForNumeric(Scanner connected, bool hasConfirmed, int observedCount)
    {
        if (trainer == null) return;
        if (hasConfirmed)
        {
            if (routeGuideLocalAiBusy) { routeGuideLocalAiRunId++; routeGuideLocalAiBusy = false; }
            trainer.ShowGameRouteAdvice(null);
            return;
        }
        var mem = connected.Memory;
        var session = (mem.ProcessId, mem.StartTicks);
        ResetRouteGuideIfSessionChanged(session);
        routeGuideLastObservedCount = observedCount;

        if (!trainerOffline && routeGuideSaveProbeAttempted != session
            && Path.IsPathFullyQualified(mem.ExecutablePath))
        {
            routeGuideSaveProbeAttempted = session;
            routeGuideDiscoveryInFlight = true;
            _ = DiscoverConnectedSavesAndRefreshRouteGuideAsync(mem.ExecutablePath, session, routeGuideGeneration);
        }

        string detectedEngine = connectionInspection?.Engine ?? PanelLanguage.Current["RouteGuide.Unknown"];
        bool isGm = EngineDetector.IsGameMaker(detectedEngine);

        var ctx = BuildCurrentGameRouteContext(
            engineLabel: detectedEngine,
            is64Bit: NativeStructureClusterer.DetectPointerSize(mem) == 8,
            hasReflection: false,
            confirmedFieldCount: 0,
            observedCandidateCount: observedCount,
            nativeClueCount: quickFieldNameHints.Length,
            graphicsSummary: InspectLoadedGraphicsAndRuntime(mem),
            isGameMaker: isGm);
        ApplyRouteAdviceToTrainer(session, ctx);
    }

    void UpdateTrainerGameRouteGuideForEngine(EngineSnapshot? snapshot, EnginePlayer? player)
    {
        if (trainer == null) return;
        bool isNativePe = snapshot?.Engine is { Length: > 0 } eng
            && (eng.Contains("原生 PE", StringComparison.Ordinal) || eng.Contains("Native", StringComparison.OrdinalIgnoreCase));
        bool hasFields = player is { Fields.Count: > 0 };
        bool onlyUnconfirmedNativeGeneric = isNativePe && hasFields
            && player!.Fields.All(f =>
                f.Structure?.Topology is "static_global" or "rtti_instance"
                && string.IsNullOrWhiteSpace(f.Meaning?.ConceptId)
                && !string.Equals(f.Group, "控制台规则变量", StringComparison.Ordinal));
        if (snapshot == null || !snapshot.Complete || (hasFields && !onlyUnconfirmedNativeGeneric) || trainerOffline)
        {
            if (routeGuideLocalAiBusy) { routeGuideLocalAiRunId++; routeGuideLocalAiBusy = false; }
            trainer.ShowGameRouteAdvice(null);
            return;
        }
        var session = (snapshot.ProcessId, snapshot.StartTicks);
        ResetRouteGuideIfSessionChanged(session);

        bool is64 = connectionInspection?.Source.ExecutablePath is { Length: > 0 } exe && File.Exists(exe)
            ? TryCheckPeIs64Bit(exe)
            : true;
        var ctx = BuildCurrentGameRouteContext(
            engineLabel: string.IsNullOrWhiteSpace(snapshot.Engine) ? PanelLanguage.Current["RouteGuide.Known"] : snapshot.Engine,
            is64Bit: is64,
            hasReflection: !isNativePe,
            confirmedFieldCount: 0,
            observedCandidateCount: 0,
            nativeClueCount: player?.Fields.Count ?? 0,
            graphicsSummary: connectionInspection?.Source is { } src ? InspectLoadedGraphicsAndRuntime(src) : "");
        ApplyRouteAdviceToTrainer(session, ctx);
    }

    void ResetRouteGuideIfSessionChanged((int ProcessId, long StartTicks) session)
    {
        if (routeGuideSession == session) return;
        routeGuideGeneration++;
        routeGuideSession = session;
        routeGuideCachedLocalAdvice = null;
        quickGroupedMatches = [];
        quickGroupedOverflow = [];
        quickGroupedLabels = [];
        quickGroupedActiveIndex = 0;
        quickGroupedPromotedIds.Clear();
        quickGroupedConfirmedIds.Clear();
        quickGroupedExpandedOffsets.Clear();
        quickGroupedIdToSlotOffset.Clear();
        quickGroupedCustomLabels.Clear();
        quickGroupedBusy = false;
        quickGroupedExpandedCurrent = false;
        quickGroupedFromOcr = false;
        quickSmartMode = "grouped";
        quickRatioMatches = [];
        quickRatioActiveIndex = 0;
        quickSelectedStepSlots = [];
        quickSelectedStep = 0;
        routeGuideFingerprintAttempted = null;
        trainer?.SetQuickGroupedState(visible: false, resetUserPin: true);
        ResetNamedLocateSession(clearUi: true);
        routeGuideCapabilityReport = null;
        routeGuideLocalAiAttempted = null;
        routeGuideSaveProbeAttempted = null;
        routeGuideLocalAiBusy = false;
        routeGuideProbingLocalAi = false;
        routeGuideDiscoveryInFlight = false;
        routeGuideLastObservedCount = 0;
    }

    void ApplyRouteAdviceToTrainer((int ProcessId, long StartTicks) session, GameRouteContext ctx)
    {
        if (trainer == null) return;
        var advice = routeGuideCachedLocalAdvice ?? LocalGameRouteAdvisor.BuildDeterministicAdvice(ctx);
        trainer.ShowGameRouteAdvice(advice, busyLocalAi: routeGuideLocalAiBusy);

        // Wait until async save + static capability discovery completes before proactively invoking 3B/7B once per session
        if (!trainerOffline && !routeGuideLocalAiBusy && !routeGuideDiscoveryInFlight
            && routeGuideLocalAiAttempted != session
            && localModelStatus == LocalModelStatus.ResidentReady)
        {
            routeGuideLocalAiAttempted = session;
            _ = RunTrainerLocalAiRouteAnalysisAsync(session, ctx, userTriggered: false);
        }

        // #3 Auto structural vftable-RVA fingerprint recovery (zero re-typing on new match / restart!)
        if (!trainerOffline && !ctx.HasReflectionMetadata && routeGuideFingerprintAttempted != session
            && !quickGroupedBusy && quickGroupedMatches.Count == 0
            && !string.IsNullOrWhiteSpace(currentGameFingerprintId)
            && scanner is { Memory.IsAlive: true } liveScanner)
        {
            routeGuideFingerprintAttempted = session;
            _ = TryAutoRecoverGroupedByFingerprintAsync(liveScanner, session, routeGuideGeneration, currentGameFingerprintId!);
        }
    }

    async Task DiscoverConnectedSavesAndRefreshRouteGuideAsync(string executablePath, (int ProcessId, long StartTicks) session, long generation)
    {
        GameCapabilityReport? capReport = null;
        try
        {
            var savesTask = DiscoverConnectedSaves(executablePath);
            try
            {
                using var capTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
                capReport = await staticReverseInspector.InspectCapabilitiesAsync(executablePath, null, capTimeout.Token);
            }
            catch { /* Static capability probe is strictly advisory and fail-closed */ }
            await savesTask;
        }
        finally
        {
            if (routeGuideGeneration == generation && routeGuideSession == session)
                routeGuideDiscoveryInFlight = false;
        }
        if (closing || trainer == null || routeGuideGeneration != generation || routeGuideSession != session) return;
        routeGuideCapabilityReport = capReport;
        routeGuideCachedLocalAdvice = null; // Invalidate any pre-discovery advice so fresh save & static recon findings apply
        if (numericTrainer is { } connected
            && ReferenceEquals(scanner, connected)
            && connected.Memory.IsAlive
            && (connected.Memory.ProcessId, connected.Memory.StartTicks) == session)
        {
            var (_, numbers) = connected.ReadConfirmedNumbers();
            bool hasConfirmed = numbers.Any(n => n.Value != "—");
            if (!hasConfirmed)
                UpdateTrainerGameRouteGuideForNumeric(connected, hasConfirmed: false, observedCount: routeGuideLastObservedCount);
        }
    }

    GameRouteContext BuildCurrentGameRouteContext(
        string engineLabel,
        bool is64Bit,
        bool hasReflection,
        int confirmedFieldCount,
        int observedCandidateCount,
        int nativeClueCount,
        string graphicsSummary,
        bool isGameMaker = false)
    {
        var candidates = (SaveEditor.SaveCandidates.ItemsSource as IEnumerable<SaveCandidateChoice>)?.ToArray() ?? [];
        var exts = candidates
            .Select(c => Path.GetExtension(c.Path))
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToArray();
        string? exeDir = connectionInspection?.Source.ExecutablePath is { Length: > 0 } exePath
            ? Path.GetDirectoryName(exePath)
            : null;
        string installPrefix = string.IsNullOrWhiteSpace(exeDir)
            ? ""
            : Path.TrimEndingDirectorySeparator(exeDir) + Path.DirectorySeparatorChar;
        bool IsLikelyInstallAssetNotSave(string path)
        {
            if (installPrefix.Length == 0 || !path.StartsWith(installPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            string rel = path[installPrefix.Length..];
            string[] segs = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length <= 1) return false; // Direct root save file (e.g. classic indie game) is allowed
            // Nested subdirectory inside install root only counts as a structured save if a segment looks like a save/profile dir.
            return !segs.Take(segs.Length - 1).Any(s =>
                s.Contains("save", StringComparison.OrdinalIgnoreCase)
                || s.Contains("profile", StringComparison.OrdinalIgnoreCase)
                || s.Contains("slot", StringComparison.OrdinalIgnoreCase)
                || s.Equals("userdata", StringComparison.OrdinalIgnoreCase));
        }

        bool hasStructured = activeBinarySchema != null
            || candidates.Any(c => StructuredSaveRouteExtensions.Contains(Path.GetExtension(c.Path)) && !IsLikelyInstallAssetNotSave(c.Path))
            || TryPickSchemaMatchedSave(candidates.Select(c => c.Path).ToArray()) != null;
        string gameplayHint = gameProfile?.Gameplay?.Trim() ?? "";
        var cap = routeGuideCapabilityReport;
        string protectionSummary = cap == null ? "" : string.Join("；", cap.Protections
            .Where(p => p.Severity == ProtectionSeverity.StrongBarrier || p.Category == "ValueEncryption")
            .Take(2)
            .Select(p => p.Product));
        string trapSummary = cap == null ? "" : string.Join("；", cap.NumericHints
            .Where(h => h.SuggestedType is "ScaledInt" or "ShiftedInt" or "Obscured" or "BigEndianOrGuestMap")
            .Take(2)
            .Select(h => h.Reason));
        string vmSummary = cap == null ? "" : string.Join(" / ", cap.EmbeddedScriptVms.Take(3));
        return new GameRouteContext(
            EngineLabel: engineLabel,
            Is64Bit: is64Bit,
            HasReflectionMetadata: hasReflection,
            ConfirmedFieldCount: confirmedFieldCount,
            ObservedCandidateCount: observedCandidateCount,
            SaveCandidateCount: candidates.Length,
            HasStructuredOrSchemaSave: hasStructured,
            SaveExtensionsSummary: string.Join("/", exts),
            NativeStructureClueCount: nativeClueCount,
            GraphicsOrRuntimeSummary: graphicsSummary,
            GameplayHintLabel: gameplayHint,
            IsGameMaker: isGameMaker || EngineDetector.IsGameMaker(engineLabel),
            ProtectionBarrierSummary: protectionSummary,
            NumericEncodingTrapSummary: trapSummary,
            EmbeddedScriptVmSummary: vmSummary);
    }

    static string InspectLoadedGraphicsAndRuntime(IMemorySource memory)
    {
        try
        {
            var names = memory.Modules
                .Select(m => Path.GetFileName(m.Name))
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToArray();
            var tags = new List<string>(3);
            if (names.Any(n => n.StartsWith("d3d12", StringComparison.OrdinalIgnoreCase) || n.StartsWith("vulkan", StringComparison.OrdinalIgnoreCase)))
                tags.Add("DX12/Vulkan");
            else if (names.Any(n => n.StartsWith("d3d11", StringComparison.OrdinalIgnoreCase) || n.StartsWith("d3d10", StringComparison.OrdinalIgnoreCase)))
                tags.Add("DX11");
            else if (names.Any(n => n.StartsWith("d3d9", StringComparison.OrdinalIgnoreCase) || n.StartsWith("d3d8", StringComparison.OrdinalIgnoreCase)))
                tags.Add("DX9/DX8");
            else if (names.Any(n => n.Equals("ddraw.dll", StringComparison.OrdinalIgnoreCase) || n.Equals("dsound.dll", StringComparison.OrdinalIgnoreCase) || n.Equals("msvfw32.dll", StringComparison.OrdinalIgnoreCase)))
                tags.Add("DirectDraw");
            else if (names.Any(n => n.Equals("opengl32.dll", StringComparison.OrdinalIgnoreCase) || n.StartsWith("SDL", StringComparison.OrdinalIgnoreCase)))
                tags.Add("OpenGL/SDL");

            if (names.Any(n => n.Contains("lua", StringComparison.OrdinalIgnoreCase)))
                tags.Add("Lua");
            if (names.Any(n => n.Contains("sqlite", StringComparison.OrdinalIgnoreCase)))
                tags.Add("SQLite");
            return string.Join(" + ", tags.Take(2));
        }
        catch { return ""; }
    }

    void HandleTrainerRouteAction(string route)
    {
        if (closing) return;
        switch (route)
        {
            case "ce":
                ActivateMainForRoute();
                ModeTabs.SelectedItem = ManualScanTab;
                if (EngineDetector.IsGameMaker(connectionInspection?.Engine))
                {
                    SelectExactScanNumberType("Float64");
                    notice = "Float64 · " + PanelLanguage.Current["RouteGuide.Scan"];
                }
                else
                {
                    notice = PanelLanguage.Current["RouteGuide.Scan"];
                }
                RefreshView();
                break;
            case "reverse_tools":
                ActivateMainForRoute();
                ModeTabs.SelectedItem = ManualScanTab;
                if (EngineDetector.IsGameMaker(connectionInspection?.Engine))
                    SelectExactScanNumberType("Float64");
                if (AdvancedScanExpander != null) AdvancedScanExpander.IsExpanded = true;
                notice = PanelLanguage.Current["Trainer.RouteReverseToolsHint"];
                RefreshView();
                break;
            case "save":
                ActivateMainForRoute();
                if (ModeTabs.Items.Count > 2) ModeTabs.SelectedIndex = 2;
                if (scanner != null && connectionInspection.HasValue)
                    _ = DiscoverConnectedSaves(scanner.Memory.ExecutablePath);
                notice = PanelLanguage.Current["RouteGuide.Save"];
                RefreshView();
                break;
            case "external_ai":
                ActivateMainForRoute();
                ModeTabs.SelectedItem = AssistantModeTab;
                if (string.IsNullOrWhiteSpace(AiPanel.Question.Text))
                {
                    string engine = connectionInspection?.Engine ?? PanelLanguage.Current["RouteGuide.Unknown"];
                    AiPanel.Question.Text = PanelLanguage.Message("RouteGuide.Ask", engine);
                }
                notice = PanelLanguage.Current["RouteGuide.External"];
                RefreshView();
                break;
            case "local_ai":
                if (routeGuideSession is not { } session) return;
                _ = TriggerManualLocalAiRouteAnalysisAsync(session);
                break;
        }
    }

    void SelectExactScanNumberType(string tag)
    {
        if (ExactNumberType == null) return;
        foreach (var item in ExactNumberType.Items)
        {
            if (item is System.Windows.Controls.ComboBoxItem cbi && string.Equals(cbi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                ExactNumberType.SelectedItem = cbi;
                return;
            }
        }
    }

    void ActivateMainForRoute()
    {
        if (WindowState == System.Windows.WindowState.Minimized) WindowState = System.Windows.WindowState.Normal;
        Activate();
    }

    async Task TriggerManualLocalAiRouteAnalysisAsync((int ProcessId, long StartTicks) session)
    {
        if (routeGuideLocalAiBusy || routeGuideProbingLocalAi || closing) return;
        long generation = routeGuideGeneration;
        if (localModelStatus != LocalModelStatus.ResidentReady)
        {
            routeGuideProbingLocalAi = true;
            try
            {
                var status = await localModelEndpoint.ProbeStatusAsync();
                if (!closing && routeGuideGeneration == generation && routeGuideSession == session) UpdateLocalAiIndicators(status);
            }
            finally
            {
                if (routeGuideGeneration == generation)
                    routeGuideProbingLocalAi = false;
            }
        }
        if (closing || trainer == null || routeGuideGeneration != generation || routeGuideSession != session) return;
        if (localModelStatus != LocalModelStatus.ResidentReady)
        {
            trainer.Say(PanelLanguage.Current["RouteGuide.Off"]);
            return;
        }
        GameRouteContext ctx;
        if (numericTrainer is { } connected
            && ReferenceEquals(scanner, connected)
            && connected.Memory.IsAlive
            && (connected.Memory.ProcessId, connected.Memory.StartTicks) == session)
        {
            ctx = BuildCurrentGameRouteContext(
                connectionInspection?.Engine ?? PanelLanguage.Current["RouteGuide.Unknown"],
                NativeStructureClusterer.DetectPointerSize(connected.Memory) == 8,
                hasReflection: false,
                confirmedFieldCount: 0,
                observedCandidateCount: routeGuideLastObservedCount,
                nativeClueCount: quickFieldNameHints.Length,
                graphicsSummary: InspectLoadedGraphicsAndRuntime(connected.Memory));
        }
        else if (engineSnapshot is { } snap && (snap.ProcessId, snap.StartTicks) == session
            && scanner is { Memory.IsAlive: true })
        {
            bool is64 = connectionInspection?.Source.ExecutablePath is { Length: > 0 } exe && File.Exists(exe)
                ? TryCheckPeIs64Bit(exe)
                : true;
            ctx = BuildCurrentGameRouteContext(
                string.IsNullOrWhiteSpace(snap.Engine) ? (connectionInspection?.Engine ?? PanelLanguage.Current["RouteGuide.Known"]) : snap.Engine,
                is64Bit: is64,
                hasReflection: true,
                confirmedFieldCount: 0,
                observedCandidateCount: 0,
                nativeClueCount: 0,
                graphicsSummary: connectionInspection?.Source is { } src ? InspectLoadedGraphicsAndRuntime(src) : "");
        }
        else
        {
            trainer.Say(PanelLanguage.Current["RouteGuide.Changed"]);
            return;
        }
        await RunTrainerLocalAiRouteAnalysisAsync(session, ctx, userTriggered: true);
    }

    async Task RunTrainerLocalAiRouteAnalysisAsync((int ProcessId, long StartTicks) session, GameRouteContext ctx, bool userTriggered)
    {
        if (routeGuideLocalAiBusy || closing || routeGuideSession != session) return;
        long generation = routeGuideGeneration;
        long runId = ++routeGuideLocalAiRunId;
        routeGuideLocalAiBusy = true;
        var fallback = routeGuideCachedLocalAdvice ?? LocalGameRouteAdvisor.BuildDeterministicAdvice(ctx);
        trainer?.ShowGameRouteAdvice(fallback, busyLocalAi: true);
        try
        {
            bool use7B = selectedAiTier == LocalAiTier.Enhanced7B;
            var result = await gameRouteAdvisor.AdviseAsync(ctx, use7B);
            if (closing || routeGuideGeneration != generation || routeGuideSession != session || routeGuideLocalAiRunId != runId) return;
            if (result.UsedLocalModel)
            {
                routeGuideCachedLocalAdvice = result;
                trainer?.ShowGameRouteAdvice(result, busyLocalAi: false);
                if (userTriggered)
                    trainer?.Say(result.Headline);
            }
            else
            {
                trainer?.ShowGameRouteAdvice(fallback, busyLocalAi: false);
                if (userTriggered)
                    trainer?.Say(PanelLanguage.Current["RouteGuide.Fallback"]);
            }
        }
        finally
        {
            if (routeGuideGeneration == generation && routeGuideLocalAiRunId == runId)
            {
                routeGuideLocalAiBusy = false;
                if (!closing && routeGuideSession == session)
                    trainer?.ShowGameRouteAdvice(routeGuideCachedLocalAdvice ?? fallback, busyLocalAi: false);
            }
        }
    }

    internal static (string CleanValues, string[] Labels) ParseQuickGroupedInput(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return ("", []);
        var parts = rawInput.Split([',', '，', ';', '；', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var values = new List<string>(parts.Length);
        var labels = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            int sep = part.IndexOfAny(['=', ':', '：']);
            if (sep > 0 && sep < part.Length - 1)
            {
                string label = part[..sep].Trim();
                string val = part[(sep + 1)..].Trim();
                values.Add(val);
                labels.Add(label);
            }
            else
            {
                values.Add(part);
                labels.Add("");
            }
        }
        return (string.Join(" ", values), labels.ToArray());
    }

    void HandleQuickSmartModeChanged(string mode)
    {
        if (closing || quickGroupedBusy) return;
        quickSmartMode = mode is "ratio" or "selected" ? mode : "grouped";
        if (quickSmartMode == "ratio")
        {
            trainer?.SetQuickGroupedState(
                visible: true,
                busy: false,
                hasMatches: quickRatioMatches.Count > 0,
                activeIndex: quickRatioActiveIndex,
                totalMatches: quickRatioMatches.Count,
                status: quickRatioMatches.Count > 0
                    ? $"血条比例模式：当前 {quickRatioActiveIndex + 1}/{quickRatioMatches.Count}，受伤/回血后输入新比例点「用新值再筛」。"
                    : "无数字血条/耐力条专用：估一个当前比例（如 60% 或 0.6）点定位，挨一刀后输新比例即可精准揪出。",
                mode: "ratio",
                customSearchLabel: quickRatioMatches.Count > 0 ? "用新比例再筛" : "扫描比例");
        }
        else if (quickSmartMode == "selected")
        {
            string stepLabel = quickSelectedStep switch
            {
                1 => "步骤2：已换选B",
                2 => "步骤3：已切回A",
                _ => "步骤1：记住A"
            };
            trainer?.SetQuickGroupedState(
                visible: true,
                busy: false,
                hasMatches: quickSelectedStep > 0,
                status: quickSelectedStep switch
                {
                    1 => "已在游戏内记住选中对象 A；现在请在游戏内改选另一个单位/物品 B，然后点「步骤2：已换选B」。",
                    2 => "已捕获换选跳变；现在请切回原来的单位/物品 A，然后点「步骤3：已切回A」锁死全局选中指针！",
                    _ => "点谁改谁（零输数字）：①先在游戏内点中单位/物品 A → 点「步骤1：记住A」；②改选 B；③切回 A 即可永久自动追踪当前选中。"
                },
                mode: "selected",
                customSearchLabel: stepLabel);
        }
        else
        {
            trainer?.SetQuickGroupedState(
                visible: true,
                busy: false,
                hasMatches: quickGroupedMatches.Count > 0,
                activeIndex: quickGroupedActiveIndex,
                totalMatches: quickGroupedMatches.Count,
                status: quickGroupedMatches.Count > 0 ? null : PanelLanguage.Current["Trainer.QuickGroupedHint"],
                canExpand: quickGroupedMatches.Count > 0 && !quickGroupedExpandedCurrent,
                mode: "grouped");
        }
    }

    async Task HandleQuickGroupedOcrAsync()
    {
        if (closing || quickGroupedBusy || trainerOffline) return;
        var active = scanner;
        if (active == null || !active.Memory.IsAlive)
        {
            trainer?.SetQuickGroupedState(visible: true, status: PanelLanguage.Current["RouteGuide.Changed"], mode: "grouped");
            return;
        }
        quickGroupedBusy = true;
        trainer?.SetQuickGroupedState(visible: true, busy: true, hasMatches: quickGroupedMatches.Count > 0,
            activeIndex: quickGroupedActiveIndex, totalMatches: quickGroupedMatches.Count,
            status: "正在截屏并使用 Windows 离线 OCR 提取同排画面数字（零显存、零写入）…", mode: "grouped");
        try
        {
            int pid = active.Memory.ProcessId;
            long startTicks = active.Memory.StartTicks;
            var extraction = await Task.Run(async () =>
            {
                var target = ScreenCapture.FindProcessWindow(pid, startTicks)
                    ?? throw new InvalidOperationException("未找到可见的游戏窗口，请先将游戏设为窗口化/无边框并取消最小化。");
                var bmp = ScreenCapture.CaptureWindowForOcr(target);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var boxes = await ScreenCapture.RecognizeWordBoxesAsync(bmp, cts.Token);
                return NativeSmartLocate.ExtractOcrNumberClusters(boxes);
            });
            if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
            if (string.IsNullOrWhiteSpace(extraction.QueryText) || extraction.Values.Count < NativeGroupedScanner.MinValues)
            {
                trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: quickGroupedMatches.Count > 0,
                    activeIndex: quickGroupedActiveIndex, totalMatches: quickGroupedMatches.Count,
                    status: extraction.Summary, canExpand: quickGroupedMatches.Count > 0 && !quickGroupedExpandedCurrent, mode: "grouped");
                trainer?.Say(extraction.Summary);
                return;
            }
            trainer?.SetQuickGroupedInputText(extraction.QueryText);
            quickGroupedFromOcr = true;
            quickGroupedBusy = false; // Hand off cleanly to HandleQuickGroupedSearchAsync
            await HandleQuickGroupedSearchAsync(extraction.QueryText, forceFreshScan: quickGroupedMatches.Count == 0);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or UnauthorizedAccessException)
        {
            if (!closing)
            {
                trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: quickGroupedMatches.Count > 0,
                    activeIndex: quickGroupedActiveIndex, totalMatches: quickGroupedMatches.Count,
                    status: ex.Message, canExpand: quickGroupedMatches.Count > 0 && !quickGroupedExpandedCurrent, mode: "grouped");
                trainer?.Say(ex.Message);
            }
        }
        finally
        {
            quickGroupedBusy = false;
        }
    }

    async Task HandleQuickGroupedSearchAsync(string rawInput, bool forceFreshScan)
    {
        if (closing || quickGroupedBusy || trainerOffline) return;
        if (quickSmartMode == "ratio")
        {
            await HandleQuickRatioSearchAsync(rawInput, forceFreshScan);
            return;
        }
        if (quickSmartMode == "selected")
        {
            await HandleQuickSelectedPointerStepAsync(forceReset: forceFreshScan);
            return;
        }
        var active = scanner;
        if (active == null || !active.Memory.IsAlive)
        {
            trainer?.SetQuickGroupedState(visible: true, status: PanelLanguage.Current["RouteGuide.Changed"], mode: "grouped");
            return;
        }
        var (cleanValues, parsedLabels) = ParseQuickGroupedInput(rawInput);
        var tokens = NativeGroupedScanner.ParseQueryTokens(cleanValues);
        if (tokens.Count is < NativeGroupedScanner.MinValues or > NativeGroupedScanner.MaxValues)
        {
            trainer?.SetQuickGroupedState(
                visible: true,
                hasMatches: quickGroupedMatches.Count > 0,
                activeIndex: quickGroupedActiveIndex,
                totalMatches: quickGroupedMatches.Count,
                status: PanelLanguage.Current["Trainer.QuickGroupedHint"],
                canExpand: quickGroupedMatches.Count > 0 && !quickGroupedExpandedCurrent,
                mode: "grouped");
            return;
        }

        quickGroupedBusy = true;
        bool doNarrow = !forceFreshScan && quickGroupedMatches.Count > 0;
        if (forceFreshScan) quickGroupedFromOcr = false;
        trainer?.SetQuickGroupedState(
            visible: true,
            busy: true,
            hasMatches: quickGroupedMatches.Count > 0,
            activeIndex: quickGroupedActiveIndex,
            totalMatches: quickGroupedMatches.Count,
            status: PanelLanguage.Current["Trainer.QuickGroupedScanning"],
            mode: "grouped");
        try
        {
            var priorMatches = quickGroupedMatches;
            var result = await Task.Run(() => doNarrow
                ? active.NarrowGroupedValues(priorMatches, cleanValues, windowBytes: 256)
                : active.ScanGroupedValues(cleanValues, windowBytes: 256, scope: scope, pruneDominantNoise: true));
            if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;

            if (result.Matches.Count == 0)
            {
                if (doNarrow)
                {
                    trainer?.SetQuickGroupedState(
                        visible: true,
                        busy: false,
                        hasMatches: quickGroupedMatches.Count > 0,
                        activeIndex: quickGroupedActiveIndex,
                        totalMatches: quickGroupedMatches.Count,
                        status: result.Summary,
                        canExpand: quickGroupedMatches.Count > 0 && !quickGroupedExpandedCurrent,
                        mode: "grouped");
                }
                else
                {
                    quickGroupedMatches = [];
                    quickGroupedOverflow = [];
                    quickGroupedActiveIndex = 0;
                    quickGroupedExpandedCurrent = false;
                    trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: false, status: result.Summary, mode: "grouped");
                }
                trainer?.Say(result.Summary);
                return;
            }

            if (parsedLabels.Length == tokens.Count && (quickGroupedLabels.Length != tokens.Count || parsedLabels.Any(l => l.Length > 0)))
                quickGroupedLabels = parsedLabels;

            await EnsureConfirmedTrackingReadyAsync(active);
            if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;

            quickGroupedMatches = result.Matches;
            quickGroupedOverflow = result.OverflowFallbackMatches ?? [];
            quickGroupedActiveIndex = 0;
            quickGroupedExpandedCurrent = false;
            PromoteQuickGroupedCluster(active, 0, result.Summary);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException)
        {
            trainer?.SetQuickGroupedState(
                visible: true,
                busy: false,
                hasMatches: quickGroupedMatches.Count > 0,
                activeIndex: quickGroupedActiveIndex,
                totalMatches: quickGroupedMatches.Count,
                status: ex.Message,
                canExpand: quickGroupedMatches.Count > 0 && !quickGroupedExpandedCurrent,
                mode: "grouped");
            trainer?.Say(ex.Message);
        }
        finally
        {
            quickGroupedBusy = false;
        }
    }

    async Task EnsureConfirmedTrackingReadyAsync(Scanner active)
    {
        if (!ReferenceEquals(numericTrainer, active))
        {
            if (engineClient != null || engineLoop != null)
                await StopEngine("已切换为屏幕多值直查结构体定位。");
            if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
            numericTrainer = active;
            numericScanId = Guid.NewGuid();
        }
        await active.StartConfirmedTrackingAsync();
    }

    void HandleQuickGroupedNext()
    {
        if (closing || quickGroupedBusy) return;
        var active = scanner;
        if (active == null || !ReferenceEquals(numericTrainer, active) || !active.Memory.IsAlive) return;
        if (quickSmartMode == "ratio")
        {
            if (quickRatioMatches.Count <= 1) return;
            quickRatioActiveIndex = (quickRatioActiveIndex + 1) % quickRatioMatches.Count;
            PromoteQuickRatioPair(active, quickRatioActiveIndex, null);
            return;
        }
        if (quickGroupedMatches.Count <= 1) return;
        quickGroupedActiveIndex = (quickGroupedActiveIndex + 1) % quickGroupedMatches.Count;
        quickGroupedExpandedCurrent = false;
        PromoteQuickGroupedCluster(active, quickGroupedActiveIndex, null);
    }

    void HandleQuickGroupedExpand()
    {
        if (closing || quickGroupedBusy || quickSmartMode != "grouped") return;
        if (quickGroupedActiveIndex < 0 || quickGroupedActiveIndex >= quickGroupedMatches.Count) return;
        var active = scanner;
        if (active == null || !ReferenceEquals(numericTrainer, active) || !active.Memory.IsAlive) return;

        var cluster = quickGroupedMatches[quickGroupedActiveIndex];
        try
        {
            var extra = active.ExpandGroupedClusterNeighbors(cluster);
            if (extra.Count == 0)
            {
                string noneMsg = "当前结构体内部与周边未发现额外合理标量槽位。";
                trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: true,
                    activeIndex: quickGroupedActiveIndex, totalMatches: quickGroupedMatches.Count,
                    status: noneMsg, canExpand: false, mode: "grouped");
                trainer?.Say(noneMsg);
                quickGroupedExpandedCurrent = true;
                return;
            }
            int added = 0;
            int mirrorCount = cluster.MirrorBaseAddresses?.Count ?? 0;
            double editScale = cluster.FixedPointFactor > 1 ? 1.0 / cluster.FixedPointFactor : 1.0;
            string scaleNote = cluster.FixedPointFactor > 1 ? $" · ×{cluster.FixedPointFactor}定点换算" : "";
            string mirrorNote = mirrorCount > 0 ? $" · 已同步 {mirrorCount + 1} 处缓冲镜像" : "";
            for (int i = 0; i < extra.Count; i++)
            {
                var slot = extra[i];
                ulong[]? slotMirrors = cluster.MirrorBaseAddresses is { Count: > 0 } mirrors
                    ? mirrors.Select(mb => unchecked((ulong)((long)mb + slot.RelativeOffsetBytes))).ToArray()
                    : null;
                string label = quickGroupedCustomLabels.TryGetValue(slot.RelativeOffsetBytes, out var customName)
                    && !string.IsNullOrWhiteSpace(customName)
                    ? customName
                    : $"同组周边 · 槽位 {i + 1}";
                string evidence = $"同结构体周边展开（相对偏移 {slot.RelativeOffset} · {slot.Kind}{scaleNote}{mirrorNote}，可用于直接修改开局为 0 的隐藏资源）。";
                try
                {
                    string id = active.PromoteAdaptiveField(slot.Address, slot.Kind, label, evidence, mirrorAddresses: slotMirrors, editScale: editScale);
                    if (!quickGroupedPromotedIds.Contains(id))
                        quickGroupedPromotedIds.Add(id);
                    quickGroupedIdToSlotOffset[id] = slot.RelativeOffsetBytes;
                    if (slot.RelativeOffsetBytes >= 0 && !quickGroupedExpandedOffsets.Contains(slot.RelativeOffsetBytes))
                        quickGroupedExpandedOffsets.Add(slot.RelativeOffsetBytes);
                    added++;
                }
                catch (InvalidOperationException) { }
            }
            quickGroupedExpandedCurrent = true;
            string msg = $"已展开同结构体周边 {added} 项槽位（含 0 值资源{mirrorNote}），可直接在下方应用或锁定。";
            trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: true,
                activeIndex: quickGroupedActiveIndex, totalMatches: quickGroupedMatches.Count,
                status: msg, canExpand: false, mode: "grouped");
            RefreshNumericTrainer(active, autoOpen: false);
            trainer?.Say(msg);
            Tell(msg);
        }
        catch (InvalidOperationException ex)
        {
            trainer?.Say(ex.Message);
        }
    }

    async Task VerifyQuickGroupedApplyEffectAsync(Scanner connected, string fieldId, NumberKind kind, string beforeText, string appliedText)
    {
        try
        {
            await Task.Delay(400);
            if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
            var (ready, fields) = connected.ReadConfirmedNumbers();
            var live = fields.FirstOrDefault(f => f.Id == fieldId);
            if (!ready || live == null || live.Value == "—" || live.LockedValue != null) return;

            bool parsedBefore = double.TryParse(beforeText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double beforeVal);
            bool parsedApplied = double.TryParse(appliedText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double appliedVal);
            bool parsedLive = double.TryParse(live.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double liveVal);
            if (!parsedBefore || !parsedApplied || !parsedLive || Math.Abs(appliedVal - beforeVal) < 0.5) return;

            double distToBefore = Math.Abs(liveVal - beforeVal);
            double distToApplied = Math.Abs(liveVal - appliedVal);
            bool snappedBack = distToBefore <= Math.Max(0.5, Math.Abs(appliedVal - beforeVal) * 0.05) && distToApplied > distToBefore * 3.0;

            if (snappedBack)
            {
                if (quickGroupedOverflow.Count > 0 && quickGroupedMatches.Count == 1)
                {
                    quickGroupedMatches = quickGroupedMatches.Concat(quickGroupedOverflow).ToArray();
                    quickGroupedOverflow = [];
                }
                string warn = quickGroupedMatches.Count > 1
                    ? "⚠ 改值 400ms 后被游戏写回原值（可能是只读展示镜像），建议点「下一组」或右键「捕获写入指令」。"
                    : "⚠ 改值 400ms 后被游戏写回原值，建议开启「锁定」或右键「捕获写入指令」。";
                trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: quickGroupedMatches.Count > 0,
                    activeIndex: quickGroupedActiveIndex, totalMatches: quickGroupedMatches.Count,
                    status: warn, canExpand: quickGroupedMatches.Count > 0 && !quickGroupedExpandedCurrent, mode: quickSmartMode);
                trainer?.Say(warn);
                return;
            }

            // Write HELD! Pin this field as confirmed so future late-game searches NEVER wipe out early-game working stats,
            // and auto-save structural vftable fingerprint (including any expanded offsets!) into LocalExperienceStore.
            quickGroupedConfirmedIds.Add(fieldId);
            bool savedFp = false;
            if (!trainerOffline && quickSmartMode == "grouped"
                && quickGroupedActiveIndex >= 0 && quickGroupedActiveIndex < quickGroupedMatches.Count)
            {
                savedFp = TrySaveVerifiedGroupedFingerprint(quickGroupedMatches[quickGroupedActiveIndex]);
            }

            bool ocrConfirmed = false;
            if (quickGroupedFromOcr && !trainerOffline)
            {
                try
                {
                    int pid = connected.Memory.ProcessId;
                    long ticks = connected.Memory.StartTicks;
                    double shownApplied = appliedVal * (double.IsFinite(live.EditScale) && live.EditScale > 0 ? live.EditScale : 1.0);
                    string expectedInt = ((long)Math.Floor(shownApplied)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    ocrConfirmed = await Task.Run(async () =>
                    {
                        var target = ScreenCapture.FindProcessWindow(pid, ticks);
                        if (target == null) return false;
                        var bmp = ScreenCapture.CaptureWindowForOcr(target);
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        var boxes = await ScreenCapture.RecognizeWordBoxesAsync(bmp, cts.Token);
                        return boxes.Any(b => b.Text.Replace(",", "").Trim() == expectedInt);
                    });
                }
                catch { }
            }

            if (closing || !ReferenceEquals(scanner, connected)) return;
            string okMsg = ocrConfirmed
                ? (savedFp ? "✓ 画面与内存双核验生效，已记住本局结构指纹（下次开新局免重输）。" : "✓ 画面与内存双核验生效。")
                : (savedFp ? "✓ 存储写入已保持生效，已记住本局结构指纹（下次开新局免重输）。" : "✓ 存储写入已保持生效，可按需开启锁定或点「展开周边」。");
            trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: quickGroupedMatches.Count > 0,
                activeIndex: quickGroupedActiveIndex, totalMatches: quickGroupedMatches.Count,
                status: okMsg, canExpand: quickGroupedMatches.Count > 0 && !quickGroupedExpandedCurrent, mode: quickSmartMode);
            trainer?.Say(okMsg);
        }
        catch { }
    }

    bool TrySaveVerifiedGroupedFingerprint(GroupedScanMatch cluster)
    {
        if (trainerOffline || string.IsNullOrWhiteSpace(currentGameFingerprintId)) return false;
        if (cluster.PrimaryVftableRva == 0 || cluster.VftableDeltaBytes <= 0 || cluster.Slots.Count == 0) return false;
        string mod = string.IsNullOrWhiteSpace(cluster.PrimaryModuleName) ? "game" : cluster.PrimaryModuleName;
        var mergedOffsets = cluster.Slots.Select(s => s.RelativeOffsetBytes)
            .Concat(quickGroupedExpandedOffsets)
            .Where(o => o >= 0)
            .Distinct()
            .Take(12)
            .ToArray();
        string offs = string.Join(",", mergedOffsets);
        string labelsEnc = string.Join("|", Enumerable.Range(0, mergedOffsets.Length)
            .Select(i =>
            {
                int off = mergedOffsets[i];
                string raw = quickGroupedCustomLabels.TryGetValue(off, out var custom) && !string.IsNullOrWhiteSpace(custom)
                    ? custom
                    : i < quickGroupedLabels.Length ? quickGroupedLabels[i] : "";
                return raw.Replace("|", "").Replace(";", "");
            }));
        string scalePart = cluster.FixedPointFactor > 1 ? $";scale={cluster.FixedPointFactor}" : "";
        string sig = $"mod={mod};vft=0x{cluster.PrimaryVftableRva:X};delta={cluster.VftableDeltaBytes};twin={cluster.TwinOffsetBytes};span={cluster.SpanBytes};kind={cluster.Slots[0].Kind};mirrors={cluster.MirrorBaseAddresses?.Count ?? 0}{scalePart};offs={offs};labels={labelsEnc}";
        try
        {
            return localExperienceStore.TryRecordVerifiedField(
                currentGameFingerprintId!,
                engineFamily: "native_x64",
                conceptKey: "resource",
                displayLabel: "多值定位结构指纹",
                locatorKind: "vft_struct_fingerprint",
                locatorSignature: sig,
                valueType: cluster.Slots[0].Kind.ToString(),
                sourceOrigin: "user_apply_confirmed",
                antiSnapbackMethod: (cluster.MirrorBaseAddresses?.Count ?? 0) > 0 ? "mirror_sync" : "none",
                succeeded: true);
        }
        catch { return false; }
    }

    internal static bool TryParseGroupedFingerprintSignature(
        string signature,
        out string moduleName,
        out ulong vftRva,
        out int vftDelta,
        out int twinOffset,
        out int spanBytes,
        out NumberKind kind,
        out int minMirrors,
        out int[] slotOffsets,
        out string[] labels,
        out int fixedPointFactor)
    {
        moduleName = ""; vftRva = 0; vftDelta = 0; twinOffset = 0; spanBytes = 0; kind = NumberKind.Float32; minMirrors = 0;
        slotOffsets = []; labels = []; fixedPointFactor = 1;
        if (string.IsNullOrWhiteSpace(signature)) return false;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in signature.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && eq < part.Length - 1)
                map[part[..eq].Trim()] = part[(eq + 1)..].Trim();
        }
        if (!map.TryGetValue("mod", out moduleName!) || string.IsNullOrWhiteSpace(moduleName)) return false;
        if (!map.TryGetValue("vft", out var vftHex) || !ulong.TryParse(vftHex.Replace("0x", "", StringComparison.OrdinalIgnoreCase), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out vftRva) || vftRva == 0) return false;
        if (!map.TryGetValue("delta", out var dStr) || !int.TryParse(dStr, out vftDelta) || vftDelta <= 0) return false;
        if (map.TryGetValue("twin", out var tStr)) int.TryParse(tStr, out twinOffset);
        if (!map.TryGetValue("span", out var sStr) || !int.TryParse(sStr, out spanBytes) || spanBytes <= 0) return false;
        if (!map.TryGetValue("kind", out var kStr) || !Enum.TryParse(kStr, ignoreCase: true, out kind)) return false;
        if (map.TryGetValue("mirrors", out var mStr)) int.TryParse(mStr, out minMirrors);
        if (map.TryGetValue("scale", out var scStr) && int.TryParse(scStr, out int parsedScale) && parsedScale is 10 or 100 or 1000)
            fixedPointFactor = parsedScale;
        if (!map.TryGetValue("offs", out var oStr)) return false;
        var parsedOffs = new List<int>();
        foreach (string tok in oStr.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(tok.Trim(), out int o) || o < 0) return false;
            parsedOffs.Add(o);
        }
        if (parsedOffs.Count == 0) return false;
        slotOffsets = parsedOffs.ToArray();
        if (map.TryGetValue("labels", out var lStr))
            labels = lStr.Split('|');
        return true;
    }

    async Task TryAutoRecoverGroupedByFingerprintAsync(Scanner active, (int ProcessId, long StartTicks) session, long generation, string fingerprintId)
    {
        try
        {
            var records = await Task.Run(() => localExperienceStore.QueryFieldExperiences(fingerprintId, limit: 16));
            if (closing || routeGuideGeneration != generation || routeGuideSession != session || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
            var fpRecs = records
                .Where(r => string.Equals(r.LocatorKind, "vft_struct_fingerprint", StringComparison.OrdinalIgnoreCase))
                .Take(4)
                .ToArray();
            if (fpRecs.Length == 0) return;

            bool recoveredAny = false;
            var seenStructKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fpRec in fpRecs)
            {
                if (closing || routeGuideGeneration != generation || routeGuideSession != session || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
                if (!TryParseGroupedFingerprintSignature(fpRec.LocatorSignature, out string mod, out ulong vftRva, out int delta,
                    out int twinOff, out int span, out var kind, out int minMirrors, out var offs, out var savedLabels, out int fpScale))
                    continue;
                string structKey = $"{mod}|0x{vftRva:X}|{delta}";
                if (!seenStructKeys.Add(structKey)) continue;

                var result = await Task.Run(() => active.ScanGroupedByVftableFingerprint(mod, vftRva, delta, span, kind, offs, minMirrors, twinOff, scope, fixedPointFactor: fpScale));
                if (closing || routeGuideGeneration != generation || routeGuideSession != session || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
                if (result.Matches.Count == 0) continue;

                await EnsureConfirmedTrackingReadyAsync(active);
                if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
                if (!recoveredAny && quickGroupedMatches.Count == 0)
                {
                    if (savedLabels.Length == offs.Length && savedLabels.Any(l => !string.IsNullOrWhiteSpace(l)))
                    {
                        quickGroupedLabels = savedLabels;
                        for (int li = 0; li < offs.Length; li++)
                            if (!string.IsNullOrWhiteSpace(savedLabels[li]))
                                quickGroupedCustomLabels[offs[li]] = savedLabels[li];
                    }
                    quickGroupedMatches = result.Matches;
                    quickGroupedOverflow = result.OverflowFallbackMatches ?? [];
                    quickGroupedActiveIndex = 0;
                    quickGroupedExpandedCurrent = false;
                    quickGroupedExpandedOffsets.Clear();
                    PromoteQuickGroupedCluster(active, 0, result.Summary, preserveConfirmed: true);
                    recoveredAny = true;
                }
                else
                {
                    // Multi-struct late-game recovery: additively promote additional verified structs without wiping struct #1!
                    var extraCluster = result.Matches[0];
                    int mc = extraCluster.MirrorBaseAddresses?.Count ?? 0;
                    double extraScale = extraCluster.FixedPointFactor > 1 ? 1.0 / extraCluster.FixedPointFactor : 1.0;
                    string sn = extraCluster.FixedPointFactor > 1 ? $" · ×{extraCluster.FixedPointFactor}定点换算" : "";
                    string mn = mc > 0 ? $" · 已自动关联 {mc + 1} 处同步缓冲镜像" : "";
                    for (int i = 0; i < extraCluster.Slots.Count; i++)
                    {
                        var slot = extraCluster.Slots[i];
                        string lbl = i < savedLabels.Length && !string.IsNullOrWhiteSpace(savedLabels[i])
                            ? savedLabels[i]
                            : $"指纹复现 · 属性 {i + 1}";
                        ulong[]? sm = extraCluster.MirrorBaseAddresses is { Count: > 0 } ms
                            ? ms.Select(mb => unchecked((ulong)((long)mb + slot.RelativeOffsetBytes))).ToArray()
                            : null;
                        try
                        {
                            string id = active.PromoteAdaptiveField(slot.Address, slot.Kind, lbl,
                                $"多结构体本地指纹自动复现（偏移 {slot.RelativeOffset} · {slot.Kind}{sn}{mn}）。", mirrorAddresses: sm, editScale: extraScale);
                            if (!quickGroupedPromotedIds.Contains(id)) quickGroupedPromotedIds.Add(id);
                            quickGroupedConfirmedIds.Add(id);
                            quickGroupedIdToSlotOffset[id] = slot.RelativeOffsetBytes;
                            if (i < savedLabels.Length && !string.IsNullOrWhiteSpace(savedLabels[i]))
                                quickGroupedCustomLabels[slot.RelativeOffsetBytes] = savedLabels[i];
                        }
                        catch (InvalidOperationException) { }
                    }
                    RefreshNumericTrainer(active, autoOpen: false);
                }
            }
        }
        catch { }
    }

    async Task HandleQuickRatioSearchAsync(string rawInput, bool forceFreshScan)
    {
        var active = scanner;
        if (active == null || !active.Memory.IsAlive)
        {
            trainer?.SetQuickGroupedState(visible: true, status: PanelLanguage.Current["RouteGuide.Changed"], mode: "ratio");
            return;
        }
        if (!NativeSmartLocate.TryParseRatioInput(rawInput, out double ratio))
        {
            trainer?.SetQuickGroupedState(visible: true, hasMatches: quickRatioMatches.Count > 0,
                activeIndex: quickRatioActiveIndex, totalMatches: quickRatioMatches.Count,
                status: "请输入当前血条/耐力条的大致比例（例如 60% 或 0.6，范围 2%～99%）。", mode: "ratio",
                customSearchLabel: quickRatioMatches.Count > 0 ? "用新比例再筛" : "扫描比例");
            return;
        }
        quickGroupedBusy = true;
        bool doNarrow = !forceFreshScan && quickRatioMatches.Count > 0;
        trainer?.SetQuickGroupedState(visible: true, busy: true, hasMatches: quickRatioMatches.Count > 0,
            activeIndex: quickRatioActiveIndex, totalMatches: quickRatioMatches.Count,
            status: $"正在只读扫描 {ratio:P0}±8% 的紧邻 (当前/上限) 血条对…", mode: "ratio",
            customSearchLabel: doNarrow ? "用新比例再筛" : "扫描比例");
        try
        {
            var prior = quickRatioMatches;
            var res = await Task.Run(() => doNarrow ? active.NarrowRatioBars(prior, ratio) : active.ScanRatioBars(ratio, scope: scope));
            if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
            if (res.Matches.Count == 0)
            {
                if (!doNarrow) { quickRatioMatches = []; quickRatioActiveIndex = 0; }
                trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: quickRatioMatches.Count > 0,
                    activeIndex: quickRatioActiveIndex, totalMatches: quickRatioMatches.Count,
                    status: res.Summary, mode: "ratio",
                    customSearchLabel: quickRatioMatches.Count > 0 ? "用新比例再筛" : "扫描比例");
                trainer?.Say(res.Summary);
                return;
            }
            await EnsureConfirmedTrackingReadyAsync(active);
            if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
            quickRatioMatches = res.Matches;
            quickRatioActiveIndex = 0;
            PromoteQuickRatioPair(active, 0, res.Summary);
        }
        finally { quickGroupedBusy = false; }
    }

    void RemoveUnconfirmedQuickGroupedFields(Scanner active, bool preserveConfirmed)
    {
        if (quickGroupedPromotedIds.Count == 0) return;
        if (!preserveConfirmed)
        {
            active.RemoveAdaptiveFields(quickGroupedPromotedIds);
            quickGroupedPromotedIds.Clear();
            quickGroupedConfirmedIds.Clear();
            return;
        }
        var (_, liveFields) = active.ReadConfirmedNumbers();
        var lockedIds = new HashSet<string>(liveFields.Where(f => f.LockedValue != null).Select(f => f.Id), StringComparer.Ordinal);
        var toRemove = new List<string>();
        var kept = new List<string>();
        foreach (string id in quickGroupedPromotedIds)
        {
            if (quickGroupedConfirmedIds.Contains(id) || lockedIds.Contains(id))
                kept.Add(id);
            else
                toRemove.Add(id);
        }
        if (toRemove.Count > 0) active.RemoveAdaptiveFields(toRemove);
        quickGroupedPromotedIds = kept;
    }

    void PromoteQuickRatioPair(Scanner active, int index, string? prefix)
    {
        if (index < 0 || index >= quickRatioMatches.Count) return;
        RemoveUnconfirmedQuickGroupedFields(active, preserveConfirmed: true);
        var pair = quickRatioMatches[index];
        string ev = $"血条比例定位（第 {index + 1}/{quickRatioMatches.Count} 对 · {pair.Ratio:P0} · {pair.Kind}）；受伤/回血后可继续输入新比例点「用新比例再筛」。";
        try
        {
            quickGroupedPromotedIds.Add(active.PromoteAdaptiveField(pair.CurAddress, pair.Kind, "比例定位 · 当前值", ev));
            quickGroupedPromotedIds.Add(active.PromoteAdaptiveField(pair.MaxAddress, pair.Kind, "比例定位 · 上限值", ev));
        }
        catch (InvalidOperationException) { }
        string msg = string.IsNullOrWhiteSpace(prefix)
            ? $"已载入第 {index + 1}/{quickRatioMatches.Count} 对血条候选（当前 {pair.CurrentValue:G6} / 上限 {pair.MaxValue:G6}，{pair.Ratio:P0}）。"
            : prefix;
        trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: true,
            activeIndex: index, totalMatches: quickRatioMatches.Count,
            status: msg, mode: "ratio", customSearchLabel: "用新比例再筛");
        trainer?.ShowItems(false);
        RefreshNumericTrainer(active, autoOpen: false);
        trainer?.Say(msg);
    }

    async Task HandleQuickSelectedPointerStepAsync(bool forceReset)
    {
        var active = scanner;
        if (active == null || !active.Memory.IsAlive)
        {
            trainer?.SetQuickGroupedState(visible: true, status: PanelLanguage.Current["RouteGuide.Changed"], mode: "selected", customSearchLabel: "步骤1：记住A");
            return;
        }
        if (forceReset)
        {
            quickSelectedStep = 0;
            quickSelectedStepSlots = [];
            HandleQuickSmartModeChanged("selected");
            return;
        }
        quickGroupedBusy = true;
        trainer?.SetQuickGroupedState(visible: true, busy: true, hasMatches: quickSelectedStep > 0,
            status: $"正在执行点谁改谁步骤 {quickSelectedStep + 1}/3（只读扫描活体对象指针）…", mode: "selected",
            customSearchLabel: quickSelectedStep == 0 ? "步骤1：记住A" : quickSelectedStep == 1 ? "步骤2：已换选B" : "步骤3：已切回A");
        try
        {
            if (quickSelectedStep == 0)
            {
                var r1 = await Task.Run(() => active.CaptureSelectedPointerStepA(scope));
                if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
                quickSelectedStepSlots = r1.Slots;
                quickSelectedStep = r1.CandidateCount > 0 ? 1 : 0;
                trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: quickSelectedStep > 0,
                    status: r1.Summary, mode: "selected", customSearchLabel: quickSelectedStep == 1 ? "步骤2：已换选B" : "步骤1：记住A");
                trainer?.Say(r1.Summary);
            }
            else if (quickSelectedStep == 1)
            {
                var prev = quickSelectedStepSlots;
                var r2 = await Task.Run(() => active.FilterSelectedPointerStepB(prev));
                if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
                quickSelectedStepSlots = r2.Slots;
                quickSelectedStep = r2.CandidateCount > 0 ? 2 : 0;
                trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: quickSelectedStep > 0,
                    status: r2.Summary, mode: "selected", customSearchLabel: quickSelectedStep == 2 ? "步骤3：已切回A" : "步骤1：记住A");
                trainer?.Say(r2.Summary);
            }
            else
            {
                var prev = quickSelectedStepSlots;
                var r3 = await Task.Run(() => active.FilterSelectedPointerStepBackA(prev));
                if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
                quickSelectedStepSlots = r3.Slots;
                quickSelectedStep = 0;
                if (r3.Slots.Count == 0)
                {
                    trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: false,
                        status: r3.Summary, mode: "selected", customSearchLabel: "步骤1：记住A");
                    trainer?.Say(r3.Summary);
                    return;
                }
                await EnsureConfirmedTrackingReadyAsync(active);
                if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
                RemoveUnconfirmedQuickGroupedFields(active, preserveConfirmed: true);
                var topSlot = r3.Slots[0];
                var scalars = active.InspectSelectedObjectScalars(topSlot.PointerA);
                var mainMod = active.Memory.Modules.FirstOrDefault(m => topSlot.PointedVftable >= m.Address && topSlot.PointedVftable < m.Address + (ulong)m.Length);
                ulong gStart = mainMod?.Address ?? 0;
                ulong gEnd = mainMod != null ? mainMod.Address + (ulong)mainMod.Length : 0;
                for (int i = 0; i < scalars.Count; i++)
                {
                    var sc = scalars[i];
                    var resolver = new DynamicAddressResolver(topSlot.SlotAddress, 8, sc.OffsetBytes, gStart, gEnd);
                    try
                    {
                        string id = active.PromoteAdaptiveField(topSlot.PointerA + (ulong)sc.OffsetBytes, sc.Kind,
                            $"当前选中 · 属性 {i + 1}", $"点谁改谁动态追踪（指针槽 0x{topSlot.SlotAddress:X} +0x{sc.OffsetBytes:X} · 切换游戏内选中对象自动跟随）。",
                            dynamicResolver: resolver);
                        quickGroupedPromotedIds.Add(id);
                    }
                    catch (InvalidOperationException) { }
                }
                trainer?.SetQuickGroupedState(visible: true, busy: false, hasMatches: quickGroupedPromotedIds.Count > 0,
                    status: r3.Summary, mode: "selected", customSearchLabel: "步骤1：记住A");
                trainer?.ShowItems(false);
                RefreshNumericTrainer(active, autoOpen: false);
                trainer?.Say(r3.Summary);
            }
        }
        finally { quickGroupedBusy = false; }
    }

    void HandleTrainerFieldRenamed(string fieldId, string newAlias)
    {
        if (closing || string.IsNullOrWhiteSpace(fieldId)) return;
        string clean = (newAlias ?? "").Trim();
        if (numericTrainer is { } active && clean.Length > 0)
            active.RenameAdaptiveField(fieldId, clean);
        if (quickGroupedIdToSlotOffset.TryGetValue(fieldId, out int slotOffset))
        {
            if (clean.Length > 0)
                quickGroupedCustomLabels[slotOffset] = clean;
            else
                quickGroupedCustomLabels.Remove(slotOffset);
            if (quickSmartMode == "grouped"
                && quickGroupedActiveIndex >= 0
                && quickGroupedActiveIndex < quickGroupedMatches.Count)
            {
                TrySaveVerifiedGroupedFingerprint(quickGroupedMatches[quickGroupedActiveIndex]);
            }
        }
    }

    void PromoteQuickGroupedCluster(Scanner active, int index, string? prefixSummary, bool preserveConfirmed = true)
    {
        if (index < 0 || index >= quickGroupedMatches.Count) return;
        RemoveUnconfirmedQuickGroupedFields(active, preserveConfirmed);
        quickGroupedExpandedOffsets.Clear();
        var cluster = quickGroupedMatches[index];
        int mirrorCount = cluster.MirrorBaseAddresses?.Count ?? 0;
        double editScale = cluster.FixedPointFactor > 1 ? 1.0 / cluster.FixedPointFactor : 1.0;
        string scaleNote = cluster.FixedPointFactor > 1 ? $" · ×{cluster.FixedPointFactor}定点换算" : "";
        string mirrorNote = mirrorCount > 0 ? $" · {mirrorCount + 1} 处同步镜像" : "";
        int promoted = 0;
        for (int i = 0; i < cluster.Slots.Count; i++)
        {
            var slot = cluster.Slots[i];
            // Never embed "0x" in display title (PlayerCopy.Clean treats "0x" as technical text and replaces it with "名称待确认").
            string label = quickGroupedCustomLabels.TryGetValue(slot.RelativeOffsetBytes, out var customName)
                && !string.IsNullOrWhiteSpace(customName)
                ? customName
                : i < quickGroupedLabels.Length && !string.IsNullOrWhiteSpace(quickGroupedLabels[i])
                    ? quickGroupedLabels[i]
                    : PanelLanguage.Message("Trainer.QuickGroupedSlot", i + 1);
            ulong[]? slotMirrors = cluster.MirrorBaseAddresses is { Count: > 0 } mirrors
                ? mirrors.Select(mb => unchecked((ulong)((long)mb + slot.RelativeOffsetBytes))).ToArray()
                : null;
            string evidence = $"屏幕多值联合定位（第 {index + 1}/{quickGroupedMatches.Count} 组 · 基址 0x{cluster.BaseAddress:X} · 偏移 {slot.RelativeOffset} · 跨度 {cluster.SpanBytes}B · {slot.Kind}{scaleNote}{mirrorNote}）；可双击名称重命名或点「展开周边」拉出同组 0 值属性。";
            try
            {
                string id = active.PromoteAdaptiveField(slot.Address, slot.Kind, label, evidence, mirrorAddresses: slotMirrors, editScale: editScale);
                quickGroupedPromotedIds.Add(id);
                quickGroupedIdToSlotOffset[id] = slot.RelativeOffsetBytes;
                promoted++;
            }
            catch (InvalidOperationException) { }
        }
        string status = quickGroupedMatches.Count > 1
            ? $"第 {index + 1}/{quickGroupedMatches.Count} 组（{promoted} 项 · {cluster.Slots[0].Kind}{scaleNote}{mirrorNote}）· 双击名称可自定义，无效点「下一组」。"
            : $"已锁定唯一结构体（{promoted} 项 · {cluster.Slots[0].Kind}{scaleNote}{mirrorNote}）· 双击名称可自定义，也可点「展开周边」。";
        if (!string.IsNullOrWhiteSpace(prefixSummary) && quickGroupedMatches.Count > 1)
            status = $"{prefixSummary} {status}";

        trainer?.SetQuickGroupedState(
            visible: true,
            busy: false,
            hasMatches: true,
            activeIndex: index,
            totalMatches: quickGroupedMatches.Count,
            status: status,
            canExpand: !quickGroupedExpandedCurrent,
            mode: "grouped");
        trainer?.ShowItems(false);
        RefreshNumericTrainer(active, autoOpen: false);
        trainer?.Say(status);
        Tell(status);
    }

    static bool TryCheckPeIs64Bit(string exePath)
    {
        try
        {
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D) return true;
            fs.Position = 0x3C;
            int peOffset = br.ReadInt32();
            if (peOffset < 0 || peOffset + 6 > fs.Length) return true;
            fs.Position = peOffset;
            if (br.ReadUInt32() != 0x00004550) return true;
            ushort machine = br.ReadUInt16();
            return machine is 0x8664 or 0xAA64;
        }
        catch { return true; }
    }
}
