using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using CheatL.Assistant;
using CheatL.Core;
using Microsoft.Win32;

namespace CheatL.Desktop;

public partial class AssistantPanel
{
    string activeWebTaskId = "";
    string? webExtractedJson;
    WebAiPromptPackage? lastWebPromptPackage;
    string recentProviderPresetId = "";
    string recentWebSiteId = "";

    internal Func<string, bool> SetClipboardText { get; set; } = text =>
    {
        Clipboard.SetText(text);
        return true;
    };

    internal Func<string?> GetClipboardText { get; set; } = () =>
        Clipboard.ContainsText() ? Clipboard.GetText() : null;

    internal Func<string, string?> PickWebPromptExportPath { get; set; } = defaultName =>
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出完整网页 AI 提问文本",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            FileName = defaultName,
            OverwritePrompt = true
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    };

    void InitializeProviderPresetsAndWebCompanion()
    {
        RefreshSmartOrderingForCurrentLocale();
        UpdateWebAiCustomUrlVisibility();
    }

    void RefreshSmartOrderingForCurrentLocale()
    {
        if (ProviderPresetCombo == null || WebAiSiteCombo == null) return;
        string locale = PanelLanguage.Current.Code;
        string? keepProviderId = (ProviderPresetCombo.SelectedItem as AiProviderPreset)?.Id;
        string? keepSiteId = (WebAiSiteCombo.SelectedItem as WebAiSite)?.Id;

        var providers = AiProviderPresets.ForLocale(locale, recentProviderPresetId);
        var sites = WebAiCompanion.SitesForLocale(locale, recentWebSiteId);

        bool prevLoading = loading;
        loading = true;
        try
        {
            ProviderPresetCombo.ItemsSource = providers;
            ProviderPresetCombo.SelectedItem = (keepProviderId != null ? providers.FirstOrDefault(p => p.Id == keepProviderId) : null) ?? providers[0];

            WebAiSiteCombo.ItemsSource = sites;
            WebAiSiteCombo.SelectedItem = (keepSiteId != null ? sites.FirstOrDefault(s => s.Id == keepSiteId) : null) ?? sites[0];
        }
        finally
        {
            loading = prevLoading;
        }
    }

    void LoadWebCompanionPreference()
    {
        if (store == null) return;
        var (siteId, customUrl, recentProvider) = store.LoadAssistantQuickPreferences();
        recentWebSiteId = siteId;
        recentProviderPresetId = recentProvider;
        loading = true;
        try
        {
            RefreshSmartOrderingForCurrentLocale();
            if (siteId.Length > 0 && WebAiSiteCombo.ItemsSource is IEnumerable<WebAiSite> sites)
                WebAiSiteCombo.SelectedItem = sites.FirstOrDefault(s => s.Id == siteId) ?? sites.First();
            if (recentProvider.Length > 0 && ProviderPresetCombo.ItemsSource is IEnumerable<AiProviderPreset> providers)
                ProviderPresetCombo.SelectedItem = providers.FirstOrDefault(p => p.Id == recentProvider) ?? providers.First();
            WebAiCustomUrl.Text = customUrl;
            UpdateWebAiCustomUrlVisibility();
        }
        finally
        {
            loading = false;
        }
    }

    void ResetWebCompanionTask()
    {
        activeWebTaskId = "";
        webExtractedJson = null;
        lastWebPromptPackage = null;
        if (ExportWebPromptButton != null) ExportWebPromptButton.Visibility = Visibility.Collapsed;
        if (WebCompanionNotice != null)
        {
            WebCompanionNotice.Visibility = Visibility.Collapsed;
            PanelLanguage.Bind(WebCompanionNotice, TextBlock.TextProperty, "Assistant.WebCompanionHint");
        }
    }

    void UpdateWebAiCustomUrlVisibility()
    {
        if (WebAiCustomUrl == null || WebAiSiteCombo == null) return;
        bool isCustom = WebAiSiteCombo.SelectedItem is WebAiSite { IsCustom: true };
        WebAiCustomUrl.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
    }

    void WebAiSite_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || loading) return;
        UpdateWebAiCustomUrlVisibility();
        if (WebAiSiteCombo.SelectedItem is WebAiSite site)
        {
            recentWebSiteId = site.Id;
            store?.SaveWebCompanionPreference(site.Id, WebAiCustomUrl.Text);
        }
    }

    void ApplyProviderPreset_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null || modelsCancellation != null || toolActionBusy) return;
        if (ProviderPresetCombo.SelectedItem is not AiProviderPreset preset) return;

        // Detach from any active saved profile before populating so saved profiles on disk stay untouched.
        activeProfileId = null;
        RefreshProfiles(null);
        recentProviderPresetId = preset.Id;
        store?.SaveWebCompanionPreference(recentWebSiteId, null, preset.Id);
        RefreshSmartOrderingForCurrentLocale();
        ApplyConnection(AiProviderPresets.CreateConnection(preset), preset.DisplayName);
        if (preset.SuggestedModels.Count > 0)
        {
            bool prevLoading = loading;
            loading = true;
            try
            {
                Model.ItemsSource = preset.SuggestedModels;
                Model.Text = preset.DefaultModel;
            }
            finally { loading = prevLoading; }
        }
        string regionTag = string.IsNullOrWhiteSpace(preset.RegionNote) ? "" : $" · {preset.RegionNote}";
        string modelTip = preset.SuggestedModels.Count > 1
            ? $"（下拉已预置高性价比/强推理模型：{string.Join(" / ", preset.SuggestedModels)}）"
            : $"（{preset.DefaultModel}）";
        AiStatus.Text = preset.RequiresKey
            ? $"已填入 {preset.DisplayName}{regionTag} {modelTip}；已保存配置未改动。粘贴 API Key 后可点「测试连接」或「保存当前配置」。"
            : $"已填入 {preset.DisplayName}{regionTag} {modelTip}；已保存配置未改动。可点「测试连接」或「获取模型」。";
    }

    void CopyAndOpenWebAi_Click(object sender, RoutedEventArgs e) => RunWebCompanionCopy(openBrowser: true);

    void CopyWebPromptOnly_Click(object sender, RoutedEventArgs e) => RunWebCompanionCopy(openBrowser: false);

    internal void RunWebCompanionCopy(bool openBrowser)
    {
        if (cancellation != null || modelsCancellation != null || toolActionBusy || !ObserveCandidateEvidence()) return;
        RefreshPreview();

        AiDraft draft;
        try
        {
            draft = Draft();
        }
        catch (ArgumentException ex)
        {
            AiStatus.Text = SetupError(ex);
            return;
        }

        if (referenceToken.Length > 0 && referenceToken != targetToken)
        {
            AiStatus.Text = "参考属于旧目标，请重新带入。";
            return;
        }

        var selectedSite = WebAiSiteCombo.SelectedItem as WebAiSite ?? WebAiCompanion.Sites[0];
        Uri? siteUri = null;
        if (openBrowser)
        {
            try
            {
                siteUri = WebAiCompanion.ResolveSiteUri(selectedSite.Id, WebAiCustomUrl.Text);
            }
            catch (ArgumentException ex)
            {
                AiStatus.Text = ex.Message;
                return;
            }
        }

        var package = WebAiCompanion.BuildPrompt(
            draft,
            structuredJson: TtcTable || advisoryDraft != null,
            activeSecret: Key.Password);

        try
        {
            if (!SetClipboardText(package.PromptText))
                throw new InvalidOperationException();
        }
        catch (Exception)
        {
            AiStatus.Text = "剪贴板暂不可用，未能复制提问；请稍后重试。";
            return;
        }

        activeWebTaskId = package.TaskId;
        lastWebPromptPackage = package;
        ExportWebPromptButton.Visibility = package.ContextTrimmed ? Visibility.Visible : Visibility.Collapsed;
        store?.SaveWebCompanionPreference(selectedSite.Id, WebAiCustomUrl.Text);

        string redactNote = package.RedactedCount > 0
            ? $"已自动脱敏 {package.RedactedCount} 处本机路径/密钥"
            : "已做基础路径与密钥脱敏检查";
        string trimNote = package.ContextTrimmed
            ? "；上下文较长已按网页上限裁剪，可点「导出完整上下文」作为附件上传"
            : "";

        WebCompanionNotice.Visibility = Visibility.Visible;
        WebCompanionNotice.Text =
            $"当前任务编号 TTC-TASK: {package.TaskId} · {redactNote}{trimNote}。消费级网页对话可能被服务商用于改进模型，发送前可自行核对。";

        if (openBrowser && siteUri != null)
        {
            try
            {
                OpenLink(siteUri);
                TargetNotice.Text = $"已复制提问 · 任务 {package.TaskId}";
                AiStatus.Text = $"已复制完整提问并在默认浏览器打开 {selectedSite.DisplayName}（任务 {package.TaskId}）。请直接 Ctrl+V 发送，拿到回复后点「从剪贴板导入回复」。";
            }
            catch (Exception)
            {
                TargetNotice.Text = $"已复制提问 · 任务 {package.TaskId}";
                AiStatus.Text = $"提问已复制到剪贴板（任务 {package.TaskId}），但未能自动打开默认浏览器；请手动切换到 {selectedSite.DisplayName} 粘贴发送。";
            }
        }
        else
        {
            TargetNotice.Text = $"已复制提问 · 任务 {package.TaskId}";
            AiStatus.Text = $"已复制完整提问到剪贴板（任务 {package.TaskId}）。请粘贴到你已登录的 AI 网页发送，拿到回复后点「从剪贴板导入回复」。";
        }
    }

    void ExportWebPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (lastWebPromptPackage == null)
        {
            AiStatus.Text = "请先点击「复制提问并打开网页」或「仅复制提问」生成本轮内容。";
            return;
        }
        string defaultName = $"ttc-web-prompt-{lastWebPromptPackage.TaskId}.txt";
        string? path = PickWebPromptExportPath(defaultName);
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            File.WriteAllText(path, lastWebPromptPackage.FullRedactedExportText, new UTF8Encoding(false));
            AiStatus.Text = $"已导出完整脱敏上下文到 {Path.GetFileName(path)}，可在网页 AI 中作为附件上传。";
        }
        catch (Exception)
        {
            AiStatus.Text = "导出文本文件失败，请检查目标目录写权限。";
        }
    }

    void ImportClipboardReply_Click(object sender, RoutedEventArgs e) => ImportReplyFromClipboard();

    internal void ImportReplyFromClipboard()
    {
        if (cancellation != null || modelsCancellation != null || toolActionBusy) return;

        string? raw;
        try
        {
            raw = GetClipboardText();
        }
        catch (Exception)
        {
            AiStatus.Text = "剪贴板暂不可用，请重新复制网页 AI 回复后再试。";
            return;
        }

        ClearPendingToolState();
        SearchSources.ItemsSource = null;
        replyIncomplete = false;

        var parsed = WebAiCompanion.ParseReply(raw, activeWebTaskId, expectJson: TtcTable);
        webExtractedJson = parsed.ExtractedJson;
        Answer.Text = parsed.DisplayText;

        var selectedSite = WebAiSiteCombo.SelectedItem as WebAiSite ?? WebAiCompanion.Sites[0];
        string taskReceipt = parsed.TaskIdMatched
            ? $"任务编号 TTC-TASK: {activeWebTaskId} 已匹配"
            : parsed.TaskIdMismatchWarning
                ? $"警告：检测到回复编号 TTC-TASK: {parsed.DetectedTaskId}，与当前任务 {activeWebTaskId} 不一致"
                : activeWebTaskId.Length > 0
                    ? $"回复未附带任务编号（当前任务 {activeWebTaskId}）"
                    : "未绑定任务编号";

        ModelReceipt.Text = $"来源：免 Key 网页版 AI 伴侣（{selectedSite.DisplayName}）· {taskReceipt}\n尚未执行任何游戏修改，请核对回复内容后再操作。";
        ModelReceipt.Visibility = Visibility.Visible;

        RefreshTtcImportState(out string? ttcError);

        if (!parsed.Success)
        {
            TargetNotice.Text = "剪贴板导入需核对原文";
            AiStatus.Text = parsed.ErrorReason;
            return;
        }

        string mismatchPrefix = parsed.TaskIdMismatchWarning
            ? $"注意：回复编号（{parsed.DetectedTaskId}）与本轮任务（{activeWebTaskId}）不一致，请确认未贴错历史回复。"
            : "";

        if (parsedTtcPack != null)
        {
            TargetNotice.Text = $"已从剪贴板解析修改表（{parsedTtcPack.Entries.Count} 项）";
            AiStatus.Text = $"{mismatchPrefix}{parsed.MethodNote}：已通过格式校验（共 {parsedTtcPack.Entries.Count} 项），请点击「预览并导入文件版修改器」核对后再导入。";
        }
        else if (TtcTable)
        {
            TargetNotice.Text = "剪贴板 JSON 未通过表包校验";
            AiStatus.Text = $"{mismatchPrefix}{parsed.MethodNote}，但未通过 TTC 表包校验（{ttcError}）；已保留内容供核对。";
        }
        else
        {
            TargetNotice.Text = "已导入网页 AI 回复";
            AiStatus.Text = $"{mismatchPrefix}{parsed.MethodNote} · 尚未执行游戏修改，结论仍需核对。";
        }
    }
}
