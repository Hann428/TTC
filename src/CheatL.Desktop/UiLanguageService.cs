using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CheatL.Desktop;

internal sealed record UiLanguageOption(string Code, string NativeName, string EnglishName);

internal sealed record UiStrings(
    string AppName,
    string AppSubtitle,
    string TabRecommended,
    string TabManualCe,
    string TabSaveEditor,
    string TabAiAssistant,
    string TabUsageGuide,
    string TabProgressStatus,
    string BtnGameConfig,
    string BtnPractice,
    string BtnQuickPanel,
    string BtnConnect,
    string BtnRefresh,
    string ChkAllProcesses,
    string ChkForegroundHud,
    string BtnCopyProfile,
    string BtnNewExact,
    string BtnRefineExact,
    string BtnRestartScan,
    string BtnPauseUnlock,
    string BtnGroupedScan,
    string BtnBlueprintScan,
    string BtnStopScan,
    string BtnAddCustomTable,
    string BtnAddBatchTable,
    string BtnSendAutoExport,
    string BtnSendCandExport,
    string AuthorLine,
    string SupportPrompt,
    string SupportLink,
    string GuideQuickTitle,
    string GuideTrainerExportTitle,
    string GuideCePatchTitle,
    string GuideApiTitle,
    string GuideSaveTitle,
    string GuideFeedbackTitle,
    string GuideCopyDiag,
    string GuideExportDiag,
    string GuideTutorialBtn);

internal static class UiLanguageService
{
    public const string DefaultCode = "zh-CN";

    public static readonly IReadOnlyList<UiLanguageOption> Supported =
    [
        new("zh-CN", "简体中文", "Simplified Chinese"),
        new("zh-TW", "繁體中文", "Traditional Chinese"),
        new("en-US", "English", "English (US)"),
        new("ru-RU", "Русский", "Russian"),
        new("ja-JP", "日本語", "Japanese"),
        new("ko-KR", "한국어", "Korean"),
        new("es-ES", "Español", "Spanish")
    ];

