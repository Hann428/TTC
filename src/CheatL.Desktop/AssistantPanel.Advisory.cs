using System.Windows;
using System.Windows.Controls;
using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.Desktop;

internal sealed record AssistantPriorContext(string EngineFamily, string GenreHint, IReadOnlyList<string> Tokens);
internal sealed record AssistantAdvisoryContext(
    IReadOnlyList<CandidateDisambiguationCandidate> Candidates, string Stamp, bool CoverageLimited);

public partial class AssistantPanel
{
    internal L0PriorStore PriorStore { get; set; } = new(conceptLabel: id =>
        FeatureVocabulary.Concepts.TryGetValue(id, out var concept) ? concept.Label : null);
    AiDraft? advisoryDraft;

    void ClearAdvisoryDraft()
    {
        if (advisoryDraft == null) return;
        advisoryDraft = null;
        Question.IsReadOnly = Context.IsReadOnly = cancellation != null;
        PanelLanguage.Bind(Send, Button.ContentProperty, Guide ? "Assistant.SearchGuide" : "Assistant.Send");
    }

    void ShowStaticPrior(L0PriorResult? result)
    {
        if (result?.Status != L0PriorStatus.Available)
        {
            PanelLanguage.Bind(PriorNotice, TextBlock.TextProperty, "Assistant.NoPriors");
            return;
        }
        var patterns = result.Patterns.Select(p => $"{p.Label}（{p.MaterialCount} 份材料）");
        var symbols = result.SymbolClues.Select(s => $"{s.SymbolToken} → {s.Label}（{s.MaterialCount} 份材料）");
        string[] lines = [.. patterns, .. symbols];
        PriorNotice.Text = lines.Length == 0
            ? "本地静态先验在当前范围无命中。"
            : "静态统计参考，非实测依据\n" + string.Join(" · ", lines);
    }

    L0PriorResult? QueryStaticPrior(AssistantContext context)
        => context.Prior is { } prior ? PriorStore.Query(prior.EngineFamily, prior.GenreHint, prior.Tokens) : null;

    void LocalAdvisoryPreset_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null || modelsCancellation != null) return;
        var current = Connection();
        // Detach from an existing saved profile before prefilling. Save remains explicit.
        if (current.Endpoint.Length > 0 || current.Model.Length > 0)
        {
            PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.PreserveLocal");
            return;
        }
        activeProfileId = null;
        RefreshProfiles(null);
        ApplySuggestedConnection(new("http://127.0.0.1:11434/v1", LocalTrainerTranslator.ActiveModel, ""), "Assistant.LocalName");
        PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.LocalFilled");
    }

    void DeepSeekPreset_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null || modelsCancellation != null) return;
        var current = Connection();
        if (current.Endpoint.Length > 0 || current.Model.Length > 0)
        {
            PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.PreserveCloud");
            return;
        }
        activeProfileId = null;
        RefreshProfiles(null);
        ApplySuggestedConnection(new("https://api.deepseek.com/v1", "deepseek-chat", "",
            true, false, "default", "default", "deepseek"), "Assistant.CloudName");
        PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.CloudFilled");
    }

    void OllamaPreset_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null || modelsCancellation != null) return;
        var current = Connection();
        if (current.Endpoint.Length > 0 || current.Model.Length > 0)
        {
            PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.PreserveOllama");
            return;
        }
        activeProfileId = null;
        RefreshProfiles(null);
        ApplySuggestedConnection(new("http://127.0.0.1:11434/v1", LocalTrainerTranslator.EnhancedModel, "",
            true, false, "default", "default", "generic"), "Assistant.OllamaName");
        PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.OllamaFilled");
    }

    void Advisory_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null || modelsCancellation != null) return;
        var context = CandidateContext?.Invoke();
        if (context is not { LocalOnly: true, Advisory: { } advisory } || context.Token != targetToken)
        {
            AiStatus.Text = "请先在当前扫描候选页取得可见观察，再准备本机消歧。";
            return;
        }
        TaskChoice.SelectedIndex = 0;
        var prior = Attach(context);
        const string goal = "根据同一轮当前可见的观察判断优先核对哪一个候选。对象归属或观察不足时，选择 A0。";
        string[] clues = prior?.Status == L0PriorStatus.Available
            ? prior.SymbolClues.Select(s => $"词根 {s.SymbolToken} → {s.Label}（{s.MaterialCount} 份材料）")
                .Concat(prior.Patterns.Select(p => $"静态概念 {p.Label}（{p.MaterialCount} 份材料）"))
                .Distinct(StringComparer.Ordinal).Take(12).ToArray()
            : [];
        try
        {
            advisoryDraft = AiDraft.CreateDisambiguation(goal + (advisory.CoverageLimited
                ? "只展示当前保留候选中的最多五组，其他候选仍可能匹配。"
                : "观察范围仅限当前保留候选。"), advisory.Candidates, clues);
        }
        catch (ArgumentException)
        {
            AiStatus.Text = "当前候选摘要不满足本机消歧合同。可重新带入候选。";
            return;
        }
        ClearResponse();
        Question.Text = goal;
        Context.Text = advisoryDraft.User;
        Question.IsReadOnly = Context.IsReadOnly = true;
        PanelLanguage.Bind(Send, Button.ContentProperty, "Assistant.SendReview");
        PreviewExpander.IsExpanded = true;
        RefreshPreview();
        TargetNotice.Text = "已准备本机只读消歧，等待发送";
        AiStatus.Text = "核对候选、证据和本机连接后再发送。";
    }
}
