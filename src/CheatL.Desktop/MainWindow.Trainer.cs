using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using CheatL.Core;

namespace CheatL.Desktop;
public partial class MainWindow
{
    TrainerWindow? trainer;
    EngineWriteRequest? trainerLockIntent;
    // Retain only the pending UI intent while an enable request is in flight.
    // It is not an active lock and never authorizes a write on its own.
    EngineWriteRequest? trainerAwaitingLock;
    string trainerAutoSession = "";
    bool trainerOffline;
    bool trainerStartupDismissed;
    (int Pid, long StartTicks)? trainerRunBaselineScope;
    int trainerPeakLiveFieldCount;
    HashSet<string> trainerPeakCoreFields = new(StringComparer.Ordinal);
    string trainerLastAutoRunSummary = "";
    bool trainerShowedNewRunHint;
    EventHandler? trainerViewRendering;
    EngineSnapshot? trainerViewSample;
    long? trainerStartupStarted;
    EngineSnapshot? trainerStartupSample;
    string? trainerStartupOwner;
    (string Name, string Type, bool CanApply, bool CanLock, bool CanConfirm)[] trainerStartupFields = [];
    static readonly TimeSpan TrainerStartupLimit = TimeSpan.FromSeconds(10);

    void BeginTrainerStartup()
    {
        CancelFirstTrainerViewCapture();
        engineDiagnostics.ResetTrainerView();
        trainerStartupStarted = Stopwatch.GetTimestamp();
        trainerStartupDismissed = false;
        trainerStartupSample = null;
        trainerStartupOwner = null;
        trainerStartupFields = [];
        TrainerStartupBar.Visibility = Visibility.Visible;
        TrainerStartupBar.IsIndeterminate = true;
        trainer?.SetStartupLoading(true);
    }

    void EndTrainerStartup()
    {
        if (trainerStartupStarted == null) return;
        trainerStartupStarted = null;
        trainerStartupSample = null;
        trainerStartupOwner = null;
        trainerStartupFields = [];
        TrainerStartupBar.IsIndeterminate = false;
        TrainerStartupBar.Visibility = Visibility.Collapsed;
    }

    static bool DiscoveryReady(EngineSnapshot snapshot) =>
        snapshot.Discovery is null or { Targeted: true } or { CompletedSweeps: > 0 };