    static readonly Dictionary<string, UiStrings> Catalog = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh-CN"] = new(
            AppName: "舔舔自适应修改器",
            AppSubtitle: "观察数值变化，定位游戏属性。",
            TabRecommended: "推荐修改",
            TabManualCe: "通用变化扫描（类CE）",
            TabSaveEditor: "存档修改",
            TabAiAssistant: "AI助手 / 攻略 / 文本翻译（规划中）",
            TabUsageGuide: "使用方式与说明",
            TabProgressStatus: "进度与实测",
            BtnGameConfig: "游戏配置",
            BtnPractice: "练习场",
            BtnQuickPanel: "快捷修改面板",
            BtnConnect: "连接进程",
            BtnRefresh: "刷新",
            ChkAllProcesses: "所有进程",
            ChkForegroundHud: "前台 HUD 辅助",
            BtnCopyProfile: "复制资料",
            BtnNewExact: "新建查找",
            BtnRefineExact: "按条件缩窄",
            BtnRestartScan: "重开查找",
            BtnPauseUnlock: "暂停并解锁",
            BtnGroupedScan: "多值联合查找",
            BtnBlueprintScan: "代码结构反演",
            BtnStopScan: "■ 停止扫描",
            BtnAddCustomTable: "加入修改项",
            BtnAddBatchTable: "批量加入修改项",
            BtnSendAutoExport: "送入独立修改器",
            BtnSendCandExport: "选中送入生成中心",
            AuthorLine: "作者：君莫舔（B站同）",
            SupportPrompt: "如果喜欢我的修改器，请考虑",
            SupportLink: "支持作者",
            GuideQuickTitle: "快速上手",
            GuideTrainerExportTitle: "导入和分享修改项",
            GuideCePatchTitle: "怎么找数值",
            GuideApiTitle: "怎么问 AI",
            GuideSaveTitle: "修改存档与恢复备份",
            GuideFeedbackTitle: "反馈问题",
            GuideCopyDiag: "预览并复制简版诊断",
            GuideExportDiag: "预览并导出诊断包",
            GuideTutorialBtn: "搜值教程"),

        ["zh-TW"] = new(
            AppName: "舔舔自適應修改器",
            AppSubtitle: "觀察數值變化，精準定位遊戲屬性。",
            TabRecommended: "推薦修改",
            TabManualCe: "通用變化掃描（類CE）",
            TabSaveEditor: "存檔修改",
            TabAiAssistant: "AI助手 / 攻略 / 文本翻譯（規劃中）",
            TabUsageGuide: "使用方式與說明",
            TabProgressStatus: "進度與實測",
            BtnGameConfig: "遊戲設定",
            BtnPractice: "練習場",
            BtnQuickPanel: "快捷修改面板",
            BtnConnect: "連接進程",
            BtnRefresh: "重新整理",
            ChkAllProcesses: "所有進程",
            ChkForegroundHud: "前台 HUD 輔助",
            BtnCopyProfile: "複製資料",
            BtnNewExact: "新建查找",
            BtnRefineExact: "條件縮窄",
            BtnRestartScan: "重開查找",
            BtnPauseUnlock: "暫停並解鎖",
            BtnGroupedScan: "多值聯合查找",
            BtnBlueprintScan: "代碼結構反演",
            BtnStopScan: "■ 停止掃描",
            BtnAddCustomTable: "加入修改項",
            BtnAddBatchTable: "批次加入修改項",
            BtnSendAutoExport: "送入獨立修改器",
            BtnSendCandExport: "選中送入生成中心",
            AuthorLine: "作者：君莫舔（B站同）",
            SupportPrompt: "如果喜歡我的修改器，請考慮",
            SupportLink: "支持作者",
            GuideQuickTitle: "快速上手",
            GuideTrainerExportTitle: "匯入與分享修改項",
            GuideCePatchTitle: "如何找數字",
            GuideApiTitle: "如何詢問 AI",
            GuideSaveTitle: "修改存檔與恢復備份",
            GuideFeedbackTitle: "回報問題",
            GuideCopyDiag: "預覽並複製簡版診斷",
            GuideExportDiag: "預覽並匯出診斷包",
            GuideTutorialBtn: "搜值教學"),

        ["en-US"] = new(
            AppName: "TTC Adaptive Trainer",
            AppSubtitle: "Observe live values, locate game attributes, and export standalone trainers.",
            TabRecommended: "Auto Discover",
            TabManualCe: "Memory Scanner (CE)",
            TabSaveEditor: "Save Editor",
            TabAiAssistant: "AI Assistant / Guides / Translate (Beta)",
            TabUsageGuide: "Guide & API Setup",
            TabProgressStatus: "Status & Games",
            BtnGameConfig: "Game Config",
            BtnPractice: "Sandbox",
            BtnQuickPanel: "Quick Trainer",
            BtnConnect: "Attach",
            BtnRefresh: "Refresh",
            ChkAllProcesses: "All Processes",
            ChkForegroundHud: "HUD Assist",
            BtnCopyProfile: "Copy Profile",
            BtnNewExact: "New Scan",
            BtnRefineExact: "Next Scan",
            BtnRestartScan: "Reset Scan",
            BtnPauseUnlock: "Pause & Unlock",
            BtnGroupedScan: "Grouped Scan",
            BtnBlueprintScan: "Code Blueprint",
            BtnStopScan: "■ Stop Scan",
            BtnAddCustomTable: "Add to Saved",
            BtnAddBatchTable: "Batch Add",
            BtnSendAutoExport: "Send to Export Hub",
            BtnSendCandExport: "Send Selected to Hub",
            AuthorLine: "Author: JunMoTian",
            SupportPrompt: "Enjoying TTC? Feel free to",
            SupportLink: "Support",
            GuideQuickTitle: "Quick start",
            GuideTrainerExportTitle: "Import and share changes",
            GuideCePatchTitle: "Find a value",
            GuideApiTitle: "Ask AI",
            GuideSaveTitle: "Edit and restore saves",
            GuideFeedbackTitle: "Report a problem",
            GuideCopyDiag: "Preview & Copy Summary",
            GuideExportDiag: "Preview & Export ZIP",
            GuideTutorialBtn: "Scan Tutorial"),

        ["es-ES"] = new(
            AppName: "TTC Adaptativo",
            AppSubtitle: "Observa cambios y localiza atributos.",
            TabRecommended: "Detección",
            TabManualCe: "Escáner (CE)",
            TabSaveEditor: "Partidas",
            TabAiAssistant: "IA y traducción",
            TabUsageGuide: "Guía y API",
            TabProgressStatus: "Progreso",
            BtnGameConfig: "Configuración",
            BtnPractice: "Práctica",
            BtnQuickPanel: "Panel rápido",
            BtnConnect: "Conectar",
            BtnRefresh: "Actualizar",
            ChkAllProcesses: "Todos",
            ChkForegroundHud: "Ayuda HUD",
            BtnCopyProfile: "Copiar ficha",
            BtnNewExact: "Escanear",
            BtnRefineExact: "Refinar",
            BtnRestartScan: "Reiniciar",
            BtnPauseUnlock: "Pausar y liberar",
            BtnGroupedScan: "Por grupo",
            BtnBlueprintScan: "Estructura",
            BtnStopScan: "■ Detener",
            BtnAddCustomTable: "Añadir a ajustes",
            BtnAddBatchTable: "Añadir lote",
            BtnSendAutoExport: "Al generador",
            BtnSendCandExport: "Enviar selección",
            AuthorLine: "Autor: JunMoTian",
            SupportPrompt: "¿Te gusta TTC? Puedes",
            SupportLink: "colaborar",
            GuideQuickTitle: "Inicio rápido",
            GuideTrainerExportTitle: "Importar y compartir cambios",
            GuideCePatchTitle: "Buscar un valor",
            GuideApiTitle: "Preguntar a la IA",
            GuideSaveTitle: "Editar y restaurar partidas",
            GuideFeedbackTitle: "Informar de un problema",
            GuideCopyDiag: "Revisar y copiar",
            GuideExportDiag: "Revisar y exportar ZIP",
            GuideTutorialBtn: "Guía de búsqueda"),

        ["ru-RU"] = new(
            AppName: "Адаптивный трейнер TTC",
            AppSubtitle: "Поиск параметров, правка и экспорт трейнеров",
            TabRecommended: "Автопоиск",
            TabManualCe: "Сканер памяти (CE)",
            TabSaveEditor: "Редактор сохранений",
            TabAiAssistant: "ИИ-помощник / Гайды / Перевод",
            TabUsageGuide: "Справка и API",
            TabProgressStatus: "Прогресс",
            BtnGameConfig: "Настройки игры",
            BtnPractice: "Песочница",
            BtnQuickPanel: "Быстрая панель",
            BtnConnect: "Подключить",
            BtnRefresh: "Обновить",
            ChkAllProcesses: "Все процессы",
            ChkForegroundHud: "HUD-помощь",
            BtnCopyProfile: "Копировать профиль",
            BtnNewExact: "Новый поиск",
            BtnRefineExact: "Отсеять",
            BtnRestartScan: "Сброс",
            BtnPauseUnlock: "Пауза / Сброс",
            BtnGroupedScan: "Групповой поиск",
            BtnBlueprintScan: "Анализ структур",
            BtnStopScan: "■ Стоп",
            BtnAddCustomTable: "В мои правки",
            BtnAddBatchTable: "Добавить выбранные",
            BtnSendAutoExport: "В центр экспорта",
            BtnSendCandExport: "Выбранные в экспорт",
            AuthorLine: "Автор: JunMoTian",
            SupportPrompt: "Нравится TTC? Вы можете",
            SupportLink: "Поддержать",
            GuideQuickTitle: "Быстрый старт",
            GuideTrainerExportTitle: "Импорт и обмен",
            GuideCePatchTitle: "Как найти число",
            GuideApiTitle: "Как спросить ИИ",
            GuideSaveTitle: "Изменение и восстановление",
            GuideFeedbackTitle: "Сообщить о проблеме",
            GuideCopyDiag: "Копировать сводку",
            GuideExportDiag: "Экспорт ZIP",
            GuideTutorialBtn: "Обучение поиску"),

        ["ja-JP"] = new(
            AppName: "TTC アダプティブトレーナー",
            AppSubtitle: "数値変化を観察し、ゲーム属性の特定から独立トレーナー出力まで対応。",
            TabRecommended: "自動検出",
            TabManualCe: "汎用スキャン (CE)",
            TabSaveEditor: "セーブ編集",
            TabAiAssistant: "AIアシスタント / 攻略 / 翻訳（開発中）",
            TabUsageGuide: "使い方とAPI設定",
            TabProgressStatus: "進捗と検証",
            BtnGameConfig: "ゲーム設定",
            BtnPractice: "練習場",
            BtnQuickPanel: "クイックパネル",
            BtnConnect: "プロセス接続",
            BtnRefresh: "更新",
            ChkAllProcesses: "全プロセス",
            ChkForegroundHud: "HUD 補助",
            BtnCopyProfile: "情報をコピー",
            BtnNewExact: "新規スキャン",
            BtnRefineExact: "絞り込み",
            BtnRestartScan: "やり直し",
            BtnPauseUnlock: "一時停止・解除",
            BtnGroupedScan: "複合スキャン",
            BtnBlueprintScan: "構造解析",
            BtnStopScan: "■ 停止",
            BtnAddCustomTable: "変更リストに追加",
            BtnAddBatchTable: "一括追加",
            BtnSendAutoExport: "生成ハブへ送る",
            BtnSendCandExport: "選択項目を生成ハブへ",
            AuthorLine: "作者：君莫舔",
            SupportPrompt: "このトレーナーが気に入ったら",
            SupportLink: "作者を支援",
            GuideQuickTitle: "クイックスタート",
            GuideTrainerExportTitle: "設定の読み込みと共有",
            GuideCePatchTitle: "数値の探し方",
            GuideApiTitle: "AI に質問する",
            GuideSaveTitle: "セーブの編集と復元",
            GuideFeedbackTitle: "問題を報告",
            GuideCopyDiag: "診断サマリーをコピー",
            GuideExportDiag: "診断ZIPを出力",
            GuideTutorialBtn: "スキャン手順"),

        ["ko-KR"] = new(
            AppName: "TTC 어댑티브 트레이너",
            AppSubtitle: "실시간 값 변화를 분석하여 게임 속성을 찾고 독립 트레이너로 내보냅니다.",
            TabRecommended: "자동 인식",
            TabManualCe: "메모리 스캔 (CE)",
            TabSaveEditor: "세이브 편집",
            TabAiAssistant: "AI 도우미 / 공략 / 번역 (개발 중)",
            TabUsageGuide: "사용법 및 API 설정",
            TabProgressStatus: "진행 및 검증",
            BtnGameConfig: "게임 설정",
            BtnPractice: "연습장",
            BtnQuickPanel: "빠른 수정 패널",
            BtnConnect: "프로세스 연결",
            BtnRefresh: "새로고침",
            ChkAllProcesses: "모든 프로세스",
            ChkForegroundHud: "HUD 보조",
            BtnCopyProfile: "정보 복사",
            BtnNewExact: "새 검색",
            BtnRefineExact: "조건 좁히기",
            BtnRestartScan: "다시 검색",
            BtnPauseUnlock: "일시정지/해제",
            BtnGroupedScan: "다중 값 검색",
            BtnBlueprintScan: "코드 구조 분석",
            BtnStopScan: "■ 스캔 중지",
            BtnAddCustomTable: "수정 목록에 추가",
            BtnAddBatchTable: "일괄 추가",
            BtnSendAutoExport: "생성 허브로 보내기",
            BtnSendCandExport: "선택 항목 허브로",
            AuthorLine: "제작: JunMoTian",
            SupportPrompt: "트레이너가 마음에 드신다면",
            SupportLink: "제작자 후원",
            GuideQuickTitle: "빠른 시작",
            GuideTrainerExportTitle: "항목 가져오기와 공유",
            GuideCePatchTitle: "값 찾기",
            GuideApiTitle: "AI에게 질문하기",
            GuideSaveTitle: "저장 파일 편집과 복원",
            GuideFeedbackTitle: "문제 신고",
            GuideCopyDiag: "진단 요약 복사",
            GuideExportDiag: "진단 ZIP 내보내기",
            GuideTutorialBtn: "스캔 튜토리얼")
    };

    public static string SettingsFilePath =>
        Path.Combine(CheatL.Assistant.UserDataPaths.Root, "ui-language.txt");

    static string BundledDefaultLanguagePath => Path.Combine(AppContext.BaseDirectory, "language.txt");

    public static string NormalizeCode(string? raw) =>
        TryNormalizeCode(raw, out string code) ? code : DefaultCode;

    // Distinguish an unavailable language from an explicit choice of Simplified Chinese.
    public static bool TryNormalizeCode(string? raw, out string code)
    {
        code = DefaultCode;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string tag = raw.Trim().Replace('_', '-');
        bool Matches(string prefix) => tag.Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || tag.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase);
        if (Matches("zh-TW") || Matches("zh-HK") || Matches("zh-Hant")) code = "zh-TW";
        else
        {
            var match = Supported.FirstOrDefault(o => Matches(o.Code.Split('-')[0]));
            if (match == null) return false;
            code = match.Code;
        }
        return true;
    }

    public static (string Code, bool NeedsFirstRunChoice) LoadSavedOrDefault(string[] cliArgs,
        string? settingsPath = null, string? bundledPath = null)
    {
        settingsPath ??= SettingsFilePath;
        bundledPath ??= BundledDefaultLanguagePath;
        foreach (string arg in cliArgs)
        {
            if (arg.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase)
                && TryNormalizeCode(arg[7..], out var selected))
                return (selected, false);
        }
        if (cliArgs.Any(a => a.EndsWith("-smoke", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            return (DefaultCode, false);
        }

        try
        {
            if (PreferenceText.Read(settingsPath, "Language") is { } saved)
            {
                if (TryNormalizeCode(saved, out var savedCode)) return (savedCode, false);
                if (saved.Length != 0) return (DefaultCode, true);
            }
            if (File.Exists(bundledPath))
            {
                string bundled = File.ReadAllText(bundledPath).Trim();
                if (TryNormalizeCode(bundled, out var c))
                {
                    SaveCode(c, settingsPath);
                    return (c, false);
                }
            }
        }
        catch { }

        return (DefaultCode, true);
    }

    public static void SaveCode(string code, string? settingsPath = null)
    {
        try
        {
            if (!TryNormalizeCode(code, out var normalized)) return;
            settingsPath ??= SettingsFilePath;
            PreferenceText.Save(settingsPath, normalized);
        }
        catch { }
    }

    public static UiStrings Get(string code) =>
        Catalog.TryGetValue(NormalizeCode(code), out var s) ? s : Catalog[DefaultCode];

    public static string? ShowFirstRunLanguageDialog(Window owner)
    {
        var dlg = CreateFirstRunLanguageDialog(owner, out var languages);
        return dlg.ShowDialog() == true && languages.SelectedItem is ListBoxItem { Tag: string chosen } ? chosen : DefaultCode;
    }

    internal static Window CreateFirstRunLanguageDialog(Window owner, out ListBox languages)
    {
        var dlg = new Window
        {
            Title = "TTC · 选择语言 / Choose Language / Выберите язык",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)owner.FindResource("ThemeCanvas"),
            Foreground = (Brush)owner.FindResource("ThemeText"),
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };

        var root = new StackPanel { Margin = new Thickness(20) };
        var heading = new TextBlock
        {
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)owner.FindResource("ThemeText")
        };
        root.Children.Add(heading);
        var startHint = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)owner.FindResource("ThemeMuted"),
            Margin = new Thickness(0, 6, 0, 14)
        };
        root.Children.Add(startHint);

        var list = new ListBox
        {
            MaxHeight = 245,
            Background = (Brush)owner.FindResource("ThemeSurface"),
            Foreground = (Brush)owner.FindResource("ThemeText"),
            BorderBrush = (Brush)owner.FindResource("ThemeLine"),
            BorderThickness = new Thickness(1)
        };
        foreach (var opt in Supported)
            list.Items.Add(new ListBoxItem { Content = $"{opt.NativeName}   ({opt.EnglishName})", Tag = opt.Code, Padding = new Thickness(8, 5, 8, 5) });
        root.Children.Add(list);

        var okBtn = new Button
        {
            Content = "确定 / Confirm / Подтвердить",
            Margin = new Thickness(0, 14, 0, 0),
            Padding = new Thickness(16, 7, 16, 7),
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = (Brush)owner.FindResource("ThemeAccentFill"),
            Foreground = (Brush)owner.FindResource("ThemeAccentOn"),
            BorderThickness = new Thickness(0),
            FontWeight = FontWeights.SemiBold
        };
        // The implicit TextBlock style otherwise overrides the inherited accent foreground.
        okBtn.ContentTemplate = (DataTemplate)owner.FindResource("FirstRunConfirmCaption");
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is ListBoxItem { Tag: string code })
            {
                var strings = PanelLanguage.Current.Catalog(code);
                heading.Text = "TTC · " + strings["Main.LanguageAuto"];
                startHint.Text = strings["Main.SelectProcess"];
                System.Windows.Automation.AutomationProperties.SetName(list, strings["Main.LanguageAuto"]);
                okBtn.Content = strings["Locale.Confirm"];
            }
        };
        list.SelectedIndex = 0;
        okBtn.IsDefault = true;
        okBtn.Click += (_, _) => dlg.DialogResult = true;
        root.Children.Add(okBtn);
        dlg.Content = root;
        languages = list;
        return dlg;
    }
}
