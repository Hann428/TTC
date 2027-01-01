using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using CheatL.Assistant;

namespace CheatL.Desktop;

public partial class TroubleshootDrawerWindow : Window
{
    sealed record QuestionRow(string Id, string Tier) : INotifyPropertyChanged
    {
        public string DisplayLabel => $"{Id} · {PanelLanguage.Current["Trouble." + Id]}";
        public string TierBadge => PanelLanguage.Current[Tier == LocalTroubleshootAdvisor.Tier7BQ28 ? "Trouble.RangeLater" : "Trouble.RangeFirst"];
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void RefreshLanguage() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    static void Label(TextBlock target, string key, params object?[] values) =>
        PanelLanguage.Bind(target, TextBlock.TextProperty, "Trouble." + key, values);

    readonly LocalTroubleshootAdvisor advisor = new();
    readonly TroubleshootLiveContext liveContext;
    readonly string? localOllamaUrl;
    readonly string? localModelTag;
    readonly Action<string, TroubleshootReply> onExecuteAction;
    readonly Action<TroubleshootReply> onMarkHelpful;

    bool use7BTier;
    string activeCategory = string.Empty;
    TroubleshootReply? currentReply;
    CancellationTokenSource? pendingCts;

    internal Func<string>? CopySupport { get; init; }
    void CopySupport_Click(object sender, RoutedEventArgs e)
    {
        if (CopySupport == null) return;
        SupportText.Text = CopySupport();
        SupportText.Visibility = Visibility.Visible;
        ContextExpander.IsExpanded = true;
        SupportText.ScrollToHome();
    }

    public TroubleshootDrawerWindow(
        TroubleshootLiveContext context,
        bool defaultUse7BTier,
        string? ollamaUrl,
        string? modelTag,
        Action<string, TroubleshootReply> executeAction,
        Action<TroubleshootReply> markHelpful)
    {
        InitializeComponent();
        liveContext = context;
        use7BTier = defaultUse7BTier;
        bool ready = !string.IsNullOrWhiteSpace(ollamaUrl) && !string.IsNullOrWhiteSpace(modelTag);
        localOllamaUrl = ready ? ollamaUrl : null;
        localModelTag = ready ? modelTag : null;
        if (ready)
        {
            PanelLanguage.Bind(Tier3BButton, ContentControl.ContentProperty, "Trouble.Tier3");
            PanelLanguage.Bind(Tier7BButton, ContentControl.ContentProperty, "Trouble.Tier7");
        }
        onExecuteAction = executeAction;
        onMarkHelpful = markHelpful;

        Label(LiveContextBanner, "Context", context.EngineClass, context.CandidateCount, context.MatchedGames, context.LocalExperienceHits);
        if (!ready) Label(ModelModeBadge, "OfflineMode");
        else Label(ModelModeBadge, "Model", modelTag);
        PanelLanguage.Bind(ContextSummaryBox, TextBox.TextProperty, "Trouble.SummaryText",
            context.EngineClass, string.IsNullOrWhiteSpace(context.FocusConcept) ? new PanelLanguage.Fragment("Trouble.Unset") : context.FocusConcept,
            context.CandidateCount, context.SnapbackObserved, context.Dr0Captured,
            string.IsNullOrWhiteSpace(context.OpcodeSample) ? "-" : context.OpcodeSample,
            context.MatchedGames, Math.Round(context.SharedFunctionRisk * 100), context.TopStrategy, context.LocalExperienceHits);

        PanelLanguage.Current.PropertyChanged += LanguageChanged;
        RefreshQuestionList();
    }