    bool WaitForTrainerStartup(EngineSnapshot? sample, EnginePlayer? player, bool operationsBusy)
    {
        if (trainerStartupStarted is not { } started) return false;
        if (operationsBusy || sample?.WatchOnly == true)
        {
            trainerStartupSample = null;
            return true;
        }
        if (Stopwatch.GetElapsedTime(started) >= TrainerStartupLimit)
        {
            EndTrainerStartup();
            return false;
        }
        if (sample is not { Complete: true } || player == null || (trainer == null && !DiscoveryReady(sample)))
        {
            trainerStartupSample = null;
            return true;
        }
        // Layout, readings and binding payloads can vary during startup. Settle
        // the visible fields and capabilities without waiting for values to stop changing.
        if (ReferenceEquals(sample, trainerStartupSample) && player.Identity == trainerStartupOwner) return true;
        var visible = player.Fields.Where(field => TrainerCatalog.CanShowInQuickPanel(sample, field))
            .Select(field => (field.Name, field.Type, TrainerCatalog.CanApply(sample, field),
                TrainerCatalog.CanLock(sample, field), field.CanConfirmEffect))
            .OrderBy(field => field.Name, StringComparer.Ordinal).ThenBy(field => field.Type, StringComparer.Ordinal)
            .ToArray();
        bool settled = visible.Length > 0 && trainerStartupSample is { } previous
            && previous.ProcessId == sample.ProcessId && previous.StartTicks == sample.StartTicks
            && player.Identity == trainerStartupOwner && visible.SequenceEqual(trainerStartupFields);
        if (settled) EndTrainerStartup();
        else
        {
            trainerStartupSample = sample;
            trainerStartupOwner = player.Identity;
            trainerStartupFields = visible;
        }
        return !settled;
    }
    void Trainer_Click(object sender, RoutedEventArgs e) => OpenTrainer();
    GameLocalizationResolver ActiveGameLocalization(string? lang = null)
    {
        string targetLang = lang ?? PanelLanguage.Current.Code;
        string? exePath = scanner?.Memory.ExecutablePath;
        if (!string.IsNullOrWhiteSpace(exePath))
            return GameLocalizationResolver.ForExecutable(exePath, targetLang);
        string? dir = SaveEditor?.DataTableDirectory?.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(dir) && System.IO.Directory.Exists(dir))
            return GameLocalizationResolver.ForInstallDirectory(dir, targetLang);
        return GameLocalizationResolver.Empty;
    }

    DiscoveryGapDiagnostics.Result DescribeGap(EngineSnapshot? source, string? concept) =>
        DiscoveryGapDiagnostics.Describe(source, saveDocument is { IsEncryptedReadOnly: false } && saveEditableCount > 0,
            SaveEditor?.SaveCandidates?.Items.Count > 0, concept, RuntimePriorGuide.Default);

    void OpenGapCard(DiscoveryGapDiagnostics.Card card)
    {
        if (closing || card.Action is not ("scan" or "save")) return;
        ModeTabs.SelectedIndex = card.Action == "save" ? 2 : 1;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (card.Action == "save") { SaveEditor.SaveFieldFilter.Focus(); return; }
        // Keep any explicit input intact. Never start a scan on navigation.
        if (string.IsNullOrWhiteSpace(FilterValue.Text))
        {
            ScanCompareChoice.SelectedIndex = 0;
            ExactNumberType.SelectedIndex = card.NumberType == "Int32" ? 1 : 0;
        }
        FilterValue.Focus();
    }

    void OpenTrainer(bool activate = true)
    {
        if (closing) return;
        if (trainer == null)
        {
            trainer = new(TrainerAction, paused => { EnginePaused.IsChecked = paused; RefreshTrainer(); }, trainerOffline,
                openPresets: () => OpenGameConfig(showPresets: true))
                { Owner = this, ShowActivated = activate };
            trainer.ConfigureAttributePresentation(RankTrainerFields, ToggleTrainerFeedback, ExportTrainerFeedback);
            trainer.SetGameItemNameLookup(id => engineSnapshot is { } current
                ? NamesForTrainer(current).Resolve(id) : null);
            trainer.InspectNumericNeighborhoodRequested += field => OpenMainNeighborhoodForField(field, activateMain: true);
            trainer.CodePatchRequested += OpenCodePatchFromTrainer;
            trainer.RestoreCodePatchesRequested += () => _ = RestoreAllCodePatchesAsync();
            trainer.OpenUpdateRequested += () => OpenUpdateDialog(latestUpdateCheck);
            trainer.OpenRemoteControlRequested += OpenRemoteControlDialog;
            if (latestUpdateCheck?.Status == UpdateCheckStatus.UpdateAvailable && latestUpdateCheck.LatestRelease is { } availRel)
            {
                var prefs = trainerOffline ? new UpdatePreferences() : updatePrefsStore.Load();
                if (trainerOffline || UpdatePreferencesStore.ShouldShowBanner(latestUpdateCheck, prefs, DateTimeOffset.UtcNow))
                    trainer.SetUpdateAvailableBadge(availRel.TagName);
            }
            if (!trainerOffline)
            {
                trainer.LayoutKey = () => currentGameFingerprintId;
                trainer.LayoutRoot = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CheatL","PanelLayouts");
            }
            trainer.GapLookup = DescribeGap;
            trainer.GapSelected += OpenGapCard;
            trainer.LightPackRequested += export => TransferLightPack(export, trainer);
            trainer.CanUndoLightPack = CanUndoPackImport;
            trainer.LightPackUndoRequested += UndoPackImport;
            trainer.LoadThirdPartyRequested += OpenThirdPartyImportDialog;
            trainer.ExportMiniTrainerRequested += OpenStandaloneExportDialog;
            trainer.SaveBridgeRequested += JumpToSaveBridge;
            trainer.RouteActionRequested += HandleTrainerRouteAction;
            trainer.QuickGroupedSearchRequested += (raw, fresh) => _ = HandleQuickGroupedSearchAsync(raw, fresh);
            trainer.QuickGroupedNextRequested += HandleQuickGroupedNext;
            trainer.QuickGroupedOcrRequested += () => _ = HandleQuickGroupedOcrAsync();
            trainer.QuickGroupedExpandRequested += HandleQuickGroupedExpand;
            trainer.QuickSmartModeChanged += HandleQuickSmartModeChanged;
            trainer.QuickNamedLocateSearchRequested += raw => _ = HandleQuickNamedLocateSearchAsync(raw);
            trainer.QuickNamedLocateNarrowRequested += raw => _ = HandleQuickNamedLocateNarrowAsync(raw);
            trainer.QuickNamedLocateClearRequested += HandleQuickNamedLocateClear;
            trainer.FieldRenamed += HandleTrainerFieldRenamed;
            trainer.ContinuousScanChanged += SetContinuousScanEnabled;
            trainer.SetContinuousScan(engineContinuousScan);
            trainer.RedetectRequested += () => _ = Guard(StartEngine);
            trainer.SetRedetectAvailable(!trainerOffline);
            trainer.ShowActiveCodePatches(lastCodePatchStatus?.ActivePatches ?? []);
            trainer.SetBuildLabel(BuildLabel.Text);
            trainer.StateChanged += (sender, _) =>
            {
                if (!closing && numericTrainer != null && sender is TrainerWindow panel && ReferenceEquals(panel, trainer))
                {
                    if (panel.WindowState == WindowState.Minimized) AiPanel.ObserveCandidateEvidence();
                    else RefreshTrainer();
                }
            };
            trainer.Closed += (_, _) =>
            {
                CancelFirstTrainerViewCapture();
                ResetTrainerTranslations();
                if (trainerStartupStarted != null) trainerStartupDismissed = true;
                trainer = null;
                trainerSourceView = null;
                AiPanel.ObserveCandidateEvidence();
                readOwnedInventory = false;
                if (pendingItemQuantity != null) { pendingItemQuantity = null; engineWriting = false; }
                CancelTrainerLocks();
            };
            RefreshTrainer();
            if (EngineDiscoveryPanel.Visibility == Visibility.Visible && EngineDiscoveryBar.IsIndeterminate)
                trainer.SetDiscoveryProgress(true, EngineDiscoveryStage.Text, EngineDiscoveryDetail.Text, percent: null, percentText: EngineDiscoveryPercent.Text);
            trainer.GuidanceStatusChanged = OnGuidanceStatus;
            UpdateLocalAiIndicators(localModelStatus, localModelStarting, localModelStopping);
            ShowStatusPanelReadings(CurrentPanelReadings());
            trainer.Show();
            QueueFirstTrainerView();
        }
        else RefreshTrainer();
        if (activate) trainer.Activate();
    }
    void CancelTrainerLocks()
    {
        _ = RestoreAllThirdPartySerializedAsync(clearImportedAfterRestore: false);
        numericTrainer?.Unlock();
        trainerLockIntent = null;
        trainerAwaitingLock = null;
        if (engineLoop?.IsCompleted == false && (engineLockRequested || engineLockActive || engineLockBusy))
        {
            QueueEngineLockStop(new("disable"));
        }
    }
    void RefreshTrainer(bool autoOpen = false)
    {
        if (trainerTranslationScope is { } scope && (engineSnapshot == null || numericTrainer != null
            || scope != (engineSnapshot.ProcessId, engineSnapshot.StartTicks)))
            ResetTrainerTranslations();
        trainer?.SetObjectBack(numericTrainer == null && CanReturnToEngineObject);
        if (numericTrainer is { } connected)
        {
            trainerSourceView = null;
            RefreshNumericTrainer(connected, autoOpen);
            AiPanel.ObserveCandidateEvidence();
            return;
        }
        var player = engineSnapshot?.Players.FirstOrDefault(p => p.Identity == displayedIdentity);
        bool operationsBusy = engineWriting || engineLockBusy;
        bool startupBusy = busy || operationsBusy || pendingWavePreset != null || engineSnapshot?.WavePreset?.Armed == true;
        if (WaitForTrainerStartup(engineSnapshot, player, startupBusy))
        {
            trainer?.SetStartupLoading(true);
            return;
        }
        if (autoOpen && !startupBusy && !trainerStartupDismissed && !trainerOffline && !closing && engineSnapshot is { Complete: true } current
            && player?.Fields.Any(field => TrainerCatalog.CanShowInQuickPanel(current, field)) == true
            && DiscoveryReady(current))
        {
            // Ranking can select another object while the same discovery is running.
            string session = $"engine:{current.ProcessId}:{current.StartTicks}";
            if (session != trainerAutoSession)
            {
                trainerAutoSession = session;
                if (trainer == null)
                {
                    OpenTrainer();
                    return;
                }
            }
        }
        if (trainerLockIntent is {} intent && (engineSnapshot?.StartTicks != intent.StartTicks || player?.Identity != intent.Identity)) trainerLockIntent = null;
        if (trainerAwaitingLock is {} awaiting && (engineSnapshot?.StartTicks != awaiting.StartTicks || player?.Identity != awaiting.Identity)) trainerAwaitingLock = null;
        bool sameProfile=engineSnapshot is {} profileSnapshot && profileToken==$"{profileSnapshot.ProcessId}:{profileSnapshot.StartTicks}";
        var gameplay=TrainerGameplayFor(engineSnapshot,profileToken,gameProfile.Gameplay,profileGameplayConfirmed);
        trainer?.SetGameplay(gameplay,sameProfile && profileGameplayConfirmed
            ? "按本次已确认玩法文本推测；未知或混合玩法回到通用排序。"
            : gameplay != TrainerGameplay.General ? $"当前引擎会话提供玩法线索 · {TrainerCatalog.GameplayLabel(gameplay)}。"
            : "玩法尚未确认；Steam类型标签仅作线索，采用通用排序。");
        var pending = trainerLockIntent ?? trainerAwaitingLock ?? (pendingEngineLock is { Action: "enable" } enable ? enable.Target : null);
        string? pendingField = pending is {} target && target.StartTicks == engineSnapshot?.StartTicks
            && player?.Identity == target.Identity && player.Fields.Any(target.MatchesField) ? target.Field : null;
        if (trainer is { } view)
        {
            if (InlineTrainerView(engineSnapshot, player) is { } inline)
                view.Refresh(inline.Snapshot, AugmentPlayerWithThirdPartyEntries(inline.Player), EnginePaused.IsChecked == true, operationsBusy, pendingField,
                    inline.Historical, inline.Source);
            else
            {
                var augmentedPlayer = AugmentPlayerWithThirdPartyEntries(player);
                view.Refresh(engineSnapshot, augmentedPlayer, EnginePaused.IsChecked == true, operationsBusy, pendingField);
                QueueTrainerTranslations(view, engineSnapshot, player);
            }
            view.SetObjectSwitcherPills(engineSnapshot is { Complete: true, Players.Count: > 1 }
                ? BuildObjectSwitcherPills(engineSnapshot, player?.Identity)
                : []);
            view.SetCrossObjectHighlights(engineSnapshot is { Complete: true, Players.Count: > 1 }
                ? BuildCrossObjectHighlights(engineSnapshot, player?.Identity,
                    (s, p) => EvaluateAttributesReadOnly(s, p, CandidateAttributesForPlayer(p)))
                : []);
            view.SetBuiltinSwitchHighlights(engineSnapshot is { Complete: true, WatchOnly: false }
                ? BuildBuiltinSwitchHighlights(engineSnapshot, player?.Identity)
                : []);
            UpdateTrainerNewRunReminder(view, engineSnapshot, player);
        }
        if (trainer is { } panel)
            foreach (var row in panel.Rows)
            {
                bool changed = engineSnapshot is { } observed && player != null
                    && engineDiagnostics.ObservedEnabledRuleQuantityChange(observed, player.Identity, row.Mode.Field);
                bool decreased = changed && engineDiagnostics.ObservedEnabledRuleQuantityChange(
                    engineSnapshot!, player!.Identity, row.Mode.Field, decreasesOnly: true);
                row.SetObservedEnabledRuleQuantityChange(changed, decreased);
            }
        trainer?.SetStartupLoading(false);
        UpdateTrainerGameRouteGuideForEngine(engineSnapshot, player);
        if (trainer != null && !engineDiagnostics.HasFirstTrainerView) trainerViewSample = engineSnapshot;
        QueueFirstTrainerView();
    }

    void ResetTrainerRunBaseline()
    {
        trainerRunBaselineScope = null;
        trainerPeakLiveFieldCount = 0;
        trainerPeakCoreFields.Clear();
        trainerLastAutoRunSummary = "";
        trainerShowedNewRunHint = false;
        trainer?.SetNewRunNotice(null);
    }

    void UpdateTrainerNewRunReminder(TrainerWindow view, EngineSnapshot? snap, EnginePlayer? player)
    {
        if (trainerOffline || snap == null)
        {
            view.SetNewRunNotice(null);
            return;
        }
        var scope = (snap.ProcessId, snap.StartTicks);
        if (trainerRunBaselineScope != scope)
        {
            trainerRunBaselineScope = scope;
            trainerPeakLiveFieldCount = 0;
            trainerPeakCoreFields.Clear();
            trainerLastAutoRunSummary = "";
            trainerShowedNewRunHint = false;
        }

        if (!snap.Complete)
        {
            if (snap.ReadRetryAvailable)
                view.SetNewRunNotice("检测到开新局或场景切换，正在尝试重新定位；若未自动恢复，请点右侧「识别 / 重新识别」。");
            return;
        }

        string status = snap.Status ?? "";
        bool autoRecovered = status.Contains("检测到新局或场景切换", StringComparison.Ordinal);
        var liveFields = player?.Fields
            .Where(f => !string.Equals(f.Name, "engine.TimeScale", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(f.Name, "Time.timeScale", StringComparison.OrdinalIgnoreCase))
            .ToArray() ?? [];
        var currentCore = new HashSet<string>(StringComparer.Ordinal);
        if (view.AttributeRanks is { } ranks)
        {
            foreach (var f in liveFields)
            {
                if (ranks.Fields.TryGetValue(f.Name, out var r) && (r.SuggestedGroup == "核心状态" || r.BoundCurrentResource))
                    currentCore.Add(f.Name);
            }
        }

        if (autoRecovered && !string.Equals(status, trainerLastAutoRunSummary, StringComparison.Ordinal))
        {
            trainerLastAutoRunSummary = status;
            trainerPeakLiveFieldCount = liveFields.Length;
            trainerPeakCoreFields = currentCore;
            view.SetNewRunNotice(null);
            view.Say("检测到开新局或场景切换，已自动重新识别本局属性；如仍有新解锁资源未出现，可点「识别 / 重新识别」。");
            return;
        }

        bool sharpCoreDrop = trainerPeakCoreFields.Count >= 2
            && currentCore.Count == 0
            && liveFields.Length < trainerPeakLiveFieldCount;
        bool halfCoreDropped = trainerPeakCoreFields.Count >= 3
            && trainerPeakCoreFields.Count(c => !currentCore.Contains(c)) * 2 >= trainerPeakCoreFields.Count
            && liveFields.Length + 2 <= trainerPeakLiveFieldCount;
        if (sharpCoreDrop || halfCoreDropped)
        {
            view.SetNewRunNotice("检测到可能开了新局或切换了场景（原核心属性已失效）；若未自动同步，请点右侧「识别 / 重新识别」。");
            return;
        }

        if (liveFields.Length > trainerPeakLiveFieldCount)
            trainerPeakLiveFieldCount = liveFields.Length;
        foreach (string c in currentCore)
            trainerPeakCoreFields.Add(c);

        view.SetNewRunNotice(null);
        if (!trainerShowedNewRunHint && liveFields.Length > 0 && currentCore.Count > 0)
        {
            trainerShowedNewRunHint = true;
            view.Say("已识别本局属性。提示：开新局或大切图时 TTC 会自动尝试重连，若未同步新局数值请点上方「识别 / 重新识别」。");
        }
    }

    void CancelFirstTrainerViewCapture()
    {
        if (trainerViewRendering != null) CompositionTarget.Rendering -= trainerViewRendering;
        trainerViewRendering = null;
        trainerViewSample = null;
    }

    void QueueFirstTrainerView()
    {
        if (trainerViewRendering != null || engineDiagnostics.HasFirstTrainerView || closing || trainerStartupStarted != null
            || numericTrainer != null || trainer is not { IsVisible: true } panel
            || engineSnapshot is not { Complete: true, WatchOnly: false } sample
            || !ReferenceEquals(sample, trainerViewSample)
            || !DiscoveryReady(sample))
            return;
        trainerViewRendering = (_, _) =>
        {
            var renderedSample = trainerViewSample;
            CancelFirstTrainerViewCapture();
            if (!closing && ReferenceEquals(panel, trainer) && trainerStartupStarted == null && numericTrainer == null
                && renderedSample is { Complete: true, WatchOnly: false } && ReferenceEquals(renderedSample, engineSnapshot)
                && DiscoveryReady(renderedSample) && panel.ReadTrainerViewport(Stopwatch.GetTimestamp()) is { } view
                && view.Identity == displayedIdentity)
                engineDiagnostics.RecordFirstTrainerView(renderedSample, view);
        };
        CompositionTarget.Rendering += trainerViewRendering;
    }
    static TrainerGameplay TrainerGameplayFor(EngineSnapshot? value,string token,string description,bool confirmed)
    {
        bool same=value!=null && token==$"{value.ProcessId}:{value.StartTicks}";
        if (same && confirmed && description.Length > 0) return TrainerCatalog.Gameplay(description, true);
        var hint = value?.GameplayHint ?? TrainerGameplay.General;
        return Enum.IsDefined(hint) ? hint : TrainerGameplay.General;
    }
    void TrainerAction(TrainerAction action)
    {
        if (TryHandleThirdPartyTrainerAction(action)) return;
        if (action.Action == "activate-ai") { ShowLocalAiMenu(trainer?.TrainerAiButtonControl); return; }
        if (action.Action == "switch-object")
        {
            if (engineSnapshot is not { Complete: true } || string.IsNullOrEmpty(action.Target)
                || !engineSnapshot.Players.Any(p => p.Identity == action.Target))
                return;
            if (EnginePlayers.SelectedItem is PlayerChoice currentChoice && currentChoice.Identity != action.Target)
            {
                if (engineObjectBack.Count == 32) engineObjectBack.RemoveAt(0);
                engineObjectBack.Add((EngineObjectFilter.Text, currentChoice.Identity));
            }
            manualEngineObject = (action.Target, EngineObjectFilter.Text);
            requestedObjectIdentity = action.Target;
            if (EnginePlayers.ItemsSource is IEnumerable<PlayerChoice> items
                && items.FirstOrDefault(p => p.Identity == action.Target) is { } nextChoice)
            {
                updatingPlayers = true;
                EnginePlayers.SelectedItem = nextChoice;
                updatingPlayers = false;
                DisplayEnginePlayer(false);
            }
            RefreshTrainer();
            if (!string.IsNullOrWhiteSpace(action.Field))
                trainer?.FocusFieldAfterObjectSwitch(action.Field);
            return;
        }
        if (action.Action == "back-object") { ReturnToEngineObject(); return; }
        if(action.Action=="inventory-view"){readOwnedInventory=action.Target=="on";return;}
        if (numericTrainer is { } connected && action.Action is "apply" or "lock" or "disable" or "disable-all"
            or "confirm-effect" or "numeric-candidate-page" or "numeric-candidate-apply"
            or "numeric-candidate-filter" or "numeric-candidate-search" or "numeric-candidate-increase" or "numeric-candidate-decrease")
        {
            NumericTrainerAction(connected, action);
            return;
        }
        if(action.Action=="quantity-item")
        {
            if(engineSnapshot is not { Complete: true } current || engineLoop?.IsCompleted!=false || engineCancellation?.IsCancellationRequested!=false
                || current.Inventory is not {} held || engineWriting || engineLockBusy || pendingItemQuantity!=null)
            {trainer?.Say("等待当前背包读取或上一项操作完成；没有修改道具数量。");return;}
            if (displayedIdentity is not { } playerIdentity || !current.Players.Any(player => player.Identity == playerIdentity)
                || held.Identity != EngineIdentity.Player(playerIdentity)
                || action.OwnerIdentity != TrainerWindow.InventoryActionOwner(current, playerIdentity))
            {
                trainer?.Say("当前背包已切换，请核对道具数量后再应用。");
                return;
            }
            if(!int.TryParse(action.Target,out int target)){trainer?.Say("目标数量请输入整数。");return;}
            var item=held.Items.FirstOrDefault(i=>i.Key==action.Field);
            if(item==null){trainer?.Say("道具已不在当前背包。");return;}
            var itemRequest=new ItemQuantityRequest(Guid.NewGuid().ToString("N"),current.StartTicks,held.Identity,item.Key,action.ExpectedQuantity??item.Quantity,target,true,item.ResourceId,action.ExpectedGroupQuantity);
            if(ItemQuantityPolicy.Validate(itemRequest,held) is {} reason){trainer?.Say(reason);return;}
            pendingItemQuantity=itemRequest;engineWriting=true;
            trainer?.Say("正在核对主线程调用并修改已有道具数量；请保持商店，不重复应用。");RefreshTrainer();return;
        }
        if (action.Action == "apply-builtin-switch")
        {
            if (engineSnapshot is not { Complete: true } current || engineLoop?.IsCompleted != false
                || engineCancellation?.IsCancellationRequested != false || engineWriting || engineLockBusy || pendingItemQuantity != null)
            {
                trainer?.Say("等待当前读取或上一项操作完成；未写入内置开关。");
                return;
            }
            var swPlayer = current.Players.FirstOrDefault(p => p.Identity == action.OwnerIdentity);
            var swField = swPlayer?.Fields.FirstOrDefault(f => f.Name == action.Field);
            if (swPlayer == null || swField == null || !TrainerCatalog.CanApply(current, swField))
            {
                trainer?.Say("该内置开关或倍率条目已变化或暂不可写，请刷新后再试。");
                return;
            }
            if (!string.IsNullOrEmpty(action.StorageBinding) && !string.Equals(swField.StorageBinding, action.StorageBinding, StringComparison.Ordinal))
            {
                trainer?.Say("该内置开关的存储绑定已变化，请展开核对最新状态后再点。");
                return;
            }
            string? rawTarget = EngineValueFormat.Raw(swField, action.Target);
            if (rawTarget == null)
            {
                trainer?.Say("目标值无效，未写入内置开关。");
                return;
            }
            pendingEngineWrite = new EngineWriteRequest(
                current.StartTicks, swPlayer.Identity, swField.Name, swField.Type, swField.Value,
                rawTarget, EnginePaused.IsChecked == true, UserInitiated: true)
            {
                StorageBinding = swField.StorageBinding
            };
            engineWriting = true;
            trainer?.Say($"正在应用 {TrainerFieldLocalization.LocalizedTitle(swField, PanelLanguage.Current.Code)} → {action.Target}…");
            RefreshTrainer();
            return;
        }
        if (action.Action == "apply-inventory-field")
        {
            if (engineSnapshot is not { Complete: true } current || engineLoop?.IsCompleted != false
                || engineCancellation?.IsCancellationRequested != false || engineWriting || engineLockBusy || pendingItemQuantity != null)
            {
                trainer?.Say("等待当前读取或上一项操作完成；没有修改道具数量。");
                return;
            }
            var invPlayer = current.Players.FirstOrDefault(p => p.Identity == action.OwnerIdentity);
            var invField = invPlayer?.Fields.FirstOrDefault(f => f.Name == action.Field);
            if (invPlayer == null || invField == null || !TrainerCatalog.CanApply(current, invField))
            {
                trainer?.Say("该道具条目已变化或暂不可写，请刷新后再试。");
                return;
            }
            if (!string.IsNullOrEmpty(action.StorageBinding) && !string.Equals(invField.StorageBinding, action.StorageBinding, StringComparison.Ordinal))
            {
                trainer?.Say("该道具存储绑定已变化，请核对最新数量后再应用。");
                return;
            }
            if (!int.TryParse(action.Target, out int targetQty) || targetQty < 0)
            {
                trainer?.Say("目标数量请输入非负整数。");
                return;
            }
            string rawTarget = EngineValueFormat.Raw(invField, targetQty.ToString()) ?? targetQty.ToString();
            pendingEngineWrite = new EngineWriteRequest(
                current.StartTicks, invPlayer.Identity, invField.Name, invField.Type, invField.Value,
                rawTarget, EnginePaused.IsChecked == true, UserInitiated: true)
            {
                StorageBinding = invField.StorageBinding
            };
            engineWriting = true;
            trainer?.Say($"正在写入 {TrainerFieldLocalization.LocalizedTitle(invField, PanelLanguage.Current.Code)} → {targetQty}（虚表守卫核对中）…");
            RefreshTrainer();
            return;
        }
        if (action.Action == "disable-all")
        { CancelTrainerLocks(); trainer?.Say("正在解除全部锁定；不恢复旧值。在途请求仍可能完成一次。"); RefreshTrainer(); return; }
        if (action.Action == "disable" && (trainerLockIntent ?? trainerAwaitingLock) is { } intent
            && intent.Field == action.Field)
        {
            if (action.OwnerIdentity != intent.Identity || action.StorageBinding != intent.StorageBinding)
            {
                trainer?.Say("快捷窗的锁定目标已变化，请在当前条目的开关操作。");
                return;
            }
            if (trainerLockIntent != null)
            {
                trainerLockIntent = null;
                if (pendingEngineWrite == intent) { pendingEngineWrite = null; engineWriting = false; }
                trainer?.Say("已取消后续锁定；已发出的单次应用可能仍会完成。"); RefreshTrainer(); return;
            }
        }
        if (engineSnapshot == null || engineLoop?.IsCompleted != false || engineCancellation?.IsCancellationRequested != false)
        { RejectTrainerAction("读取会话已停止。请重新识别。"); return; }
        var player = engineSnapshot.Players.FirstOrDefault(p => p.Identity == displayedIdentity);
        var field = player?.Fields.FirstOrDefault(f => f.Name == action.Field);
        if (action.Action is "open-source" or "prepare-source")
        {
            if (action.Action == "prepare-source" && (engineWriting || engineLockBusy || engineLockActive
                || pendingEngineLock != null || trainerLockIntent != null || trainerAwaitingLock != null))
            {
                trainer?.Say(engineLockActive ? "请先解除当前锁定，再选中此项输入框。"
                    : "上一项操作正在处理，完成后可选中此项输入框。");
                return;
            }
            if (ReturnForInlineEditor(action, player)) return;
            if (engineSnapshot is not { Complete: true, GenericReadOnly: true }
                || player == null || player.Identity != action.OwnerIdentity || field?.SourceObjectId == null
                || field.SourceObjectId != action.Target || !TryGetEngineReference(field, out var sourceId))
            { RejectTrainerAction("来源已变化，请在当前条目重新定位。"); return; }
            RememberTrainerSource(engineSnapshot, player, field, sourceId);
            OpenEngineReference(sourceId);
            return;
        }
        if (action.Action == "disable")
        {
            if(trainerAwaitingLock?.Field==action.Field)trainerAwaitingLock=null;
            var armed = engineLocks.FirstOrDefault(e => e.Active && e.Field == action.Field
                && (action.LockIdentity.Length > 0 ? e.Identity == action.LockIdentity
                    : EngineIdentity.Player(e.Identity) == EngineIdentity.Player(displayedIdentity ?? "")));
            if (action.LockIdentity.Length > 0 && armed == null) { trainer?.Say("该锁定已结束，请查看当前状态。"); return; }
            if (armed==null && (player == null || field == null)) { trainer?.Say("没有可解除的本局锁定。"); return; }
            if (trainerLockIntent?.Field == action.Field) trainerLockIntent = null;
            QueueEngineLockStop(new("disable", Identity: armed?.Identity??player!.Identity, Field: action.Field));
            trainer?.Say("正在解除此项；不恢复原值。"); RefreshTrainer(); return;
        }
        if (action.Action is not ("apply" or "lock")) return;
        if (field == null || !TrainerCatalog.CanApply(engineSnapshot, field))
        { RejectTrainerAction(TrainerCatalog.ApplyUnavailableReason(field)); return; }
        if (string.IsNullOrEmpty(action.OwnerIdentity) || action.OwnerIdentity != player?.Identity)
        { RejectTrainerAction("快捷窗的目标对象已变化，请在当前条目重新操作。"); return; }
        if (action.EditScale!=field.EditScale || (action.EditUnit!=null || action.EditScale!=1) && action.EditUnit!=field.EditUnit)
        { RejectTrainerAction(PanelLanguage.Current["Scale.Changed"]); return; }
        if (action.StorageBinding != field.StorageBinding)
        { RejectTrainerAction("快捷窗的字段存储已变化，请在当前条目重新操作。"); return; }
        if (action.Action == "lock" && field.LiveLockTarget)
        {
            if (string.IsNullOrWhiteSpace(field.StorageBinding) || EncodeTrainerReading(action.DisplayedValue, field.Type) == null)
            { RejectTrainerAction("快捷窗没有有效的实读值或存储绑定，请等待本项重新读取。"); return; }
        }
        else if (!MatchesTrainerReading(field, action.DisplayedValue))
        { RejectTrainerAction("快捷窗的实读值已变化，请核对当前值后重新操作。"); return; }
        if (engineWriting || engineLockBusy || trainerLockIntent != null)
        { RejectTrainerAction("上一项操作尚未结束，请等返回结果。"); return; }
        var actionPolicy = TrainerCatalog.ResolveActionPolicy(engineSnapshot, field);
        if (action.Action == "lock" && actionPolicy is not (AttributeActionPolicy.ApplyAndLock or AttributeActionPolicy.LockOnly))
        { RejectTrainerAction("此项暂不支持锁定，可单次应用。"); return; }
        if (action.Action == "apply" && actionPolicy == AttributeActionPolicy.LockOnly)
        { RejectTrainerAction(TrainerCatalog.DescribeActionPolicy(engineSnapshot, field).Reason); return; }
        QueueEngineWrite(player!.Identity, field, action.Target, action.Action == "lock",
            lockMode: action.LockMode, gainMultiplier: action.GainMultiplier);
        if (pendingEngineWrite == null)
        {
            RejectTrainerAction(EngineWriteStatus.Text);
            return;
        }
        string capTip = action.Action == "apply" ? ExceedsMaxHealthNotice(player, field, action.Target) : "";
        trainer?.Say(capTip.Length > 0 ? $"{EngineWriteStatus.Text} {capTip}" : EngineWriteStatus.Text); RefreshTrainer();
    }
    static string ExceedsMaxHealthNotice(EnginePlayer? player, EngineAttribute field, string targetText)
    {
        if (player == null || !TrainerCatalog.IsRevertProneCurrentHealth(field)) return "";
        if (!double.TryParse(targetText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double target) || !double.IsFinite(target))
            return "";
        var maxField = player.Fields
            .Where(other => other.Name != field.Name && other.Type != "Bool"
                && (other.Meaning?.ConceptId == "M-0233"
                    || other.Label.Contains("最大生命", StringComparison.Ordinal)
                    || other.SourceName.Contains("stat_max_hp", StringComparison.OrdinalIgnoreCase)
                    || other.SourceName.Contains("max_stats.health", StringComparison.OrdinalIgnoreCase))
                && double.TryParse(other.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
                && double.IsFinite(v) && v > 0)
            .OrderByDescending(other => other.EditScope != "派生缓存")
            .FirstOrDefault();
        if (maxField == null || !double.TryParse(maxField.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double max)
            || target <= max) return "";
        return $"提示：目标 {target:G7} 高于当前上限 {max:G7}，游戏回血或刷新时可能将其截断回 {max:G7}；请先提高源头上限词条或开启锁定。";
    }
    void RejectTrainerAction(string reason)
    {
        string message = "快捷操作未发出。 " + reason;
        trainer?.Say(message);
        engineDiagnostics.Notice(message, DateTimeOffset.UtcNow);
        DisplayDiagnostics();
    }
    static bool MatchesTrainerReading(EngineAttribute field, string? displayed)
    {
        if (string.IsNullOrWhiteSpace(displayed) || displayed == "—" || field.Value == "—") return false;
        if (displayed == field.Value) return true;
        if (field.Type == "Bool")
            return EngineValueFormat.Raw(field, displayed) is { } parsed && parsed == EngineValueFormat.Raw(field, field.Value);
        return EncodeTrainerReading(displayed, field.Type) is { } shown
            && EncodeTrainerReading(field.Value, field.Type) is { } current && shown.AsSpan().SequenceEqual(current);
    }
    static byte[]? EncodeTrainerReading(string? value, string type)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (type == "SByte")
            return sbyte.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out sbyte sb)
                ? [unchecked((byte)sb)] : null;
        if (type == "UInt32")
            return uint.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out uint u32)
                ? BitConverter.GetBytes(u32) : null;
        if (type == "UInt64")
            return ulong.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out ulong u64)
                ? BitConverter.GetBytes(u64) : null;
        if (type is not ("Byte" or "Int16" or "UInt16" or "Int32" or "Int64" or "Float32" or "Float64")) return null;
        try { return Numbers.Encode(value, Enum.Parse<NumberKind>(type)); }
        catch (Exception error) when (error is FormatException or OverflowException) { return null; }
    }
    void CompleteEngineWrite(EngineWriteRequest write, EngineSnapshot result)
    {
        engineWriting = false;
        // A late result retains its original target; it cannot replace the displayed player's receipt.
        if (IsDisplayedEngineWrite(write, result))
        {
            lastSuccessfulEngineWrite = result.WriteResult?.ReadBackMatches == true ? write : null;
            if (lastSuccessfulEngineWrite != null)
            {
                if (long.TryParse(write.NewValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long canonicalValue))
                    lastSuccessfulEngineWrite = write with { NewValue = canonicalValue.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                else if (ulong.TryParse(write.NewValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out ulong canonicalUnsigned))
                    lastSuccessfulEngineWrite = write with { NewValue = canonicalUnsigned.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            }
            if(lastSuccessfulEngineWrite!=null && result.WriteResult?.ObservedValue is {} observedValue)
                lastSuccessfulEngineWrite=write with {NewValue=observedValue};
            lockVerifiedWrite = lastSuccessfulEngineWrite;
            RememberSaveBridge(result.WatchOnly ? null : lastSuccessfulEngineWrite);
        }
        EngineWriteStatus.Text = EngineWriteFeedback(write, result);
        UpdateEngineEditor(false);
        CompleteTrainerWrite(write, result);
    }
    EngineAttribute? DisplayedWriteField(EngineWriteRequest write, EngineSnapshot result)
        => engineSnapshot is {} current && current.ProcessId == result.ProcessId
            && current.StartTicks == write.StartTicks && result.StartTicks == write.StartTicks
            && displayedIdentity == write.Identity
            ? current.Players.FirstOrDefault(p => p.Identity == write.Identity)?.Fields.FirstOrDefault(f => f.Name == write.Field)
            : null;
    bool IsDisplayedEngineWrite(EngineWriteRequest write, EngineSnapshot result)
        => write.MatchesField(DisplayedWriteField(write, result));
    string EngineWriteFeedback(EngineWriteRequest write, EngineSnapshot result)
        => EngineTargetFeedback(write, result, result.WriteResult?.Message ?? "应用结果未知；不会自动重试。");

    string EngineTargetFeedback(EngineWriteRequest write, EngineSnapshot result, string message)
    {
        var displayed = DisplayedWriteField(write, result);
        if (write.MatchesField(displayed)) return message;
        var original = result.Players.FirstOrDefault(p => p.Identity == write.Identity);
        if (displayed == null)
        {
            var names = NamesForTrainer(result);
            return OriginalEngineTargetFeedback(original, write.Identity, write.Field, message,
                names.Count > 0 ? id => names.Resolve(id) : null);
        }
        string target = string.IsNullOrWhiteSpace(original?.DisplayName) ? write.Identity : original.DisplayName;
        return $"原存储 {target} · {write.Field} · {message}（当前字段的存储或类型已变化）";
    }

    static string OriginalEngineTargetFeedback(EnginePlayer? original, string identity, string name, string message, Func<string, string?>? itemNameLookup = null)
    {
        string target = string.IsNullOrWhiteSpace(original?.DisplayName) ? identity : original.DisplayName;
        var matchedField = original?.Fields.FirstOrDefault(f => f.Name == name);
        if ((string.Equals(identity, "native:rtti-inventory", StringComparison.Ordinal)
            || identity.EndsWith(":inventory", StringComparison.Ordinal)) && matchedField != null)
        {
            string loc = TrainerWindow.LocalizedInventoryItemTitle(matchedField, PanelLanguage.Current.Code, itemNameLookup);
            return $"{loc}：{message}";
        }
        string? label = matchedField?.Label;
        string field = string.IsNullOrWhiteSpace(label) || label == name ? name : $"{label} ({name})";
        return $"原目标 {target} · {field}：{message}（当前展示对象或字段已改变）";
    }
    void CompleteTrainerWrite(EngineWriteRequest write, EngineSnapshot result)
    {
        string feedback = EngineWriteFeedback(write, result);
        if (result.WriteResult?.ReadBackMatches == true && !write.PreparingLock
            && DisplayedWriteField(write, result) is { } liveField)
        {
            var ownerPlayer = result.Players.FirstOrDefault(p => p.Identity == write.Identity);
            string capTip = ExceedsMaxHealthNotice(ownerPlayer, liveField, result.WriteResult.ObservedValue ?? write.NewValue);
            if (capTip.Length > 0)
                feedback = $"{feedback} {capTip}";
        }
        trainer?.Say(feedback);
        trainer?.FinishAttempt(write,result.WriteResult);
        if (result.WriteResult?.ReadBackMatches == true)
        {
            if (!write.PreparingLock)
            {
                if (write.Type == "Bool")
                {
                    if (write.NewValue.Equals("true", StringComparison.OrdinalIgnoreCase) || write.NewValue == "1")
                        TrainerSoundEffects.PlayLockOn();
                    else
                        TrainerSoundEffects.PlayLockOff();
                }
                else
                {
                    TrainerSoundEffects.PlayApply();
                }
            }
            trainer?.AcceptReadback(write);
            if (string.Equals(write.Identity, "native:rtti-inventory", StringComparison.Ordinal)
                || write.Identity.EndsWith(":inventory", StringComparison.Ordinal))
                trainer?.NoteInventoryFieldApplied(write.Field);
            if (!write.PreparingLock)
                RecordVerifiedEngineFieldExperience(write, result, fromLockActive: false);
        }
        RecordLiveRankingLabelSnapshot(write, result);
        if (trainerLockIntent != write) return;
        trainerLockIntent = null;
        if (result.WriteResult?.ReadBackMatches != true
            || !IsDisplayedEngineWrite(write, result)
            || pendingEngineLock != null || result.Players.FirstOrDefault(p => p.Identity == write.Identity)?.Fields.FirstOrDefault(f => f.Name == write.Field) is not {} field
            || !write.MatchesField(field) || !TrainerCatalog.CanLock(result, field))
        {
            string abortMessage = feedback + "；没有启用锁定。";
            if (trainer != null) trainer.Say(abortMessage);
            else EngineLockStateText.Text = abortMessage;
            return;
        }
        // The toggle explicitly authorizes apply + enable; no claim of gameplay verification.
        var verified = lastSuccessfulEngineWrite;
        if (verified == null || verified.Field != write.Field || verified.Identity != write.Identity)
        {
            const string staleMessage = "应用后的当前采样已变化，未保留可锁定回执；没有启用锁定。请核对修改诊断中的原始反馈。";
            if (trainer != null) trainer.Say(staleMessage);
            else EngineLockStateText.Text = staleMessage;
            return;
        }
        pendingEngineLock = new("enable", verified with { UserInitiated = true, LockMode = write.LockMode, GainMultiplier = write.GainMultiplier })
        {
            LockMode = write.LockMode,
            GainMultiplier = write.GainMultiplier
        };
        trainerAwaitingLock = pendingEngineLock.Target;
        engineLockRequested = engineLockBusy = true;
        const string enablingMessage = "存储核对一致，正在申请锁定；实际游戏作用仍需验证。";
        if (trainer != null) trainer.Say(enablingMessage);
        else EngineLockStateText.Text = enablingMessage;
    }
    void CompleteTrainerLock(EngineLockRequest command,EngineSnapshot result)
    {
        if(command.Action=="enable" && command.Target is {} target)
        {
            if(trainerAwaitingLock is {} awaiting && awaiting.Identity==target.Identity && awaiting.Field==target.Field)
                trainerAwaitingLock=null;
            bool CancelsTarget(EngineLockRequest? stop) => stop is { Action: "disable" or "remove" }
                && (stop.Field.Length == 0 || stop.Identity == target.Identity && stop.Field == target.Field);
            bool canceled = CancelsTarget(pendingEngineLock) || queuedEngineLockStops.Any(CancelsTarget);
            if(canceled)
            {
                trainer?.Say(EngineTargetFeedback(target, result, "锁定已请求取消，正在处理解除；不恢复旧值。在途应用可能已完成一次。"));
                return;
            }
            var entry=result.LockStatus?.Entries?.FirstOrDefault(e=>e.Identity==target.Identity && e.Field==target.Field);
            if (entry?.Active == true)
            {
                TrainerSoundEffects.PlayLockOn();
                RecordVerifiedEngineFieldExperience(target, result, fromLockActive: true);
            }
            string feedback = entry?.Active == true ? entry.Message : "未启用锁定：" + (result.LockStatus?.Message ?? result.Status);
            trainer?.Say(EngineTargetFeedback(target, result, feedback));
        }
        else if(command.Action=="pulse" && result.LockStatus?.Entries?.Any(e=>!e.Active && e.Message.Contains("停止",StringComparison.Ordinal))==true)
            trainer?.Say(result.LockStatus.Message);
        else if (command.Action is "disable" or "remove")
        {
            TrainerSoundEffects.PlayLockOff();
            string feedback = result.LockStatus?.Message ?? "解除结果未返回；当前状态未知，请核对主窗口。";
            if (command.Identity.Length > 0 && command.Field.Length > 0 && displayedIdentity is { } displayed
                && EngineIdentity.Player(displayed) != EngineIdentity.Player(command.Identity))
            {
                var original = result.Players.FirstOrDefault(player => player.Identity == command.Identity);
                feedback = OriginalEngineTargetFeedback(original, command.Identity, command.Field, feedback);
            }
            trainer?.Say(feedback);
        }
    }
}
