// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    bool namedLocateBusy;
    string namedLocateActiveLabel = "";
    IReadOnlyList<(ulong Address, NumberKind Kind)> namedLocateNativeCandidates = [];
    readonly List<string> namedLocatePromotedIds = [];

    void ResetNamedLocateSession(bool clearUi = true)
    {
        namedLocateNativeCandidates = [];
        namedLocateActiveLabel = "";
        namedLocatePromotedIds.Clear();
        if (clearUi)
            trainer?.SetQuickNamedLocateState(visible: false, busy: false, canNarrow: false, hasResult: false, status: null, resetUserPin: true);
    }

    void HandleQuickNamedLocateClear()
    {
        namedLocateNativeCandidates = [];
        namedLocateActiveLabel = "";
        trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: false, hasResult: false, status: null);
    }

    internal async Task<EngineSnapshot?> RequestTargetedEngineHintAsync(string rawHint, int timeoutMs = 9000)
    {
        if (closing || engineLoop == null || engineLoop.IsCompleted || engineClient == null || string.IsNullOrWhiteSpace(rawHint))
            return null;
        pendingTargetValueHintTcs?.TrySetResult(null);
        var tcs = new TaskCompletionSource<EngineSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingTargetValueHintTcs = tcs;
        pendingTargetValueHint = rawHint.Trim();
        engineSleepWakeTcs?.TrySetResult(true);

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        if (ReferenceEquals(completed, tcs.Task))
            return await tcs.Task;
        if (ReferenceEquals(pendingTargetValueHintTcs, tcs))
        {
            pendingTargetValueHintTcs = null;
            pendingTargetValueHint = null;
        }
        return engineSnapshot;
    }

    async Task HandleQuickNamedLocateSearchAsync(string rawInput)
    {
        if (closing || namedLocateBusy || trainerOffline) return;
        var active = scanner;
        if (active == null || !active.Memory.IsAlive)
        {
            trainer?.SetQuickNamedLocateState(visible: true, status: PanelLanguage.Current["RouteGuide.Changed"]);
            return;
        }

        var queries = NamedValueLocate.Parse(rawInput);
        if (queries.Count == 0)
        {
            string bare = (rawInput ?? "").Trim();
            if (bare.Length > 0 && engineSnapshot is { Complete: true, Players.Count: > 0 } bareSnap && numericTrainer == null)
            {
                string lang = PanelLanguage.Current.Code;
                var names = NamesForTrainer(bareSnap);
                Func<EngineAttribute, string?> itemTitleResolver = f => TrainerWindow.LocalizedInventoryItemTitle(f, lang, id => names.Resolve(id));
                var bareHits = NamedValueLocate.RankLiveByNameOnly(bareSnap, bare, lang, maxResults: 4, itemTitleResolver: itemTitleResolver);
                if (bareHits.Count > 0)
                {
                    ApplyManagedNamedLocateHits([bareHits[0]], fromDeepProbe: false);
                    return;
                }
                string notFoundMsg = $"当前活体属性与已持有道具中未找到「{bare}」（未持有道具在游戏内获取 1 件后自动出现；或输入「{bare} 数值」深搜）。";
                trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: false, hasResult: false, status: notFoundMsg);
                trainer?.Say(notFoundMsg);
                return;
            }
            trainer?.SetQuickNamedLocateState(visible: true, status: PanelLanguage.Current["Trainer.NamedLocateHint"]);
            return;
        }

        namedLocateBusy = true;
        namedLocateNativeCandidates = [];
        namedLocateActiveLabel = queries[0].Label;
        trainer?.SetQuickNamedLocateState(visible: true, busy: true, status: PanelLanguage.Current["Trainer.NamedLocateSearching"]);
        try
        {
            bool hasManagedEngine = engineSnapshot is { Complete: true, Players.Count: > 0 } && numericTrainer == null;
            if (hasManagedEngine && engineSnapshot is { } liveSnap)
            {
                // Stage 1: Instant full-pool live match (attributes + inventory, <10 ms, preserves managed engine).
                var stage1 = await ResolveManagedNamedQueriesAsync(liveSnap, queries);
                if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;

                if (stage1.Hits.Count > 0 && stage1.MissingQueries.Count == 0)
                {
                    ApplyManagedNamedLocateHits(stage1.Hits, fromDeepProbe: false);
                    return;
                }

                // Stage 2: Managed deep value probe — bypasses quota caps with full object/table guards.
                if (engineLoop is { IsCompleted: false } && engineClient != null)
                {
                    string missingHint = stage1.MissingQueries.Count > 0
                        ? string.Join(" ", stage1.MissingQueries.Select(q => $"{q.Label}={q.RawValueText}"))
                        : rawInput;
                    trainer?.SetQuickNamedLocateState(visible: true, busy: true,
                        status: PanelLanguage.Message("Trainer.NamedLocateDeepProbing", string.Join("、", queries.Select(q => q.Label))));
                    var refreshedSnap = await RequestTargetedEngineHintAsync(missingHint, timeoutMs: 9000);
                    if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;

                    if (refreshedSnap is { Complete: true, Players.Count: > 0 })
                    {
                        var stage2 = await ResolveManagedNamedQueriesAsync(refreshedSnap, queries);
                        if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
                        if (stage2.Hits.Count > 0)
                        {
                            ApplyManagedNamedLocateHits(stage2.Hits, fromDeepProbe: true, missingLabels: stage2.MissingQueries.Select(q => q.Label).ToArray());
                            return;
                        }
                    }
                }
                else if (stage1.Hits.Count > 0)
                {
                    ApplyManagedNamedLocateHits(stage1.Hits, fromDeepProbe: false, missingLabels: stage1.MissingQueries.Select(q => q.Label).ToArray());
                    return;
                }
            }

            // Stage 3: Native C++ / Unreflected fallback.
            if (queries.Count >= 2)
            {
                await RunNativeMultiPairNamedLocateAsync(active, queries);
            }
            else
            {
                await RunNativeSinglePairNamedLocateAsync(active, queries[0]);
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException)
        {
            trainer?.SetQuickNamedLocateState(visible: true, busy: false, status: ex.Message);
            trainer?.Say(ex.Message);
        }
        finally
        {
            namedLocateBusy = false;
        }
    }

    async Task<(List<NamedValueMatch> Hits, List<NamedValueQueryItem> MissingQueries)> ResolveManagedNamedQueriesAsync(
        EngineSnapshot snapshot, IReadOnlyList<NamedValueQueryItem> queries)
    {
        string lang = PanelLanguage.Current.Code;
        var chosen = new List<NamedValueMatch>();
        var missing = new List<NamedValueQueryItem>();
        var seenFields = new HashSet<string>(StringComparer.Ordinal);

        var names = NamesForTrainer(snapshot);
        Func<EngineAttribute, string?> itemTitleResolver = f => TrainerWindow.LocalizedInventoryItemTitle(f, lang, id => names.Resolve(id));

        foreach (var q in queries)
        {
            var ranked = NamedValueLocate.RankLiveCandidates(snapshot, q, lang, maxResults: 8, itemTitleResolver: itemTitleResolver);
            if (ranked.Count == 0)
            {
                missing.Add(q);
                continue;
            }

            NamedValueMatch winner = ranked[0];
            // If local 3B/7B AI is already resident AND top 2 candidates are close/ambiguous, ask AI for a fast 2.5s tie-break.
            if (ranked.Count >= 2 && (ranked[0].TotalScore - ranked[1].TotalScore) <= 18
                && selectedAiTier != LocalAiTier.ZeroModelT0 && localModelStatus == LocalModelStatus.ResidentReady)
            {
                var aiWinner = await TryDisambiguateNamedLocateWithLocalAiAsync(q, ranked);
                if (aiWinner != null) winner = aiWinner;
            }

            if (seenFields.Add($"{winner.Player.Identity}|{winner.Field.Name}"))
                chosen.Add(winner);

            // If there is a close runner-up with strong score (and single query), also pin #2 so user can compare in one glance.
            if (queries.Count == 1 && ranked.Count >= 2
                && !winner.IsInventoryItem
                && ranked[0].TotalScore - ranked[1].TotalScore <= 12
                && ranked[1].TotalScore >= 120
                && !ranked[1].IsInventoryItem
                && seenFields.Add($"{ranked[1].Player.Identity}|{ranked[1].Field.Name}"))
            {
                chosen.Add(ranked[1]);
            }
        }
        return (chosen, missing);
    }

    async Task<NamedValueMatch?> TryDisambiguateNamedLocateWithLocalAiAsync(
        NamedValueQueryItem query, IReadOnlyList<NamedValueMatch> candidates)
    {
        try
        {
            var inv = await localModelEndpoint.ProbeInventoryAsync();
            if (!inv.Online) return null;
            var (_, tag) = LocalOllamaRuntime.ResolveInstalledModel(selectedAiTier, inv.ResidentTags, allowSafeDowngrade: true);
            if (string.IsNullOrEmpty(tag)) return null;

            var items = candidates.Take(6).Select((c, idx) => new
            {
                i = idx,
                field = c.Field.SourceName.Length > 0 ? c.Field.SourceName : c.Field.Name,
                val = c.Field.Value,
                topo = c.Field.Structure?.Topology ?? "",
                scale = c.ScaleHint
            }).ToArray();

            string userJson = JsonSerializer.Serialize(new { want = query.Label, hud = query.RawValueText, candidates = items });
            var payload = new
            {
                model = tag,
                stream = false,
                format = "json",
                options = new { temperature = 0.0, num_predict = 48 },
                messages = new[]
                {
                    new { role = "system", content = "你是单机游戏内存字段消歧助手。根据玩家提供的画面属性名(want)与画面值(hud)，从 candidates 数组中选出最可能对应的真实可写字段索引。仅输出合法JSON：{\"index\":0}。" },
                    new { role = "user", content = userJson }
                }
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2600));
            using var gate = await LocalOllamaRuntime.AcquireChatSlotAsync(useGlobalGate: false, cts.Token);
            using var http = new HttpClient { BaseAddress = LocalOllamaRuntime.ActiveEndpoint, Timeout = TimeSpan.FromMilliseconds(2500) };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync("api/chat", content, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("message", out var msgEl)
                || !msgEl.TryGetProperty("content", out var contentEl))
                return null;
            using var inner = JsonDocument.Parse(contentEl.GetString() ?? "{}");
            if (inner.RootElement.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out int chosenIdx)
                && chosenIdx >= 0 && chosenIdx < Math.Min(candidates.Count, 6))
            {
                return candidates[chosenIdx];
            }
        }
        catch { }
        return null;
    }

    void ApplyManagedNamedLocateHits(IReadOnlyList<NamedValueMatch> hits, bool fromDeepProbe, string[]? missingLabels = null)
    {
        var invHits = hits.Where(static h => h.IsInventoryItem).ToArray();
        var attrHits = hits.Where(static h => !h.IsInventoryItem).ToArray();

        if (attrHits.Length == 0 && invHits.Length > 0)
        {
            var topInv = invHits[0];
            string lang = PanelLanguage.Current.Code;
            string? resolved = engineSnapshot is { } snapNow
                ? TrainerWindow.LocalizedInventoryItemTitle(topInv.Field, lang, id => NamesForTrainer(snapNow).Resolve(id))
                : null;
            string searchName = !string.IsNullOrWhiteSpace(resolved) ? resolved
                : (!string.IsNullOrWhiteSpace(topInv.Field.Label) ? topInv.Field.Label : topInv.Query.Label);
            bool isZeroHit = double.TryParse(topInv.Field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double hitVal) && hitVal == 0d;
            trainer?.FocusNamedLocateInventory(searchName, ensureZeroVisible: isZeroHit);
            string invMsg = $"✓ 已在「道具」页定位「{searchName}」（实读 {topInv.Field.Value} · {topInv.MatchReason}），可直接改数点应用。";
            trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: false, hasResult: true, status: invMsg);
            trainer?.Say(invMsg);
            Tell(invMsg);
            return;
        }

        // If the primary attribute belongs to a different managed object than currently displayed, switch object cleanly.
        var primary = attrHits[0];
        if (!string.IsNullOrWhiteSpace(primary.Player.Identity)
            && !string.Equals(displayedIdentity, primary.Player.Identity, StringComparison.Ordinal)
            && engineSnapshot is { Players.Count: > 1 })
        {
            requestedObjectIdentity = primary.Player.Identity;
            manualEngineObject = (primary.Player.Identity, EngineObjectFilter.Text);
            RefreshTrainer(autoOpen: false);
        }

        var pinTargets = attrHits
            .Select(h => (h.Field.Name, (string?)h.Query.Label))
            .ToArray();
        int pinned = trainer?.PinAndFocusNamedLocateFields(pinTargets, clearSearch: true) ?? 0;

        string summaryItems = string.Join("；", attrHits.Take(3).Select(h =>
            $"「{h.Query.Label}」(实读 {h.Field.Value} · {h.MatchReason})"));
        string prefix = fromDeepProbe ? "✓ 深扫穿透限额并置顶" : "✓ 已定向定位并置顶";
        string missNote = missingLabels is { Length: > 0 } ? $" · 未命中：{string.Join("、", missingLabels)}" : "";
        string scaleWarn = attrHits.Any(static h => h.ScaleHint.Contains("定点", StringComparison.Ordinal))
            ? "（注意：该值按放大倍数存储，修改时请按实读倍率输入）"
            : attrHits.Any(static h => h.ScaleHint.Contains("归一化", StringComparison.Ordinal))
                ? "（注意：该值按 0~1 小数存储，如 1.0 表示 100%）"
                : "";
        string status = pinned > 0
            ? $"{prefix} {summaryItems}{scaleWarn}{missNote}"
            : $"{prefix} {summaryItems}（请切到「属性」页查看）{missNote}";

        trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: false, hasResult: true, status: status);
        trainer?.Say(status);
        Tell(status);
    }

    async Task RunNativeMultiPairNamedLocateAsync(Scanner active, IReadOnlyList<NamedValueQueryItem> queries)
    {
        string cleanValues = string.Join(" ", queries.Select(static q => q.Value.ToString(CultureInfo.InvariantCulture)));
        string[] labels = queries.Select(static q => q.Label).ToArray();
        var result = await Task.Run(() => active.ScanGroupedValues(cleanValues, windowBytes: 256, scope: scope, pruneDominantNoise: true));
        if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;

        if (result.Matches.Count == 0)
        {
            string missMsg = $"未在原生内存中发现同结构体组合「{string.Join(" / ", labels)}」；若它们分散在不同对象里，请一次只输入 1 项「名称=数值」并用变值再筛。";
            trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: false, hasResult: false, status: missMsg);
            trainer?.Say(missMsg);
            return;
        }

        await EnsureConfirmedTrackingReadyAsync(active);
        if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;

        var cluster = result.Matches[0];
        int promoted = 0;
        int mirrorCount = cluster.MirrorBaseAddresses?.Count ?? 0;
        for (int i = 0; i < cluster.Slots.Count; i++)
        {
            var slot = cluster.Slots[i];
            string label = i < labels.Length && !string.IsNullOrWhiteSpace(labels[i]) ? labels[i] : $"定向定位 #{i + 1}";
            ulong[]? slotMirrors = cluster.MirrorBaseAddresses is { Count: > 0 } mirrors
                ? mirrors.Select(mb => unchecked((ulong)((long)mb + slot.RelativeOffsetBytes))).ToArray()
                : null;
            string evidence = $"定向名称+数值结构体直查（偏移 {slot.RelativeOffset} · {slot.Kind}{(mirrorCount > 0 ? $" · {mirrorCount + 1} 处同步镜像" : "")}）。";
            try
            {
                string id = active.PromoteAdaptiveField(slot.Address, slot.Kind, label, evidence, mirrorAddresses: slotMirrors);
                if (!namedLocatePromotedIds.Contains(id)) namedLocatePromotedIds.Add(id);
                promoted++;
            }
            catch (InvalidOperationException) { }
        }

        trainer?.ShowItems(false);
        RefreshNumericTrainer(active, autoOpen: false);
        string msg = $"✓ 已在原生内存定位同组 {promoted} 项「{string.Join(" / ", labels)}」，已加入下方列表并命名，可直接修改或锁定。";
        trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: false, hasResult: true, status: msg);
        trainer?.Say(msg);
        Tell(msg);
    }

    async Task RunNativeSinglePairNamedLocateAsync(Scanner active, NamedValueQueryItem query)
    {
        string targetText = query.IsPercent
            ? (query.Value / 100.0).ToString("0.####", CultureInfo.InvariantCulture)
            : query.Value.ToString(CultureInfo.InvariantCulture);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var scanRes = await Task.Run(() => NativeGroupedScanner.ScanExact(
            active.Memory, targetText, forcedKind: null, maxHits: 4096, scope: scope, cancellation: cts.Token), cts.Token);
        if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;

        if (scanRes.Hits.Count == 0 && query.IsPercent)
        {
            string rawPct = query.Value.ToString(CultureInfo.InvariantCulture);
            scanRes = await Task.Run(() => NativeGroupedScanner.ScanExact(
                active.Memory, rawPct, forcedKind: null, maxHits: 4096, scope: scope, cancellation: cts.Token), cts.Token);
            if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;
        }

        if (scanRes.Hits.Count == 0)
        {
            string noneMsg = $"未在原生内存中找到「{query.Label}={query.RawValueText}」（可能采用加密或放大存储）；请确认画面数值或改用第 2 页「未知初值 / 变大变小」扫描。";
            trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: false, hasResult: false, status: noneMsg);
            trainer?.Say(noneMsg);
            return;
        }

        namedLocateActiveLabel = query.Label;
        namedLocateNativeCandidates = scanRes.Hits.Select(static h => (h.Address, h.Kind)).ToArray();

        if (scanRes.Hits.Count <= 6)
        {
            await PromoteNativeNamedLocateHitsAsync(active, query.Label, scanRes.Hits);
        }
        else
        {
            string narrowMsg = $"原生内存命中 {scanRes.Hits.Count}{(scanRes.Truncated ? "+" : "")} 处「{query.Label}={query.RawValueText}」：请回游戏让它变化一次，在框里输入变化后的新数值，再点「变值再筛」。";
            trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: true, hasResult: false, status: narrowMsg);
            trainer?.Say(narrowMsg);
        }
    }

    async Task HandleQuickNamedLocateNarrowAsync(string rawInput)
    {
        if (closing || namedLocateBusy || trainerOffline) return;
        var active = scanner;
        if (active == null || !active.Memory.IsAlive)
        {
            trainer?.SetQuickNamedLocateState(visible: true, status: PanelLanguage.Current["RouteGuide.Changed"]);
            return;
        }
        if (namedLocateNativeCandidates.Count == 0)
        {
            await HandleQuickNamedLocateSearchAsync(rawInput);
            return;
        }

        // Accept either bare new number ("19") or "名称=19"
        string trimmed = (rawInput ?? "").Trim();
        string newValText = "";
        var parsedPairs = NamedValueLocate.Parse(trimmed);
        if (parsedPairs.Count > 0)
        {
            if (string.IsNullOrWhiteSpace(namedLocateActiveLabel))
                namedLocateActiveLabel = parsedPairs[0].Label;
            newValText = parsedPairs[0].IsPercent
                ? (parsedPairs[0].Value / 100.0).ToString("0.####", CultureInfo.InvariantCulture)
                : parsedPairs[0].Value.ToString(CultureInfo.InvariantCulture);
        }
        else if (NamedValueLocate.TryParseNumericToken(trimmed, out double val, out bool isPct, out _))
        {
            newValText = isPct
                ? (val / 100.0).ToString("0.####", CultureInfo.InvariantCulture)
                : val.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: true,
                status: "请输入变化后的新数值（例如 18 或 生命=18），再点「变值再筛」。");
            return;
        }

        namedLocateBusy = true;
        trainer?.SetQuickNamedLocateState(visible: true, busy: true, canNarrow: true,
            status: PanelLanguage.Current["Trainer.NamedLocateNarrowing"]);
        try
        {
            var prior = namedLocateNativeCandidates;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var narrowed = await Task.Run(() => NativeGroupedScanner.NarrowExact(
                active.Memory, prior, newValText, maxHits: 4096, cancellation: cts.Token), cts.Token);
            if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;

            if (narrowed.Hits.Count == 0)
            {
                string keepMsg = $"按新值 {newValText} 缩窄后为 0 项（保留上轮 {prior.Count} 处候选，可核对数值后重试或点「清空」重新查）。";
                trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: true, hasResult: false, status: keepMsg);
                trainer?.Say(keepMsg);
                return;
            }

            namedLocateNativeCandidates = narrowed.Hits.Select(static h => (h.Address, h.Kind)).ToArray();
            if (narrowed.Hits.Count <= 6)
            {
                await PromoteNativeNamedLocateHitsAsync(active, namedLocateActiveLabel, narrowed.Hits);
            }
            else
            {
                string nextMsg = $"已缩窄至 {narrowed.Hits.Count} 处「{namedLocateActiveLabel}={newValText}」：再变化一次输入新值点「变值再筛」即可收敛！";
                trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: true, hasResult: false, status: nextMsg);
                trainer?.Say(nextMsg);
            }
        }
        finally
        {
            namedLocateBusy = false;
        }
    }

    async Task PromoteNativeNamedLocateHitsAsync(Scanner active, string label, IReadOnlyList<ExactScanHit> hits)
    {
        await EnsureConfirmedTrackingReadyAsync(active);
        if (closing || !ReferenceEquals(scanner, active) || !active.Memory.IsAlive) return;

        string cleanLabel = string.IsNullOrWhiteSpace(label) ? "定向定位" : label.Trim();
        int promoted = 0;
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            string rowLabel = hits.Count == 1 ? cleanLabel : $"{cleanLabel} #{i + 1}";
            string evidence = $"定向名称+数值直查命中（{h.Kind} · 实读 {h.Value}），可直接修改、锁定或双击重命名。";
            try
            {
                string id = active.PromoteAdaptiveField(h.Address, h.Kind, rowLabel, evidence);
                if (!namedLocatePromotedIds.Contains(id)) namedLocatePromotedIds.Add(id);
                promoted++;
            }
            catch (InvalidOperationException) { }
        }
        trainer?.ShowItems(false);
        RefreshNumericTrainer(active, autoOpen: false);
        bool keepNarrow = hits.Count > 1;
        string msg = hits.Count == 1
            ? $"✓ 已精准锁定「{cleanLabel}」（{hits[0].Kind} · 实读 {hits[0].Value}），已置入下方列表可直接修改或锁定！"
            : $"✓ 已收敛至 {promoted} 项「{cleanLabel}」并置入下方列表；若想继续筛到唯一项，可变化后点「变值再筛」。";
        trainer?.SetQuickNamedLocateState(visible: true, busy: false, canNarrow: keepNarrow, hasResult: true, status: msg);
        trainer?.Say(msg);
        Tell(msg);
    }
}
