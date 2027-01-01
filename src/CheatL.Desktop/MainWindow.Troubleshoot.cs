using System.Windows;
using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    void RevealUnsatisfiedButtonsAfterReadout(bool isEngineReadout)
    {
        if (isEngineReadout)
        {
            if (EngineUnsatisfiedButton.Visibility != Visibility.Visible)
                EngineUnsatisfiedButton.Visibility = Visibility.Visible;
        }
        else
        {
            if (ScanUnsatisfiedButton.Visibility != Visibility.Visible)
                ScanUnsatisfiedButton.Visibility = Visibility.Visible;
        }
    }

    TroubleshootLiveContext BuildTroubleshootLiveContext()
    {
        string focusConcept = string.Empty;
        if (ModeTabs.SelectedIndex == 0 && EngineFields.SelectedItem is EngineFieldRow ef)
            focusConcept = InferDecisionConcept($"{ef.Name} {ef.Guess}") ?? ef.Name;
        else if (CandidateGrid.SelectedItem is CandidateView cv)
            focusConcept = InferDecisionConcept($"{cv.DisplayName} {cv.Id}") ?? cv.DisplayName;

        int candCount = CandidateGrid.Items.Count;
        if (ModeTabs.SelectedIndex == 0 && EngineFields.Items.Count > 0)
            candCount = EngineFields.Items.Count;

        bool snapback = EngineWriteStatus.Text.Contains("回弹", StringComparison.Ordinal)
            || EngineWriteStatus.Text.Contains("恢复", StringComparison.Ordinal);

        string opcode = lastCodePatchStatus?.CapturedWriter?.Summary ?? string.Empty;
        bool dr0Captured = lastCodePatchStatus?.CapturedWriter is not null;

        int matchedGames = 0;
        double sharedRisk = 0.0;
        string topStrategy = "code_injection_hook";

        if (dr0Captured && !string.IsNullOrWhiteSpace(opcode))
        {
            var m = decisionIndexStore.QueryOpcodeMotif([opcode]);
            if (m is not null)
            {
                matchedGames = m.DistinctGameCount;
                sharedRisk = m.SharedFuncRiskRate;
                topStrategy = m.DominantMethod;
            }
        }
        if (matchedGames == 0 && !string.IsNullOrWhiteSpace(focusConcept))
        {
            var priors = decisionIndexStore.QueryDiscoveryPriors(currentGameEngineFamily, focusConcept, 1);
            if (priors.Count > 0)
            {
                matchedGames = priors[0].DistinctGameCount;
                topStrategy = priors[0].DiscoveryMethod;
            }
        }

        int expHits = string.IsNullOrWhiteSpace(currentGameFingerprintId)
            ? 0
            : localExperienceStore.QueryFieldExperiences(currentGameFingerprintId, limit: 16).Count;

        string[] activationHints = string.IsNullOrWhiteSpace(focusConcept)
            ? []
            : RuntimePriorGuide.Default.QueryActivationHints(focusConcept)
                .Where(static h => !string.IsNullOrWhiteSpace(h.ZhHint))
                .Select(static h => $"{h.ZhHint}（跨 {h.DistinctGames} 款修改器）")
                .Take(3)
                .ToArray();

        string fewShotMemory = string.IsNullOrWhiteSpace(currentGameEngineFamily)
            ? ""
            : LocalMemoryFewShotBuilder.Build(
                localExperienceStore,
                currentGameFingerprintId,
                currentGameEngineFamily,
                string.IsNullOrWhiteSpace(focusConcept) ? null : [focusConcept],
                maxItems: 4,
                maxChars: 280).PromptSnippet;

        return new TroubleshootLiveContext(
            currentGameEngineFamily,
            focusConcept,
            candCount,
            snapback,
            dr0Captured,
            opcode,
            expHits,
            matchedGames,
            sharedRisk,
            topStrategy,
            activationHints,
            fewShotMemory);
    }

    void OpenTroubleshootDrawer_Click(object sender, RoutedEventArgs e)
    {
        var ctx = BuildTroubleshootLiveContext();
        string? ollamaUrl = null;
        string? modelTag = null;
        var effective = CurrentTiers().Active;
        bool prefer7B = effective == LocalAiTier.Enhanced7B;
        if (effective != LocalAiTier.ZeroModelT0)
        {
            ollamaUrl = LocalOllamaRuntime.ActiveEndpoint.ToString().TrimEnd('/');
            modelTag = LocalTrainerTranslator.ActiveModel;
        }

        var dlg = new TroubleshootDrawerWindow(
            ctx,
            prefer7B,
            ollamaUrl,
            modelTag,
            HandleTroubleshootAction,
            reply =>
            {
                var (_, msg) = RecordAssistantConfirmedExperience(
                    $"{reply.QuestionId} ({ctx.FocusConcept})",
                    $"{reply.Diagnosis} -> {reply.RecommendedAction}");
                notice = $"[{reply.QuestionId}] {msg}";
                RefreshView();
            })
        {
            Owner = this,
            CopySupport = () => CopySupportSummary(Clipboard.SetText)
        };
        dlg.ShowDialog();
    }

    void HandleTroubleshootAction(string action, TroubleshootReply reply)
    {
        switch (action)
        {
            case "open_dr0":
                ModeTabs.SelectedItem = ManualScanTab;
                notice = $"[{reply.QuestionId}] 已切到第 2 页类 CE，请选择目标地址后点击「查找谁写入了它（DR0）」。";
                RefreshView();
                break;
            case "switch_unknown_scan":
                ModeTabs.SelectedItem = ManualScanTab;
                notice = $"[{reply.QuestionId}] 已切到第 2 页类 CE，可点击「先记初值（未知数值）」并在游戏中触发变动缩窄。";
                RefreshView();
                break;
            case "open_multi_scan":
                ModeTabs.SelectedItem = ManualScanTab;
                notice = $"[{reply.QuestionId}] 已切到第 2 页类 CE，可使用多值联合查找一步缩窄关联属性。";
                RefreshView();
                break;
            case "run_disambiguation":
                ModeTabs.SelectedItem = ManualScanTab;
                DisambiguateCandidates_Click(this, new RoutedEventArgs());
                break;
            case "expand_struct_neighbors":
                ModeTabs.SelectedItem = ManualScanTab;
                notice = $"[{reply.QuestionId}] 已切到第 2 页，双击候选即可展开结构体邻域并查看本机经验与跨游戏共现高亮。";
                RefreshView();
                break;
            case "restore_all_patches":
                _ = RestoreAllCodePatchesAsync();
                notice = $"[{reply.QuestionId}] 已触发全部代码补丁无损还原。";
                RefreshView();
                break;
            case "open_standalone_export":
                OpenStandaloneExportFromCustomTable();
                break;
            case "open_save_backup":
                if (ModeTabs.Items.Count > 2) ModeTabs.SelectedIndex = 2;
                notice = $"[{reply.QuestionId}] 已切到第 3 页存档修改，请优先点击「恢复备份」保护原存档。";
                RefreshView();
                break;
            case "handoff_external_ai":
                ModeTabs.SelectedItem = AssistantModeTab;
                AiPanel.Question.Text = $"我在 TTC 遇到问题 {reply.QuestionId}：{reply.Diagnosis}\n请基于下方只读现场给出更深入的定位或安全补丁方案（严禁无守卫 NOP）：";
                notice = $"[{reply.QuestionId}] 已切到第 4 页 AI 助手，可点「一键只读探查上下文」后发送给 DeepSeek / Ollama。";
                RefreshView();
                break;
            case "switch_lock_verify":
                if (ModeTabs.Items.Count > 0) ModeTabs.SelectedIndex = 0;
                notice = $"[{reply.QuestionId}] 已回到第 1 页属性列表，请先记录前值并做单次显式应用复核。";
                RefreshView();
                break;
            case "save_experience":
                var (_, savedMsg) = RecordAssistantConfirmedExperience(reply.QuestionId, reply.Diagnosis);
                notice = $"[{reply.QuestionId}] {savedMsg}";
                RefreshView();
                break;
        }
    }
}
