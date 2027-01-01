using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CheatL.Assistant;

namespace CheatL.Desktop;

public partial class ExperienceManagerWindow
{
    sealed record BarItem(string Label, string RightText, double Percent);
    sealed record AnchorRow(string Anchor, string Rules, string MaxGames, string TopNeighborText);
    sealed record EngineRow(string Engine, string Priors, string Concepts, string Support);
    sealed record NeighborProbeRow(string Neighbor, string Prob, string Games, string Support);
    sealed record DiscoveryProbeRow(string Method, string Width, string AntiSnap, string SlgRate, string Conf);

    static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    static readonly Brush BrushOk = FrozenBrush(0x2E, 0xA0, 0x43);
    static readonly Brush BrushWarn = FrozenBrush(0xD2, 0x99, 0x22);
    static readonly Brush BrushErr = FrozenBrush(0xDA, 0x36, 0x33);
    static readonly Brush BrushIdle = FrozenBrush(0x8B, 0x94, 0x9E);

    LocalExperienceDiagnostics? lastExpDiag;
    DecisionIndexDiagnostics? lastIndexDiag;

    void DiagTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || !ReferenceEquals(e.OriginalSource, DiagTabs)) return;
        if (DiagTabs.SelectedIndex is 0 or 2) RefreshDiagnostics();
    }

    void RefreshDiag_Click(object sender, RoutedEventArgs e)
    {
        Reload();
        RefreshDiagnostics();
        PopulateProbeSelectors();
    }

    void CopySummary_Click(object sender, RoutedEventArgs e)
    {
        RefreshDiagnostics();
        if (lastExpDiag is null) return;
        string text = LocalExperienceStore.BuildRedactedDiagnosticsText(lastExpDiag, lastIndexDiag, telemetry?.Snapshot());
        try
        {
            Clipboard.SetText(text);
            OverviewStatus.Text = D("SummaryCopied");
        }
        catch (Exception ex)
        {
            OverviewStatus.Text = string.Format(CultureInfo.GetCultureInfo(PanelLanguage.Current.Code), T("Error"), ex.Message);
        }
    }

    void JumpCurrentGame_Click(object sender, RoutedEventArgs e)
    {
        updatingOnlyCurrentGame = true;
        try { OnlyCurrentGameCheck.IsChecked = true; }
        finally { updatingOnlyCurrentGame = false; }
        offset = 0;
        DiagTabs.SelectedIndex = 1;
        Reload();
    }

    internal void RefreshDiagnostics()
    {
        if (!ready) return;
        OverviewStatus.Text = "";
        var culture = CultureInfo.GetCultureInfo(PanelLanguage.Current.Code);
        string? curFp = CurrentFingerprintId();
        try
        {
            lastExpDiag = store.GetDiagnosticsSummary(curFp);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            lastExpDiag = new LocalExperienceDiagnostics(
                false, "", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.0, null,
                Array.Empty<LabelCountItem>(), Array.Empty<LabelCountItem>(), Array.Empty<LabelCountItem>(), null);
            OverviewStatus.Text = string.Format(culture, T("Error"), ex.Message);
        }

        lastIndexDiag = decisionIndex.GetDiagnosticsSummary();
        var telSnap = telemetry?.Snapshot();

        RenderHealthStrip(lastExpDiag, lastIndexDiag, culture);
        RenderKpiTiles(lastExpDiag, lastIndexDiag, telSnap, culture);
        RenderOverviewBreakdowns(lastExpDiag, culture);
        RenderCurrentGameBanner(lastExpDiag, culture);
        RenderDecisionIndexTab(lastIndexDiag, culture);
    }

    void RenderHealthStrip(LocalExperienceDiagnostics exp, DecisionIndexDiagnostics idx, CultureInfo culture)
    {
        if (exp.DatabaseExists)
        {
            LocalHealthDot.Fill = exp.CorruptBackupCount > 0 ? BrushWarn : BrushOk;
            LocalHealthText.Text = string.Format(culture, D("HealthReady"), exp.SchemaVersion, FormatBytes(exp.FileSizeBytes));
        }
        else
        {
            LocalHealthDot.Fill = BrushIdle;
            LocalHealthText.Text = D("HealthEmpty");
        }

        if (idx.IsValidated && idx.Metadata is { } m)
        {
            IndexHealthDot.Fill = BrushOk;
            IndexHealthText.Text = string.Format(culture, D("HealthVerified"), m.CatalogVersion, FormatBytes(idx.FileSizeBytes));
        }
        else
        {
            IndexHealthDot.Fill = idx.FileExists ? BrushErr : BrushWarn;
            IndexHealthText.Text = idx.FailureReason switch
            {
                "missing_file" => D("HealthMissing"),
                "unverified_zero_game_names" => D("HealthUnverified"),
                _ => D("HealthInvalid")
            };
        }

        if (idx.L0PriorExists)
        {
            L0HealthDot.Fill = BrushOk;
            L0HealthText.Text = string.Format(culture, D("L0Ready"), FormatBytes(idx.L0PriorBytes), idx.L0PriorTableCount);
        }
        else
        {
            L0HealthDot.Fill = BrushIdle;
            L0HealthText.Text = D("L0Missing");
        }
    }

    void RenderKpiTiles(LocalExperienceDiagnostics exp, DecisionIndexDiagnostics idx, DecisionLayerTelemetrySnapshot? tel, CultureInfo culture)
    {
        KpiGamesValue.Text = string.Format(culture, D("KpiGamesVal"), exp.FingerprintCount, exp.ActiveFieldCount);
        KpiGamesSub.Text = string.Format(culture, D("KpiGamesSub"), exp.TotalSessionCount);

        KpiConfValue.Text = exp.TotalFieldExperiences > 0 ? exp.AverageFieldConfidence.ToString("P0", culture) : "—";
        KpiConfSub.Text = string.Format(culture, D("KpiConfSub"), exp.TotalPatchOutcomes, exp.SideEffectPatchCount);

        if (idx.IsValidated && idx.Metadata is { } m)
        {
            int totalRules = m.OpcodeMotifCount + m.StructCooccurrenceCount + m.DiscoveryPriorCount;
            KpiRulesValue.Text = totalRules.ToString("N0", culture);
            KpiRulesSub.Text = string.Format(culture, D("KpiRulesSub"), m.OpcodeMotifCount, m.StructCooccurrenceCount, m.DiscoveryPriorCount);
        }
        else
        {
            KpiRulesValue.Text = "0";
            KpiRulesSub.Text = D("HealthMissing");
        }

        if (tel is { TotalQueries: > 0 })
        {
            KpiSessionValue.Text = tel.OverallHitRate.ToString("P0", culture);
            KpiSessionSub.Text = string.Format(culture, D("KpiSessionSub"), tel.TotalHits, tel.TotalQueries, tel.HighRiskWarningsShown);
        }
        else
        {
            KpiSessionValue.Text = "—";
            KpiSessionSub.Text = D("KpiSessionIdle");
        }
    }

    void RenderOverviewBreakdowns(LocalExperienceDiagnostics exp, CultureInfo culture)
    {
        int totalState = exp.ActiveFieldCount + exp.NeedsReverifyFieldCount + exp.StaleFieldCount + exp.SideEffectPatchCount;
        if (totalState == 0)
        {
            StateBars.ItemsSource = Array.Empty<BarItem>();
            StateBarsEmpty.Visibility = Visibility.Visible;
        }
        else
        {
            StateBarsEmpty.Visibility = Visibility.Collapsed;
            var items = new List<BarItem>();
            void AddState(string label, int count)
            {
                if (count <= 0) return;
                double pct = 100.0 * count / totalState;
                items.Add(new(label, $"{count} ({pct:F0}%)", pct));
            }
            AddState(T("Active"), exp.ActiveFieldCount);
            AddState(T("Reverify"), exp.NeedsReverifyFieldCount);
            AddState(T("Stale"), exp.StaleFieldCount);
            AddState(T("SideEffect"), exp.SideEffectPatchCount);
            StateBars.ItemsSource = items;
        }

        if (exp.ByLocatorKind.Count == 0)
        {
            LocatorBars.ItemsSource = Array.Empty<BarItem>();
            LocatorBarsEmpty.Visibility = Visibility.Visible;
        }
        else
        {
            LocatorBarsEmpty.Visibility = Visibility.Collapsed;
            var catalog = PanelLanguage.Current.Catalog(PanelLanguage.Current.Code);
            LocatorBars.ItemsSource = exp.ByLocatorKind.Take(5).Select(x =>
            {
                string label = catalog.TryGetValue("Experience.Kind." + x.Key, out var loc) ? loc : x.Key;
                double pct = x.Ratio * 100.0;
                return new BarItem(label, $"{x.Count} ({pct:F0}%)", pct);
            }).ToArray();
        }
    }

    void RenderCurrentGameBanner(LocalExperienceDiagnostics exp, CultureInfo culture)
    {
        if (exp.CurrentGame is { } cg)
        {
            CurrentGameBanner.Text = string.Format(culture, D("CurrentGameActive"),
                cg.FingerprintSummary, cg.EngineFamily, cg.ActiveFields, cg.NeedsReverifyFields, cg.StaleFields, cg.SideEffectPatches);
            JumpCurrentGameButton.Visibility = Visibility.Visible;
        }
        else
        {
            CurrentGameBanner.Text = D("CurrentGameIdle");
            JumpCurrentGameButton.Visibility = Visibility.Collapsed;
        }
    }

    void RenderDecisionIndexTab(DecisionIndexDiagnostics idx, CultureInfo culture)
    {
        if (!idx.IsValidated || idx.Metadata is not { } m)
        {
            IndexSummaryBanner.Text = string.Format(culture, D("IndexUnavailableHint"), idx.FailureReason);
            MethodBars.ItemsSource = null;
            AnchorsGrid.ItemsSource = null;
            EnginesGrid.ItemsSource = null;
            NeighborResultGrid.ItemsSource = null;
            HighRiskCalloutText.Text = "";
            IndexAnalyticsBody.Visibility = Visibility.Collapsed;
            return;
        }

        IndexAnalyticsBody.Visibility = Visibility.Visible;
        string builtShort = idx.BuiltUtc.Length >= 10 ? idx.BuiltUtc[..10] : idx.BuiltUtc;
        IndexSummaryBanner.Text = string.Format(culture, D("IndexSummaryLine"),
            m.CatalogVersion, idx.SourceTotalRows, idx.MinDistinctGames, builtShort);
        HighRiskCalloutText.Text = string.Format(culture, D("HighRiskCallout"),
            idx.HighRiskMotifCount, m.OpcodeMotifCount, idx.HighRiskMotifRate);

        var catalog = PanelLanguage.Current.Catalog(PanelLanguage.Current.Code);
        MethodBars.ItemsSource = idx.DominantMethods.Take(6).Select(x =>
        {
            string label = catalog.TryGetValue("Diag.Method." + x.Method, out var loc) ? loc : x.Method;
            string right = string.Format(culture, D("MethodRowInfo"), x.MotifCount, x.Share, x.AvgSharedFuncRisk);
            return new BarItem(label, right, x.Share * 100.0);
        }).ToArray();

        AnchorsExpander.Header = string.Format(culture, D("ExpanderAnchors"),
            idx.DistinctAnchorCount, idx.DistinctNeighborCount, m.StructCooccurrenceCount);
        AnchorsGrid.ItemsSource = idx.TopAnchors.Select(a => new AnchorRow(
            a.AnchorConcept,
            a.RuleCount.ToString("N0", culture),
            a.MaxDistinctGames.ToString("N0", culture),
            string.IsNullOrEmpty(a.TopNeighbor) ? "—" : $"{a.TopNeighbor} ({a.TopConditionalProb:P0})")).ToArray();

        EnginesExpander.Header = string.Format(culture, D("ExpanderEngines"), m.DiscoveryPriorCount);
        EnginesGrid.ItemsSource = idx.EngineCoverage.Select(e => new EngineRow(
            e.EngineClass,
            e.PriorCount.ToString("N0", culture),
            e.DistinctConcepts.ToString("N0", culture),
            e.TotalSupport.ToString("N0", culture))).ToArray();
    }

    void PopulateProbeSelectors()
    {
        var anchors = decisionIndex.ListAvailableAnchorConcepts();
        if (anchors.Count == 0) anchors = ["health", "max_health", "mana", "currency", "stamina"];
        FillComboPreservingSelection(AnchorChoice, anchors);

        var engines = decisionIndex.ListAvailableEngineClasses();
        if (engines.Count == 0) engines = ["generic", "unity", "unreal", "godot", "native_x64", "native_x86"];
        FillComboPreservingSelection(EngineChoice, engines);

        var concepts = decisionIndex.ListAvailableDiscoveryConcepts();
        if (concepts.Count == 0) concepts = ["health", "currency", "mana", "ammo", "speed"];
        FillComboPreservingSelection(ConceptChoice, concepts);
    }

    static void FillComboPreservingSelection(ComboBox box, IReadOnlyList<string> values)
    {
        string? prev = box.SelectedItem as string;
        box.ItemsSource = values;
        if (prev != null && values.Contains(prev)) box.SelectedItem = prev;
        else if (values.Count > 0) box.SelectedIndex = 0;
    }

    void ProbeMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        MotifProbePanel.Visibility = ModeMotifRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        NeighborProbePanel.Visibility = ModeNeighborRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DiscoveryProbePanel.Visibility = ModeDiscoveryRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    void SampleSubss_Click(object sender, RoutedEventArgs e) { AsmProbeInput.Text = "subss [rcx+0x28], xmm0\nmovss [rcx+0x28], xmm0"; RunMotifProbe_Click(sender, e); }
    void SampleMov_Click(object sender, RoutedEventArgs e) { AsmProbeInput.Text = "mov [rax+0x14], edx"; RunMotifProbe_Click(sender, e); }
    void SampleDec_Click(object sender, RoutedEventArgs e) { AsmProbeInput.Text = "dec [rdi+0x30]"; RunMotifProbe_Click(sender, e); }

    internal void RunMotifProbe_Click(object sender, RoutedEventArgs e)
    {
        var culture = CultureInfo.GetCultureInfo(PanelLanguage.Current.Code);
        var lines = (AsmProbeInput.Text ?? "")
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var res = decisionIndex.QueryOpcodeMotifDetailed(lines);
        if (res.LookupKeys.Count == 0)
        {
            MotifResultHeader.Text = D("MotifNoInput");
            MotifLookupChainText.Text = "";
            MotifRiskBarsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        string chain = string.Join(" → ", res.LookupKeys);
        if (res.Match is not { } match)
        {
            MotifResultHeader.Text = string.Format(culture, D("MotifNoMatch"), chain);
            MotifLookupChainText.Text = "";
            MotifRiskBarsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var catalog = PanelLanguage.Current.Catalog(PanelLanguage.Current.Code);
        string methodLabel = catalog.TryGetValue("Diag.Method." + match.DominantMethod, out var ml) ? ml : match.DominantMethod;
        MotifResultHeader.Text = string.Format(culture, D("MotifHitHeader"),
            match.MotifKey, match.MotifLevel, methodLabel, match.DistinctGameCount, match.SupportCount);
        MotifLookupChainText.Text = string.Format(culture, D("MotifChain"), chain);
        MotifRiskBarsPanel.Visibility = Visibility.Visible;

        RiskSharedBar.Value = match.SharedFuncRiskRate * 100.0;
        RiskSharedVal.Text = match.SharedFuncRiskRate.ToString("P0", culture);
        RiskFactionBar.Value = match.FactionGuardRate * 100.0;
        RiskFactionVal.Text = match.FactionGuardRate.ToString("P0", culture);
        RiskRevertBar.Value = match.RevertRequiredRate * 100.0;
        RiskRevertVal.Text = match.RevertRequiredRate.ToString("P0", culture);
        MotifGuidanceText.Text = match.GuidanceZh;

        var local = store.GetPatchOutcomeSummaryForMotif(match.MotifKey, CurrentFingerprintId());
        MotifLocalCrossCheckText.Text = local.TotalOutcomes == 0
            ? D("LocalMotifNone")
            : string.Format(culture, D("LocalMotifWarn"), local.TotalOutcomes, local.ConfirmedCount, local.SideEffectCount, local.CurrentGameSideEffectCount);
    }

    internal void RunNeighborProbe_Click(object sender, RoutedEventArgs e)
    {
        var culture = CultureInfo.GetCultureInfo(PanelLanguage.Current.Code);
        string anchor = AnchorChoice.SelectedItem as string ?? "health";
        string rawOff = (OffsetInput.Text ?? "").Trim();
        if (!TryParseSignedOffset(rawOff, out int delta))
        {
            NeighborSummaryText.Text = string.Format(culture, D("NeighborBucketOut"), rawOff);
            NeighborResultGrid.ItemsSource = Array.Empty<NeighborProbeRow>();
            return;
        }
        string? bucket = DecisionIndexStore.BucketOffset(delta);
        if (bucket is null)
        {
            NeighborSummaryText.Text = string.Format(culture, D("NeighborBucketOut"), rawOff);
            NeighborResultGrid.ItemsSource = Array.Empty<NeighborProbeRow>();
            return;
        }
        string vt = (TypeChoice.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Any";
        var rows = decisionIndex.QueryStructNeighbors(anchor, delta, vt, limit: 10);
        NeighborSummaryText.Text = string.Format(culture, D("NeighborSummary"), bucket, rows.Count);
        NeighborResultGrid.ItemsSource = rows.Select(r => new NeighborProbeRow(
            r.NeighborConcept,
            r.ConditionalProb.ToString("P1", culture),
            r.DistinctGameCount.ToString("N0", culture),
            r.SupportCount.ToString("N0", culture))).ToArray();
    }

    internal void RunDiscoveryProbe_Click(object sender, RoutedEventArgs e)
    {
        var culture = CultureInfo.GetCultureInfo(PanelLanguage.Current.Code);
        string eng = EngineChoice.SelectedItem as string ?? "generic";
        string concept = ConceptChoice.SelectedItem as string ?? "health";
        var rows = decisionIndex.QueryDiscoveryPriors(eng, concept, limit: 8);
        DiscoverySummaryText.Text = string.Format(culture, D("DiscoverySummary"), eng, concept, rows.Count);
        DiscoveryResultGrid.ItemsSource = rows.Select(r => new DiscoveryProbeRow(
            r.DiscoveryMethod,
            r.StorageWidthHint,
            r.AntiSnapbackMethod,
            r.SlgMultiUnitRate.ToString("P0", culture),
            r.Confidence.ToString("P0", culture))).ToArray();
    }

    internal static bool TryParseSignedOffset(string text, out int delta)
    {
        delta = 0;
        if (string.IsNullOrWhiteSpace(text)) return true;
        string s = text.Trim();
        int sign = 1;
        if (s.StartsWith('-')) { sign = -1; s = s[1..].Trim(); }
        else if (s.StartsWith('+')) { s = s[1..].Trim(); }
        if (s.Length == 0 || s[0] is '+' or '-') return false;

        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (uint.TryParse(s[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hx)
                && hx <= int.MaxValue)
            {
                delta = sign * (int)hx;
                return true;
            }
            return false;
        }
        if (uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out uint dec)
            && dec <= int.MaxValue)
        {
            delta = sign * (int)dec;
            return true;
        }
        return false;
    }

    static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F2} MiB",
        >= 1024 => $"{bytes / 1024.0:F1} KiB",
        _ => $"{bytes} B"
    };
}
