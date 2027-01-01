using System.Windows;
using System.Windows.Controls;

namespace CheatL.Desktop;

public partial class MainWindow
{
    string currentLanguageCode = UiLanguageService.DefaultCode;
    bool suppressLanguagePickerEvent;
    string languageSettingsPath = UiLanguageService.SettingsFilePath;

    void InitializeLanguagePicker(string code)
    {
        currentLanguageCode = code;

        suppressLanguagePickerEvent = true;
        try
        {
            LanguagePicker.Items.Clear();
            int selectedIdx = 0;
            for (int i = 0; i < UiLanguageService.Supported.Count; i++)
            {
                var opt = UiLanguageService.Supported[i];
                LanguagePicker.Items.Add(new ComboBoxItem { Content = opt.NativeName, Tag = opt.Code });
                if (opt.Code.Equals(currentLanguageCode, StringComparison.OrdinalIgnoreCase))
                    selectedIdx = i;
            }
            LanguagePicker.SelectedIndex = selectedIdx;
        }
        finally
        {
            suppressLanguagePickerEvent = false;
        }

        ApplyUiLanguage(currentLanguageCode);
    }

    void MaybePromptFirstRunLanguage(bool isAutomatedMode)
    {
        if (isAutomatedMode) return;
        var (_, needsPrompt) = UiLanguageService.LoadSavedOrDefault(Environment.GetCommandLineArgs());
        if (!needsPrompt) return;

        string? picked = UiLanguageService.ShowFirstRunLanguageDialog(this);
        string code = UiLanguageService.NormalizeCode(picked);
        UiLanguageService.SaveCode(code, languageSettingsPath);
        SelectLanguageInPicker(code);
        ApplyUiLanguage(code);
    }

    void SelectLanguageInPicker(string code)
    {
        suppressLanguagePickerEvent = true;
        try
        {
            for (int i = 0; i < LanguagePicker.Items.Count; i++)
            {
                if (LanguagePicker.Items[i] is ComboBoxItem { Tag: string c } && c.Equals(code, StringComparison.OrdinalIgnoreCase))
                {
                    LanguagePicker.SelectedIndex = i;
                    break;
                }
            }
        }
        finally
        {
            suppressLanguagePickerEvent = false;
        }
    }

    void LanguagePicker_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (suppressLanguagePickerEvent) return;
        if (LanguagePicker.SelectedItem is not ComboBoxItem { Tag: string code }) return;
        string normalized = UiLanguageService.NormalizeCode(code);
        if (normalized.Equals(currentLanguageCode, StringComparison.OrdinalIgnoreCase)) return;
        currentLanguageCode = normalized;
        UiLanguageService.SaveCode(normalized, languageSettingsPath);
        ApplyUiLanguage(normalized);
    }

    void ApplyUiLanguage(string code)
    {
        currentLanguageCode = UiLanguageService.NormalizeCode(code);
        PanelLanguage.Current.Select(currentLanguageCode);
        UpdateTableGroupOptions();
        var s = UiLanguageService.Get(currentLanguageCode);

        // Main tabs
        if (ModeTabs.Items.Count >= 6)
        {
            if (ModeTabs.Items[0] is TabItem t0) t0.Header = s.TabRecommended;
            ManualScanTab.Header = s.TabManualCe;
            SaveModeTab.Header = s.TabSaveEditor;
            AssistantModeTab.Header = s.TabAiAssistant;
            UsageGuideTab.Header = s.TabUsageGuide;
            ProgressStatusTab.Header = s.TabProgressStatus;
        }
        RefreshUpdateBannerLanguage();

        // Top-left title & subtitle
        if (currentLanguageCode == "zh-CN")
        {
            ProductTitleRunLeft.Text = "舔舔";
            AdaptiveTitle.Text = "自适应";
            ProductTitleRunRight.Text = "修改器";
        }
        else if (currentLanguageCode == "zh-TW")
        {
            ProductTitleRunLeft.Text = "舔舔";
            AdaptiveTitle.Text = "自適應";
            ProductTitleRunRight.Text = "修改器";
        }
        else
        {
            ProductTitleRunLeft.Text = s.AppName;
            AdaptiveTitle.Text = "";
            ProductTitleRunRight.Text = "";
        }
        ProductSubtitleText.Text = s.AppSubtitle;

        // Top-right & process bar controls
        BtnTrainerQuick.Content = s.BtnQuickPanel;
        AuthorCreditText.Text = s.AuthorLine;
        SupportPromptRun.Text = s.SupportPrompt;
        SupportLinkRun.Text = s.SupportLink;

        BtnConnectProcess.Content = s.BtnConnect;
        BtnRefreshProcesses.Content = s.BtnRefresh;
        AllProcesses.Content = s.ChkAllProcesses;
        UseForegroundHud.Content = s.ChkForegroundHud;
        BtnCopyProfile.Content = s.BtnCopyProfile;

        // Page 1 & Page 2 core action buttons
        AddEngineToCustomTable.Content = s.BtnAddCustomTable;
        SendAutoToExportButton.Content = s.BtnSendAutoExport;
        BtnNewExactScan.Content = s.BtnNewExact;
        BtnRefineExactScan.Content = s.BtnRefineExact;
        BtnRestartScan.Content = s.BtnRestartScan;
        BtnPauseUnlock.Content = s.BtnPauseUnlock;
        GroupedScanButton.Content = s.BtnGroupedScan;
        BlueprintScanButton.Content = s.BtnBlueprintScan;
        StopScanButton.Content = s.BtnStopScan;
        AddNumericSingle.Content = s.BtnAddCustomTable;
        AddNumericBatch.Content = s.BtnAddBatchTable;
        SendCandidatesToExportButton.Content = s.BtnSendCandExport;
    }
}
