using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    sealed record NeighborhoodSlotView(NativeNeighborSlot Slot, string Hint)
    {
        public string RelativeOffset => Slot.RelativeOffset;
        public NumberKind Kind => Slot.Kind;
        public string Value => Slot.Value;
    }

    string? pressedCandidate;
    Scanner? pressedCandidateOwner;
    Scanner? observationOwner;
    string? observationField;
    long observationTime;
    NativeObservationSummary? observation;
    NativeCandidateStructure? observationStructure;
    CheatL.Assistant.L0NativeNeighborhoodAnalysis? observationL0;
    NativeStrideReport? lastStrideReport;
    string? lastAutoInspectedKey;
    bool autoInspectPending;
    CheatL.Assistant.L0NativeStructMatcher? nativeStructMatcher;

    CheatL.Assistant.L0NativeStructMatcher NativeStructMatcher() =>
        nativeStructMatcher ??= CheatL.Assistant.L0NativeStructMatcher.Load(
            Path.Combine(AppContext.BaseDirectory, "priors", "l0-prior.sqlite"));

    NativeObservationSummary? CurrentNeighborhood(Scanner? owner) =>
        ReferenceEquals(owner, observationOwner) && owner is { Memory.IsAlive: true }
        && observationField == selectedId && Environment.TickCount64 - observationTime < 30000 ? observation : null;

    NativeCandidateStructure? CurrentObservationStructure(Scanner? owner) =>
        CurrentNeighborhood(owner) is not null ? observationStructure : null;

    (int Before, int After) SelectedNeighborhoodWindow()
    {
        string? tag = (NeighborhoodWindowChoice?.SelectedItem as ComboBoxItem)?.Tag as string;
        return tag switch
        {
            "128,1024" => (128, 1024),
            "256,2048" => (256, 2048),
            _ => (64, 256)
        };
    }

    async void InspectNeighbors_Click(object sender, RoutedEventArgs e) => await InspectSelectedNeighborhood();

    async void GroupedScan_Click(object sender, RoutedEventArgs e) => await Guard(RunGroupedScanAsync);

    async void BlueprintScan_Click(object sender, RoutedEventArgs e) => await Guard(RunNativeBlueprintDiscoveryAsync);

    sealed record NativeBlueprintCache(Scanner Owner, NativeCodeStructAnalysis Analysis);
    volatile NativeBlueprintCache? cachedNativeBlueprints;
    CancellationTokenSource? page2ScanCts;
    CancellationTokenSource? autoNativeBlueprintCts;
    bool page2ManualScanActive;
    bool nativeBlueprintPassPending;
    long nativeBlueprintPassStarted;
    string? nativeBlueprintStageText;
    double nativeBlueprintStagePercent;
    static readonly TimeSpan NativeBlueprintPassCeiling = TimeSpan.FromSeconds(30);

    CancellationTokenSource BeginPage2ManualScan(string busyText)
    {
        try { page2ScanCts?.Cancel(); } catch (ObjectDisposedException) { }
        var cts = new CancellationTokenSource();
        page2ScanCts = cts;
        page2ManualScanActive = true;
        if (StopScanButton != null) StopScanButton.Visibility = Visibility.Visible;
        if (NumericActivityText != null) NumericActivityText.Text = busyText;
        if (NumericActivityBar != null)
        {
            NumericActivityBar.Visibility = Visibility.Visible;
            NumericActivityBar.IsIndeterminate = true;
        }
        return cts;
    }

    void EndPage2ManualScan(CancellationTokenSource? ownerCts = null)
    {
        bool isCurrent = ownerCts == null || ReferenceEquals(page2ScanCts, ownerCts);
        if (isCurrent)
        {
            page2ManualScanActive = false;
            page2ScanCts = null;
            if (StopScanButton != null && !(scanner?.Stats.Searching ?? false) && !IsNativeBlueprintPassActive())
                StopScanButton.Visibility = Visibility.Collapsed;
        }
        try { (ownerCts ?? page2ScanCts)?.Dispose(); } catch (ObjectDisposedException) { }
    }

    async void StopScan_Click(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        try
        {
            var active = scanner;
            bool stopped = false;
            if (page2ScanCts != null)
            {
                try { page2ScanCts.Cancel(); } catch (ObjectDisposedException) { }
                stopped = true;
            }
            if (autoNativeBlueprintCts != null)
            {
                try { autoNativeBlueprintCts.Cancel(); } catch (ObjectDisposedException) { }
                stopped = true;
            }
            if (active != null && active.ExactState.Searching)
            {
                await active.StopExactScanAsync();
                if (closing) return;
                stopped = true;
            }
            if (StopScanButton != null
                && !(scanner?.ExactState.Searching ?? false)
                && !page2ManualScanActive
                && !IsNativeBlueprintPassActive())
                StopScanButton.Visibility = Visibility.Collapsed;
            if (stopped && (active == null || ReferenceEquals(scanner, active)))
            {
                Tell("已停止当前扫描；已确认属性保持不变，可随时重新查找。");
                RefreshView();
            }
        }
        catch (Exception ex)
        {
            if (!closing) Tell(ex.Message);
        }
    }

    bool IsNativeBlueprintPassActive() =>
        nativeBlueprintPassPending && System.Diagnostics.Stopwatch.GetElapsedTime(nativeBlueprintPassStarted) < NativeBlueprintPassCeiling;

    void BeginNativeBlueprintPass()
    {
        nativeBlueprintPassPending = true;
        nativeBlueprintPassStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        SetNativeBlueprintStage(15, "步骤 1/4：反演活体代码结构蓝图（绕过磁盘加壳，只读）…");
    }

    void SetNativeBlueprintStage(double percent, string stage)
    {
        nativeBlueprintStagePercent = Math.Clamp(percent, 0, 100);
        nativeBlueprintStageText = stage;
        if (NumericActivityText != null) NumericActivityText.Text = stage;
        if (NumericDiscoveryPercent != null)
        {
            NumericDiscoveryPercent.Text = $"{nativeBlueprintStagePercent:0}%";
            NumericDiscoveryPercent.Visibility = Visibility.Visible;
        }
        if (NumericActivityBar != null)
        {
            NumericActivityBar.Visibility = Visibility.Visible;
            NumericActivityBar.IsIndeterminate = false;
            NumericActivityBar.Value = nativeBlueprintStagePercent;
        }
        if (TrainerStartupBar != null)
        {
            TrainerStartupBar.Visibility = Visibility.Visible;
            TrainerStartupBar.IsIndeterminate = false;
            TrainerStartupBar.Value = nativeBlueprintStagePercent;
        }
    }

    void EndNativeBlueprintPass()
    {
        nativeBlueprintPassPending = false;
        nativeBlueprintStageText = null;
        nativeBlueprintStagePercent = 0;
        if (NumericDiscoveryPercent != null)
        {
            NumericDiscoveryPercent.Text = "";
            NumericDiscoveryPercent.Visibility = Visibility.Collapsed;
        }
    }

    static long[] ParseLongQueryValues(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var list = new List<long>();
        foreach (string part in raw.Split([',', '，', ';', '；', ' ', '\t', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (long.TryParse(part.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out long v))
                list.Add(v);
        }
        return list.ToArray();
    }

    async Task RunAutomaticNativeBlueprintPassAsync(Scanner owner)
    {
        int promotedTotal = 0;
        try { autoNativeBlueprintCts?.Cancel(); } catch (ObjectDisposedException) { }
        var passCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        autoNativeBlueprintCts = passCts;
        var ct = passCts.Token;
        bool IsActivePass() => !closing
            && !ct.IsCancellationRequested
            && ReferenceEquals(autoNativeBlueprintCts, passCts)
            && ReferenceEquals(scanner, owner)
            && ReferenceEquals(numericTrainer, owner)
            && owner.Memory.IsAlive;
        try
        {
            var matcher = NativeStructMatcher();
            SetNativeBlueprintStage(18, "步骤 1/4：反演活体代码结构蓝图（绕过磁盘加壳，只读）…");
            var analysis = await Task.Run(() => owner.AnalyzeNativeCodeBlueprints(ct), ct);
            if (!IsActivePass()) return;
            cachedNativeBlueprints = new NativeBlueprintCache(owner, analysis);

            SetNativeBlueprintStage(45, "步骤 2/4：解析最新存档与游戏数据表索引（只读）…");
            var (saveGlobals, saveFps, saveLargeStreams, matchedSavePath, itemIdNames) = await Task.Run(() =>
            {
                var (sg, sf, streams, activeSave) = NativeBlueprintInstanceFinder.CorroborateLatestSaveWithActivePath(
                    owner.Memory, owner.Memory.ExecutablePath, scope, ct);
                var names = NativeBlueprintInstanceFinder.LoadItemIdNameLookup(owner.Memory.ExecutablePath, ct);
                return (sg, sf, streams, activeSave, names);
            }, ct);
            if (!IsActivePass()) return;
            if (!string.IsNullOrWhiteSpace(matchedSavePath))
                _ = PreferActiveMatchedSaveAsync(matchedSavePath);

            if (analysis.Blueprints.Count == 0 && analysis.StaticGlobals.Count == 0 && saveGlobals.Count == 0)
                return;

            SetNativeBlueprintStage(75, "步骤 3/4：定位金钱、当前角色与已佩戴装备（只读）…");
            var (charMatched, tableMatched) = await Task.Run(() =>
            {
                // Tier 1: Zero-input Character/Player/Unit structural plausibility + repeating stride + save-stream corroboration
                var chars = analysis.Blueprints.Count > 0
                    ? NativeBlueprintInstanceFinder.EnrichWithCompanionObjects(
                        owner.Memory,
                        NativeBlueprintInstanceFinder.BindByStructuralPlausibility(
                            owner.Memory, analysis.Blueprints, scope, ct, saveLargeStreams: saveLargeStreams),
                        analysis, ct)
                    : [];

                // Tier 2: Data-table + structured save fingerprints (later filtered to ONLY equipped items when characters are found!)
                var fps = new List<BlueprintRecordFingerprint>(saveFps);
                if (analysis.Blueprints.Count > 0)
                    fps.AddRange(NativeBlueprintInstanceFinder.LoadFingerprintsFromInstallDir(owner.Memory.ExecutablePath, ct));
                var tables = analysis.Blueprints.Count > 0 && fps.Count > 0
                    ? owner.BindNativeBlueprints(analysis.Blueprints, fps, scope)
                    : [];
                return (chars, tables);
            }, ct);
            if (!IsActivePass()) return;

            SetNativeBlueprintStage(95, "步骤 4/4：完成属性归类与排序，准备打开快捷修改面板…");
            int boundInstances = 0;

            // Priority 1: Save-corroborated party gold / global resources (ALWAYS FIRST!)
            foreach (var sg in saveGlobals)
            {
                try
                {
                    owner.PromoteAdaptiveField(sg.Address, sg.Kind, sg.Label, sg.Evidence);
                    promotedTotal++;
                }
                catch (InvalidOperationException) { }
            }

            // Priority 2: Active Character / Hero core stats + currently worn equipment slots (with item ID -> Name!)
            // For single-player Float32 FPS/action games (no party save corroboration), promote ONLY Player #1 (the local
            // player) so the flat Quick Panel is never cluttered with duplicate BOT/NPC targets!
            bool singlePlayerFloatEntity = saveGlobals.Count == 0 && charMatched.Count > 0
                && charMatched[0].Fields.Any(f => f.Kind == NumberKind.Float32);
            var topChars = charMatched.Take(singlePlayerFloatEntity ? 1 : 2).ToArray();
            foreach (var inst in topChars)
            {
                var ids = owner.PromoteBoundBlueprintInstance(inst, matcher.ResolveFieldZhLabel, maxFields: singlePlayerFloatEntity ? 12 : 14, itemIdNameLookup: itemIdNames);
                if (ids.Count > 0) { boundInstances++; promotedTotal += ids.Count; }
            }

            // Priority 3: Readable static globals / console variables recovered from game modules
            if (analysis.StaticGlobals.Count > 0)
                promotedTotal += owner.PromoteStaticBlueprintGlobals(analysis.StaticGlobals, matcher.ResolveFieldZhLabel, maxFields: 14).Count;

            // Priority 4: Equipped items ONLY when characters exist (never clutter Quick Panel with unowned shop items!)
            int equippedTablePromoted = 0;
            if (topChars.Length > 0)
            {
                var equippedIds = NativeBlueprintInstanceFinder.ExtractEquippedItemIds(topChars);
                if (equippedIds.Count > 0 && tableMatched.Count > 0)
                {
                    var wornTables = tableMatched.Where(t =>
                        t.RecordIndex is int rIdx && (equippedIds.Contains(rIdx) || equippedIds.Contains(rIdx + 1)))
                        .Take(2);
                    foreach (var inst in wornTables)
                    {
                        var tagged = inst with { InstanceLabel = $"当前已装备 · {inst.InstanceLabel}" };
                        var ids = owner.PromoteBoundBlueprintInstance(tagged, matcher.ResolveFieldZhLabel, maxFields: 6);
                        if (ids.Count > 0) { boundInstances++; equippedTablePromoted++; promotedTotal += ids.Count; }
                    }
                }
            }
            else if (saveGlobals.Count == 0 && tableMatched.Count > 0)
            {
                foreach (var inst in tableMatched.Take(2))
                {
                    var ids = owner.PromoteBoundBlueprintInstance(inst, matcher.ResolveFieldZhLabel, maxFields: 8);
                    if (ids.Count > 0) { boundInstances++; promotedTotal += ids.Count; }
                }
            }

            if (promotedTotal > 0)
            {
                string equipNote = equippedTablePromoted > 0 ? $" · 已佩戴装备 {equippedTablePromoted} 件" : "";
                string tierNote = $"角色 {charMatched.Count} 组 · 存档全局 {saveGlobals.Count} 项{equipNote}";
                EngineText.Text = $"原生代码/存档自动反演就绪 · {analysis.Blueprints.Count} 组蓝图（{tierNote}）· 已直出 {promotedTotal} 项正式字段至快捷窗「属性」页";
                Tell($"自动反演完成（{tierNote}）：已排好序并直出 {promotedTotal} 项正式字段至快捷窗「属性」页。");
            }
        }
        catch (Exception) { }
        finally
        {
            bool isCurrent = ReferenceEquals(autoNativeBlueprintCts, passCts);
            bool canceled = ct.IsCancellationRequested;
            if (isCurrent)
            {
                autoNativeBlueprintCts = null;
                EndNativeBlueprintPass();
                if (ReferenceEquals(numericTrainer, owner))
                    EndTrainerStartup();
            }
            passCts.Dispose();
            if (isCurrent && !canceled && !closing && ReferenceEquals(scanner, owner)
                && ReferenceEquals(numericTrainer, owner) && owner.Memory.IsAlive)
            {
                RefreshView();
                if (!trainerOffline && !trainerStartupDismissed)
                {
                    if (promotedTotal > 0)
                    {
                        trainerAutoSession = NumericOwner(owner.Memory);
                        OpenTrainer(activate: false);
                        RefreshTrainer(false);
                        trainer?.ShowItems(false);
                    }
                    else
                    {
                        RefreshTrainer(autoOpen: true);
                    }
                }
            }
        }
    }

    async Task RunNativeBlueprintDiscoveryAsync()
    {
        var owner = Connected();
        if (BlueprintScanButton != null) BlueprintScanButton.IsEnabled = false;
        var scanCts = BeginPage2ManualScan("代码结构反演中（可随时点「停止扫描」中止）…");
        var ct = scanCts.Token;
        try
        {
            Tell("正在从活体内存执行代码字符串反演（只读，绕过磁盘加壳）…");
            var matcher = NativeStructMatcher();
            var existingCache = cachedNativeBlueprints;
            var analysis = await Task.Run(() =>
            {
                if (existingCache != null && ReferenceEquals(existingCache.Owner, owner))
                    return existingCache.Analysis;
                return owner.AnalyzeNativeCodeBlueprints(ct);
            }, ct);
            if (closing || !ReferenceEquals(scanner, owner)) return;
            cachedNativeBlueprints = new NativeBlueprintCache(owner, analysis);

            int promotedTotal = 0;
            int boundInstances = 0;

            // 1. Save-file corroborated globals (party gold/currency) + Character structural plausibility + item lookup
            var (saveGlobals, saveFps, saveLargeStreams, itemIdNames, charMatched) = await Task.Run(() =>
            {
                var (sg, sf, streams) = NativeBlueprintInstanceFinder.CorroborateLatestSaveDetailed(
                    owner.Memory, owner.Memory.ExecutablePath, scope, ct);
                var names = NativeBlueprintInstanceFinder.LoadItemIdNameLookup(owner.Memory.ExecutablePath, ct);
                var cm = analysis.Blueprints.Count > 0
                    ? NativeBlueprintInstanceFinder.EnrichWithCompanionObjects(
                        owner.Memory,
                        NativeBlueprintInstanceFinder.BindByStructuralPlausibility(
                            owner.Memory, analysis.Blueprints, scope, ct, saveLargeStreams: streams),
                        analysis, ct)
                    : [];
                return (sg, sf, streams, names, cm);
            }, ct);
            if (closing || !ReferenceEquals(scanner, owner)) return;

            foreach (var sg in saveGlobals)
            {
                try { owner.PromoteAdaptiveField(sg.Address, sg.Kind, sg.Label, sg.Evidence); promotedTotal++; }
                catch (InvalidOperationException) { }
            }
            var topChars = charMatched.Take(2).ToArray();
            foreach (var inst in topChars)
            {
                var ids = owner.PromoteBoundBlueprintInstance(inst, matcher.ResolveFieldZhLabel, maxFields: 14, itemIdNameLookup: itemIdNames);
                if (ids.Count > 0) { boundInstances++; promotedTotal += ids.Count; }
            }

            // 2. Promote readable static globals directly into Quick Panel
            if (analysis.StaticGlobals.Count > 0)
            {
                var staticIds = owner.PromoteStaticBlueprintGlobals(analysis.StaticGlobals, matcher.ResolveFieldZhLabel, maxFields: 6);
                promotedTotal += staticIds.Count;
            }

            // 3. Bind via discovered game data-table fingerprints (equipped items only when characters exist!)
            if (analysis.Blueprints.Count > 0)
            {
                var tableMatched = await Task.Run(() =>
                {
                    var fps = new List<BlueprintRecordFingerprint>(saveFps);
                    fps.AddRange(NativeBlueprintInstanceFinder.LoadFingerprintsFromInstallDir(owner.Memory.ExecutablePath, ct));
                    return fps.Count > 0
                        ? owner.BindNativeBlueprints(analysis.Blueprints, fps, scope)
                        : [];
                }, ct);
                if (closing || !ReferenceEquals(scanner, owner)) return;
                if (topChars.Length > 0)
                {
                    var equippedIds = NativeBlueprintInstanceFinder.ExtractEquippedItemIds(topChars);
                    foreach (var inst in tableMatched.Where(t =>
                        t.RecordIndex is int rIdx && (equippedIds.Contains(rIdx) || equippedIds.Contains(rIdx + 1))).Take(2))
                    {
                        var tagged = inst with { InstanceLabel = $"当前已装备 · {inst.InstanceLabel}" };
                        var ids = owner.PromoteBoundBlueprintInstance(tagged, matcher.ResolveFieldZhLabel, maxFields: 6);
                        if (ids.Count > 0) { boundInstances++; promotedTotal += ids.Count; }
                    }
                }
                else if (saveGlobals.Count == 0)
                {
                    foreach (var inst in tableMatched.Take(2))
                    {
                        var ids = owner.PromoteBoundBlueprintInstance(inst, matcher.ResolveFieldZhLabel, maxFields: 8);
                        if (ids.Count > 0) { boundInstances++; promotedTotal += ids.Count; }
                    }
                }
            }

            // 3. If user typed 2+ numbers in GroupedValuesBox, bind directly against exact blueprint offsets!
            long[] queryNums = ParseLongQueryValues(GroupedValuesBox?.Text?.Trim() ?? "");
            if (analysis.Blueprints.Count > 0 && queryNums.Length >= 2)
            {
                var matched = await Task.Run(() =>
                    NativeBlueprintInstanceFinder.BindByUnnamedAnchorValues(owner.Memory, analysis.Blueprints, queryNums, scope, ct), ct);
                if (closing || !ReferenceEquals(scanner, owner)) return;
                foreach (var inst in matched.Take(2))
                {
                    var ids = owner.PromoteBoundBlueprintInstance(inst, matcher.ResolveFieldZhLabel);
                    if (ids.Count > 0) { boundInstances++; promotedTotal += ids.Count; }
                }
            }

            string bpPreview = analysis.Blueprints.Count > 0
                ? string.Join("；", analysis.Blueprints.Take(3).Select(bp =>
                    $"{bp.Label}（例：{string.Join("/", bp.Fields.Where(f => !f.IsLikelyInternalNoise).Take(5).Select(f =>
                    {
                        string? zh = matcher.ResolveFieldZhLabel(f.FieldName);
                        return string.IsNullOrWhiteSpace(zh) ? f.FieldName : $"{zh}({f.FieldName})";
                    }))}）"))
                : "未检出多字段配置/解析器蓝图";

            if (promotedTotal > 0)
            {
                RefreshView();
                OpenTrainer();
                RefreshTrainer(true);
                trainer?.ShowItems(false);
            }
            string msg = promotedTotal > 0
                ? $"{analysis.Summary} 已直出 {promotedTotal} 项正式字段至快捷窗「属性」页（实例命中 {boundInstances} 组）。{bpPreview}"
                : $"{analysis.Summary} {bpPreview}；在「多值联合」输入任意 2～4 个角色属性即可直接按官方偏移全量带出。";
            Tell(msg);
            DetailText.Text = msg;
        }
        catch (OperationCanceledException)
        {
            Tell("已手动停止代码结构反演。");
        }
        finally
        {
            EndPage2ManualScan(scanCts);
            if (BlueprintScanButton != null) BlueprintScanButton.IsEnabled = true;
        }
    }

    async Task RunGroupedScanAsync()
    {
        var owner = Connected();
        string raw = GroupedValuesBox?.Text?.Trim() ?? "";
        int windowBytes = ((GroupedWindowChoice?.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "128" => 128,
            "512" => 512,
            _ => 256
        };
        NumberKind? kind = (ExactNumberType?.SelectedItem as ComboBoxItem)?.Tag switch
        {
            "Int32" => NumberKind.Int32,
            "Int64" => NumberKind.Int64,
            "Float32" => NumberKind.Float32,
            "Float64" => NumberKind.Float64,
            "Int16" => NumberKind.Int16,
            "UInt16" => NumberKind.UInt16,
            "Byte" => NumberKind.Byte,
            _ => null
        };
        if (GroupedScanButton != null) GroupedScanButton.IsEnabled = false;
        var scanCts = BeginPage2ManualScan("多值联合查找中（可随时点「停止扫描」中止）…");
        var ct = scanCts.Token;
        try
        {
            Tell("正在执行多值联合与官方蓝图匹配（只读）…");
            var matcher = NativeStructMatcher();
            long[] queryNums = ParseLongQueryValues(raw);

            // First try matching exact compiler-recovered struct blueprints (zero-guess official field names!)
            int bpPromoted = 0;
            if (queryNums.Length >= 2)
            {
                var existingCache = cachedNativeBlueprints;
                var (bpAnalysis, bpResult) = await Task.Run(() =>
                {
                    var curAnalysis = (existingCache != null && ReferenceEquals(existingCache.Owner, owner))
                        ? existingCache.Analysis
                        : owner.AnalyzeNativeCodeBlueprints(ct);
                    var bound = curAnalysis.Blueprints.Count > 0
                        ? NativeBlueprintInstanceFinder.BindByUnnamedAnchorValues(owner.Memory, curAnalysis.Blueprints, queryNums, scope, ct)
                        : [];
                    return (curAnalysis, bound);
                }, ct);
                if (closing || !ReferenceEquals(scanner, owner)) return;
                cachedNativeBlueprints = new NativeBlueprintCache(owner, bpAnalysis);
                foreach (var inst in bpResult.Take(2))
                {
                    bpPromoted += owner.PromoteBoundBlueprintInstance(inst, matcher.ResolveFieldZhLabel).Count;
                }
                if (bpPromoted > 0)
                {
                    RefreshView();
                    OpenTrainer();
                    RefreshTrainer(true);
                    trainer?.ShowItems(false);
                    string bpMsg = $"已通过活体代码结构体蓝图精确命中，自动带出 {bpPromoted} 项带正式字段名的可写属性至快捷窗「属性」页。";
                    Tell(bpMsg);
                    DetailText.Text = bpMsg;
                    return;
                }
            }

            var result = await Task.Run(() => owner.ScanGroupedValues(raw, windowBytes, kind, scope, ct), ct);
            if (closing || !ReferenceEquals(scanner, owner)) return;
            Tell(result.Summary);
            if (result.Matches.Count == 0) return;

            string firstId = "";
            int tracked = 0;
            // Track all slots of the top 3 tightest clusters into observation (zero writes!)
            for (int m = 0; m < Math.Min(result.Matches.Count, 3); m++)
            {
                var cluster = result.Matches[m];
                foreach (var slot in cluster.Slots)
                {
                    string label = $"联合#{m + 1} {slot.RelativeOffset} ({slot.QueryText})";
                    string id = owner.TrackObservedNeighbor(slot.Address, slot.Kind, label);
                    if (string.IsNullOrEmpty(firstId)) firstId = id;
                    tracked++;
                }
            }
            RefreshView();
            if (!string.IsNullOrEmpty(firstId))
            {
                OpenMainNeighborhoodForField(firstId, activateMain: false);
                DetailText.Text = $"{result.Summary} 已将前 {Math.Min(result.Matches.Count, 3)} 组（共 {tracked} 项）加入观察列表。";
            }
        }
        catch (OperationCanceledException)
        {
            Tell("已手动停止多值联合查找。");
        }
        finally
        {
            EndPage2ManualScan(scanCts);
            if (GroupedScanButton != null) GroupedScanButton.IsEnabled = true;
        }
    }

    async Task InspectSelectedNeighborhood(string? explicitField = null, bool autoExpand = false, bool preserveSelection = false)
    {
        var owner = scanner;
        if (owner == null || !InspectNeighbors.IsEnabled) return;
        InspectNeighbors.IsEnabled = false;
        try
        {
            string field = explicitField ?? Selected();
            var (beforeBytes, afterBytes) = SelectedNeighborhoodWindow();
            var structure = await Task.Run(() => owner.InspectConfirmedCandidateStructure(field, beforeBytes, afterBytes));
            if (closing || !ReferenceEquals(scanner, owner)) return;
            if (autoExpand && ModeTabs.SelectedIndex != 1) return;
            if (explicitField == null && selectedId != field) return;
            if (explicitField != null && !preserveSelection) selectedId = field;

            double? targetNum = null;
            if (CandidateGrid.ItemsSource is IReadOnlyList<CandidateView> rows
                && rows.FirstOrDefault(r => HasCandidateType(r, field)) is { } match
                && double.TryParse(match.Current, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double parsed))
                targetNum = parsed;

            var value = NativeObservationSummary.From(structure);
            var l0Slots = structure.Neighbors
                .Select(n => new CheatL.Assistant.L0ObservedNeighborSlot(n.OffsetBytes, n.RelativeOffset, n.Kind.ToString(), n.NumericValue))
                .ToArray();
            var l0 = NativeStructMatcher().AnalyzeNeighborhood(l0Slots, structure.TargetKind.ToString(), targetNum);
            observationOwner = owner;
            observationField = preserveSelection ? (selectedId ?? field) : field;
            observationTime = Environment.TickCount64;
            observation = value;
            observationStructure = structure;
            observationL0 = l0;
            RenderNeighborhoodDetails(value, structure, l0);
            if (autoExpand && ModeTabs.SelectedIndex == 1 && !CandidateEditDetails.IsExpanded)
                CandidateEditDetails.IsExpanded = true;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            if (ReferenceEquals(scanner, owner) && !closing && !autoExpand)
            {
                ClearNeighborhoodUi();
                NeighborhoodText.Text = "目标连接已重置，邻域读取已中止。";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or KeyNotFoundException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (ReferenceEquals(scanner, owner) && !closing && !autoExpand)
            {
                ClearNeighborhoodUi();
                NeighborhoodText.Text = ex.Message;
            }
        }
        catch (Exception)
        {
            if (ReferenceEquals(scanner, owner) && !closing && !autoExpand)
            {
                ClearNeighborhoodUi();
                NeighborhoodText.Text = "邻域结构读取失败，请重新确认候选后重试。";
            }
        }
        finally { InspectNeighbors.IsEnabled = true; }
    }

    void TryAutoInspectConvergedCandidate(Scanner? owner, IReadOnlyList<CandidateView> views, bool exactSearching, ScanStats stats)
    {
        if (owner == null || !owner.Memory.IsAlive || exactSearching || stats.Searching || autoInspectPending || closing)
            return;
        if (ModeTabs.SelectedIndex != 1 || !owner.ExactState.Complete || views.Count is 0 or > 4) return;
        string targetField = !string.IsNullOrEmpty(selectedId) ? selectedId : views[0].Id;
        string key = $"{owner.Memory.ProcessId}:{owner.Memory.StartTicks}:{targetField}";
        if (lastAutoInspectedKey == key) return;
        lastAutoInspectedKey = key;
        autoInspectPending = true;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (closing || !ReferenceEquals(scanner, owner) || ModeTabs.SelectedIndex != 1) return;
                string liveField = !string.IsNullOrEmpty(selectedId) ? selectedId : views[0].Id;
                await InspectSelectedNeighborhood(liveField, autoExpand: true, preserveSelection: true);
            }
            finally { autoInspectPending = false; }
        });
    }

    internal void OpenMainNeighborhoodForField(string fieldId, bool activateMain)
    {
        if (closing || scanner == null) return;
        if (!activateMain && ModeTabs.SelectedIndex != 1) return;
        if (activateMain)
        {
            ModeTabs.SelectedIndex = 1;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
        if (CandidateGrid.ItemsSource is IReadOnlyList<CandidateView> rows
            && rows.FirstOrDefault(r => HasCandidateType(r, fieldId)) is { } match)
        {
            CandidateGrid.SelectedItem = match;
            CandidateGrid.ScrollIntoView(match);
        }
        if (activateMain)
        {
            selectedId = fieldId;
            chosenTypeId = fieldId;
        }
        CandidateEditDetails.IsExpanded = true;
        _ = InspectSelectedNeighborhood(fieldId, autoExpand: true, preserveSelection: !activateMain);
    }

    void RenderNeighborhoodDetails(NativeObservationSummary value, NativeCandidateStructure structure,
        CheatL.Assistant.L0NativeNeighborhoodAnalysis l0)
    {
        NeighborhoodText.Text = value.Describe();
        var leads = structure.PointerLeads.Take(4).Select(lead => $"{lead.Expression} ({lead.PointerWidthBytes}B)").ToArray();
        NeighborhoodLeadsText.Text = leads.Length > 0
            ? "1 级静态指针引导（待重开验证）：" + string.Join("；", leads)
            : "暂未发现 1 级静态模块指针引导。";
        NeighborhoodLeadsText.Visibility = Visibility.Visible;

        var playbook = NativeStructMatcher().RecommendPlaybookForLabel(structure.FieldName);
        string playbookHint = playbook is null
            ? ""
            : $"L0 v4.5 策略参考（{playbook.SourceCount} 份真实见证）：{playbook.ArchetypeZh} · {playbook.DiscoveryMethod} / {playbook.AntiSnapbackMethod}（常见 {playbook.StorageWidthHint}）";
        string combinedHint = string.Join("；", new[] { l0.SummaryHint, playbookHint }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrWhiteSpace(combinedHint))
        {
            NeighborhoodL0HintText.Text = combinedHint;
            NeighborhoodL0HintText.Visibility = Visibility.Visible;
        }
        else
        {
            NeighborhoodL0HintText.Text = "";
            NeighborhoodL0HintText.Visibility = Visibility.Collapsed;
        }

        var slots = structure.Neighbors.Take(64)
            .Select(s => new NeighborhoodSlotView(s,
                EnrichNeighborhoodSlotHint(
                    structure.FieldName,
                    s.RelativeOffset,
                    s.Kind.ToString(),
                    l0.SlotHints.GetValueOrDefault(CheatL.Assistant.L0NativeStructMatcher.SlotHintKey(s.RelativeOffset, s.Kind.ToString()), ""))))
            .ToArray();
        NeighborhoodGrid.ItemsSource = slots;
        AddNeighborCandidate.IsEnabled = false;
        AddNeighborToTtc.IsEnabled = false;
        NeighborhoodSlotsPanel.Visibility = slots.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void ClearNeighborhoodUi()
    {
        observation = null;
        observationStructure = null;
        observationL0 = null;
        observationOwner = null;
        observationField = null;
        NeighborhoodText.Text = "";
        NeighborhoodLeadsText.Text = "";
        NeighborhoodLeadsText.Visibility = Visibility.Collapsed;
        NeighborhoodL0HintText.Text = "";
        NeighborhoodL0HintText.Visibility = Visibility.Collapsed;
        NeighborhoodGrid.ItemsSource = null;
        AddNeighborCandidate.IsEnabled = false;
        AddNeighborToTtc.IsEnabled = false;
        NeighborhoodSlotsPanel.Visibility = Visibility.Collapsed;
    }

    void NeighborhoodGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        bool hasSelection = NeighborhoodGrid.SelectedItems.Count > 0;
        if (AddNeighborCandidate != null) AddNeighborCandidate.IsEnabled = hasSelection;
        if (AddNeighborToTtc != null) AddNeighborToTtc.IsEnabled = hasSelection;
    }

    void AddNeighborCandidate_Click(object sender, RoutedEventArgs e)
    {
        var owner = scanner;
        var selectedViews = NeighborhoodGrid.SelectedItems.Cast<NeighborhoodSlotView>().ToArray();
        if (owner == null || selectedViews.Length == 0) return;
        try
        {
            string lastId = "";
            int added = 0;
            foreach (var item in selectedViews)
            {
                var slot = item.Slot;
                string label = string.IsNullOrWhiteSpace(item.Hint) ? $"邻域 {slot.RelativeOffset}" : $"邻域 {slot.RelativeOffset} · {item.Hint}";
                lastId = owner.TrackObservedNeighbor(slot.Address, slot.Kind, label);
                added++;
            }
            if (!string.IsNullOrEmpty(lastId))
            {
                selectedId = lastId;
                chosenTypeId = lastId;
                RefreshView();
                if (CandidateGrid.ItemsSource is IReadOnlyList<CandidateView> rows
                    && rows.FirstOrDefault(row => HasCandidateType(row, lastId)) is { } match)
                {
                    CandidateGrid.SelectedItem = match;
                    CandidateGrid.ScrollIntoView(match);
                }
            }
            DetailText.Text = $"已批量加入 {added} 个邻域槽位到观察，核对后可确认写入。";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException)
        {
            NeighborhoodText.Text = ex.Message;
        }
    }

    void AddNeighborToTtc_Click(object sender, RoutedEventArgs e) => RunCustomTableAction(() =>
    {
        var owner = Connected();
        var selectedViews = NeighborhoodGrid.SelectedItems.Cast<NeighborhoodSlotView>().ToArray();
        if (selectedViews.Length == 0) throw new InvalidOperationException("请先在邻域表中勾选一个或多个槽位。");

        int added = 0, updated = 0, skipped = 0;
        foreach (var item in selectedViews)
        {
            var slot = item.Slot;
            if (customTableRows.Count >= CustomTablePack.MaximumEntries) { skipped++; continue; }
            try
            {
                string label = $"邻域 {slot.RelativeOffset} ({slot.Kind})";
                string id = owner.TrackObservedNeighbor(slot.Address, slot.Kind, label);
                var view = owner.Views(true, id, true).FirstOrDefault(v => v.Id == id);
                if (view == null) { skipped++; continue; }
                var (row, res) = RecordNumericCandidate(owner, view, label);
                if (string.IsNullOrWhiteSpace(row.Group)) row.Group = "邻域结构";
                if (res == NumericTableInsert.Added) added++;
                else updated++;
            }
            catch (InvalidOperationException) { skipped++; }
        }
        RefreshView();
        UpdateTableGroupOptions();
        TellTable($"邻域批量加表：新增 {added}、更新 {updated}、跳过 {skipped}（仅只读绑定，未自动写入）。");
    });

    void ExpandStrideArray_Click(object sender, RoutedEventArgs e) => RunCustomTableAction(() =>
    {
        var owner = Connected();
        var template = NeighborhoodGrid.SelectedItems.Cast<NeighborhoodSlotView>()
            .Select(v => (v.Slot.OffsetBytes, v.Slot.Kind, string.IsNullOrWhiteSpace(v.Hint) ? v.RelativeOffset : v.Hint))
            .ToArray();

        var chosen = CandidateGrid.SelectedItems.Cast<CandidateView>().DistinctBy(r => r.Id).ToArray();
        NativeStrideReport? report;
        if (chosen.Length >= 2)
        {
            report = owner.AnalyzeStrideFromPair(chosen[0].Id, chosen[1].Id, maxUnits: 12, templateSlots: template);
        }
        else
        {
            string anchorId = Selected();
            report = owner.DetectAutoStride(anchorId, maxUnits: 12, templateSlots: template)
                ?? throw new InvalidOperationException("未能从单个锚点自动确认连续步长；请在上方候选表中按 Ctrl 同时选中第 1 位和第 2 位角色的同类属性后再点击展开。");
        }

        lastStrideReport = report;
        NeighborhoodText.Text = report.Summary;
        int added = 0, updated = 0, skipped = 0;
        foreach (var unit in report.Units)
        {
            string group = $"单位 #{unit.UnitIndex}";
            foreach (var slot in unit.Slots)
            {
                if (customTableRows.Count >= CustomTablePack.MaximumEntries) { skipped++; continue; }
                try
                {
                    string label = $"{group} · {slot.Label} ({slot.RelativeOffset})";
                    string id = owner.TrackObservedNeighbor(slot.Address, slot.Kind, label);
                    var view = owner.Views(true, id, true).FirstOrDefault(v => v.Id == id);
                    if (view == null) { skipped++; continue; }
                    var (row, res) = RecordNumericCandidate(owner, view, label);
                    row.Group = group;
                    if (res == NumericTableInsert.Added) added++;
                    else updated++;
                }
                catch (InvalidOperationException) { skipped++; }
            }
        }
        RefreshView();
        UpdateTableGroupOptions();
        TellTable($"{report.Summary} 已导入修改项列表：新增 {added}、更新 {updated}、跳过 {skipped}（未自动写入）。");
    });

    void ShowLocalDraft(string description, bool table)
    {
        ModeTabs.SelectedItem = AssistantModeTab;
        AssistantTabs.SelectedIndex = 0;
        AiPanel.SetLocalObservationDraft(description, table);
    }

    void OpenObservationDraft_Click(object sender, RoutedEventArgs e) =>
        ShowLocalDraft(BuildObservationDraftDescription(), table: true);

    string BuildObservationDraftDescription()
    {
        var owner = scanner;
        var summary = CurrentNeighborhood(owner);
        var structure = CurrentObservationStructure(owner);
        if (summary is null || structure is null)
            return "当前未选定已剖析邻域结构；请基于下方上下文生成带待绑定 session_address 槽位的 TTC 草稿。";
        string neighborLines = structure.Neighbors.Count == 0 ? "无非零邻域标量"
            : string.Join("；", structure.Neighbors.Take(16).Select(n => $"{n.RelativeOffset} {n.Kind}={n.Value}"));
        string leadLines = structure.PointerLeads.Count == 0 ? "无静态模块 1 级指针"
            : string.Join("；", structure.PointerLeads.Take(4).Select(l => l.Expression));
        string l0Line = !string.IsNullOrWhiteSpace(observationL0?.SummaryHint) ? $"\n{observationL0.SummaryHint}" : "";
        string strideLine = lastStrideReport is not null ? $"\n阵列步长：{lastStrideReport.Summary}" : "";
        return $"{summary.Describe()}\n目标字段：{structure.FieldName}（{structure.TargetKind}）\n邻域标量：{neighborLines}\n静态指针：{leadLines}{l0Line}{strideLine}";
    }

    ScanCandidateFilter CandidateDisplayFilter() => new(
        CandidateNumberFilter.SelectedIndex switch
        {
            1 => ScanCandidateTypes.Integer,
            2 => ScanCandidateTypes.FloatingPoint,
            _ => ScanCandidateTypes.All
        },
        CandidateNonnegative.IsChecked == true,
        CandidateHideNoise.IsChecked == true,
        CandidateKeyword.Text.Trim(),
        ScanCandidateRange.Parse(CandidateMinimum.Text, CandidateMaximum.Text),
        CandidateChangedOnly.IsChecked == true);

    void ScanDisplayFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || closing) return;
        if (MainViewIsVisible)
        {
            RefreshMainView();
            return;
        }
        // Filter edits can finish after minimization. Reproject only the existing
        // samples here. Periodic refresh and automatic inspection stay suspended.
        if (ModeTabs.SelectedItem != ManualScanTab || scanner is not { } connected) return;
        var exact = connected.ExactState;
        bool includeOther = ShowOther.IsChecked == true || exact.Searching || exact.Complete || exact.Overflow;
        var filter = CandidateDisplayFilter();
        var rows = connected.Views(true, selectedId, includeOther, filter, CurrentHudFrame(connected), maxRows: 2000);
        DisplayNumericCandidates(rows, includeOther, connected.Stats, exact.Progress, exact.Searching, filter);
    }

    static string EmptyScanHint(bool busy, bool filtered, bool includeOther, ExactSearchState? exact)
        => busy || exact?.Searching == true ? "PlayerScan.Busy" :
           exact is { Complete:true, Matches:0, Overflow:false } ? "PlayerScan.None" :
           filtered ? "PlayerScan.Hidden" : includeOther ? "PlayerScan.Wait" : "PlayerScan.Other";

    void DisplayNumericCandidates(IReadOnlyList<CandidateView> views, bool includeOther, ScanStats stats,
        ExactScanProgress? scanProgress = null, bool exactSearching = false, ScanCandidateFilter? filter = null)
    {
        // A refinement temporarily publishes no unconfirmed rows. Keep the prior viewport inert until it resolves.
        if (!exactSearching || views.Count != 0 || CandidateGrid.Items.Count == 0) UpdateCandidateRows(views);
        CandidateGrid.IsEnabled = CandidateEditDetails.IsEnabled = !exactSearching;
        AddNumericSingle.IsEnabled = !exactSearching;
        AddNumericBatch.IsEnabled = !exactSearching && CandidateGrid.SelectedItems.Count > 1;
        EmptyText.Visibility = CandidateGrid.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var displayFilter = filter ?? CandidateDisplayFilter();
        int hiddenNoise = displayFilter.HideNoise && !exactSearching && scanner is { } activeScanner
            ? activeScanner.CountHiddenByNoise(true, includeOther, displayFilter, CurrentHudFrame(activeScanner))
            : 0;
        bool filtering = displayFilter.Types != ScanCandidateTypes.All || displayFilter.Nonnegative
            || (displayFilter.HideNoise && hiddenNoise > 0)
            || !string.IsNullOrEmpty(displayFilter.Keyword) || displayFilter.Range.IsActive || displayFilter.ChangedOnly;
        PanelLanguage.Bind(EmptyText,TextBlock.TextProperty,
            EmptyScanHint(stats.Searching || exactSearching,filtering,includeOther,scanner?.ExactState));
        if (hiddenNoise > 0 && CandidateGrid.Items.Count == 0 && !exactSearching)
        {
            EmptyText.Text = $"{EmptyText.Text}（当前有 {hiddenNoise} 项被「隐藏噪声」过滤，取消勾选即可查看全部）";
        }
        RenderNumericProgress(stats, scanProgress);
        if (observation is not null && CurrentNeighborhood(scanner) is null) ClearNeighborhoodUi();
        if (MainViewIsVisible) TryAutoInspectConvergedCandidate(scanner, views, exactSearching, stats);
        if (CandidateGrid.SelectedItem is CandidateView selected)
            DetailText.Text = selected.Evidence + "  |  " + selected.Storage;
    }

    static bool SameVisibleRow(CandidateView first, CandidateView second) =>
        (first with { Types = second.Types }) == second && (first.Types ?? []).SequenceEqual(second.Types ?? []);

    static bool HasCandidateType(CandidateView row, string id) => row.Id == id || row.Types?.Any(type => type.Id == id) == true;

    static IReadOnlyList<CandidateView> RetainCandidateOrder(IReadOnlyList<CandidateView> previous, IReadOnlyList<CandidateView> latest)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < previous.Count; index++)
        {
            var row = previous[index];
            ranks.TryAdd(row.Id, index);
            foreach (var type in row.Types ?? []) ranks.TryAdd(type.Id, index);
        }
        return latest.OrderByDescending(row => row.HudPriority).ThenBy(row =>
        {
            int rank = ranks.GetValueOrDefault(row.Id, int.MaxValue);
            foreach (var type in row.Types ?? []) rank = Math.Min(rank, ranks.GetValueOrDefault(type.Id, int.MaxValue));
            return rank;
        }).ToArray();
    }

    readonly HashSet<string> starredCandidateIds = new(StringComparer.Ordinal);
    readonly Dictionary<string, CandidateView> starredCandidateSnapshots = new(StringComparer.Ordinal);
    int starredCandidatePid;

    void CandidateStar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CandidateView row) return;
        int curPid = scanner?.Memory.ProcessId ?? numericTrainer?.Memory.ProcessId ?? 0;
        if (curPid != 0 && starredCandidatePid != curPid)
        {
            starredCandidateIds.Clear();
            starredCandidateSnapshots.Clear();
            starredCandidatePid = curPid;
        }
        if (starredCandidateIds.Add(row.Id))
        {
            starredCandidateSnapshots[row.Id] = row with { IsStarred = true };
            TellTable($"已标星变化候选「{row.DisplayName}」（★），点击「导出独立修改器」将与 2 窗标星项一并导出。");
        }
        else
        {
            starredCandidateIds.Remove(row.Id);
            starredCandidateSnapshots.Remove(row.Id);
            TellTable($"已取消标星变化候选「{row.DisplayName}」。");
        }
        if (CandidateGrid.ItemsSource is IReadOnlyList<CandidateView> current)
            UpdateCandidateRows(current);
        e.Handled = true;
    }

    void UpdateCandidateRows(IReadOnlyList<CandidateView> views)
    {
        int curPid = scanner?.Memory.ProcessId ?? numericTrainer?.Memory.ProcessId ?? 0;
        if (curPid != 0 && starredCandidatePid != 0 && starredCandidatePid != curPid)
        {
            starredCandidateIds.Clear();
            starredCandidateSnapshots.Clear();
            starredCandidatePid = curPid;
        }
        var previous = CandidateGrid.ItemsSource as IReadOnlyList<CandidateView> ?? [];
        var decorated = views.Select(v =>
        {
            bool starred = starredCandidateIds.Contains(v.Id);
            var updated = v.IsStarred == starred ? v : v with { IsStarred = starred };
            if (starred) starredCandidateSnapshots[updated.Id] = updated;
            return updated;
        }).ToArray();
        var ordered = RetainCandidateOrder(previous, decorated);
        if (previous.Count == ordered.Count && previous.Zip(ordered, SameVisibleRow).All(equal => equal)
            && CandidateGrid.ItemsSource != null) return;

        var selected = CandidateGrid.SelectedItems.Cast<CandidateView>().Select(row => row.Id).ToArray();
        var primary = selectedId == null ? null : ordered.FirstOrDefault(row => HasCandidateType(row, selectedId));
        var scroll = CandidateGrid.Template?.FindName("DG_ScrollViewer", CandidateGrid) as ScrollViewer;
        double top = scroll?.VerticalOffset ?? 0;
        double left = scroll?.HorizontalOffset ?? 0;
        refreshing = true;
        try
        {
            CandidateGrid.ItemsSource = ordered;
            if (ordered.Count > 0) RevealUnsatisfiedButtonsAfterReadout(isEngineReadout: false);
            CandidateGrid.SelectedItem = primary;
            foreach (string id in selected)
                if (ordered.FirstOrDefault(row => HasCandidateType(row, id)) is { } row && !CandidateGrid.SelectedItems.Contains(row))
                    CandidateGrid.SelectedItems.Add(row);
            if (CandidateGrid.SelectedItem is CandidateView current)
            {
                selectedId = current.Id;
                RefreshCandidateTypes(current);
            }
            else ClearCandidateDetails();
            if (scroll != null)
            {
                scroll.ScrollToVerticalOffset(top);
                scroll.ScrollToHorizontalOffset(left);
            }
        }
        finally { refreshing = false; }
    }

    void RefreshCandidateTypes(CandidateView row)
    {
        if (row.Types?.Count == 1) chosenTypeId = row.Id;
        if (TypeChoice.ItemsSource is not IReadOnlyList<CandidateType> prior || !prior.SequenceEqual(row.Types ?? []))
            TypeChoice.ItemsSource = row.Types;
        TypeChoice.SelectedItem = (TypeChoice.ItemsSource as IReadOnlyList<CandidateType>)?.FirstOrDefault(type => type.Id == chosenTypeId);
        if (TypeChoice.SelectedItem == null) chosenTypeId = null;
    }

    void ClearCandidateDetails()
    {
        selectedId = chosenTypeId = null;
        TypeChoice.ItemsSource = null;
        NameValue.Clear();
        WriteValue.Clear();
        DetailText.Text = "选择候选后可核对其读数和存储类型。";
        ClearNeighborhoodUi();
    }

    void ResetNumericCandidateDisplay()
    {
        refreshing = true;
        try
        {
            pressedCandidate = null;
            pressedCandidateOwner = null;
            if (CandidateGrid.ItemsSource != null) CandidateGrid.ItemsSource = null;
            ClearCandidateDetails();
        }
        finally { refreshing = false; }
    }

    void CandidateGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1) return;
        pressedCandidate = CandidateRowFrom(e.OriginalSource)?.Id;
        pressedCandidateOwner = scanner;
    }

    CandidateView? CandidateRowFrom(object source) => source is DependencyObject node
        && ItemsControl.ContainerFromElement(CandidateGrid, node) is DataGridRow { Item: CandidateView view } ? view : null;

    CheatL.Assistant.LocalCandidateDisambiguator? candidateDisambiguator;
    bool candidateDisambiguating;

    async void DisambiguateCandidates_Click(object sender, RoutedEventArgs e)
    {
        if (closing || candidateDisambiguating) return;
        var selected = CandidateGrid.SelectedItems.OfType<CandidateView>().Take(5).ToArray();
        if (selected.Length < 2 && CandidateGrid.ItemsSource is IEnumerable<CandidateView> allRows)
            selected = allRows.Take(5).ToArray();
        if (selected.Length < 2)
        {
            Tell("请先扫描出至少 2 项变化候选（或按 Ctrl 多选 2～5 项），再点击「AI 区分候选」。");
            return;
        }

        static string CleanLine(string? text, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(text)) return "无";
            string s = new string(text.Where(c => !char.IsControl(c)).Take(maxLen).ToArray()).Trim();
            return s.Length == 0 ? "无" : s;
        }

        var items = new List<CheatL.Assistant.CandidateDisambiguationCandidate>(selected.Length);
        for (int i = 0; i < selected.Length; i++)
        {
            var row = selected[i];
            string id = $"C{i + 1}";
            string label = CleanLine($"{row.DisplayName} ({row.Current})", 120);
            var obs = new List<string>
            {
                CleanLine($"最近变化：{row.LastChange}；当前值：{row.Current}；1秒前：{row.OneSecond}；3秒前：{row.ThreeSeconds}", 480),
                CleanLine($"存储类型与状态：{row.Storage} · {row.State}", 480)
            };
            if (!string.IsNullOrWhiteSpace(row.Evidence))
                obs.Add(CleanLine($"观察依据：{row.Evidence}", 480));
            items.Add(new(id, label, obs));
        }

        var owner = scanner;
        (int ProcessId, long StartTicks)? ownerKey = owner is null ? null : (owner.Memory.ProcessId, owner.Memory.StartTicks);
        bool IsSameTarget() => !closing
            && ReferenceEquals(scanner, owner)
            && (owner is null || (owner.Memory.IsAlive && (owner.Memory.ProcessId, owner.Memory.StartTicks) == ownerKey));

        string goal = CleanLine($"核对当前 {selected.Length} 项变化候选中最值得优先验证的真实源头数值（只读，不自动写入）。", 400);
        candidateDisambiguating = true;
        if (DisambiguateCandidatesButton != null) DisambiguateCandidatesButton.IsEnabled = false;
        CandidateEditDetails.IsExpanded = true;
        DetailText.Text = "正在只读核对候选变化趋势（优先本机模型，未开启则自动使用零显存离线规则）…";
        try
        {
            candidateDisambiguator ??= new CheatL.Assistant.LocalCandidateDisambiguator();
            var result = await candidateDisambiguator.DisambiguateAsync(goal, items);
            if (!IsSameTarget()) return;
            DetailText.Text = result.SummaryText;
            Tell(result.UsedLocalModel
                ? $"已完成本机 AI 候选区分（{result.SourceTag}），结果已显示在候选详情栏。"
                : "本机模型未常驻，已使用零显存离线规则给出核对顺序（见候选详情栏）。");
        }
        catch (Exception ex)
        {
            if (IsSameTarget()) DetailText.Text = "候选区分失败：" + ex.Message;
        }
        finally
        {
            candidateDisambiguating = false;
            if (!closing && DisambiguateCandidatesButton != null) DisambiguateCandidatesButton.IsEnabled = true;
        }
    }

    static string ScanByteCount(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024.0 * 1024 * 1024):F2} GiB"
        : bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):F1} MiB" : $"{bytes / 1024.0:F1} KiB";

    void RenderNumericProgress(ScanStats stats, ExactScanProgress? progress)
    {
        if (StopScanButton != null)
        {
            bool showStop = (scanner?.ExactState.Searching ?? false) || page2ManualScanActive || IsNativeBlueprintPassActive();
            StopScanButton.Visibility = showStop ? Visibility.Visible : Visibility.Collapsed;
        }
        if (IsNativeBlueprintPassActive() && !string.IsNullOrWhiteSpace(nativeBlueprintStageText))
        {
            NumericActivityBar.Visibility = Visibility.Visible;
            NumericActivityBar.IsIndeterminate = false;
            NumericActivityBar.Value = nativeBlueprintStagePercent;
            NumericActivityText.Text = nativeBlueprintStageText;
            if (NumericDiscoveryPercent != null)
            {
                NumericDiscoveryPercent.Text = $"{nativeBlueprintStagePercent:0}%";
                NumericDiscoveryPercent.Visibility = Visibility.Visible;
            }
            return;
        }
        if (page2ManualScanActive)
            return;
        NumericActivityBar.Visibility = stats.Searching ? Visibility.Visible : Visibility.Collapsed;
        NumericActivityBar.IsIndeterminate = NumericActivityBar.Visibility == Visibility.Visible && progress?.TotalBytes is not > 0;
        if (NumericDiscoveryPercent != null)
        {
            NumericDiscoveryPercent.Visibility = Visibility.Collapsed;
            NumericDiscoveryPercent.Text = "";
        }
        if (progress is not { } sample)
        {
            NumericActivityBar.Value = 0;
            NumericActivityText.Text = $"通用变化观察 · {stats.Status}";
            return;
        }
        string scanned = ScanByteCount(sample.ScannedBytes);
        string range = sample.TotalBytes is long total ? $" / {ScanByteCount(total)}" : "";
        string rate = sample.BytesPerSecond > 0 ? $" · {ScanByteCount((long)sample.BytesPerSecond)}/秒" : "";
        string remaining = sample.EstimatedRemaining is TimeSpan eta ? $" · 约剩 {Math.Ceiling(eta.TotalSeconds):F0} 秒" : "";
        NumericActivityText.Text = stats.Searching
            ? $"扫描 {scanned}{range} · 已用 {sample.Elapsed.TotalSeconds:F1} 秒{rate}{remaining}"
            : $"{stats.Status} · 已检查 {scanned}{range} · 耗时 {sample.Elapsed.TotalSeconds:F1} 秒{rate}";
        NumericActivityBar.Value = sample.TotalBytes is > 0 ? Math.Clamp(sample.ScannedBytes * 100d / sample.TotalBytes.Value, 0, 100) : 0;
    }
}