    void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PanelLanguage.Code)) return;
        foreach (var row in QuestionList.Items.OfType<QuestionRow>()) row.RefreshLanguage();
        if (currentReply is { EvidenceUsed.Count: > 0 } reply)
            Label(EvidenceText, "Evidence", string.Join(PanelLanguage.Current["Trouble.Separator"], reply.EvidenceUsed));
    }

    void RefreshQuestionList()
    {
        Tier3BButton.FontWeight = use7BTier ? FontWeights.Normal : FontWeights.Bold;
        Tier7BButton.FontWeight = use7BTier ? FontWeights.Bold : FontWeights.Normal;

        var specs = LocalTroubleshootAdvisor.GetQuestionsForTier(use7BTier);
        if (!string.IsNullOrWhiteSpace(activeCategory))
            specs = specs.Where(q => q.Category == activeCategory).ToArray();

        QuestionList.SelectedIndex = -1;
        QuestionList.ItemsSource = specs.Select(q => new QuestionRow(q.Id, q.Tier)).ToArray();
    }

    void Tier3B_Click(object sender, RoutedEventArgs e)
    {
        use7BTier = false;
        RefreshQuestionList();
    }

    void Tier7B_Click(object sender, RoutedEventArgs e)
    {
        use7BTier = true;
        RefreshQuestionList();
    }

    void Category_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string cat })
        {
            activeCategory = cat;
            RefreshQuestionList();
        }
    }

    async void QuestionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        pendingCts?.Cancel();
        pendingCts?.Dispose();
        pendingCts = null;
        currentReply = null;
        EvidenceText.Visibility = StepsText.Visibility = RiskWarningText.Visibility = Visibility.Collapsed;
        ExecuteActionButton.Visibility = MarkHelpfulButton.Visibility = HandoffPage4Button.Visibility = Visibility.Collapsed;
        MarkHelpfulButton.IsEnabled = true;
        PanelLanguage.Bind(MarkHelpfulButton, ContentControl.ContentProperty, "Trouble.Helpful");
        if (QuestionList.SelectedItem is not QuestionRow row)
        {
            Label(DiagnosisHeading, "Pick");
            Label(DiagnosisBody, "PickBody");
            Label(SourceBadgeText, "Pending");
            return;
        }
        pendingCts = new CancellationTokenSource();
        var ct = pendingCts.Token;

        Label(DiagnosisHeading, "Analyzing", row.Id);
        Label(DiagnosisBody, "Wait");
        Label(SourceBadgeText, "Busy");

        try
        {
            var reply = await advisor.AdviseAsync(row.Id, liveContext, localOllamaUrl, localModelTag, ct: ct);
            if (ct.IsCancellationRequested) return;
            RenderReply(reply);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            Label(DiagnosisHeading, "Error", row.Id);
            DiagnosisBody.Text = ex.Message;
        }
    }

    void RenderReply(TroubleshootReply reply)
    {
        currentReply = reply;
        string confidence = reply.Confidence switch { "high" => "High", "low" => "Low", _ => "Medium" };
        Label(DiagnosisHeading, "Conclusion", reply.QuestionId, new PanelLanguage.Fragment("Trouble." + confidence));
        if (reply.UsedLocalModel) Label(SourceBadgeText, "ModelSource", localModelTag);
        else Label(SourceBadgeText, "OfflineSource");
        DiagnosisBody.Text = reply.Diagnosis;

        if (reply.EvidenceUsed.Count > 0)
        {
            Label(EvidenceText, "Evidence", string.Join(PanelLanguage.Current["Trouble.Separator"], reply.EvidenceUsed));
            EvidenceText.Visibility = Visibility.Visible;
        }

        StepsText.Text = string.Join("\n", reply.Steps.Select((s, i) => $"{i + 1}. {s}"));
        StepsText.Visibility = Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(reply.RiskWarning))
        {
            Label(RiskWarningText, "Risk", reply.RiskWarning);
            RiskWarningText.Visibility = Visibility.Visible;
        }

        if (reply.RecommendedAction != "none" && LocalTroubleshootAdvisor.ValidActions.Contains(reply.RecommendedAction))
        {
            PanelLanguage.Bind(ExecuteActionButton, ContentControl.ContentProperty, "Trouble.Action." + reply.RecommendedAction);
            ExecuteActionButton.Visibility = Visibility.Visible;
        }
        MarkHelpfulButton.Visibility = Visibility.Visible;
        HandoffPage4Button.Visibility = Visibility.Visible;
    }

    void ExecuteAction_Click(object sender, RoutedEventArgs e)
    {
        if (currentReply is null) return;
        onExecuteAction(currentReply.RecommendedAction, currentReply);
        Close();
    }

    void MarkHelpful_Click(object sender, RoutedEventArgs e)
    {
        if (currentReply is null) return;
        onMarkHelpful(currentReply);
        PanelLanguage.Bind(MarkHelpfulButton, ContentControl.ContentProperty, "Trouble.Saved");
        MarkHelpfulButton.IsEnabled = false;
    }

    void HandoffPage4_Click(object sender, RoutedEventArgs e)
    {
        if (currentReply is null) return;
        onExecuteAction("handoff_external_ai", currentReply);
        Close();
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        pendingCts?.Cancel();
        pendingCts?.Dispose();
        PanelLanguage.Current.PropertyChanged -= LanguageChanged;
        base.OnClosed(e);
    }
}
