using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using CheatL.Assistant;
using CheatL.Core;
using NHotkey.Wpf;

namespace CheatL.Desktop;

internal sealed record TrainerInlineSource(string OverviewIdentity, string ProjectedField, string? ResolvedField);

public sealed record TrainerAction(string Field, string Target, string Action,int? ExpectedQuantity = null,int? ExpectedGroupQuantity = null,
    string LockIdentity = "", string OwnerIdentity = "", string? DisplayedValue = null)
{
    public string? StorageBinding { get; init; }
    public double EditScale { get; init; } = 1;
    public string? EditUnit { get; init; }
    public bool RoundUp { get; init; }
    public string? LockMode { get; init; }
    public double GainMultiplier { get; init; }
}
public sealed record TrainerMode(EngineAttribute Field)
{
    public string Text => Field.EditScope=="探索试改" ? "原始值" : Field.EditScope.Length > 0 ? Field.EditScope : "当前值";
    public string DisplayTitle => TrainerCatalog.ChineseTitle(Field);
}
public sealed class TrainerRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public string Key { get; }
    public string Title { get; private set; }
    public string DisplayTitle
    {
        get
        {
            string lang = PanelLanguage.Current.Code;
            if (Presentation is { OfficialTitle.Length: > 0 } official && official.OfficialLanguage == lang)
                return official.OfficialTitle;
            if (Presentation is { Label.Length: > 0 } rank)
                return TrainerCatalog.LocalizeDisplayLabel(mode.Field, rank.Label, lang);
            if (!HasProjectedPlayerGroup || mode.Field.Group != "待判断")
                return TrainerCatalog.LocalizedTitle(mode.Field, lang);
            int separator = FieldIdentifier.LastIndexOf('.');
            string name = mode.Field.SourceName.Length > 0 ? mode.Field.SourceName : FieldIdentifier[(separator + 1)..];
            return name + " · " + TrainerCatalog.PendingJudgmentSuffix(lang);
        }
    }
    internal void RefreshLanguage()
    {
        Changed(nameof(DisplayTitle));
        Changed(nameof(SecondaryFieldIdentifier));
        Changed(nameof(PlayerTitle));
        Changed(nameof(PlayerSource)); Changed(nameof(PlayerStatus)); Changed(nameof(MeaningAdvice)); NotifyEvidence();
        Changed(nameof(SwitchText)); Changed(nameof(BooleanStateText)); Changed(nameof(LockTargetLabel));
    }
    public string PlayerTitle => PanelAlias.Length == 0 ? PlayerCopy.Clean(DisplayTitle) : PanelAlias;
    bool isRenaming;
    string renameDraft = "";
    public bool IsRenaming
    {
        get => isRenaming;
        internal set { if (isRenaming == value) return; isRenaming = value; Changed(); }
    }
    public string RenameDraft
    {
        get => renameDraft;
        set { if (renameDraft == value) return; renameDraft = value ?? ""; Changed(); }
    }
    internal void BeginRename()
    {
        RenameDraft = PlayerTitle;
        IsRenaming = true;
    }
    internal void EndRename() => IsRenaming = false;
    bool immediateSnapback;
    SnapbackSourceHint? snapbackSource;
    bool snapbackHasCrossObjects;
    internal SnapbackSourceHint? SnapbackSource => snapbackSource;
    internal void SetSnapbackGuidance(bool snappedBack, SnapbackSourceHint? source, bool hasCrossObjects)
    {
        immediateSnapback = snappedBack;
        snapbackSource = snappedBack ? source : null;
        snapbackHasCrossObjects = snappedBack && hasCrossObjects;
        RefreshProperties();
    }
    public bool ShowSnapbackGuidance => immediateSnapback && !On;
    public string SnapbackGuidanceText => ShowSnapbackGuidance ? PanelLanguage.Current["Trainer.SnapbackHint"] : "";
    public bool HasSnapbackSourceButton => ShowSnapbackGuidance && snapbackSource != null;
    public string SnapbackSourceButtonText => snapbackSource is { } s
        ? new PanelLanguage.Fragment("Trainer.SnapbackJumpSource", s.TargetFieldLabel, s.TargetFieldValue).Render()
        : "";
    public string SnapbackSourceTooltip => snapbackSource is { } s
        ? $"{s.TargetObjectLabel} · {s.TargetFieldLabel} = {s.TargetFieldValue}"
        : "";
    public bool ShowSnapbackCrossObjectFallback => ShowSnapbackGuidance && snapbackSource == null && snapbackHasCrossObjects;
    // Changing the selected mode must not relabel or hide a different field.
    PanelPreference? displayPreference;
    bool PreferenceMatches => displayPreference is { } p && p.Field==FieldIdentifier && p.Type==Mode.Field.Type;
    public string PanelAlias => PreferenceMatches ? displayPreference!.Alias : "";
    public bool PanelHidden => PreferenceMatches && displayPreference!.Hidden;
    internal int PanelOrder { get; set; } = -1;
    internal void ClearPreference()
    {
        ManuallyPlaced=false;
        ManualSection="";
        SetPreference(new(FieldIdentifier,Mode.Field.Type,false,false,-1,""));
    }
    internal void SetPreference(PanelPreference item)
    {
        Pinned=item.Pinned;
        displayPreference=item;
        PanelOrder=item.Order;
        if (PanelOrder>=0) ManuallyPlaced=true;
        Changed(nameof(PanelAlias)); Changed(nameof(PanelHidden)); Changed(nameof(PlayerTitle)); Changed(nameof(MeaningAdvice)); NotifyEvidence();
    }
    internal QuickEvidence Evidence => QuickFieldEvidence.Classify(mode.Field,
        lastSnapshot is { Complete: true } && !historicalReading && !IsIneffective && !IsThirdPartyCaveInput,
        writable && lastSnapshot?.WatchOnly == false,
        HasBoundCurrentResource || (mode.Field.Meaning?.CalculationRole == "current_state" &&
            TrainerCatalog.CoreStatePriority(mode.Field, Gameplay) < 1000),
        Presentation is { OfficialTitle.Length: > 0 } official && official.OfficialLanguage == PanelLanguage.Current.Code && PanelAlias.Length == 0,
        IsEffective, attempts.TryGetValue(FieldIdentifier, out var attempt)
            ? attempt.HasReadback && EngineValueFormat.SameReading(mode.Field, mode.Field.Value, attempt.Target)
            : bridgeReceipts.TryGetValue(FieldIdentifier, out var receipt) && receipt.MatchesField(mode.Field)
                ? EngineValueFormat.SameReading(mode.Field, mode.Field.Value, receipt.NewValue) : null);
    public string EvidenceLabel => PanelLanguage.Current["Evidence." + Evidence];
    public string CompactEvidenceLabel => PanelLanguage.Current["Evidence.Compact." + Evidence];
    public string EvidenceHint => PanelLanguage.Current["Evidence." + Evidence + "Hint"];
    void NotifyEvidence()
    {
        Changed(nameof(EvidenceLabel));
        Changed(nameof(CompactEvidenceLabel));
        Changed(nameof(EvidenceHint));
    }
    public string PlayerSource => PanelLanguage.Current[
        lastSnapshot == null ? "Trainer.WaitReading" : ShowApply ? (IsNumeric ? "Quick.Use" : "Quick.Toggle") :
        ShowLock ? "Quick.Hold" : ShowFieldSource || ShowInlineSourceControls ? "Trainer.Edit" : "Trainer.ReadOnly"];

    public string FieldIdentifier => mode.Field.Name;
    public string SecondaryFieldIdentifier => HasProjectedPlayerGroup
        || DisplayTitle.StartsWith(FieldIdentifier + " · ", StringComparison.Ordinal)
        ? "" : FieldIdentifier;
    internal bool HasProjectedPlayerGroup => TrainerCatalog.IsLinkedPlayerField(mode.Field);
    IReadOnlyDictionary<string, TrainerRankDetails>? rankFields;
    TrainerRankDetails? Presentation => rankFields?.GetValueOrDefault(mode.Field.Name);
    internal int PresentationScore => Presentation?.Score ?? EvidenceRank;
    internal bool HasBoundCurrentResource => Presentation?.BoundCurrentResource == true;
    internal bool PrioritizeCoreReading => HasBoundCurrentResource || CoreStatePriority < 1000;
    internal bool IsEffective => Presentation?.Verdict == EffectivenessVerdict.Effective;
    internal bool IsIneffective => Presentation?.Verdict == EffectivenessVerdict.Ineffective;
    internal bool HasChanged => Presentation?.Changed == true;
    internal bool IsAwaitingTranslation => Presentation is { OfficialTitle.Length: > 0 } local && local.OfficialLanguage == PanelLanguage.Current.Code
        ? false : Presentation is { Label.Length: > 0 } r
        ? r.Label.EndsWith("待译", StringComparison.Ordinal)
        : mode.DisplayTitle.EndsWith("待译", StringComparison.Ordinal);
    internal bool IsSuperseded => mode.Field.Structure?.SupersededByPair == true;
    internal bool CurrentlyDiscovered => lastSnapshot != null;
    public string OwnerClassLabel => mode.Field.Structure?.OwnerClassToken is { Length: > 0 } owner ? owner : "当前对象 / 所属组件待判断";
    public string FeedbackLabel => IsEffective ? "已验有效" : IsIneffective ? "已标无效" : "";
    public bool FeedbackAvailable { get; private set; }
    bool IsFullAttributeRow { get; set; }
    public bool ShowQuickArrangement => !IsFullAttributeRow;
    public bool CanPinFromView => !IsFullAttributeRow || TrainerCatalog.IsScalarField(mode.Field);
    public bool CanCodePatchFromView => IsNumeric && TrainerCatalog.IsScalarField(mode.Field);
    public string SupersededLabel => IsSuperseded ? "同组件较完整字段已覆盖" : "";
    internal void SetPresentation(IReadOnlyDictionary<string, TrainerRankDetails>? details, bool feedbackAvailable, bool fullRow)
    {
        var previous = Presentation;
        bool supportChanged = FeedbackAvailable != feedbackAvailable || IsFullAttributeRow != fullRow;
        rankFields = details;
        FeedbackAvailable = feedbackAvailable;
        IsFullAttributeRow = fullRow;
        if (supportChanged)
        {
            Changed(nameof(FeedbackAvailable));
            Changed(nameof(ShowQuickArrangement));
            Changed(nameof(CanPinFromView));
            Changed(nameof(ShowInlineSourceControls));
            Changed(nameof(ShowFieldSource));
            Changed(nameof(ShowReadOnlyMessage));
            Changed(nameof(ShowValueEditor));
            Changed(nameof(ApplyButtonVisible));
            Changed(nameof(NumericLockVisible));
            Changed(nameof(SwitchText));
            Changed(nameof(ValueHint));
        }
        if (previous == Presentation) return;
        Changed(nameof(DisplayTitle));
        Changed(nameof(SecondaryFieldIdentifier));
        Changed(nameof(PlayerTitle));
        Changed(nameof(PlayerSource)); Changed(nameof(PlayerStatus)); Changed(nameof(MeaningAdvice)); NotifyEvidence();
        Changed(nameof(FeedbackLabel));
        Changed(nameof(ActionHint));
    }
    public IReadOnlyList<TrainerMode> Modes { get; private set; }
    TrainerMode mode;
    readonly Dictionary<string, string> targets = new();
    bool valueInputFocused;
    string? focusedSample;
    readonly Dictionary<string, string> appliedValues = new();
    readonly Dictionary<string,(string Target,string Status,bool HasReadback)> attempts=new();
    string rememberedLockTarget="";
    bool pinned, newlyDiscovered;
    public bool Pinned
    {
        get => pinned;
        internal set
        {
            if (pinned == value) return;
            pinned = value;
            Changed();
            Changed(nameof(PinText));
        }
    }
    public bool NewlyDiscovered
    {
        get => newlyDiscovered;
        internal set
        {
            if (newlyDiscovered == value) return;
            newlyDiscovered = value;
            Changed();
            Changed(nameof(AppliedMark));
            Changed(nameof(InlineAppliedMark));
            Changed(nameof(ValueHint));
        }
    }
    public bool ManuallyPlaced { get; internal set; }
    public string ManualSection { get; internal set; } = "";
    public TrainerSection? Section { get; internal set; }
    public int DisplayOrder { get; internal set; }
    internal int EvidenceOrder { get; private set; }
    public string PinText => Pinned ? "★" : "☆";
    int actionWeight;
    public bool ActionVerified => actionWeight>0;
    internal int ActionWeight
    {
        get => actionWeight;
        set { if (actionWeight==value) return; actionWeight=value; Changed(nameof(ActionVerified)); }
    }
    public bool WasApplied => appliedValues.Count > 0;
    public bool ShowModifiedHighlight => WasApplied && !IsActiveRow && !Locked && !Pending;
    internal long RecentOrder { get; set; }
    internal bool HasModifiedQueueState => WasApplied || On || Pending;
    internal bool InRecentModifiedLane => HasModifiedQueueState && (!ManuallyPlaced || ManualSection.Length == 0 || ManualSection == "最近应用");
    internal bool HasCurrentReadingOrWarning =>
        !historicalReading && lastSnapshot != null && TrainerCatalog.HasScalarReading(mode.Field)
        || ShowUnavailable || LockRecovering || LockStopped
        || attempts.TryGetValue(mode.Field.Name, out var attempt) && !attempt.HasReadback;
    internal static bool IsDerivedCacheAttribute(EngineAttribute field) => TrainerCatalog.IsDerivedCacheField(field);
    internal bool IsDerivedCacheField => IsDerivedCacheAttribute(mode.Field);
    internal bool IsLockOnlyField => lockable && TrainerCatalog.RequiresLockOnlyControl(mode.Field);
    public string AppliedMark => IsLockOnlyField
        ? (IsDerivedCacheField ? "⚠ 派生缓存易被游戏重算 · 仅保留锁定（可改源头或开启锁定）" : "⚠ 易受规则重算或回血拉回 · 仅保留锁定开关")
        : attempts.TryGetValue(mode.Field.Name,out var attempt)?"上次目标："+DisplayTarget(attempt.Target)+" · "+attempt.Status
        : LastApplied.Length>0 ? "上次应用："+DisplayTarget(LastApplied)+" · 存储已回读" : WasApplied?"其他模式曾应用 · 切换可查看":NewlyDiscovered?"新发现":"";
    public string InlineAppliedMark => IsFeatureSwitch && On ? "" : AppliedMark;
    internal TrainerGameplay Gameplay { get; set; }
    public int CoreStatePriority => Modes.Min(m=>TrainerCatalog.CoreStatePriority(m.Field,Gameplay));
    internal int ProjectedHealthPriority => HasProjectedPlayerGroup ? mode.Field.Meaning?.ConceptId switch
    {
        "M-0232" or "M-0003" => 0,
        "M-0233" => 1,
        _ => 2
    } : 2;
    public int EvidenceRank => Modes.Max(m=>m.Field.EvidenceRank);
    internal const string TentativeApplyCategory = "待判断 · 可应用";
    internal const string ThirdPartyCategory = "三方载入";
    internal bool HasTentativeCoreGroup => mode.Field.Group == "核心状态"
        && mode.Field.Label.StartsWith("推测：", StringComparison.Ordinal)
        && !TrainerCatalog.IsGameSwitch(mode.Field);
    public string Category
    {
        get
        {
            var attribute = mode.Field;
            if (attribute.Group == "当前选中对象")
                return "当前选中对象";
            if (attribute.Group == ThirdPartyCategory || (attribute.Name.StartsWith("tp:", StringComparison.Ordinal) && attribute.CanTrialWrite))
                return ThirdPartyCategory;
            if (TrainerCatalog.IsTentativeGameSwitch(attribute)) return "其它已识别";
            if (HasTentativeCoreGroup || (HasProjectedPlayerGroup ? attribute.Group == "核心状态" : CoreStatePriority < 1000))
                return "核心状态";
            if (attribute.Group is "怪物配置" or "公会奖励价格") return attribute.Group;
            if (!IsSuperseded && !IsIneffective && lastSnapshot is { WatchOnly: false } live
                && TrainerCatalog.CanShowInQuickPanel(live, attribute) && Presentation?.SuggestedGroup is { } group)
                return group;
            if (HasProjectedPlayerGroup || attribute.Group is "主要" or "次要") return attribute.Group;

            bool unknownLabel = attribute.Label.Length == 0 || attribute.Label.StartsWith("待判断", StringComparison.Ordinal);
            bool untranslatedEnglish = unknownLabel || IsAwaitingTranslation;
            if (writable)
            {
                string basis = FeatureVocabulary.Describe(attribute).Basis;
                if (basis != "adapter_contract" && (untranslatedEnglish || attribute.Label.StartsWith("推测", StringComparison.Ordinal)
                    || attribute.Meaning != null && basis == "unknown"))
                    return TentativeApplyCategory;
            }
            return attribute.SourceName.Length == 0 && unknownLabel ? "待判断" : "其它已识别";
        }
    }
    internal void ClearAppliedHistory() { appliedValues.Clear();bridgeReceipts.Clear();attempts.Clear(); if(ManualSection=="最近应用"){ManualSection=Category;ManuallyPlaced=false;} if(!On && !Pending)RecentOrder=0; RefreshProperties(); }
    readonly Dictionary<string, EngineWriteRequest> bridgeReceipts = new();
    internal EngineWriteRequest? BridgeReceipt => lastSnapshot is { WatchOnly:false } current && IsNumeric &&
        bridgeReceipts.TryGetValue(mode.Field.Name, out var receipt) && receipt.StartTicks == current.StartTicks &&
        receipt.MatchesField(mode.Field) && LastApplied == receipt.NewValue ? receipt : null;
    public bool CanBridge => BridgeReceipt != null;
    public string LastApplied => appliedValues.GetValueOrDefault(mode.Field.Name,"");
    bool on, pending, writable, lockable, busy;
    const string RuleDrainNotice = "开关已开启，实际余量曾下降。";
    (string Field, string Binding, bool Decreased)? observedRuleQuantityChange;
    EngineSnapshot? lastSnapshot;
    EngineLockEntry? lockEntry;
    string message = "", shortcut = "设置快捷键";
    public TrainerRow(TrainerFeature feature)
    {
        Feature = feature;
        Key = feature.Key; Title = feature.Title; EvidenceOrder = feature.EvidenceOrder;
        Modes = feature.Modes.Select(f => new TrainerMode(f)).ToArray(); mode = Modes[0];
    }
    public TrainerMode Mode { get => mode; set { if (value == null || value == mode) return; mode = value; ActionWeight=0; if (lastSnapshot != null) UpdateCapability(lastSnapshot); ResetFocusedSample(); RefreshProperties(); } }
    bool IsInventoryCapacityField => mode.Field.Structure?.Topology is "inventory_item" or "rtti_inventory";
    string SampleInput=>EngineValueFormat.Input(mode.Field with {Value=!IsInventoryCapacityField && mode.Field.ObservedTotalValue.Length>0?mode.Field.ObservedTotalValue:mode.Field.Value});
    public string Target
    {
        get => lastSnapshot == null ? "—" : On ? SampleInput : targets.GetValueOrDefault(mode.Field.Name, focusedSample ?? SampleInput);
        set => EditorTarget = value;
    }
    public string EditorTarget
    {
        get => lastSnapshot == null ? "" : on && lockEntry is { } entry
            ? EngineValueFormat.Input(mode.Field with { Value = entry.Value })
            : targets.GetValueOrDefault(mode.Field.Name, "");
        set
        {
            if (value == EditorTarget) return;
            if (value.Length == 0) targets.Remove(mode.Field.Name);
            else targets[mode.Field.Name] = value;
            Changed(); Changed(nameof(Target)); Changed(nameof(HasDraft)); Changed(nameof(ValueHint));
        }
    }
    readonly Dictionary<string, string> preEditSamples = new(StringComparer.Ordinal);
    internal string CurrentRawSample => SampleInput;
    internal string? PreEditSample => preEditSamples.GetValueOrDefault(mode.Field.Name);
    public bool CanDoubleNumeric => ShowApply && mode.Field.Type != "Bool" && !On
        && double.TryParse(SampleInput, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
        && double.IsFinite(v) && v > 0 && v < 1e9;
    public bool CanRevertBeforeEdit => ShowApply && mode.Field.Type != "Bool" && !On && preEditSamples.ContainsKey(mode.Field.Name);
    public bool CanUseSmartLockModes => lastSnapshot is { Complete: true, WatchOnly: false } && IsNumeric && ShowLock && !On && ToggleEnabled;
    internal void RecordPreEditIfNeeded(string sample)
    {
        if (string.IsNullOrWhiteSpace(sample) || sample == "—") return;
        if (preEditSamples.TryAdd(mode.Field.Name, sample))
            Changed(nameof(CanRevertBeforeEdit));
    }
    internal string? ComputeDoubledInput()
    {
        if (!double.TryParse(SampleInput, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
            || !double.IsFinite(v) || v <= 0 || v >= 1e9)
            return null;
        double doubled = v * 2.0;
        bool isInt = mode.Field.Type is "Int32" or "UInt32" or "Int64" or "UInt64" or "Int16" or "UInt16" or "Byte" or "SByte";
        return isInt
            ? ((long)Math.Round(doubled)).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : doubled.ToString("G7", System.Globalization.CultureInfo.InvariantCulture);
    }
    bool historicalReading;
    bool IsThirdPartyCaveInput => mode.Field.StorageBinding?.StartsWith("tp-cave-input:", StringComparison.Ordinal) == true;
    bool IsThirdPartyCaveInputActive => IsThirdPartyCaveInput && mode.Field.EditScope == "洞槽生效";
    public string Current => lastSnapshot == null ? "—" : EngineValueFormat.Display(mode.Field,!IsInventoryCapacityField && mode.Field.ObservedTotalValue.Length>0?mode.Field.ObservedTotalValue:mode.Field.Value);
    public string NumericReadout => IsThirdPartyCaveInput
        ? (IsThirdPartyCaveInputActive ? "已设目标 " + Current : "写入型 · 建议 " + Current)
        : (historicalReading ? "上次实读 " : "实读 ") + Current;
    internal void SetHistoricalReading(bool value)
    {
        if (historicalReading == value) return;
        historicalReading = value;
        NotifyEvidence();
        Changed(nameof(NumericReadout));
        Changed(nameof(BooleanStateText));
        Changed(nameof(IsActiveRow));
        Changed(nameof(ShowModifiedHighlight));
        Changed(nameof(ValueHint));
        Changed(nameof(ShowSecondaryReadout));
    }
    public string ValueBreakdown => lastSnapshot==null || mode.Field.ObservedTotalValue.Length==0?""
        : IsInventoryCapacityField
            ? $"当前 {Current} · 上限 {EngineValueFormat.Display(mode.Field,mode.Field.ObservedTotalValue)}"
            : $"基础 {EngineValueFormat.Display(mode.Field,mode.Field.Value)} · 总计 {Current}";
    public bool HasBreakdown=>ValueBreakdown.Length>0;
    public string BaseValueLabel => HasBreakdown
        ? (IsInventoryCapacityField
            ? "上限 "+EngineValueFormat.Display(mode.Field,mode.Field.ObservedTotalValue)
            : "基础 "+EngineValueFormat.Display(mode.Field,mode.Field.Value))
        : "";
    // The Boolean setting's edit unit does not describe the companion sample.
    string RelatedQuantityReadout => IsFeatureSwitch && lastSnapshot is { Complete: true, WatchOnly: false }
        && BooleanReading != null && mode.Field.RelatedQuantity is { Amount: >= 0, Capacity: > 0 } sample
        && double.IsFinite(sample.Amount) && double.IsFinite(sample.Capacity)
        ? FormattableString.Invariant($"余量 {sample.Amount:G7} / {sample.Capacity:G7}") : "";
    string? VehicleCapacityReadout => lastSnapshot is { Complete: true, WatchOnly: false }
        ? EngineValueFormat.VehicleCapacityAndPercent(mode.Field) : null;
    public string SecondaryReadout => VehicleCapacityReadout is { } total ? "容量 " + total
        : RelatedQuantityReadout is { Length: > 0 } quantity ? quantity : BaseValueLabel;
    public bool ShowSecondaryReadout => !historicalReading && SecondaryReadout.Length > 0;
    public string SecondaryReadoutHint => VehicleCapacityReadout is { } total ? $"容量 {total}。比例由本次实读余量和容量计算。"
        : RelatedQuantityReadout is { Length: > 0 } quantity ? quantity : ValueHint;
    public string LockTargetLabel => On && rememberedLockTarget.Length>0
        ? (Pending ? "申请目标 " + rememberedLockTarget
            : LockModes.Normalize(lockEntry?.LockMode) switch
            {
                LockModes.NonDecreasing => new PanelLanguage.Fragment("Quick.FloorValue", rememberedLockTarget).Render(),
                LockModes.ZeroClamp => PanelLanguage.Current["Quick.Clamp"],
                LockModes.GainMultiplier => GainLabel,
                _ => "锁定目标 " + rememberedLockTarget
            })
        : "";
    public string Unit => mode.Field.EditUnit;
    public bool ValueReadOnly => !Editable;
    internal bool IsNumeric => mode.Field.Type != "Bool";
    public bool ShowValueEditor => IsNumeric && (writable || On || ShowInlineSourceControls);
    public bool ShowNumericReading => IsNumeric;
    public bool ShowBooleanReading => !IsNumeric;
    bool IsFeatureSwitch => TrainerCatalog.IsGameSwitch(mode.Field);
    string? BooleanReading => lastSnapshot == null || IsNumeric ? null : EngineValueFormat.Raw(mode.Field, mode.Field.Value);
    internal string? BooleanApplyTarget => BooleanReading switch { "false" => "true", "true" => "false", _ => null };
    public string BooleanStateText => BooleanReading switch
    {
        "false" => PanelLanguage.Current[historicalReading ? "Quick.LastDisabled" : "Quick.Disabled"],
        "true" => PanelLanguage.Current[historicalReading ? "Quick.LastEnabled" : "Quick.Enabled"],
        _ => "—"
    };
    public string ApplyButtonText => BooleanReading switch { "false" => "开启", "true" => "关闭", _ => "应用" };
    public string ApplyButtonName => ApplyButtonText + Title;
    public bool ApplyEnabled => ShowApply && Editable && (IsNumeric || BooleanApplyTarget != null);
    public bool ApplyButtonVisible => IsNumeric
        ? ShowApply || ShowInlineSourceControls
        : !IsFeatureSwitch && ShowApply && BooleanApplyTarget != null;
    public bool NumericLockVisible => IsNumeric && (ShowLock || ShowInlineSourceControls);
    public bool BooleanLockVisible => !IsFeatureSwitch && !IsNumeric && ShowLock;
    public bool BooleanLockEnabled => BooleanLockVisible && ToggleEnabled && (On || BooleanReading != null);
    public string BooleanLockText => Pending ? "取消锁定" : Locked ? "解除锁定" : BooleanReading switch
    {
        "true" => "锁定开启",
        "false" => "锁定关闭",
        _ => "锁定"
    };
    public string BooleanLockName => BooleanLockText + Title;
    public bool FeatureSwitchVisible => IsFeatureSwitch && (ShowApply || On);
    internal bool FeatureReleaseOnly => Locked && BooleanReading == null;
    internal bool FeatureShouldTurnOff => Locked || BooleanReading == "true";
    public bool FeatureSwitchActive => BooleanReading == "true";
    /// <summary>
    /// True when the modification is currently active/enabled (either actively locked or a live Bool switch turned ON).
    /// Closed/turned-off items return false so they stay neutral original color even inside Recent Applied.
    /// </summary>
    public bool IsActiveRow => Locked || IsThirdPartyCaveInputActive || (!IsNumeric && !historicalReading && BooleanReading == "true");
    public bool FeatureSwitchEnabled => FeatureSwitchVisible
        && (Pending || FeatureReleaseOnly ? ToggleEnabled : writable && !busy && BooleanReading != null);
    public string FeatureSwitchText => Pending ? "取消锁定" : FeatureReleaseOnly ? "解除锁定"
        : FeatureShouldTurnOff ? "关闭" : "开启";
    public string FeatureSwitchName => FeatureSwitchText + Title;
    string DisplayTarget(string value)
    {
        if (IsNumeric) return EngineValueFormat.Display(mode.Field, value);
        return EngineValueFormat.Raw(mode.Field, value) switch { "true" => "开启", "false" => "关闭", _ => value };
    }
    public bool HasDraft => !On && writable && targets.ContainsKey(mode.Field.Name) && Target != SampleInput;

    internal bool UntouchedFocusedSampleIsStale => focusedSample != null && !targets.ContainsKey(mode.Field.Name)
        && focusedSample != SampleInput;
    public bool ShowLock => lockable || on || pending;
    public bool ShowApply => lastSnapshot != null
        ? TrainerCatalog.ResolveActionPolicy(lastSnapshot, mode.Field) is AttributeActionPolicy.ApplyAndLock or AttributeActionPolicy.ApplyOnly
        : writable && !IsLockOnlyField;
    public bool ShowConfirmEffect => mode.Field.CanConfirmEffect;
    public bool ShowReadOnly => lastSnapshot != null && !ShowLock && !ShowApply;
    bool HasFieldSource => !IsFullAttributeRow && ShowReadOnly && mode.Field.SourceObjectId != null;
    public bool ShowInlineSourceControls => IsNumeric && HasFieldSource;
    public bool ShowFieldSource => !IsNumeric && HasFieldSource;
    public bool ShowReadOnlyMessage => ShowReadOnly && !HasFieldSource;
    public string ReadOnlyText => TrainerCatalog.IsVehicleResourceTotal(mode.Field) ? "实时只读 · 整车汇总"
        : TrainerCatalog.ApplyUnavailableReason(mode.Field);
    public bool ShowUnavailable => lastSnapshot == null && !ShowLock;
    public string UnavailableText { get; private set; } = "读取停止";
    public string ValueHint => mode.Field.EditScale!=1 && lastSnapshot!=null ? PanelLanguage.Current["Scale.Hint"] : lastSnapshot == null ? "本场景尚无有效实读值；已记住此字段。"
        +(On?$" 锁定目标：{rememberedLockTarget}，等待重新定位；暂不写入。":"")
        +(LastApplied.Length>0?$" 上次应用并回读：{DisplayTarget(LastApplied)}；不代表当前值或持续效果。":"")
        : IsThirdPartyCaveInput
            ? (IsThirdPartyCaveInputActive
                ? $"FLiNG 联锁代码洞写入槽已生效（当前已设目标：{Current}；此项为单向写入钩子，不读取游戏原有余额；填 0 可暂停单槽，点「全部解除」100% 还原）。"
                : $"FLiNG 联锁代码洞写入项（未部署，尚未读取游戏原值；建议值 {Current}，输入框留空点「应用」按建议值生效，或输入任意自定义数值后点「应用」）。")
        : ShowInlineSourceControls ? NumericReadout + "。选中输入框后读取来源，读到可应用字段时即可修改。"
        : historicalReading ? $"上次实读 {Current}。"
        : !writable ? $"当前实读 {Current}。{SwitchText}。"
        : $"当前实读：{Current}；{(ValueBreakdown.Length>0?ValueBreakdown+(IsInventoryCapacityField?"；实读为当前持有数，上限为当前底层容器可安全增至上限。":"；实读呈现总计，应用目标会同时设定基础和总计，随后可被加成重算。"):"")}{(HasDraft?"待应用目标："+Target+Unit+"；":"")}{(On?"锁定目标："+rememberedLockTarget+"；":"")}{(AppliedMark.Length>0?AppliedMark+"；":"")}模式：{Mode.Text}。"
            + (Editable ? (ShowApply ? "Enter 单次应用，Esc 取消未应用输入。" : "Enter 切换锁定，Esc 取消未锁定输入。") : "");
    public string LockAdvice => lastSnapshot == null ? "等待实读" : !writable ? SwitchText
        : ShowLock ? TrainerCatalog.LockGuidance(mode.Field).Label : "单次应用";
    public string MeaningAdvice => RuleQuantityNotice is { Length: > 0 } notice
        ? notice == RuleDrainNotice ? "开启期间余量下降" : "余量曾变化"
        : IsThirdPartyCaveInput && mode.Field.Note.Length > 0
        ? mode.Field.Note
        : IsFeatureSwitch && lastSnapshot is { Complete: true, WatchOnly: false }
        && BooleanReading != null && mode.Field.RelatedQuantity == null && mode.Field.Note.Length > 0
        ? mode.Field.Note
        : FormatLocalModelRowAdvice() is { Length: > 0 } aiNote
        ? aiNote
        : lastSnapshot != null && writable && ShowLock && !TrainerCatalog.IsGameSwitch(mode.Field)
            && mode.Field.Meaning?.CalculationRole=="current_state" && string.IsNullOrEmpty(mode.Field.EditScope)
        ? PanelLanguage.Current["Evidence.CurrentLock"]
        : FeatureVocabulary.Compact(mode.Field) is { Length: > 0 } role ? role + " · " + LockAdvice
        : PanelAlias.Length > 0 && LockAdvice == "语义待确认" ? "" : LockAdvice;

    string? FormatLocalModelRowAdvice()
    {
        if (Presentation == null) return null;
        string? note = Presentation.PolicyAdviceNote;
        bool isLocalAiNote = !string.IsNullOrEmpty(note)
            && (note.StartsWith("3B", StringComparison.Ordinal) || note.StartsWith("7B", StringComparison.Ordinal));
        if (isLocalAiNote)
        {
            string prefix = Presentation.LocalModelTranslated ? "AI补译 · " : "";
            string combined = prefix + note;
            return combined.Length <= 42 ? combined : combined[..41] + "…";
        }
        if (Presentation.LocalModelTranslated)
            return "本机AI补译 · " + LockAdvice;
        return null;
    }
    string OfflineTips
    {
        get
        {
            var guide = RuntimePriorGuide.Default;
            return guide.MultiTrainerLoaded && RuntimePriorGuide.DemandSlug(mode.Field.Name) is { } slug
                ? OfflineAdvice.Details(slug, guide) : "";
        }
    }
    public string MeaningDetails => OfflineTips+DisplayTitle+"\n"+FieldIdentifier+"\n"+FeatureVocabulary.Details(FeatureVocabulary.Describe(mode.Field))+"\n\n"+AvailableActionExplanation;
    public string ActionHint
    {
        get
        {
            string policySummary = lastSnapshot == null ? "" : TrainerCatalog.DescribeActionPolicy(lastSnapshot, mode.Field) is var p
                ? $"权限策略：{p.Label} · {p.Reason}\n" : "";
            string adviceSummary = Presentation?.PolicyAdviceNote is { Length: > 0 } advice ? advice + "\n" : "";
            return OfflineTips + Capability + " · " + Mode.Text + "\n"
                + policySummary
                + adviceSummary
                + (ShowInlineSourceControls ? "选中本行输入框以读取来源。\n" : writable ? AvailableActionExplanation + "\n" : "")
                + (IsFeatureSwitch && On && AppliedMark.Length > 0 ? AppliedMark + "\n" : "")
                + (RuleQuantityNotice.Length > 0 ? RuleQuantityNotice + "\n" : "") + Status + "\n" + Detail
                + (Presentation is { Explanation.Length: > 0 } presentation ? "\n" + presentation.Explanation : "");
        }
    }
    string AvailableActionExplanation => !writable ? SwitchText
        : IsFeatureSwitch && ShowLock ? "开启时先核对回读，再维持开启。关闭时解除维持并关闭功能。"
        : !IsNumeric ? ShowLock ? "开启或关闭只应用一次。锁定会保持按钮所示的状态。" : "点击开启或关闭以应用。"
        : ShowLock ? TrainerCatalog.LockGuidance(mode.Field).Explanation
        : "当前仅支持单次应用。应用会设定输入的目标值，随后数值可随游戏变化。";
    string GainLabel => new PanelLanguage.Fragment("Quick.Gain", $"{(lockEntry?.GainMultiplier > 1 ? lockEntry.GainMultiplier : 2):G3}").Render();
    public bool On => on || pending;
    public bool Locked => on;
    public bool Pending => pending;
    public bool LockRecovering => on && (lastSnapshot == null || mode.Field.Value == "—" || lockEntry is { Waiting: true } or { Verifying: true });
    bool LockStopped => lockEntry is { Active: false, Prepared: false } stopped && stopped.Message.Contains("停止", StringComparison.Ordinal);
    public bool IsZeroClampPreferred => IsNumeric && TrainerCatalog.IsZeroClampPreferred(mode.Field);
    public bool IsFreezeTimeCandidate => IsNumeric && TrainerCatalog.IsFreezeTimeCandidate(mode.Field);
    public string SwitchText => TrainerCatalog.IsVehicleResourceTotal(mode.Field) ? "修改来源待定位" : pending ? "核对中" : on
        ? lockEntry?.Verifying == true ? "复核中" : LockRecovering ? "待续接"
            : LockModes.Normalize(lockEntry?.LockMode) switch
            {
                LockModes.NonDecreasing => PanelLanguage.Current["Quick.Floor"],
                LockModes.ZeroClamp => PanelLanguage.Current["Quick.Clamp"],
                LockModes.GainMultiplier => GainLabel,
                _ => IsFreezeTimeCandidate ? "已冻结" : "已锁定"
            }
        : LockStopped ? "已停止" : lockEntry?.Prepared == true ? "待启用"
        : ShowInlineSourceControls ? "锁定"
        : !writable && mode.Field.ShowInQuickPanel ? "仅显示读数"
        : IsZeroClampPreferred ? "归零锁"
        : IsFreezeTimeCandidate ? "冻结时间" : "锁定";
    public string LockNotice => LockStopped || LockRecovering ? lockEntry?.Message ?? "" : "";
    public string RuleQuantityNotice => !LockStopped && !LockRecovering && mode.Field is { Value: "true", StorageBinding: { } binding }
        && observedRuleQuantityChange is { } change && (change.Field, change.Binding) == (mode.Field.Name, binding)
        ? change.Decreased ? RuleDrainNotice : "开关开启期间，采到余量变化。" : "";
    internal void SetObservedEnabledRuleQuantityChange(bool observed, bool decreased = false)
    {
        (string Field, string Binding, bool Decreased)? current = observed && mode.Field.StorageBinding is { } binding
            ? (mode.Field.Name, binding, decreased) : null;
        if (observedRuleQuantityChange == current) return;
        observedRuleQuantityChange = current;
        Changed(nameof(RuleQuantityNotice));
        Changed(nameof(MeaningAdvice));
        Changed(nameof(ActionHint));
    }
    internal string ActiveLockIdentity => on && !pending && lockEntry is {} entry && entry.Field == mode.Field.Name ? entry.Identity : "";
    public bool ToggleEnabled => (pending || on || lockable) && (!busy || pending || on && (lastSnapshot == null || mode.Field.Value == "—"));
    public bool Editable => writable && !on && !pending && !busy;
    public bool Removable => !on && !pending && !busy;
    public string Capability => !writable ? SwitchText : IsLockOnlyField
        ? (IsDerivedCacheField ? "派生缓存 · 仅保留锁定开关（建议改源头或开启锁定）" : "易受游戏规则还原 · 仅保留锁定开关")
        : lockable ? "应用后正常变化 · 锁定保持目标"
        : mode.Field.EditScope=="来源值" ? "应用来源值 · 正常重算路径需核对" : "应用原始值 · 可能被重算覆盖";
    public string PlayerStatus => PlayerCopy.IsTechnical(Status) ? PlayerSource : Status;
    public string Status => message.Length > 0 ? message : mode.Field.Note;
    public string Detail => mode.Field.Name + " · " + mode.Field.Type + " · " + mode.Field.Note+"\n"+FeatureVocabulary.Details(FeatureVocabulary.Describe(mode.Field));
    public string Shortcut { get => shortcut; set { shortcut = value; Changed(); } }
    public Key Hotkey { get; set; }
    public ModifierKeys Modifiers { get; set; }
    internal TrainerFeature Feature { get; private set; }
    public void Update(TrainerFeature feature, EngineSnapshot snapshot, bool operationBusy, string? pendingField)
    {
        string previousTarget = Target;
        string previousEditorTarget = EditorTarget;
        var previousField = mode.Field;
        var previousState = PresentationState();
        bool titleChanged = Title != feature.Title;
        Feature = feature;
        Title = feature.Title;
        EvidenceOrder = feature.EvidenceOrder;
        lastSnapshot = snapshot;
        string name = mode.Field.Name;
        bool discardedDraft = false;
        bool modesChanged = !CanReuseModes(feature.Modes);
        if (modesChanged)
        {
            foreach (var previous in Modes)
            {
                var field = previous.Field;
                var next = feature.Modes.FirstOrDefault(f => f.Name == field.Name);
                if (next != null && SameInputBinding(field, next)) continue;
                if (targets.Remove(field.Name)) discardedDraft = true;
                appliedValues.Remove(field.Name);
                bridgeReceipts.Remove(field.Name);
                attempts.Remove(field.Name);
            }
            Modes = feature.Modes.Select(f => new TrainerMode(f)).ToArray();
        }
        // Ordinary samples don't invalidate a draft for the same storage.
        mode = Modes.FirstOrDefault(m => m.Field.Name == name) ?? Modes[0];
        IEnumerable<EngineLockEntry>? entries = null;
        if (snapshot.LockStatus?.Entries is { Count: > 0 } lockEntries && snapshot.Players.FirstOrDefault() is { } owner)
        {
            string ownerIdentity = EngineIdentity.Player(owner.Identity);
            entries = lockEntries.Where(entry => EngineIdentity.Player(entry.Identity) == ownerIdentity);
        }
        var activeEntry = entries?.FirstOrDefault(e => e.Active && Modes.Any(m => m.Field.Name == e.Field));
        if (pendingField != null && Modes.FirstOrDefault(m => m.Field.Name == pendingField) is { } waitingMode)
            mode = waitingMode;
        else if (activeEntry != null && Modes.FirstOrDefault(m => m.Field.Name == activeEntry.Field) is { } activeMode)
            mode = activeMode;

        // Bind lockEntry/on/rememberedLockTarget strictly to the resolved mode so multi-mode rows never mix mode A lock onto mode B.
        var entry = entries?.FirstOrDefault(e => e.Active && e.Field == mode.Field.Name)
            ?? entries?.FirstOrDefault(e => e.Field == mode.Field.Name);
        if (entry is { Active: true })
            rememberedLockTarget = DisplayTarget(entry.Value);
        else if (pendingField == mode.Field.Name && targets.TryGetValue(mode.Field.Name, out string? draft))
            rememberedLockTarget = draft + Unit;
        else if (pendingField == mode.Field.Name && IsFeatureSwitch)
            rememberedLockTarget = "开启";
        else
            rememberedLockTarget = "";
        lockEntry = entry;
        on = entry?.Active == true; pending = pendingField == mode.Field.Name; busy = operationBusy;
        UpdateCapability(snapshot);
        if (!writable || On || focusedSample == null || !SameInputBinding(previousField, mode.Field))
            ResetFocusedSample();
        message = pending ? "正在核对并申请锁定。可点击锁定控件取消后续锁定。" : entry?.Message ??
            (discardedDraft ? "旧目标已撤销。请核对当前字段读数。" : "");
        if (titleChanged)
        {
            Changed(nameof(Title)); Changed(nameof(ApplyButtonName)); Changed(nameof(BooleanLockName)); Changed(nameof(FeatureSwitchName));
        }
        if (modesChanged || previousState != PresentationState())
            RefreshProperties(includeTarget: previousTarget != Target, includeEditorTarget: previousEditorTarget != EditorTarget);
    }
    bool CanReuseModes(IReadOnlyList<EngineAttribute> fields)
    {
        if (fields.Count != Modes.Count) return false;
        // Drafts are keyed by name. Recheck them whenever several modes share a name.
        HashSet<string>? names = fields.Count > 1 ? new(fields.Count, StringComparer.Ordinal) : null;
        for (int i = 0; i < fields.Count; i++)
            if (fields[i] != Modes[i].Field || names?.Add(fields[i].Name) == false) return false;
        return true;
    }
    // A new snapshot still resolves eligibility, lock evidence and focus before WPF sees the row.
    (bool HasReading, bool SmartLock, TrainerMode Mode, bool On, bool Pending, bool Writable, bool Lockable, bool Busy,
        EngineLockEntry? LockEntry, string Message, string LockTarget, string? FocusedSample) PresentationState() =>
        (lastSnapshot != null, CanUseSmartLockModes, mode, on, pending, writable, lockable, busy, lockEntry, message, rememberedLockTarget, focusedSample);
    internal static bool SameInputBinding(EngineAttribute left, EngineAttribute right) => left.Name == right.Name
        && left.Type == right.Type && left.StorageBinding == right.StorageBinding
        && left.EditScale == right.EditScale && left.EditUnit == right.EditUnit;
    void ResetFocusedSample() => focusedSample = valueInputFocused && writable && !On ? SampleInput : null;
    internal void SetValueInputFocused(bool focused)
    {
        if (valueInputFocused == focused) return;
        string previousTarget = Target;
        valueInputFocused = focused;
        ResetFocusedSample();
        if (previousTarget != Target) Changed(nameof(Target));

    }
    void UpdateCapability(EngineSnapshot snapshot)
    {
        writable = TrainerCatalog.CanApply(snapshot, mode.Field);
        lockable = TrainerCatalog.CanLock(snapshot, mode.Field);
    }
    public void Invalidate(bool waiting = false, EngineLockEntry? entry = null)
    {
        targets.Clear(); // An unavailable sample cannot keep an old number in the live-value editor.
        focusedSample = null;
        if (entry is { Active: true } && Modes.FirstOrDefault(candidate => candidate.Field.Name == entry.Field) is {} lockedMode)
            mode = lockedMode;
        lastSnapshot = null; pending = writable = lockable = false; busy = true;
        observedRuleQuantityChange = null;
        lockEntry = entry;
        on = waiting && entry?.Active == true;
        rememberedLockTarget = on ? DisplayTarget(entry!.Value) : "";
        UnavailableText = waiting ? "等待对象" : "读取停止";
        message = LockNotice.Length > 0 ? LockNotice : waiting ? "已记住属性；等待本场景对象；旧输入不会自动应用。" : "读取停止或身份已变化；没有可用写入目标。";
        RefreshProperties();
    }
    internal void DiscardDraft() { if (!Editable) return; targets.Remove(mode.Field.Name); ResetFocusedSample(); RefreshProperties(); }
    internal void AcknowledgeDraft(string rawTarget, EngineAttribute? targetField = null, EngineWriteRequest? receipt = null)
    {
        var field = targetField ?? mode.Field;
        appliedValues[field.Name] = rawTarget;
        if (receipt is { UserInitiated:true, PreparingLock:false }) bridgeReceipts[field.Name] = receipt;
        else bridgeReceipts.Remove(field.Name);
        RefreshProperties();
        if (On) return;
        string draftText = targets.TryGetValue(field.Name, out string? saved) ? saved
            : field.Name == mode.Field.Name ? Target : "";
        if (EngineValueFormat.Raw(field, draftText) != rawTarget) return;
        targets.Remove(field.Name);
        if (field.Name == mode.Field.Name) ResetFocusedSample();
        RefreshProperties();
    }
    internal void FinishAttempt(string rawTarget, EngineWriteResult? result, EngineAttribute? targetField = null)
    {
        var field = targetField ?? mode.Field;
        if (result?.ReadBackMatches == true)
        {
            immediateSnapback = false;
            snapbackSource = null;
        }
        else
        {
            bridgeReceipts.Remove(field.Name);
        }
        string outcome = result == null ? "结果未知" : result.ReadBackMatches ? "存储已回读" : result.Attempted ? "结果未确认" : "未写入";
        attempts[field.Name] = (rawTarget, outcome, result?.ReadBackMatches == true);
        if (targets.TryGetValue(field.Name, out string? draft) && EngineValueFormat.Raw(field, draft) == rawTarget)
        {
            targets.Remove(field.Name);
            if (field.Name == mode.Field.Name) ResetFocusedSample();
        }
        RefreshProperties();
    }
    internal void DiscardSceneDrafts(bool retainHistory = false)
    {
        targets.Clear();
        focusedSample = null;
        observedRuleQuantityChange = null;
        immediateSnapback = false;
        snapbackSource = null;
        snapbackHasCrossObjects = false;
        if (retainHistory)
        {
            attempts.Clear();
            RefreshProperties();
        }
        else ClearAppliedHistory();
    }
    static readonly PropertyChangedEventArgs[] refreshedProperties = new[]
    {
        nameof(EvidenceLabel), nameof(CompactEvidenceLabel), nameof(EvidenceHint), nameof(CanBridge), nameof(WasApplied), nameof(ShowModifiedHighlight), nameof(AppliedMark), nameof(InlineAppliedMark),
        nameof(Modes), nameof(Mode), nameof(PlayerTitle), nameof(PlayerSource), nameof(DisplayTitle), nameof(FieldIdentifier), nameof(SecondaryFieldIdentifier),
        nameof(FeedbackLabel), nameof(OwnerClassLabel), nameof(SupersededLabel), nameof(CanPinFromView),
        nameof(Target), nameof(EditorTarget), nameof(Current), nameof(NumericReadout), nameof(ValueBreakdown),
        nameof(SecondaryReadout), nameof(ShowSecondaryReadout), nameof(SecondaryReadoutHint),
        nameof(BaseValueLabel), nameof(LockTargetLabel), nameof(HasBreakdown), nameof(On), nameof(Locked),
        nameof(CanUseSmartLockModes), nameof(Pending), nameof(SwitchText), nameof(LockRecovering), nameof(LockNotice), nameof(RuleQuantityNotice), nameof(ToggleEnabled),
        nameof(ShowSnapbackGuidance), nameof(SnapbackGuidanceText), nameof(HasSnapbackSourceButton), nameof(SnapbackSourceButtonText), nameof(SnapbackSourceTooltip), nameof(ShowSnapbackCrossObjectFallback),
        nameof(Editable), nameof(Removable), nameof(Capability), nameof(Status), nameof(PlayerStatus), nameof(Detail), nameof(Unit),
        nameof(ValueReadOnly), nameof(HasDraft), nameof(ShowLock), nameof(ShowApply), nameof(ShowConfirmEffect),
        nameof(ShowValueEditor), nameof(ShowNumericReading), nameof(ShowBooleanReading), nameof(BooleanStateText), nameof(FeatureSwitchActive), nameof(IsActiveRow), nameof(ApplyButtonText), nameof(ApplyButtonName), nameof(ApplyEnabled), nameof(ApplyButtonVisible),
        nameof(NumericLockVisible), nameof(BooleanLockVisible), nameof(BooleanLockEnabled), nameof(BooleanLockText), nameof(BooleanLockName),
        nameof(FeatureSwitchVisible), nameof(FeatureSwitchEnabled), nameof(FeatureSwitchText), nameof(FeatureSwitchName),
        nameof(ShowReadOnly), nameof(ShowFieldSource), nameof(ShowInlineSourceControls), nameof(ShowReadOnlyMessage), nameof(ReadOnlyText),
        nameof(ShowUnavailable), nameof(UnavailableText), nameof(ValueHint),
        nameof(ActionHint), nameof(LastApplied), nameof(LockAdvice), nameof(MeaningAdvice), nameof(MeaningDetails)
    }.Select(name => new PropertyChangedEventArgs(name)).ToArray();

    (string Field,string Type) lastPreferenceField;
    void RefreshProperties(bool includeTarget = true, bool includeEditorTarget = true)
    {
        if (PropertyChanged == null) return;
        if (lastPreferenceField != (FieldIdentifier,Mode.Field.Type))
        {
            lastPreferenceField = (FieldIdentifier,Mode.Field.Type);
            Changed(nameof(PanelAlias)); Changed(nameof(PanelHidden));
        }
        foreach (var args in refreshedProperties)
            if ((includeTarget || args.PropertyName != nameof(Target))
                && (includeEditorTarget || args.PropertyName != nameof(EditorTarget))) PropertyChanged?.Invoke(this, args);
    }
}

public partial class TrainerWindow : Window
{
    internal void ShowStatusReadings(IReadOnlyList<StatusPanelReading> readings)
    {
        StatusPanelText.Text = string.Join("    ", readings.Select(r => r.Display));
        StatusPanelObservation.Visibility = readings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    readonly Action<TrainerAction> dispatch;
    readonly Action<bool> setPaused;
    readonly Action? openPresets;
    readonly ObservableCollection<TrainerRow> rows = [];
    readonly Dictionary<string, TrainerRow> unavailableRows = new(StringComparer.Ordinal);
    readonly HashSet<string> chosen = [];
    // Recommendation history is scoped to this player/run. A manual removal remains removed.
    readonly HashSet<string> recommendedSeen = [];
    IReadOnlyList<TrainerFeature> catalog = [];
    EngineSnapshot? snapshot;
    string lastApplicationStatus="";
    string identity = "";
    string lockOwner = "";
    string orderIdentity = "";
    string sceneIdentity = "";
    readonly List<string> rowOrder = [];
    readonly List<string> recentPending=[];
    long recentTouchSequence;
    readonly Dictionary<string, long> recentTouches = new(StringComparer.Ordinal);
    readonly bool offline;
    readonly string prefix = "CheatL-panel-" + Guid.NewGuid().ToString("N") + "-";
    readonly HashSet<string> registered = [];
    TrainerRow? capturing;
    TrainerRow? focusedValueRow;
    bool valueFocusLossQueued;
    bool initialized;
    bool operationBusy;
    string? pendingField;
    TrainerRow? dragging;
    Point dragStart;
    bool dragActive;
    bool isClosed;
    DateTime nextDragScroll;
    const string DragFormat="CheatL.TrainerRow";
    public TrainerWindow(Action<TrainerAction> dispatch, Action<bool> setPaused, bool offline = false, Action? openPresets = null)
    {
        this.dispatch = dispatch; this.setPaused = setPaused; this.offline = offline; this.openPresets = openPresets;
        InitializeComponent();
        FieldRecovery.SetBinding(VisibilityProperty,new System.Windows.Data.Binding(nameof(Visibility)) { Source=EmptyFields });
        ItemRecovery.SetBinding(VisibilityProperty,new System.Windows.Data.Binding(nameof(Visibility)) { Source=EmptyInventory });
        ManagementFeatures.ItemsSource = rows;
        InitializePresentation();
        PresetsButton.Visibility = openPresets == null ? Visibility.Collapsed : Visibility.Visible;
        WindowViewport.Attach(this);
        PreviewKeyDown += CaptureKey;
        AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(ValueFocusLost));
        PanelLanguage.Current.PropertyChanged += OnPanelLanguageChanged;
        TrainerSoundEffects.EnabledChanged += OnSoundEnabledChanged;
        UpdateSoundToggleVisual(TrainerSoundEffects.Enabled);
        SetCompactRowsMode(LoadCompactRowsPreference(offline), persist: false);
        Closed += (_, _) => { isClosed = true; PanelLanguage.Current.PropertyChanged -= OnPanelLanguageChanged; TrainerSoundEffects.EnabledChanged -= OnSoundEnabledChanged; ClearHotkeys(); };
    }
    void OnPanelLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (isClosed) return;
        ResetComparison();
        EvidenceBar.Visibility = Visibility.Collapsed;
        RefreshRowLanguages();
        fullWindow?.RefreshRowLanguages();
        if (e.PropertyName == nameof(PanelLanguage.Code))
        {
            BuiltinSwitchesList.Items.Refresh();
            BuiltinSwitchPills?.Items.Refresh();
            ObjectSwitcherPills?.Items.Refresh();
            RefreshBuiltinSwitchesSummary();
            RefreshCrossObjectToggleText();
        }
        RefreshGap(EmptyFields.Visibility == Visibility.Visible ? 0 : 1);
    }
    internal void RefreshRowLanguages()
    {
        foreach (var row in rows) row.RefreshLanguage();
        foreach (var row in inventoryRows) row.RefreshLanguage();
    }
    void Presets_Click(object sender, RoutedEventArgs e) => openPresets?.Invoke();
    internal void SetObjectBack(bool available) => BackObjectButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
    void BackObject_Click(object sender, RoutedEventArgs e) => dispatch(new("", "", "back-object"));
    // Window-local opt-in. The normal view keeps the exact field in the tooltip.
    public static readonly DependencyProperty ShowOriginalNamesProperty = DependencyProperty.Register(
        nameof(ShowOriginalNames),typeof(bool),typeof(TrainerWindow),new PropertyMetadata(false));
    public bool ShowOriginalNames
    {
        get => (bool)GetValue(ShowOriginalNamesProperty);
        set => SetValue(ShowOriginalNamesProperty,value);
    }
    public static readonly DependencyProperty CompactRowsModeProperty = DependencyProperty.Register(
        nameof(CompactRowsMode), typeof(bool), typeof(TrainerWindow), new PropertyMetadata(false));
    public bool CompactRowsMode
    {
        get => (bool)GetValue(CompactRowsModeProperty);
        set => SetValue(CompactRowsModeProperty, value);
    }
    bool routeGuideCollapsed;
    bool routeGuideUserChoice;
    internal void SetCompactRowsMode(bool enabled, bool persist = true)
    {
        CompactRowsMode = enabled;
        if (CompactRowsToggle != null) CompactRowsToggle.IsChecked = enabled;
        if (persist && !offline) SaveCompactRowsPreference(enabled);
        if (!routeGuideUserChoice)
            ApplyRouteGuideCollapse(enabled);
        fullWindow?.SetCompactRowsMode(enabled, persist: false);
    }
    void CompactRows_Click(object sender, RoutedEventArgs e) =>
        SetCompactRowsMode(CompactRowsToggle?.IsChecked == true, persist: true);
    void GameRouteToggle_Click(object sender, RoutedEventArgs e)
    {
        routeGuideUserChoice = true;
        ApplyRouteGuideCollapse(!routeGuideCollapsed);
    }
    void ApplyRouteGuideCollapse(bool collapsed)
    {
        routeGuideCollapsed = collapsed;
        if (GameRouteBody != null)
            GameRouteBody.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (GameRouteToggleButton != null)
        {
            string key = collapsed ? "Trainer.RouteExpand" : "Trainer.RouteCollapse";
            PanelLanguage.Bind(GameRouteToggleButton, Button.ContentProperty, key);
            PanelLanguage.Bind(GameRouteToggleButton, System.Windows.Automation.AutomationProperties.NameProperty, key);
        }
    }
    static bool LoadCompactRowsPreference(bool isOffline)
    {
        if (isOffline || IsOfflineSmokeProcess()) return false;
        try
        {
            string path = CompactRowsPreferencePath();
            if (System.IO.File.Exists(path))
            {
                string raw = System.IO.File.ReadAllText(path).Trim();
                return raw.Equals("1", StringComparison.Ordinal) || raw.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return false;
    }
    static void SaveCompactRowsPreference(bool enabled)
    {
        if (IsOfflineSmokeProcess()) return;
        try
        {
            string path = CompactRowsPreferencePath();
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(path, enabled ? "1" : "0");
        }
        catch { }
    }
    static string CompactRowsPreferencePath() => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CheatL", "compact-rows.txt");
    static bool IsOfflineSmokeProcess()
    {
        try
        {
            foreach (string arg in Environment.GetCommandLineArgs())
            {
                if (arg.Contains("offline-smoke", StringComparison.OrdinalIgnoreCase)
                    || arg.Equals("--offline-only", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }
    internal IReadOnlyList<TrainerRow> Rows => rows;
    internal bool MoveRow(TrainerRow source, TrainerRow target, bool after=false, bool manual=true)
    {
        if(!rows.Contains(source) || !rows.Contains(target) || source==target)return false;
        if (manual && source.Section is {} section && section == target.Section && presentationOrder.UsesAutomaticOrder(section))
        {
            // Keep every other group's positions while adopting this group's visible order.
            var positions = Enumerable.Range(0, rows.Count).Where(i => rows[i].Section == section).ToArray();
            var ordered = positions.Select(i => rows[i])
                .OrderBy(r => r, Comparer<TrainerRow>.Create(presentationOrder.Compare)).ToArray();
            for (int i = 0; i < positions.Length; i++)
            {
                int fromIndex = rows.IndexOf(ordered[i]);
                int toIndex = positions[i];
                if (fromIndex == toIndex) continue;
                rows.Move(fromIndex, toIndex);
                rows.Move(toIndex + 1, fromIndex);
            }
        }
        int from=rows.IndexOf(source),to=rows.IndexOf(target)+(after?1:0);
        if(from<to)to--;
        if(from==to)return false;
        rows.Move(from,to);
        if(manual)
        {
            source.ManualSection = source.Section?.Title is "常用" or "已验有效"
                ? source.Category
                : source.Section?.Title ?? source.Category;
            source.ManuallyPlaced=true;
        }
        var hiddenOrder = rowOrder.Select((key, index) => (key, index))
            .Where(position => unavailableRows.ContainsKey(position.key)).ToArray();
        rowOrder.Clear(); rowOrder.AddRange(rows.Select(r => r.Key));
        foreach (var (key, index) in hiddenOrder) rowOrder.Insert(Math.Min(index, rowOrder.Count), key);
        // Automatic recent moves share the presentation refresh after the whole batch.
        if (manual) { RefreshPresentation(true); RememberLayout(true); }
        return true;
    }
    void MoveTop_Click(object sender,RoutedEventArgs e)
    { if((sender as FrameworkElement)?.DataContext is TrainerRow row && rows.Count>0){row.Pinned=true;if (!MoveRow(row,rows[0])) RememberLayout();RefreshPresentation(true);UpdateFullPins();} }
    void Grip_Down(object sender,MouseButtonEventArgs e)
    { dragging=(sender as FrameworkElement)?.DataContext as TrainerRow;dragStart=e.GetPosition(this); }
    void Grip_Move(object sender,MouseEventArgs e)
    {
        if(e.LeftButton!=MouseButtonState.Pressed){dragging=null;return;}
        if(dragging==null || !rows.Contains(dragging))return;
        var point=e.GetPosition(this);
        if(Math.Abs(point.X-dragStart.X)<SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(point.Y-dragStart.Y)<SystemParameters.MinimumVerticalDragDistance)return;
        dragActive=true;
        try{DragDrop.DoDragDrop((DependencyObject)sender,new DataObject(DragFormat,dragging),DragDropEffects.Move);}
        finally{dragActive=false;dragging=null;}
    }
    void Row_DragOver(object sender,DragEventArgs e)
    {
        e.Effects=e.Data.GetData(DragFormat) is TrainerRow row && rows.Contains(row)?DragDropEffects.Move:DragDropEffects.None;
        e.Handled=true;
        if(e.Effects==DragDropEffects.None || DateTime.UtcNow<nextDragScroll)return;
        var scroll=Descendants(Features).OfType<ScrollViewer>().FirstOrDefault();
        if(scroll==null)return;
        var point=e.GetPosition(scroll);nextDragScroll=DateTime.UtcNow.AddMilliseconds(120);
        if(point.Y<28)scroll.LineUp();else if(point.Y>scroll.ActualHeight-28)scroll.LineDown();
    }
    void Row_Drop(object sender,DragEventArgs e)
    {
        if(e.Data.GetData(DragFormat) is TrainerRow source && (sender as FrameworkElement)?.DataContext is TrainerRow target)
        {
            var element=(FrameworkElement)sender;
            bool pinChanged = false;
            if(target.Pinned && !source.Pinned){source.Pinned=true;pinChanged=true;}
            else if(!target.Pinned && source.Section!=target.Section){Say("跨分组拖动请放入常用区；同组可自由排序。");e.Handled=true;return;}
            if(MoveRow(source,target,e.GetPosition(element).Y>element.ActualHeight/2))Say("字段顺序已调整；本次会话刷新保留顺序，没有修改游戏数值。");
            if(pinChanged) { RememberLayout(); UpdateFullPins(); }
        }
        RefreshPresentation(); e.Handled=true;
    }
    internal void FinishAttempt(EngineWriteRequest write,EngineWriteResult? result)
    {
        fullWindow?.FinishAttempt(write, result);
        if (!HasDisplayedWrite(write)) return;
        if (result?.ReadBackMatches!=true) appliedHints.RemoveAll(h=>h.Original.Name==write.Field);
        bool hasCrossObjects = CrossObjectList?.ItemsSource is IReadOnlyList<CrossObjectHighlight> col && col.Count > 0;
        foreach (var row in rows)
        {
            var matched = row.Modes.FirstOrDefault(m => write.MatchesField(m.Field));
            if (matched != null)
            {
                row.FinishAttempt(write.NewValue, result, matched.Field);
                if (result is { Attempted: true, ReadBackMatches: false } && !write.PreparingLock)
                {
                    var related = MainWindow.FindRelatedCrossObjectSource(snapshot, write.Identity, matched.Field);
                    row.SetSnapbackGuidance(true, related, hasCrossObjects);
                }
            }
        }
        if (StrongFilterSelected) RefreshPresentation(true);
    }
    internal IReadOnlyList<TableReadback> ShareableReadbacks(EngineSnapshot current,EnginePlayer owner)
    {
        var result=new List<TableReadback>();
        if (snapshot is not {Complete:true,WatchOnly:false,Players:[var player]} sample ||
            !current.Complete || current.WatchOnly || current.StartTicks!=sample.StartTicks ||
            current.ProcessId!=sample.ProcessId || player.Identity!=owner.Identity ||
            current.Players.Count(p=>p.Identity==owner.Identity)!=1 || !current.Players.Contains(owner))
            return result;
        var active=owner.Fields.ToLookup(f=>f.Name,StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var field=row.Mode.Field;
            if (!row.CurrentlyDiscovered || row.Pending || row.HasDraft || row.IsIneffective ||
                string.IsNullOrEmpty(row.LastApplied) || string.IsNullOrEmpty(field.StorageBinding) ||
                active[field.Name].Take(2).ToArray() is not [var live] || live.Type!=field.Type ||
                !TrainerRow.SameInputBinding(field,live) || !EngineValueFormat.SameReading(live,live.Value,row.LastApplied) ||
                !TrainerCatalog.CanApply(current,live)) continue;
            string keys="";
            if (row.Hotkey!=Key.None)
            {
                var mods=row.Modifiers;
                if ((mods & ~(ModifierKeys.Control|ModifierKeys.Alt|ModifierKeys.Shift))!=0)
                    throw new System.IO.InvalidDataException("热键不支持分享。");
                keys=(mods.HasFlag(ModifierKeys.Control)?"Ctrl+":"")+
                     (mods.HasFlag(ModifierKeys.Alt)?"Alt+":"")+
                     (mods.HasFlag(ModifierKeys.Shift)?"Shift+":"")+row.Hotkey;
            }
            result.Add(new(live.Name,live.Type,TrainerCatalog.ChineseTitle(live),row.LastApplied,live.Value,keys) { EditScale=live.EditScale, EditUnit=live.EditUnit });
        }
        return result;
    }

    internal void AcceptReadback(EngineWriteRequest write)
    {
        fullWindow?.AcceptReadback(write);
        if (!HasDisplayedWrite(write)) return;
        RememberAppliedHint(write);
        var added = catalog.FirstOrDefault(f => f.Modes.Any(write.MatchesField));
        if(added!=null && chosen.Add(added.Key)){SynchronizeRows();UpdateRows();}
        TrainerRow? movedRow = null;
        foreach (var row in rows.ToArray())
        {
            var matched = row.Modes.FirstOrDefault(m => write.MatchesField(m.Field));
            if (matched == null) continue;
            movedRow ??= row;
            row.AcknowledgeDraft(write.NewValue, matched.Field, write);
            SyncRecentState(row, lockBecameActive: true);
            recentPending.Remove(row.Key);
            recentPending.Add(row.Key);
        }
        if (movedRow != null)
        {
            if (IsFullAttributes) fullRecentSection.Expanded = true;
            else if (sections.TryGetValue("最近应用", out var recentSection)) recentSection.Expanded = true;
        }
        FlushRecent(); RefreshPresentation();
        if (movedRow != null && !FocusIsInValueEditor && Features.IsVisible && MatchesPresentation(movedRow))
            Features.ScrollIntoView(movedRow);
    }
    bool HasDisplayedWrite(EngineWriteRequest write) => snapshot?.StartTicks == write.StartTicks
        && snapshot.Players.Any(p => p.Identity == write.Identity && p.Fields.Any(write.MatchesField));
    void FlushRecent()
    {
        // Keep the focused editor in place before and during typing.
        if (FocusIsInValueEditor) return;
        foreach(string key in recentPending)
            if(rows.FirstOrDefault(r=>r.Key==key) is {} row && !row.Pinned && !row.ManuallyPlaced && rows.Count>0)MoveRow(row,rows[0],manual:false);
        recentPending.Clear();
    }
    void SyncRecentState(TrainerRow row, bool lockBecameActive)
    {
        if (!row.HasModifiedQueueState)
        {
            recentTouches.Remove(row.Key);
            row.RecentOrder = 0;
            return;
        }
        if (lockBecameActive)
        {
            long nextOrder = ++recentTouchSequence;
            recentTouches[row.Key] = nextOrder;
            row.RecentOrder = nextOrder;
            return;
        }
        if (recentTouches.TryGetValue(row.Key, out long existing) && existing > 0)
            row.RecentOrder = existing;
        else if (row.RecentOrder > 0)
            recentTouches[row.Key] = row.RecentOrder;
        else
        {
            long fallbackOrder = ++recentTouchSequence;
            recentTouches[row.Key] = fallbackOrder;
            row.RecentOrder = fallbackOrder;
        }
    }
    internal bool Managing => ManageView.Visibility == Visibility.Visible;
    internal void SetManaging(bool managing)
    {
        if (ShowingNumericCandidates && !managing) return;
        if (ShowingNumericCandidates) ShowItems(false);
        if(itemView)ShowItems(false);
        MainList.Visibility = managing ? Visibility.Collapsed : Visibility.Visible;
        ManageView.Visibility = managing ? Visibility.Visible : Visibility.Collapsed;
        SyncCrossObjectVisibility();
        PanelLanguage.Bind(ManageButton, Button.ContentProperty, managing ? "Trainer.BackList" : "Trainer.Manage");
    }
    void Manage_Click(object sender, RoutedEventArgs e) => SetManaging(!Managing);
    void SoundToggle_Click(object sender, RoutedEventArgs e)
    {
        bool next = !TrainerSoundEffects.Enabled;
        TrainerSoundEffects.Enabled = next;
        if (next) TrainerSoundEffects.PlayApply();
    }
    void OnSoundEnabledChanged(bool soundEnabled)
    {
        if (isClosed) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!isClosed) UpdateSoundToggleVisual(soundEnabled);
        }));
    }
    void UpdateSoundToggleVisual(bool soundEnabled)
    {
        SoundOnIcon.Visibility = soundEnabled ? Visibility.Visible : Visibility.Collapsed;
        SoundOffIcon.Visibility = soundEnabled ? Visibility.Collapsed : Visibility.Visible;
        string key = soundEnabled ? "Trainer.SoundOn" : "Trainer.SoundOff";
        PanelLanguage.Bind(SoundToggleButton, FrameworkElement.ToolTipProperty, key);
        PanelLanguage.Bind(SoundToggleButton, System.Windows.Automation.AutomationProperties.NameProperty, key);
    }
    internal void EditKey(TrainerRow row, Key key)
    {
        if (!rows.Contains(row) || !row.Editable) return;
        if (key == Key.Enter)
        {
            if (row.ShowApply) Send(row, "apply");
            else if (row.ShowLock) Send(row, row.On ? "disable" : "lock");
        }
        else if (key == Key.Escape) { row.DiscardDraft(); Say("已取消未应用的输入；没有写入或恢复游戏数值。"); }
    }
    void Value_KeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrainerRow { Editable: true } row
            || e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true; EditKey(row, e.Key);
    }
    void Value_Focus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox { DataContext: TrainerRow row }) return;
        if (focusedValueRow != row) focusedValueRow?.SetValueInputFocused(false);
        focusedValueRow = row;
        row.SetValueInputFocused(true);
        Say(row.ValueHint);
        if (!row.ShowInlineSourceControls) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (isClosed) return;
            if (ReferenceEquals(focusedValueRow, row) && FocusIsInValueEditor && row.ShowInlineSourceControls)
                RequestFieldSource(row, "prepare-source");
        }));
    }
    bool FocusIsInValueEditor => focusedValueRow != null
        && Keyboard.FocusedElement is TextBox editor && ReferenceEquals(editor.DataContext, focusedValueRow);
    void ValueFocusLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (focusedValueRow == null || valueFocusLossQueued) return;
        valueFocusLossQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            valueFocusLossQueued = false;
            if (isClosed || FocusIsInValueEditor || focusedValueRow is not { } row) return;
            focusedValueRow = null;
            row.SetValueInputFocused(false);
            FlushRecent();
            RefreshPresentation();
        }));
    }
    internal void Say(string text)
    {
        Feedback.Text = text;
        fullWindow?.Say(text);
    }
    internal Func<EngineSnapshot?, string?, DiscoveryGapDiagnostics.Result>? GapLookup { get; set; }
    internal event Action<DiscoveryGapDiagnostics.Card>? GapSelected;

    void RefreshGap(int visible)
    {
        if (IsFullAttributes || snapshot == null || GapLookup == null) { GapBar.Visibility = Visibility.Collapsed; return; }
        string? term = visible == 0 ? RuntimePriorGuide.DemandSlug(FieldSearch.Text) : null;
        var result = GapLookup(snapshot, term);
        GapBar.Visibility = result.Cards.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (result.Cards.Count == 0) return;
        var text = PanelLanguage.Current;
        // Only localized action keys reach the player, never a path or a raw catalog note.
        GapTip.Text = text["Gap.Label"] + " · " + text[result.Cards[0].TextKey];
        GapScan.Tag = result.Cards.First(c => c.Action == "scan");
        GapSave.Tag = result.Cards.FirstOrDefault(c => c.Action == "save");
        GapSave.Visibility = GapSave.Tag == null ? Visibility.Collapsed : Visibility.Visible;
        if (GapSave.Tag is DiscoveryGapDiagnostics.Card save)
        {
            GapSave.Content = text[save.TextKey];
            System.Windows.Automation.AutomationProperties.SetName(GapSave, text[save.TextKey]);
        }
    }

    void Gap_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DiscoveryGapDiagnostics.Card card } && GapBar.Visibility == Visibility.Visible
            && (sender == GapScan || sender == GapSave) && snapshot != null && GapLookup != null)
            GapSelected?.Invoke(card);
    }

    internal void UpdatePriorAdvice(int visible)
    {
        RefreshGap(visible);
        bool waiting = snapshot is { Complete: false } || snapshot?.ReadRetryAvailable == true;
        var guide = RuntimePriorGuide.Default;
        IReadOnlyList<RuntimePriorGuide.ActivationHintEntry> tips = [];
        if ((visible == 0 || waiting) && guide.MultiTrainerLoaded)
        {
            if (RuntimePriorGuide.DemandSlug(FieldSearch.Text) is { } slug)
                tips = guide.QueryActivationHints(slug);
            if (tips.Count == 0) tips = guide.QueryActivationHints("general");
        }
        OfflineAdvice.Bind(EmptyPriorAdvice, visible == 0 ? tips : []);
        OfflineAdvice.Bind(WaitingPriorAdvice, waiting && visible != 0 ? tips.Take(1).ToArray() : []);
    }

    internal void SetReadRecovery(string? text)
    {
        ReadRecoveryFeedback.Text = text ?? "";
        ReadRecoveryFeedback.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }
    internal void SetStartupLoading(bool loading)
    {
        var visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        if (TrainerStartupPanel.Visibility == visibility) return;
        TrainerStartupPanel.Visibility = visibility;
        TrainerStartupProgress.IsIndeterminate = loading;
        if (!loading)
        {
            TrainerStartupPercent.Text = "";
            TrainerStartupDetail.Text = "";
            TrainerStartupDetail.Visibility = Visibility.Collapsed;
        }
        TrainerToolbar.Visibility = TrainerContent.Visibility = TrainerFooter.Visibility = ManageButton.Visibility =
            loading ? Visibility.Collapsed : Visibility.Visible;
        if (loading)
        {
            TrainerScanBanner.Visibility = Visibility.Collapsed;
            TrainerScanProgress.IsIndeterminate = false;
            PanelLanguage.Bind(Context, TextBlock.TextProperty, "Trainer.WaitReading");
            HideTimeScale();
            Hotkeys.IsChecked = false;
            ClearHotkeys();
        }
    }

    internal void SetDiscoveryProgress(bool active, string? stage = null, string? detail = null, double? percent = null, string? percentText = null)
    {
        if (!active)
        {
            TrainerScanBanner.Visibility = Visibility.Collapsed;
            TrainerScanProgress.IsIndeterminate = false;
            TrainerScanProgress.Value = 0;
            if (TrainerStartupPanel.Visibility == Visibility.Visible)
            {
                TrainerStartupPercent.Text = "";
                TrainerStartupDetail.Text = "";
                TrainerStartupDetail.Visibility = Visibility.Collapsed;
            }
            return;
        }

        string safeStage = string.IsNullOrWhiteSpace(stage) ? PanelLanguage.Current["Trainer.Checking"] : stage;
        string safeDetail = detail ?? "";
        bool indeterminate = percent is null;
        double clampedPercent = percent is { } p ? Math.Clamp(p, 0, 100) : 0;
        string safePercent = percentText ?? (percent is { } pct ? $"{Math.Floor(Math.Clamp(pct, 0, 100)):F0}%" : "");

        if (TrainerStartupPanel.Visibility == Visibility.Visible)
        {
            TrainerStartupStage.Text = safeStage;
            TrainerStartupPercent.Text = safePercent;
            TrainerStartupProgress.IsIndeterminate = indeterminate;
            TrainerStartupProgress.Value = clampedPercent;
            TrainerStartupDetail.Text = safeDetail;
            TrainerStartupDetail.Visibility = string.IsNullOrWhiteSpace(safeDetail) ? Visibility.Collapsed : Visibility.Visible;
            TrainerScanBanner.Visibility = Visibility.Collapsed;
            TrainerScanProgress.IsIndeterminate = false;
            return;
        }

        // During re-scan / live discovery when the quick panel is already open, show a compact top progress strip without wiping rows.
        TrainerScanStage.Text = safeStage;
        TrainerScanPercent.Text = safePercent;
        TrainerScanProgress.IsIndeterminate = indeterminate;
        TrainerScanProgress.Value = clampedPercent;
        TrainerScanDetail.Text = safeDetail;
        TrainerScanDetail.Visibility = string.IsNullOrWhiteSpace(safeDetail) ? Visibility.Collapsed : Visibility.Visible;
        TrainerScanBanner.Visibility = Visibility.Visible;
    }
    internal void ShowNumericScanStatus(bool ready, ScanStats stats)
    {
        PanelLanguage.Bind(EmptyFields, TextBlock.TextProperty, rows.Count == 0 ? "Trainer.NumericEmpty" : "Trainer.NoMatch");
        if (!ready || rows.Count == 0)
        {
            string read = stats.ReadBytes < 1048576 ? $"{stats.ReadBytes / 1024} KiB" : $"{stats.ReadBytes / 1048576.0:F1} MiB";
            PanelLanguage.Bind(Summary, ToolTipProperty, "Trainer.BytesRead", stats.Status, read);
            PanelLanguage.Bind(Summary, TextBlock.TextProperty, "Trainer.WithSuffix",
                string.IsNullOrWhiteSpace(stats.Status) || PlayerCopy.IsTechnical(stats.Status)
                    ? new PanelLanguage.Fragment("Trainer.WaitReading") : stats.Status, "");
        }
    }
    void RefreshCore(EngineSnapshot? value, EnginePlayer? player, bool paused, bool busy, string? pendingField,
        IReadOnlySet<string>? historicalFields, TrainerInlineSource? inlineSource)
    {
        Summary.ClearValue(ToolTipProperty);
        Context.ToolTip=null;
        PanelLanguage.Bind(EmptyFields, TextBlock.TextProperty, "Trainer.NoApplicable");
        if (!IsFullAttributes) RefreshInventory(value,player,busy);
        Paused.IsChecked = paused;
        operationBusy = busy; this.pendingField = pendingField;
        RefreshTimeScale(value, player, historicalFields);
        EvidenceRefresh(value,player,historicalFields);
        if (value == null || player == null || !value.Complete)
        {
            presentationOrder.ClearPending();
            snapshot = player == null || value == null ? value : value with { Players = [player] };
            bool waiting = value?.ReadRetryAvailable == true;
            bool emptyView = value is { Complete: true } && player == null;
            bool retainLocks = value?.LockStatus?.Active == true && (emptyView || waiting && value.LockRecoveryAvailable);
            foreach (var row in rows)
            {
                row.SetHistoricalReading(false);
                var entry = value is {} retained && identity == $"{retained.ProcessId}:{retained.StartTicks}:{lockOwner}"
                    ? FindUnavailableLock(retained, row, retainLocks) : null;
                row.Invalidate(waiting || emptyView && entry?.Active == true, entry);
            }
            var survivingLocks = rows.Where(row => row.On).Select(row => row.Mode.Field.Name).ToHashSet(StringComparer.Ordinal);
            if (retainLocks && value is {} retainedValue && identity == $"{retainedValue.ProcessId}:{retainedValue.StartTicks}:{lockOwner}")
                foreach (var row in unavailableRows.Values)
                    if (FindUnavailableLock(retainedValue, row, allowActive: true) is { Active: true } entry)
                    {
                        row.Invalidate(true, entry);
                        survivingLocks.Add(entry.Field);
                        chosen.Add(row.Key);
                    }
            catalog = KeepLockedModes(KnownCatalog(), survivingLocks).ToArray();
            SynchronizeRows(preserveUnavailable: true);
            PanelLanguage.Bind(Context, TextBlock.TextProperty, emptyView ? "Trainer.NoObject" : waiting ? "Trainer.Relocating" : "Trainer.ConnectHint");
            string statusKey = rows.Count == 0 ? "Trainer.NoApplicable"
                : emptyView ? (retainLocks ? "Trainer.UnlockAvailable" : "Trainer.Unavailable")
                : waiting ? "Trainer.WaitObject" : "Trainer.Stopped";
            PanelLanguage.Bind(Summary, TextBlock.TextProperty, "Trainer.WithSuffix", new PanelLanguage.Fragment(statusKey),
                rows.Count == 0 || emptyView || waiting ? LockRecoverySummary() : "");
            if (rows.Count > 0) PanelLanguage.Bind(EmptyFields, TextBlock.TextProperty, "Trainer.NoMatch");
            if (itemView) BindInventorySummary();
            Hotkeys.IsChecked = false;
            ClearHotkeys(); RefreshPresentation(); return;
        }
        ResetFieldFiltersForNewProcess(value);
        var editingRow = FocusIsInValueEditor ? focusedValueRow : null;
        var editingField = editingRow?.Mode.Field;
        bool openingSourceEditor = editingRow?.ShowInlineSourceControls == true;
        var sampledFields = player.Fields;
        string previousOwner = lockOwner;
        lockOwner = EngineIdentity.Player(player.Identity);
        int observedFields = historicalFields == null ? TrainerCatalog.ScalarCoverage(value, player).Read
            : player.Fields.Count(field => !historicalFields.Contains(field.Name) && TrainerCatalog.HasScalarReading(field));
        var activeLocks = value.LockStatus is { Active: true, Entries: { } entries }
            ? entries.Where(entry => entry.Active && EngineIdentity.Player(entry.Identity) == lockOwner)
                .Select(entry => entry.Field).ToHashSet(StringComparer.Ordinal)
            : [];
        if (Godot4Presentation && !IsGodot4Engine(value.Engine))
        {
            scrollToTopPending = false;
            UpdateGroupExpansion(() => sections[TrainerRow.TentativeApplyCategory].Expanded = true);
        }
        snapshot = value with { Players = [player] };
        player = player with
        {
            Fields = IsFullAttributes ? player.Fields : player.Fields.Where(field =>
                (TrainerCatalog.CanShowInQuickPanel(value, field) && !TrainerRow.IsDerivedCacheAttribute(field))
                || activeLocks.Contains(field.Name) || field.Name == pendingField || extraQuickPins.Contains(field.Name)).ToArray()
        };
        string presentation = value.ProcessId + ":" + value.StartTicks + ":"
            + (inlineSource is { } source ? EngineIdentity.Player(source.OverviewIdentity) : lockOwner);
        string scene=value.ProcessId+":"+value.StartTicks+":"+player.Identity;
        if(scene!=sceneIdentity)
        {
            rankedFields = null;
            presentationOrder.ClearPending();
            if (Godot4Presentation && inlineSource == null) scrollToTopPending = true;
            // A wave change invalidates all drafts, but not the same player's confirmed history.
            bool sameOwner = presentation == identity && lockOwner.Length > 0 && lockOwner == previousOwner;
            foreach (var retained in unavailableRows.Values) retained.DiscardSceneDrafts(sameOwner);
            recentPending.Clear();
            if (!sameOwner) { recentTouches.Clear(); recentTouchSequence = 0; }
            foreach (var row in rows)
            {
                row.DiscardSceneDrafts(sameOwner);
                row.Hotkey = Key.None;
                row.Modifiers = ModifierKeys.None;
                row.Shortcut = "设置快捷键";
            }
            ClearHotkeys();Hotkeys.IsChecked=false;sceneIdentity=scene;
        }
        if (presentation != orderIdentity)
        {
            orderIdentity = presentation;
            rowOrder.Clear();
            recentPending.Clear();
            recentTouches.Clear();
            recentTouchSequence = 0;
            tentativeExpansionChoice = null;
            if (Godot4Presentation) scrollToTopPending = true;
        }
        if (presentation != identity)
        {
            lastApplicationStatus="";
            identity = presentation; ClearHotkeys();foreach(var row in rows)row.Invalidate();rows.Clear(); chosen.Clear();recommendedSeen.Clear();catalog=[]; initialized = false; capturing = null;
            unavailableRows.Clear();
            ownerSections.Clear();
            Hotkeys.IsChecked = false; SetManaging(false); // Preferences never reactivate a lock or hotkey in a new run.
        }
        BindPanelLayout();
        var known = KnownCatalog().ToLookup(feature => feature.Key, StringComparer.Ordinal);
        var nextCatalog = IsFullAttributes
            ? player.Fields.Select((field, index) => new TrainerFeature("field:" + field.Name, field.Name, 0, [field], index)).ToArray()
            : TrainerCatalog.Create(player).ToArray();
        if (!IsFullAttributes)
        {
            KeepInlineSourceRow(known, nextCatalog, inlineSource);
            ReuseFeatureKeys(known, nextCatalog);
        }
        var unavailableLocks = activeLocks;
        if (activeLocks.Count > 0)
        {
            unavailableLocks = new(activeLocks, StringComparer.Ordinal);
            unavailableLocks.ExceptWith(nextCatalog.SelectMany(feature => feature.Modes).Select(mode => mode.Name));
            if (unavailableLocks.Count > 0)
                RetainUnavailableLockModes(known, nextCatalog, unavailableLocks);
        }
        var liveFeatures = new Dictionary<string, TrainerFeature>(nextCatalog.Length, StringComparer.Ordinal);
        foreach (var feature in nextCatalog)
            liveFeatures.TryAdd(feature.Key, feature);
        if (!SameFieldSignature(catalog, nextCatalog))
        { ClearHotkeys(); Hotkeys.IsChecked = false; }
        var remembered = known.SelectMany(group => group).Where(feature =>
            chosen.Contains(feature.Key) && !liveFeatures.ContainsKey(feature.Key));
        catalog = nextCatalog.Concat(KeepLockedModes(remembered, unavailableLocks)).ToArray();
        var recommendations=nextCatalog.Select(f=>f.Key).ToArray();
        HashSet<string> added = initialized
            ? recommendations.Where(key => !recommendedSeen.Contains(key) && !chosen.Contains(key)).ToHashSet(StringComparer.Ordinal)
            : [];
        if (!initialized) { chosen.UnionWith(recommendations); initialized = true; }
        else chosen.UnionWith(added);
        recommendedSeen.UnionWith(recommendations);
        chosen.UnionWith(nextCatalog.Where(feature => feature.Modes.Any(mode =>
            activeLocks.Contains(mode.Name) || mode.Name == pendingField)).Select(feature => feature.Key));
        SynchronizeRows(preserveUnavailable: true);
        if (added.Count > 0)
            foreach (var row in rows.Where(row => added.Contains(row.Key))) row.NewlyDiscovered = true;
        // Remember semantic rows within the same player/run; every current value still comes from this snapshot.
        int next = 0;
        Dictionary<string, TrainerRow>? unordered = null;
        foreach (string key in rowOrder)
        {
            if (next == rows.Count) break;
            if (rows[next].Key == key)
            {
                next++;
                continue;
            }

            var ordered = (unordered ??= rows.ToDictionary(row => row.Key, StringComparer.Ordinal)).GetValueOrDefault(key);
            if (ordered == null) continue;
            rows.Move(rows.IndexOf(ordered), next++);
        }
        foreach (var row in rows)
        {
            bool wasActiveLock = row.On || row.Pending;
            if (liveFeatures.TryGetValue(row.Key, out var live))
                row.Update(live, snapshot!, busy, pendingField);
            else row.Invalidate(true, FindUnavailableLock(value, row, allowActive: true));
            row.SetHistoricalReading(historicalFields?.Contains(row.Mode.Field.Name) == true);
            SyncRecentState(row, lockBecameActive: !wasActiveLock && (row.On || row.Pending));
        }
        if(!IsFullAttributes && added.Count>0 && !busy && pendingField==null)
        {
            string code = PanelLanguage.Current.Code;
            var captions = nextCatalog.Where(f=>added.Contains(f.Key)).Take(3).Select(f =>
                code=="zh-CN" ? f.DisplayTitle : PlayerCopy.Clean(TrainerCatalog.LocalizedTitle(f.Modes[0],code)));
            Say(PanelLanguage.Message("Proof.Added",string.Join(code is "zh-CN" or "zh-TW" or "ja-JP" ? "、" : ", ", captions)));
        }
        object who = string.IsNullOrWhiteSpace(player.DisplayName) || PlayerCopy.IsTechnical(player.DisplayName)
            ? new PanelLanguage.Fragment("Quick.Player") : player.DisplayName;
        if (value.Discovery is { Targeted: false, CompletedSweeps: 0, TotalSlots: > 0 } discovery)
            PanelLanguage.Bind(Context,TextBlock.TextProperty,"Quick.Finding",who,
                Math.Clamp(100.0 * discovery.VisitedSlots / discovery.TotalSlots,0,99).ToString("0"));
        else PanelLanguage.Bind(Context,TextBlock.TextProperty,"Trainer.WithSuffix",who,"");
        Context.ToolTip = $"{player.DisplayName} · PID {value.ProcessId}\n{player.Evidence}".TrimEnd();
        if(!busy && pendingField==null && value.ApplicationStatus.Length>0 && value.ApplicationStatus!=lastApplicationStatus)
        {
            lastApplicationStatus=value.ApplicationStatus;
            Say(value.ApplicationStatus); // One contextual update; never move keyboard focus.
        }
        int applicable = rows.Count(row => row.ShowApply);
        if (rows.Count > 0)
        {
            PanelLanguage.Bind(EmptyFields, TextBlock.TextProperty, "Trainer.NoMatch");
            int pending = rows.Count(r => r.Pending);
            PanelLanguage.Bind(Summary, TextBlock.TextProperty, "Trainer.LiveSummary", rows.Count, observedFields, applicable,
                rows.Count(r => r.Locked && !r.LockRecovering), LockRecoverySummary(),
                historicalFields is { Count: > 0 } ? new PanelLanguage.Fragment("Trainer.LastRead", historicalFields.Count) : "",
                pending > 0 ? new PanelLanguage.Fragment("Trainer.PendingCount", pending) : "",
                rows.Any(row => row.ShowApply && row.ShowValueEditor) ? new PanelLanguage.Fragment("Trainer.OrangeDraft") : "");
        }
        else
        {
            var empty = observedFields == 0 ? new PanelLanguage.Fragment("Trainer.NoApplicable")
                : new PanelLanguage.Fragment("Trainer.ReadOnlyCount", observedFields);
            PanelLanguage.Bind(Summary, TextBlock.TextProperty, "Trainer.WithSuffix", empty, LockRecoverySummary());
        }
        if (editingField != null && ReferenceEquals(editingRow, focusedValueRow) && FocusIsInValueEditor
            && !TrainerRow.SameInputBinding(editingField, editingRow!.Mode.Field)
            && !(openingSourceEditor && editingRow.Editable && editingField.Type == editingRow.Mode.Field.Type
                && (editingField.Name == editingRow.FieldIdentifier
                    || inlineSource?.ProjectedField == editingField.Name && inlineSource.ResolvedField == editingRow.FieldIdentifier)))
        {
            if (!FieldSearch.Focus()) Keyboard.ClearFocus();
            Say("编辑字段已变化。请重新选中要修改的数值。");
        }
        RefreshPresentation(sampledFields: sampledFields);
        if (itemView) BindInventorySummary();
    }
    static void KeepInlineSourceRow(ILookup<string, TrainerFeature> known, TrainerFeature[] next, TrainerInlineSource? source)
    {
        if (source?.ResolvedField is not { } resolved) return;
        var previous = known.SelectMany(group => group)
            .FirstOrDefault(feature => feature.Modes is [var mode] && mode.Name == source.ProjectedField);
        if (previous == null || next.Any(feature => feature.Key == previous.Key)) return;
        int index = Array.FindIndex(next, feature => feature.Modes is [var mode] && mode.Name == resolved);
        if (index >= 0) next[index] = next[index] with { Key = previous.Key };
    }
    static void ReuseFeatureKeys(ILookup<string, TrainerFeature> known, TrainerFeature[] live)
    {
        if (known.Count == 0) return;
        ILookup<(string Name, string Type), string>? previousByMode = null;
        HashSet<string>? naturalKeys = null;
        Dictionary<string, int>? claims = null;
        for (int index = 0; index < live.Length; index++)
        {
            var feature = live[index];
            if (known.Contains(feature.Key)) continue;

            previousByMode ??= known.SelectMany(group => group).SelectMany(previous =>
                previous.Modes.Select(mode => (mode.Name, mode.Type, previous.Key)))
                .ToLookup(mode => (mode.Name, mode.Type), mode => mode.Key);
            var matches = feature.Modes.SelectMany(mode => previousByMode[(mode.Name, mode.Type)])
                .Distinct().Take(2).ToArray();
            if (matches.Length != 1) continue;

            string key = matches[0];
            naturalKeys ??= live.Select(current => current.Key).ToHashSet(StringComparer.Ordinal);
            if (naturalKeys.Contains(key)) continue;
            claims ??= new(StringComparer.Ordinal);
            // Splits with several claimants retain their own current keys.
            if (!claims.TryAdd(key, index)) claims[key] = -1;
        }
        if (claims == null) return;
        foreach (var (key, index) in claims)
            if (index >= 0) live[index] = live[index] with { Key = key };
    }

    static void RetainUnavailableLockModes(ILookup<string, TrainerFeature> known, TrainerFeature[] live,
        HashSet<string> unavailableLocks)
    {
        for (int index = 0; index < live.Length; index++)
        {
            var feature = live[index];
            var previousModes = known[feature.Key].SelectMany(previous => previous.Modes);
            if (!previousModes.Any(previous =>
                feature.Modes.Any(current => current.Name == previous.Name && current.Type == previous.Type)))
                continue;

            // Claim the missing mode once, including when a separate former row is still cached.
            var missing = previousModes.Where(mode => unavailableLocks.Remove(mode.Name))
                .Select(mode => mode with { Value = "—", CanTrialWrite = false }).ToArray();
            if (missing.Length > 0)
                live[index] = feature with { Modes = [..feature.Modes, ..missing] };
        }
    }

    internal static bool SameFieldSignature(IReadOnlyList<TrainerFeature> previous, IReadOnlyList<TrainerFeature> next)
    {
        // The common sampling path changes values but keeps field names and types in the same order.
        // Keep the original order-independent comparison for moves or changes in grouping.
        return SameOrderedFields(previous, next) || SortedFields(previous).SequenceEqual(SortedFields(next));

        static bool SameOrderedFields(IReadOnlyList<TrainerFeature> left, IReadOnlyList<TrainerFeature> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                var leftModes = left[i].Modes;
                var rightModes = right[i].Modes;
                if (leftModes.Count != rightModes.Count) return false;
                for (int j = 0; j < leftModes.Count; j++)
                {
                    if (leftModes[j].Name != rightModes[j].Name || leftModes[j].Type != rightModes[j].Type)
                        return false;
                }
            }
            return true;
        }

        static IEnumerable<(string Name, string Type)> SortedFields(IReadOnlyList<TrainerFeature> features) =>
            features.SelectMany(feature => feature.Modes).Select(field => (field.Name, field.Type))
                .OrderBy(field => field.Name, StringComparer.Ordinal).ThenBy(field => field.Type, StringComparer.Ordinal);
    }

    IEnumerable<TrainerFeature> KnownCatalog() => catalog.Concat(unavailableRows.Values.Select(row => row.Feature));
    static IEnumerable<TrainerFeature> KeepLockedModes(IEnumerable<TrainerFeature> features, HashSet<string> activeLocks)
    {
        if (activeLocks.Count == 0) yield break;
        var unassigned = new HashSet<string>(activeLocks, StringComparer.Ordinal);
        foreach (var feature in features)
        {
            var locked = feature.Modes.Where(mode => unassigned.Remove(mode.Name)).ToArray();
            if (locked.Length > 0) yield return feature with { Modes = locked };
        }
    }
    object LockRecoverySummary()
    {
        var recovering = new HashSet<(string Identity, string Field)>();
        var visible = new HashSet<(string Identity, string Field)>();
        int legacyRows = 0;
        foreach (var row in rows)
        {
            if (row.ActiveLockIdentity.Length > 0)
            {
                var key = (row.ActiveLockIdentity, row.FieldIdentifier);
                visible.Add(key);
                if (row.LockRecovering) recovering.Add(key);
            }
            else if (row.LockRecovering) legacyRows++;
        }
        if (snapshot is { LockStatus: { Active: true, Entries: { } entries } } current
            && identity == $"{current.ProcessId}:{current.StartTicks}:{lockOwner}"
            && (current.Complete || current.ReadRetryAvailable && current.LockRecoveryAvailable))
            foreach (var entry in entries)
                if (entry.Active && !string.IsNullOrEmpty(entry.Field) && (entry.Waiting || entry.Verifying)
                    && EngineIdentity.Player(entry.Identity) == lockOwner)
                    recovering.Add((entry.Identity, entry.Field));
        int count = recovering.Count + legacyRows;
        int hidden = recovering.Count(key => !visible.Contains(key));
        return count > 0 ? new PanelLanguage.Fragment("Trainer.Recovering", count,
            hidden > 0 ? new PanelLanguage.Fragment("Trainer.HiddenLocks", hidden) : "") : "";
    }
    EngineLockEntry? FindUnavailableLock(EngineSnapshot value, TrainerRow row, bool allowActive)
    {
        var owned = value.LockStatus?.Entries?.Where(entry => EngineIdentity.Player(entry.Identity) == lockOwner);
        return (allowActive ? owned?.FirstOrDefault(entry =>
                entry.Active && row.Modes.Any(mode => mode.Field.Name == entry.Field)) : null)
            ?? owned?.FirstOrDefault(entry => !entry.Active && entry.Field == row.Mode.Field.Name);
    }
    void SynchronizeRows(bool preserveUnavailable = false)
    {
        var positions = new Dictionary<string, int>(catalog.Count, StringComparer.Ordinal);
        for (int i = 0; i < catalog.Count; i++)
            positions.TryAdd(catalog[i].Key, i);
        foreach (var row in rows.Where(r => !chosen.Contains(r.Key) || !positions.ContainsKey(r.Key)).ToArray())
        {
            if (ReferenceEquals(capturing, row)) capturing = null;
            if (preserveUnavailable && chosen.Contains(row.Key))
            {
                if (!row.ShowUnavailable) row.Invalidate();
                row.Hotkey = Key.None; row.Modifiers = ModifierKeys.None; row.Shortcut = "设置快捷键";
                unavailableRows[row.Key] = row;
            }
            Unregister(row);
            rows.Remove(row);
        }
        var rowKeys = rows.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        int insertAt = 0;
        for (int position = 0; position < catalog.Count; position++)
        {
            var feature = catalog[position];
            if (!chosen.Contains(feature.Key) || !rowKeys.Add(feature.Key)) continue;
            var row = unavailableRows.Remove(feature.Key, out var previous) ? previous : new TrainerRow(feature);
            ReadPreference(row);
            if (rowOrder.Count > 0)
            {
                rows.Add(row);
                continue;
            }
            // Catalog ranks are visited in order. Every already-passed row also precedes this rank.
            while (insertAt < rows.Count && positions[rows[insertAt].Key] <= position)
                insertAt++;
            rows.Insert(insertAt++, row);
        }
        var selected = (Available.SelectedItem as TrainerFeature)?.Key;
        Available.ItemsSource = catalog.Where(f => !chosen.Contains(f.Key)).ToArray();
        Available.SelectedItem = ((IEnumerable<TrainerFeature>)Available.ItemsSource).FirstOrDefault(f => f.Key == selected)
            ?? ((IEnumerable<TrainerFeature>)Available.ItemsSource).FirstOrDefault();
    }
    void Send(TrainerRow row, string action)
    {
        string target = row.Target;
        if (action is "apply" or "lock")
        {
            if (!rows.Contains(row) || row.FeatureSwitchVisible) return;
            if (action == "apply" ? !row.ApplyEnabled : !row.ToggleEnabled) return;
            if (!row.IsNumeric)
            {
                string? booleanTarget = action == "apply" ? row.BooleanApplyTarget : EngineValueFormat.Raw(row.Mode.Field, row.Mode.Field.Value);
                if (booleanTarget == null) return;
                target = booleanTarget;
            }
            else if (row.UntouchedFocusedSampleIsStale)
            {
                row.DiscardDraft();
                if (action == "lock" && row.Mode.Field.LiveLockTarget)
                    target = row.Target;
                else
                {
                    Say("实读值已更新，请核对数值后再操作。");
                    return;
                }
            }
            // One-click Zero-Clamp for unambiguously lower-is-better gauges (stress/radiation/toxicity/cooldown/baseMass/cost)
            // whenever the user clicks Lock without typing a custom override value.
            if (action == "lock" && row.IsZeroClampPreferred && !row.HasDraft)
            {
                row.EditorTarget = "0";
                SendTarget(row, "lock", "0", LockModes.ZeroClamp);
                return;
            }
            // One-click Freeze Time for daytime/world-clock/countdown scalars when clicking Lock without a custom value.
            if (action == "lock" && row.IsFreezeTimeCandidate && !row.HasDraft
                && !string.IsNullOrWhiteSpace(row.CurrentRawSample) && row.CurrentRawSample != "—")
            {
                SendTarget(row, "lock", row.CurrentRawSample);
                return;
            }
        }
        SendTarget(row, action, target);
    }
    void SendTarget(TrainerRow row, string action, string target, string? lockMode = null, double gainMultiplier = 0)
    {
        if (action == "apply" && row.Mode.Field.Type != "Bool")
            row.RecordPreEditIfNeeded(row.CurrentRawSample);
        dispatch(new(row.Mode.Field.Name, target, action,
            LockIdentity: action == "disable" ? row.ActiveLockIdentity : "",
            OwnerIdentity: snapshot?.Players.FirstOrDefault()?.Identity ?? "",
            DisplayedValue: row.Mode.Field.Value) { StorageBinding = row.Mode.Field.StorageBinding,
                EditScale=row.Mode.Field.EditScale, EditUnit=row.Mode.Field.EditUnit,
                LockMode = lockMode, GainMultiplier = gainMultiplier });
    }
    void DoubleValue_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrainerRow row || !row.CanDoubleNumeric) return;
        if (row.ComputeDoubledInput() is not { Length: > 0 } doubled) return;
        row.EditorTarget = doubled;
        SendTarget(row, "apply", doubled);
    }
    void RevertBeforeEdit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrainerRow row || !row.CanRevertBeforeEdit) return;
        if (row.PreEditSample is not { Length: > 0 } orig) return;
        row.EditorTarget = orig;
        SendTarget(row, "apply", orig);
    }
    void LockNonDecreasing_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrainerRow row || !row.CanUseSmartLockModes || !rows.Contains(row)) return;
        string target = string.IsNullOrWhiteSpace(row.Target) || row.Target == "—" ? row.CurrentRawSample : row.Target;
        if (string.IsNullOrWhiteSpace(target) || target == "—") return;
        SendTarget(row, "lock", target, LockModes.NonDecreasing);
    }
    void LockZeroClamp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrainerRow row || !row.CanUseSmartLockModes || !rows.Contains(row)) return;
        row.EditorTarget = "0";
        SendTarget(row, "lock", "0", LockModes.ZeroClamp);
    }
    void LockGainMultiplier_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrainerRow row || !row.CanUseSmartLockModes || !rows.Contains(row)) return;
        if (sender is not FrameworkElement { Tag: string tagText } || tagText is not ("2" or "5" or "10")) return;
        double mult = double.Parse(tagText, System.Globalization.CultureInfo.InvariantCulture);
        string target = row.CurrentRawSample;
        if (string.IsNullOrWhiteSpace(target) || target == "—") return;
        SendTarget(row, "lock", target, LockModes.GainMultiplier, mult);
    }
    void Toggle_Click(object sender, RoutedEventArgs e)
    {
        // No optimistic activation: returned lock status owns switch state.
        if ((sender as FrameworkElement)?.DataContext is TrainerRow row)
        {
            Send(row, row.On ? "disable" : "lock");
            ((ToggleButton)sender).GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
        }
    }
    void BooleanLock_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrainerRow { BooleanLockEnabled: true } row })
            Send(row, row.On ? "disable" : "lock");
    }
    void FeatureSwitch_Requested(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrainerRow row }) ToggleFeature(row);
    }
    void ToggleFeature(TrainerRow row)
    {
        if (!row.FeatureSwitchEnabled || !rows.Contains(row)) return;
        if (row.Pending || row.FeatureReleaseOnly) SendTarget(row, "disable", "false");
        else if (row.FeatureShouldTurnOff) SendTarget(row, "apply", "false");
        else SendTarget(row, row.ShowLock ? "lock" : "apply", "true");
    }
    void Apply_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is TrainerRow row) Send(row, "apply"); }
    void FieldSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrainerRow { ShowFieldSource: true } row })
            RequestFieldSource(row);
    }
    void RequestFieldSource(TrainerRow row, string action = "open-source")
    {
        if (rows.Contains(row) && row.Mode.Field.SourceObjectId is { } source
            && snapshot?.Players.FirstOrDefault() is { } owner)
            dispatch(new(row.FieldIdentifier, source, action, OwnerIdentity: owner.Identity));
    }
    void ConfirmEffect_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrainerRow row && row.ShowConfirmEffect)
            Send(row, "confirm-effect");
    }
    internal bool RemoveRow(TrainerRow row)
    {
        if(!rows.Contains(row) || !row.Removable)return false;
        chosen.Remove(row.Key);SynchronizeRows();RefreshPresentation(true);return true;
    }
    void Remove_Click(object sender, RoutedEventArgs e)
    { if ((sender as FrameworkElement)?.DataContext is TrainerRow row)RemoveRow(row); }
    void Add_Click(object sender, RoutedEventArgs e)
    { if (Available.SelectedItem is TrainerFeature feature) { chosen.Add(feature.Key); SynchronizeRows(); UpdateRows(); } }
    void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (rows.Any(r => r.On)) { Say("请先解除面板内锁定，再恢复推荐项。"); return; }
        chosen.Clear(); recommendedSeen.Clear(); unavailableRows.Clear(); chosen.UnionWith(catalog.Select(f=>f.Key));recommendedSeen.UnionWith(chosen); SynchronizeRows();
        UpdateRows();
    }
    void UpdateRows()
    {
        if (snapshot != null)
            foreach (var row in rows)
                if (catalog.FirstOrDefault(f => f.Key == row.Key) is { } feature)
                    row.Update(feature, snapshot, operationBusy, pendingField);
        RefreshPresentation();
    }
    void Paused_Click(object sender, RoutedEventArgs e) => setPaused(Paused.IsChecked == true);
    internal bool HasModifiedRows => rows.Any(row => row.HasModifiedQueueState);

    internal Action<bool>? GuidanceStatusChanged { get; set; }
    PanelLanguage.Fragment? guidanceMessage;
    string guidedDiscoverySummary => guidanceMessage?.Render() ?? "";
    internal void SetGuidedDiscoverySummary(string summary)
    {
        string clean = (summary ?? "").Trim();
        // The ranking callback supplies either two counts or a fallback ending in T0.
        bool failed = clean.EndsWith("T0", StringComparison.Ordinal);
        var counts = System.Text.RegularExpressions.Regex.Matches(clean, @"[0-9]+");
        guidanceMessage = !failed && counts.Count == 3 && (clean.StartsWith("3B") || clean.StartsWith("7B"))
            ? new("Health.Guided", clean[..2], counts[1].Value, counts[2].Value) : null;
        if (clean.Length != 0) GuidanceStatusChanged?.Invoke(failed);
        RefreshPresentation();
    }

    internal Button? TrainerAiButtonControl => TrainerAiButton;

    internal void SetLocalAiState(PanelLanguage.Fragment text, PanelLanguage.Fragment toolTip, bool enabled, string visualState = "idle")
    {
        if (TrainerAiButton == null) return;
        text.BindTo(TrainerAiButton, Button.ContentProperty);
        toolTip.BindTo(TrainerAiButton, ToolTipProperty);
        TrainerAiButton.IsEnabled = enabled;
        TrainerAiButton.Tag = visualState;
    }

    bool showAllSwitchesExpanded;
    bool crossObjectPanelExpanded;

    internal void SetBuiltinSwitchHighlights(IReadOnlyList<BuiltinSwitchHighlight> highlights)
    {
        if (BuiltinSwitchesPanel == null) return;
        if (BuiltinSwitchesList.ItemsSource is IReadOnlyList<BuiltinSwitchHighlight> existing
            && existing.SequenceEqual(highlights))
            return;
        BuiltinSwitchesList.ItemsSource = highlights;
        if (BuiltinSwitchPills != null)
            BuiltinSwitchPills.ItemsSource = highlights.Count <= 6 ? highlights : highlights.Take(6).ToArray();
        if (highlights.Count <= 6) showAllSwitchesExpanded = false;
        SyncCrossObjectVisibility();
        RefreshBuiltinSwitchesSummary();
    }

    void RefreshBuiltinSwitchesSummary()
    {
        if (BuiltinSwitchesList.ItemsSource is not IReadOnlyList<BuiltinSwitchHighlight> highlights
            || highlights.Count == 0)
            return;
        int switches = highlights.Count(h => h.IsBooleanSwitch);
        int mults = highlights.Count - switches;
        string head = switches > 0 && mults > 0
            ? new PanelLanguage.Fragment("Quick.BuiltinsMixed", switches, mults).Render()
            : $"{PanelLanguage.Current[switches > 0 ? "Quick.BuiltinToggle" : "Quick.BuiltinMultiplier"]} ({highlights.Count})";
        if (BuiltinSwitchesBarLabel != null) BuiltinSwitchesBarLabel.Text = head;
        if (BuiltinSwitchesSummary != null)
        {
            System.Windows.Data.BindingOperations.ClearBinding(BuiltinSwitchesSummary, TextBlock.TextProperty);
            BuiltinSwitchesSummary.Text = head;
        }
        if (MoreSwitchesButton != null)
        {
            MoreSwitchesButton.Visibility = highlights.Count > 6 ? Visibility.Visible : Visibility.Collapsed;
            MoreSwitchesButton.Content = new PanelLanguage.Fragment("Trainer.MoreSwitches", highlights.Count).Render();
        }
    }

    internal void SetObjectSwitcherPills(IReadOnlyList<ObjectSwitcherPill> pills)
    {
        if (ObjectSwitcherPills == null) return;
        if (ObjectSwitcherPills.ItemsSource is IReadOnlyList<ObjectSwitcherPill> existing
            && existing.SequenceEqual(pills))
            return;
        ObjectSwitcherPills.ItemsSource = pills;
        SyncCrossObjectVisibility();
        RefreshCrossObjectToggleText();
    }

    void RefreshCrossObjectToggleText()
    {
        if (CrossObjectToggleButton == null) return;
        int count = CrossObjectList?.ItemsSource is IReadOnlyList<CrossObjectHighlight> list ? list.Count : 0;
        CrossObjectToggleButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count > 0)
            CrossObjectToggleButton.Content = new PanelLanguage.Fragment("Trainer.MoreCrossObjects", count).Render();
    }

    internal void SetCrossObjectHighlights(IReadOnlyList<CrossObjectHighlight> highlights)
    {
        if (CrossObjectPanel == null) return;
        if (CrossObjectList.ItemsSource is IReadOnlyList<CrossObjectHighlight> existing
            && existing.SequenceEqual(highlights))
            return;
        CrossObjectList.ItemsSource = highlights;
        if (highlights.Count == 0) crossObjectPanelExpanded = false;
        SyncCrossObjectVisibility();
        RefreshCrossObjectToggleText();
        if (highlights.Count > 0)
        {
            int writable = highlights.Count(item => item.CanApply);
            CrossObjectSummary.Text = writable > 0
                ? $"其他对象重点属性（{highlights.Count} 项，其中 {writable} 项可应用）· 展开一键切换"
                : $"其他对象可读属性（{highlights.Count} 项）· 展开一键切换";
        }
    }

    internal void SyncCrossObjectVisibility()
    {
        bool mainVisible = !IsFullAttributes && MainList != null && MainList.Visibility == Visibility.Visible;
        bool hasBuiltins = BuiltinSwitchesList?.ItemsSource is IReadOnlyList<BuiltinSwitchHighlight> blist && blist.Count > 0;
        int builtinCount = BuiltinSwitchesList?.ItemsSource is IReadOnlyList<BuiltinSwitchHighlight> bl ? bl.Count : 0;
        bool hasObjectPills = ObjectSwitcherPills?.ItemsSource is IReadOnlyList<ObjectSwitcherPill> olist && olist.Count > 1;
        bool hasCrossItems = CrossObjectList?.ItemsSource is IReadOnlyList<CrossObjectHighlight> clist && clist.Count > 0;

        if (BuiltinSwitchesBar != null)
            BuiltinSwitchesBar.Visibility = hasBuiltins && mainVisible ? Visibility.Visible : Visibility.Collapsed;
        if (BuiltinSwitchesPanel != null)
        {
            bool showOverflow = hasBuiltins && mainVisible && builtinCount > 6 && showAllSwitchesExpanded;
            BuiltinSwitchesPanel.Visibility = showOverflow ? Visibility.Visible : Visibility.Collapsed;
            if (showOverflow) BuiltinSwitchesPanel.IsExpanded = true;
        }
        if (ObjectSwitcherBar != null)
            ObjectSwitcherBar.Visibility = hasObjectPills && mainVisible ? Visibility.Visible : Visibility.Collapsed;
        if (CrossObjectPanel != null)
        {
            bool showCross = hasCrossItems && mainVisible && (!hasObjectPills || crossObjectPanelExpanded);
            CrossObjectPanel.Visibility = showCross ? Visibility.Visible : Visibility.Collapsed;
            if (showCross && crossObjectPanelExpanded) CrossObjectPanel.IsExpanded = true;
        }
    }

    void ToggleAllSwitches_Click(object sender, RoutedEventArgs e)
    {
        showAllSwitchesExpanded = !showAllSwitchesExpanded;
        SyncCrossObjectVisibility();
    }

    void ObjectPill_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ObjectSwitcherPill pill && !pill.IsSelected)
            dispatch(new("", pill.Identity, "switch-object"));
    }

    void ToggleCrossObjectPanel_Click(object sender, RoutedEventArgs e)
    {
        crossObjectPanelExpanded = !crossObjectPanelExpanded;
        SyncCrossObjectVisibility();
    }

    void SnapbackJumpSource_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrainerRow row && row.SnapbackSource is { } src)
            dispatch(new(src.TargetFieldName, src.TargetIdentity, "switch-object"));
    }

    void SnapbackOpenCrossObjects_Click(object sender, RoutedEventArgs e)
    {
        crossObjectPanelExpanded = true;
        SyncCrossObjectVisibility();
        if (CrossObjectPanel != null) CrossObjectPanel.IsExpanded = true;
    }

    internal void FocusFieldAfterObjectSwitch(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return;
        if (MainList.Visibility != Visibility.Visible) SelectOrdinaryTrainerTab(false);
        FieldFilter.SelectedIndex = 0;
        FieldSearch.Clear();
        HideZero.IsChecked = false;
        var target = rows.FirstOrDefault(r => r.Modes.Any(m => string.Equals(m.Field.Name, fieldName, StringComparison.Ordinal)));
        if (target == null) return;
        if (!MatchesPresentation(target) && ShowAllFields != null)
            ShowAllFields.IsChecked = true;
        RefreshPresentation(true);
        if (target.Section != null) target.Section.Expanded = true;
        Features.ScrollIntoView(target);
        Say($"已切换至源头对象，定位到「{target.PlayerTitle}」（当前实读 {target.Current}），直接填写目标值点「应用」即可。");
    }

    void TrainerAi_Click(object sender, RoutedEventArgs e) => dispatch(new("", "", "activate-ai"));
    void SwitchCrossObject_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CrossObjectHighlight item)
            dispatch(new(item.FieldName, item.Identity, "switch-object"));
    }
    void BuiltinSwitchAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BuiltinSwitchHighlight item && item.CanApply
            && snapshot is { Complete:true, WatchOnly:false } && !operationBusy && BuiltinSwitchesList.Items.Contains(item))
        {
            dispatch(new(item.FieldName, item.TargetValue, "apply-builtin-switch",
                OwnerIdentity: item.Identity, DisplayedValue: item.CurrentValue)
            { StorageBinding = item.StorageBinding });
        }
    }

    void DisableAll_Click(object sender, RoutedEventArgs e) => dispatch(new("", "", "disable-all"));
    void Shortcut_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrainerRow row) return;
        capturing = row; Say("请按 Ctrl/Alt/Shift 与一个键设置快捷键。Esc取消，Backspace清除。快捷键执行此项开关，单次项执行应用。");
    }
    void CaptureKey(object sender, KeyEventArgs e)
    {
        if (capturing == null && Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            if (itemView && ItemSearch != null)
            {
                e.Handled = true;
                ItemSearch.Focus();
                ItemSearch.SelectAll();
                return;
            }
            if (!itemView && MainList.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                FieldSearch.Focus();
                FieldSearch.SelectAll();
                return;
            }
        }
        if (ShortcutFocus.IsEditor(e.OriginalSource) || ShortcutFocus.IsEditor(Keyboard.FocusedElement)
            || e.Key == Key.Tab)
        {
            capturing = null;
            return;
        }
        if(capturing==null && e.Key==Key.F1 && Keyboard.Modifiers==ModifierKeys.None)
        {
            string? details=(Keyboard.FocusedElement as FrameworkElement)?.DataContext switch{TrainerRow selected=>selected.MeaningDetails,InventoryRow item=>item.MeaningDetails,_=>null};
            if(details!=null){e.Handled=true;MessageBox.Show(this,details,"属性与修改说明",MessageBoxButton.OK,MessageBoxImage.Information);return;}
        }
        if(capturing==null && e.Key==Key.F2 && Keyboard.Modifiers==ModifierKeys.None)
        {
            var targetRow = (Keyboard.FocusedElement as FrameworkElement)?.DataContext as TrainerRow
                ?? Features?.SelectedItem as TrainerRow;
            if (targetRow != null && rows.Contains(targetRow))
            {
                e.Handled = true;
                BeginInlineRename(targetRow);
                return;
            }
        }
        if (capturing is not {} row) return;
        if (!rows.Contains(row)) { capturing = null; return; }
        var key = e.Key == Key.System ? e.SystemKey : e.Key; e.Handled = true;
        if (key == Key.Escape) { capturing = null; Say("已取消设置。"); return; }
        if (key == Key.Back) { Unregister(row); row.Hotkey = Key.None; row.Modifiers = ModifierKeys.None; row.Shortcut = "设置快捷键"; capturing = null; return; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        if (ConfigureShortcut(row, key, Keyboard.Modifiers)) capturing = null;
    }
    void Meaning_Click(object sender,RoutedEventArgs e)
    {
        string? details=(sender as FrameworkElement)?.DataContext switch{TrainerRow row=>row.MeaningDetails,InventoryRow row=>row.MeaningDetails,_=>null};
        if(details!=null)MessageBox.Show(this,details,"属性与修改说明",MessageBoxButton.OK,MessageBoxImage.Information);
    }
    internal event Action<string, string, string?, string, string>? CodePatchRequested;
    internal event Action? RestoreCodePatchesRequested;
    internal event Action? LoadThirdPartyRequested;
    internal event Action<IReadOnlyList<TrainerRow>>? ExportMiniTrainerRequested;
    internal event Action<EngineWriteRequest>? SaveBridgeRequested;
    void SaveBridge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrainerRow { BridgeReceipt: { } write } } && HasDisplayedWrite(write))
            (quickWindow ?? this).SaveBridgeRequested?.Invoke(write);
    }
    internal event Action<string>? RouteActionRequested;
    internal event Action<string, bool>? QuickGroupedSearchRequested;
    internal event Action? QuickGroupedNextRequested;
    internal event Action? QuickGroupedOcrRequested;
    internal event Action? QuickGroupedExpandRequested;
    internal event Action<string>? QuickSmartModeChanged;
    internal event Action<string>? QuickNamedLocateSearchRequested;
    internal event Action<string>? QuickNamedLocateNarrowRequested;
    internal event Action? QuickNamedLocateClearRequested;
    bool quickGroupedSessionActive;
    bool quickGroupedUserPinned;
    bool quickNamedLocateUserPinned;
    bool quickNamedLocateSessionActive;
    bool syncingSmartMode;
    internal IReadOnlyList<TrainerRow> PinnedRows => rows.Where(r => r.Pinned).ToArray();
    internal event Action<bool>? LightPackRequested;
    internal event Action? LightPackUndoRequested;
    internal Func<bool>? CanUndoLightPack { get; set; }
    bool exportingPack;

    void LoadThirdParty_Click(object sender, RoutedEventArgs e) => OfferPack(false);
    void ExportMiniTrainer_Click(object sender, RoutedEventArgs e) => OfferPack(true);

    internal void OfferPack(bool export, string? message = null)
    {
        exportingPack = export;
        var words = PanelLanguage.Current;
        QuickPackHint.Text = message ?? words[export ? "Pack.Share" : "Pack.Read"];
        string label = words[export ? "Wave18.Export" : "Wave18.Import"] + " (.ttc-pack)";
        QuickPackOpen.Content = label;
        System.Windows.Automation.AutomationProperties.SetName(QuickPackOpen, label);
        QuickPackUndo.Visibility = !export && CanUndoLightPack?.Invoke() == true ? Visibility.Visible : Visibility.Collapsed;
        QuickPackBar.Visibility = Visibility.Visible;
        if (message == null) QuickPackOpen.Focus();
    }

    void QuickPackOpen_Click(object sender, RoutedEventArgs e) => LightPackRequested?.Invoke(exportingPack);
    void QuickPackUndo_Click(object sender, RoutedEventArgs e) => LightPackUndoRequested?.Invoke();
    void QuickPackClose_Click(object sender, RoutedEventArgs e)
    {
        QuickPackBar.Visibility = Visibility.Collapsed;
        (exportingPack ? ExportMiniTrainerButton : LoadThirdPartyButton).Focus();
    }
    void ClearQuickFilters_Click(object sender,RoutedEventArgs e)
    {
        SetFieldLookup("");
        RefreshPresentation(true);
        FieldSearch.Focus();
    }

    void FindByValue_Click(object sender,RoutedEventArgs e) =>
        (quickWindow ?? this).RouteActionRequested?.Invoke("ce");

    void RouteToSave_Click(object sender, RoutedEventArgs e) => RouteActionRequested?.Invoke("save");
    void RouteToCe_Click(object sender, RoutedEventArgs e) => RouteActionRequested?.Invoke("ce");
    void RouteReverseTools_Click(object sender, RoutedEventArgs e) => RouteActionRequested?.Invoke("reverse_tools");
    void RouteToExternalAi_Click(object sender, RoutedEventArgs e) => RouteActionRequested?.Invoke("external_ai");
    void RouteLocalAi_Click(object sender, RoutedEventArgs e) => RouteActionRequested?.Invoke("local_ai");

    void QuickGroupedSearch_Click(object sender, RoutedEventArgs e)
        => QuickGroupedSearchRequested?.Invoke(QuickGroupedInput?.Text?.Trim() ?? "", false);

    void QuickGroupedReset_Click(object sender, RoutedEventArgs e)
        => QuickGroupedSearchRequested?.Invoke(QuickGroupedInput?.Text?.Trim() ?? "", true);

    void QuickGroupedNext_Click(object sender, RoutedEventArgs e)
        => QuickGroupedNextRequested?.Invoke();

    void QuickGroupedOcr_Click(object sender, RoutedEventArgs e)
        => QuickGroupedOcrRequested?.Invoke();

    void QuickGroupedExpand_Click(object sender, RoutedEventArgs e)
        => QuickGroupedExpandRequested?.Invoke();

    void QuickSmartMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingSmartMode || QuickSmartMode?.SelectedItem is not ComboBoxItem item) return;
        string mode = item.Tag as string ?? "grouped";
        QuickSmartModeChanged?.Invoke(mode);
    }

    void QuickGroupedInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            QuickGroupedSearchRequested?.Invoke(QuickGroupedInput?.Text?.Trim() ?? "", false);
        }
    }

    internal void SetQuickGroupedInputText(string text)
    {
        if (QuickGroupedInput != null)
            QuickGroupedInput.Text = text ?? "";
    }

    void QuickNamedLocateSearch_Click(object sender, RoutedEventArgs e)
        => QuickNamedLocateSearchRequested?.Invoke(QuickNamedLocateInput?.Text?.Trim() ?? "");

    void QuickNamedLocateNarrow_Click(object sender, RoutedEventArgs e)
        => QuickNamedLocateNarrowRequested?.Invoke(QuickNamedLocateInput?.Text?.Trim() ?? "");

    void QuickNamedLocateClear_Click(object sender, RoutedEventArgs e)
    {
        if (QuickNamedLocateInput != null) QuickNamedLocateInput.Text = "";
        QuickNamedLocateClearRequested?.Invoke();
    }

    void QuickNamedLocateInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (QuickNamedLocateNarrowButton?.Visibility == Visibility.Visible)
                QuickNamedLocateNarrowRequested?.Invoke(QuickNamedLocateInput?.Text?.Trim() ?? "");
            else
                QuickNamedLocateSearchRequested?.Invoke(QuickNamedLocateInput?.Text?.Trim() ?? "");
        }
    }

    void NamedLocateToggle_Click(object sender, RoutedEventArgs e)
    {
        if (QuickNamedLocateBanner == null) return;
        bool currentlyVisible = QuickNamedLocateBanner.Visibility == Visibility.Visible;
        quickNamedLocateUserPinned = !currentlyVisible;
        QuickNamedLocateBanner.Visibility = quickNamedLocateUserPinned ? Visibility.Visible : Visibility.Collapsed;
        if (quickNamedLocateUserPinned && QuickGroupedBanner != null)
        {
            quickGroupedUserPinned = false;
            QuickGroupedBanner.Visibility = Visibility.Collapsed;
            SyncSmartLocateToggleHighlight();
        }
        SyncNamedLocateToggleHighlight();
        if (quickNamedLocateUserPinned && QuickNamedLocateInput != null)
            QuickNamedLocateInput.Focus();
    }

    void SyncNamedLocateToggleHighlight()
    {
        if (NamedLocateToggleButton == null) return;
        bool active = QuickNamedLocateBanner?.Visibility == Visibility.Visible;
        if (active) NamedLocateToggleButton.SetResourceReference(Button.BackgroundProperty, "ThemeSelected");
        else NamedLocateToggleButton.ClearValue(Button.BackgroundProperty);
    }

    internal void SetQuickNamedLocateState(
        bool visible,
        bool busy = false,
        bool canNarrow = false,
        bool hasResult = false,
        string? status = null,
        bool resetUserPin = false)
    {
        if (resetUserPin) quickNamedLocateUserPinned = false;
        quickNamedLocateSessionActive = hasResult || canNarrow;
        if (QuickNamedLocateBanner == null) return;
        bool showBanner = visible || quickNamedLocateUserPinned;
        QuickNamedLocateBanner.Visibility = showBanner ? Visibility.Visible : Visibility.Collapsed;
        if (showBanner && QuickGroupedBanner != null && !quickGroupedSessionActive)
        {
            quickGroupedUserPinned = false;
            QuickGroupedBanner.Visibility = Visibility.Collapsed;
            SyncSmartLocateToggleHighlight();
        }
        SyncNamedLocateToggleHighlight();
        if (QuickNamedLocateInput != null) QuickNamedLocateInput.IsEnabled = !busy;
        if (QuickNamedLocateSearchButton != null) QuickNamedLocateSearchButton.IsEnabled = !busy;
        if (QuickNamedLocateNarrowButton != null)
        {
            QuickNamedLocateNarrowButton.Visibility = canNarrow ? Visibility.Visible : Visibility.Collapsed;
            QuickNamedLocateNarrowButton.IsEnabled = !busy;
        }
        if (QuickNamedLocateClearButton != null)
        {
            QuickNamedLocateClearButton.Visibility = hasResult || canNarrow || !string.IsNullOrWhiteSpace(QuickNamedLocateInput?.Text)
                ? Visibility.Visible : Visibility.Collapsed;
            QuickNamedLocateClearButton.IsEnabled = !busy;
        }
        if (QuickNamedLocateStatus != null)
        {
            QuickNamedLocateStatus.Text = status ?? "";
            QuickNamedLocateStatus.Visibility = string.IsNullOrWhiteSpace(status) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    internal int PinAndFocusNamedLocateFields(IReadOnlyList<(string FieldName, string? SuggestedAlias)> matches, bool clearSearch = true)
    {
        if (matches.Count == 0) return 0;
        if (Managing) SetManaging(false);
        if (ShowingNumericCandidates || itemView) ShowItems(false);
        if (clearSearch)
        {
            FieldFilter.SelectedIndex = 0;
            FieldSearch.Clear();
            HideZero.IsChecked = false;
        }
        bool addedExtra = false;
        foreach (var (fieldName, _) in matches)
        {
            if (!string.IsNullOrWhiteSpace(fieldName))
                addedExtra |= extraQuickPins.Add(fieldName);
        }
        if (addedExtra && currentAttributeView is { } view)
            RefreshFromAttributeView(view);

        int pinnedCount = 0;
        TrainerRow? firstHit = null;
        foreach (var (fieldName, suggestedAlias) in matches)
        {
            var row = rows.FirstOrDefault(r =>
                string.Equals(r.FieldIdentifier, fieldName, StringComparison.Ordinal)
                || r.Modes.Any(m => string.Equals(m.Field.Name, fieldName, StringComparison.Ordinal)));
            if (row == null) continue;
            string nextAlias = row.PanelAlias;
            if (!string.IsNullOrWhiteSpace(suggestedAlias)
                && string.IsNullOrWhiteSpace(row.PanelAlias)
                && ShouldApplyNamedLocateAlias(row.DisplayTitle, suggestedAlias))
            {
                nextAlias = suggestedAlias.Trim();
            }
            var proposed = new PanelPreference(row.FieldIdentifier, row.Mode.Field.Type, true,
                false, row.PanelOrder, nextAlias);
            if (TrainerPanelLayout.Valid(proposed))
                row.SetPreference(proposed);
            else
                row.Pinned = true;
            firstHit ??= row;
            pinnedCount++;
        }
        if (pinnedCount > 0)
        {
            RefreshPresentation(true);
            RememberLayout();
            UpdateFullPins();
            if (firstHit != null)
            {
                if (firstHit.Section != null) firstHit.Section.Expanded = true;
                scrollToTopPending = true;
                Features.ScrollIntoView(firstHit);
            }
        }
        return pinnedCount;
    }

    static bool ShouldApplyNamedLocateAlias(string currentTitle, string suggestedAlias)
    {
        string cleanCurrent = (currentTitle ?? "")
            .Replace("推测：", "", StringComparison.Ordinal)
            .Replace("待判断：", "", StringComparison.Ordinal)
            .Trim();
        string cleanSuggested = suggestedAlias.Trim();
        if (cleanSuggested.Length == 0 || cleanSuggested.Length > 24) return false;
        if (cleanCurrent.Contains(cleanSuggested, StringComparison.OrdinalIgnoreCase)) return false;
        return currentTitle!.StartsWith("待判断", StringComparison.Ordinal)
            || currentTitle.Contains("备用", StringComparison.Ordinal)
            || currentTitle.Contains("数值", StringComparison.Ordinal)
            || currentTitle.Contains("字段", StringComparison.Ordinal)
            || currentTitle.Contains("数量", StringComparison.Ordinal)
            || currentTitle.StartsWith("推测：", StringComparison.Ordinal);
    }

    internal void FocusNamedLocateInventory(string queryText, bool ensureZeroVisible = false)
    {
        if (Managing) SetManaging(false);
        ShowItems(true);
        if (ensureZeroVisible && HideZeroItems != null && HideZeroItems.IsChecked == true)
        {
            HideZeroItems.IsChecked = false;
            hideZeroItems = false;
        }
        SetItemSearchQuery(queryText);
    }

    void SmartLocateToggle_Click(object sender, RoutedEventArgs e)
    {
        if (QuickGroupedBanner == null) return;
        bool currentlyVisible = QuickGroupedBanner.Visibility == Visibility.Visible;
        quickGroupedUserPinned = !currentlyVisible;
        QuickGroupedBanner.Visibility = quickGroupedUserPinned ? Visibility.Visible : Visibility.Collapsed;
        if (quickGroupedUserPinned && QuickNamedLocateBanner != null)
        {
            quickNamedLocateUserPinned = false;
            QuickNamedLocateBanner.Visibility = Visibility.Collapsed;
            SyncNamedLocateToggleHighlight();
        }
        SyncSmartLocateToggleHighlight();
        if (quickGroupedUserPinned && QuickGroupedInput != null && QuickGroupedInputBox?.Visibility == Visibility.Visible)
            QuickGroupedInput.Focus();
    }

    void SyncSmartLocateToggleHighlight()
    {
        if (SmartLocateToggleButton == null) return;
        bool active = QuickGroupedBanner?.Visibility == Visibility.Visible;
        if (active) SmartLocateToggleButton.SetResourceReference(Button.BackgroundProperty, "ThemeSelected");
        else SmartLocateToggleButton.ClearValue(Button.BackgroundProperty);
    }

    internal void SetQuickGroupedState(
        bool visible,
        bool busy = false,
        bool hasMatches = false,
        int activeIndex = 0,
        int totalMatches = 0,
        string? status = null,
        bool canExpand = false,
        string mode = "grouped",
        string? customSearchLabel = null,
        string? customPlaceholderKey = null,
        bool resetUserPin = false)
    {
        if (resetUserPin) quickGroupedUserPinned = false;
        quickGroupedSessionActive = hasMatches;
        if (QuickGroupedBanner == null) return;
        bool showBanner = visible || quickGroupedUserPinned || hasMatches || (GameRouteGuideBanner?.Visibility == Visibility.Visible);
        QuickGroupedBanner.Visibility = showBanner ? Visibility.Visible : Visibility.Collapsed;
        SyncSmartLocateToggleHighlight();
        if (QuickSmartMode != null)
        {
            QuickSmartMode.IsEnabled = !busy;
            syncingSmartMode = true;
            try
            {
                for (int i = 0; i < QuickSmartMode.Items.Count; i++)
                {
                    if (QuickSmartMode.Items[i] is ComboBoxItem cbi && string.Equals(cbi.Tag as string, mode, StringComparison.Ordinal))
                    {
                        if (QuickSmartMode.SelectedIndex != i) QuickSmartMode.SelectedIndex = i;
                        break;
                    }
                }
            }
            finally { syncingSmartMode = false; }
        }
        bool showInput = mode != "selected";
        if (QuickGroupedInputBox != null)
            QuickGroupedInputBox.Visibility = showInput ? Visibility.Visible : Visibility.Collapsed;
        if (QuickGroupedInput != null) QuickGroupedInput.IsEnabled = !busy;
        if (QuickGroupedPlaceholder != null)
        {
            string phKey = customPlaceholderKey ?? (mode == "ratio" ? "Trainer.QuickSmartRatioPlaceholder" : "Trainer.QuickGroupedPlaceholder");
            PanelLanguage.Bind(QuickGroupedPlaceholder, TextBlock.TextProperty, phKey);
        }
        if (QuickGroupedOcrButton != null)
        {
            QuickGroupedOcrButton.Visibility = mode == "grouped" ? Visibility.Visible : Visibility.Collapsed;
            QuickGroupedOcrButton.IsEnabled = !busy;
        }
        if (QuickGroupedSearchButton != null)
        {
            QuickGroupedSearchButton.IsEnabled = !busy;
            if (!string.IsNullOrWhiteSpace(customSearchLabel))
            {
                System.Windows.Data.BindingOperations.ClearBinding(QuickGroupedSearchButton, Button.ContentProperty);
                QuickGroupedSearchButton.Content = customSearchLabel;
            }
            else
            {
                PanelLanguage.Bind(QuickGroupedSearchButton, Button.ContentProperty,
                    hasMatches ? "Trainer.QuickGroupedNarrow" : "Trainer.QuickGroupedSearch");
            }
        }
        if (QuickGroupedExpandButton != null)
        {
            QuickGroupedExpandButton.Visibility = mode == "grouped" && hasMatches && canExpand ? Visibility.Visible : Visibility.Collapsed;
            QuickGroupedExpandButton.IsEnabled = !busy;
        }
        if (QuickGroupedNextButton != null)
        {
            QuickGroupedNextButton.Visibility = hasMatches && totalMatches > 1 ? Visibility.Visible : Visibility.Collapsed;
            QuickGroupedNextButton.IsEnabled = !busy;
            if (totalMatches > 1)
                QuickGroupedNextButton.Content = $"{PanelLanguage.Current["Trainer.QuickGroupedNext"]} ({activeIndex + 1}/{totalMatches})";
        }
        if (QuickGroupedResetButton != null)
        {
            QuickGroupedResetButton.Visibility = hasMatches || mode == "selected" ? Visibility.Visible : Visibility.Collapsed;
            QuickGroupedResetButton.IsEnabled = !busy;
        }
        if (QuickGroupedStatus != null)
        {
            QuickGroupedStatus.Text = status ?? "";
            QuickGroupedStatus.Visibility = string.IsNullOrWhiteSpace(status) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    internal void ShowGameRouteAdvice(GameRouteAdvice? advice, bool busyLocalAi = false)
    {
        if (GameRouteGuideBanner == null || GameRouteHeadline == null || GameRouteSummary == null || GameRouteBadge == null)
            return;
        if (advice == null)
        {
            GameRouteGuideBanner.Visibility = Visibility.Collapsed;
            if (QuickGroupedBanner != null && !quickGroupedSessionActive && !quickGroupedUserPinned)
                QuickGroupedBanner.Visibility = Visibility.Collapsed;
            SyncSmartLocateToggleHighlight();
            return;
        }
        if (advice.UsedLocalModel)
        {
            GameRouteHeadline.Text = advice.Headline;
            GameRouteSummary.Text = advice.Steps.Count == 0 ? advice.Summary
                : $"{advice.Summary}\n• {string.Join("  • ", advice.Steps.Take(2))}";
        }
        else
        {
            string primary = advice.PrimaryRoute switch
            {
                "save" => "Trainer.RouteSave",
                "refresh" => "RouteGuide.Refresh",
                "external_ai" => "Trainer.RouteExternalAi",
                "reverse_tools" => "Trainer.RouteReverseTools",
                _ => "Trainer.RouteCe"
            };
            PanelLanguage.Bind(GameRouteHeadline, TextBlock.TextProperty, "RouteGuide.Primary", new PanelLanguage.Fragment(primary));
            PanelLanguage.Bind(GameRouteSummary, TextBlock.TextProperty, "RouteGuide.Steps");
        }
        PanelLanguage.Bind(GameRouteBadge, TextBlock.TextProperty, busyLocalAi ? "RouteGuide.Busy"
            : advice.UsedLocalModel ? "Trainer.RouteLocalAi" : "RouteGuide.Static");

        var primaryStyle = TryFindResource("RoutePrimaryButton") as Style;
        var normalStyle = TryFindResource("MetalButton") as Style;
        if (RouteToCeButton != null)
            RouteToCeButton.Style = advice.PrimaryRoute == "ce" ? primaryStyle ?? normalStyle : normalStyle;
        if (RouteReverseToolsButton != null)
            RouteReverseToolsButton.Style = advice.PrimaryRoute == "reverse_tools" ? primaryStyle ?? normalStyle : normalStyle;
        if (RouteToSaveButton != null)
            RouteToSaveButton.Style = advice.PrimaryRoute == "save" ? primaryStyle ?? normalStyle : normalStyle;
        if (RouteToAiButton != null)
            RouteToAiButton.Style = advice.PrimaryRoute == "external_ai" ? primaryStyle ?? normalStyle : normalStyle;
        if (RouteLocalAiButton != null)
            RouteLocalAiButton.IsEnabled = !busyLocalAi;

        GameRouteGuideBanner.Visibility = Visibility.Visible;
        if (QuickGroupedBanner != null && !offline)
            QuickGroupedBanner.Visibility = Visibility.Visible;
        SyncSmartLocateToggleHighlight();
    }
    internal event Action<bool>? ContinuousScanChanged;
    internal event Action? RedetectRequested;
    bool syncingContinuousScan;
    internal void SetContinuousScan(bool enabled)
    {
        syncingContinuousScan = true;
        try
        {
            if (ContinuousScanToggle != null) ContinuousScanToggle.IsChecked = enabled;
        }
        finally { syncingContinuousScan = false; }
        fullWindow?.SetContinuousScan(enabled);
    }
    internal void SetRedetectAvailable(bool available)
    {
        var vis = available && !IsFullAttributes ? Visibility.Visible : Visibility.Collapsed;
        if (RedetectButton != null) RedetectButton.Visibility = vis;
        if (NamedLocateToggleButton != null) NamedLocateToggleButton.Visibility = vis;
        if (SmartLocateToggleButton != null) SmartLocateToggleButton.Visibility = vis;
    }
    internal void SetNewRunNotice(string? message)
    {
        if (TrainerNewRunBanner == null || TrainerNewRunBannerText == null) return;
        bool show = !string.IsNullOrWhiteSpace(message) && !IsFullAttributes;
        TrainerNewRunBannerText.Text = show ? message! : "";
        TrainerNewRunBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
    void Redetect_Click(object sender, RoutedEventArgs e)
    {
        SetNewRunNotice(null);
        (quickWindow ?? this).RedetectRequested?.Invoke();
    }
    void ContinuousScan_Click(object sender, RoutedEventArgs e)
    {
        if (syncingContinuousScan) return;
        bool enabled = ContinuousScanToggle.IsChecked == true;
        (quickWindow ?? this).ContinuousScanChanged?.Invoke(enabled);
    }
    void QuickPackOther_Click(object sender, RoutedEventArgs e)
    {
        QuickPackClose_Click(sender,e);
        if (exportingPack) ExportMiniTrainerRequested?.Invoke(PinnedRows);
        else LoadThirdPartyRequested?.Invoke();
    }
    void CodePatch_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrainerRow row) return;
        string identity = snapshot?.Players.FirstOrDefault()?.Identity ?? "";
        (quickWindow ?? this).CodePatchRequested?.Invoke(identity, row.Mode.Field.Name, row.Mode.Field.StorageBinding, row.DisplayTitle, row.Mode.Field.Type);
    }
    void RestoreCodePatches_Click(object sender, RoutedEventArgs e) => RestoreCodePatchesRequested?.Invoke();
    internal void ShowActiveCodePatches(IReadOnlyList<EngineActiveCodePatchInfo> patches)
    {
        if (ActiveCodePatchBanner == null || ActiveCodePatchBannerText == null) return;
        if (patches.Count == 0)
        {
            ActiveCodePatchBanner.Visibility = Visibility.Collapsed;
            ActiveCodePatchBannerText.Text = "";
            return;
        }
        string preview = string.Join("；", patches.Take(2).Select(p => $"{p.ModuleName}+0x{p.Rva:X} ({p.Mode})"));
        ActiveCodePatchBannerText.Text = $"活动代码补丁 {patches.Count} 项：{preview}";
        ActiveCodePatchBanner.Visibility = Visibility.Visible;
    }
    internal bool ConfigureShortcut(TrainerRow row, Key key, ModifierKeys modifiers)
    {
        if (!rows.Contains(row)) return false;
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift)) == 0 || modifiers.HasFlag(ModifierKeys.Windows))
        { Say("请使用 Ctrl/Alt/Shift 组合键，不接受单键或 Windows 保留组合。"); return false; }
        if (key is Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed) { Say("此键不能用作快捷键。"); return false; }
        if (rows.Any(r => r != row && r.Hotkey == key && r.Modifiers == modifiers)) { Say("此快捷键已用于另一项，请换一个组合。"); return false; }
        string display;
        try { display = new KeyGesture(key, modifiers).GetDisplayStringForCulture(System.Globalization.CultureInfo.CurrentCulture); }
        catch (ArgumentException) { Say("此组合不受支持，请换一个快捷键。"); return false; }
        Unregister(row); row.Hotkey = key; row.Modifiers = modifiers;
        row.Shortcut = display;
        if (Hotkeys.IsChecked == true) Register(row); else Say("已设置，勾选启用快捷键后生效。");
        return true;
    }
    void Hotkeys_Click(object sender, RoutedEventArgs e)
    {
        ClearHotkeys();
        if (Hotkeys.IsChecked == true && snapshot?.Complete == true) foreach (var row in rows) if (row.Hotkey != Key.None) Register(row);
    }
    internal void SetEditingFocus(bool editing)
    {
        if (isClosed || offline) return;
        if (editing) { capturing = null; ClearHotkeys(); }
        else if (Hotkeys.IsChecked == true && snapshot?.Complete == true)
            foreach (var row in rows) if (row.Hotkey != Key.None) Register(row);
    }

    void Register(TrainerRow row)
    {
        if (ShortcutFocus.IsEditor(Keyboard.FocusedElement)) return;
        if (offline) { Say("离线自检：未注册系统快捷键。"); return; }
        string name = prefix + row.Key;
        try
        {
            HotkeyManager.Current.AddOrReplace(name, row.Hotkey, row.Modifiers, true, (_, e) => {
                e.Handled = true;
                InvokeShortcut(row, ForegroundAllowed());
            });
            registered.Add(name); Say($"快捷键 {row.Shortcut} 已注册；仅在游戏或面板前台响应。");
        }
        catch (Exception ex) { Say($"{row.Shortcut} 注册失败，未生效：{ex.Message}"); }
    }
    internal void InvokeShortcut(TrainerRow row, bool foregroundAllowed)
    {
        if (ShortcutFocus.IsEditor(Keyboard.FocusedElement) || capturing != null || dragActive || snapshot?.Complete != true || !foregroundAllowed || !rows.Contains(row)) return;
        if (row.FeatureSwitchVisible) ToggleFeature(row);
        else if (row.ToggleEnabled) Send(row, row.On ? "disable" : "lock");
        else if (row.ApplyEnabled) Send(row, "apply");
    }
    internal static bool AllowsForeground(uint pid, int gamePid, bool panelActive) => panelActive || (gamePid > 0 && pid == gamePid);
    bool ForegroundAllowed()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        return AllowsForeground(pid, snapshot?.ProcessId ?? 0, IsActive);
    }
    void Unregister(TrainerRow row)
    { string name = prefix + row.Key; if (registered.Remove(name)) HotkeyManager.Current.Remove(name); }
    void ClearHotkeys() { foreach (var name in registered.ToArray()) HotkeyManager.Current.Remove(name); registered.Clear(); }
    internal event Action? OpenUpdateRequested;
    internal event Action? OpenRemoteControlRequested;
    internal string StatusTextForRemote => Context?.Text ?? "";
    internal void SetUpdateAvailableBadge(string? tagName)
    {
        if (TrainerUpdateBadgeButton == null) return;
        if (string.IsNullOrWhiteSpace(tagName))
        {
            TrainerUpdateBadgeButton.Visibility = Visibility.Collapsed;
            return;
        }
        TrainerUpdateBadgeButton.Content = PanelLanguage.Message("Update.AvailableShort", tagName);
        TrainerUpdateBadgeButton.Visibility = Visibility.Visible;
    }
    void TrainerUpdateBadge_Click(object sender, RoutedEventArgs e) => OpenUpdateRequested?.Invoke();
    void RemoteControl_Click(object sender, RoutedEventArgs e) => OpenRemoteControlRequested?.Invoke();
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
}
