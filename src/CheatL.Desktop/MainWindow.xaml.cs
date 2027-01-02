using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CheatL.Core;
using Microsoft.Win32;

namespace CheatL.Desktop;

public partial class MainWindow : Window
{
    sealed record ProcessChoice(int Id, string Label, BitmapSource? Icon = null);
    Scanner? scanner;
    (IMemorySource Source, string Engine)? connectionInspection;
    Scanner? fieldNameHintConnection;
    (int Pid, long Ticks)? fieldNameHintIdentity;
    (string Engine, TrainerGameplay Gameplay, string Description, EngineFieldNameHint[] Hints)? fieldNameHintSource;
    EngineFieldNameHint[] quickFieldNameHints = [];
    PracticeWindow? practice;
    IReadOnlyList<MemoryRegion>? scope;
    long offset;
    bool busy, closing, closeReady, refreshing;
    string? selectedId;
    string? chosenTypeId;
    string notice = "";
    DateTime noticeUntil;
    string? diagnosticStatus;
    readonly string? applicationBuildId;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    bool editingInput;
    void TrackEditorFocus(object sender, ProcessInputEventArgs e)
    {
        if (e.StagingItem.Input is not KeyboardFocusChangedEventArgs f ||
            (f.RoutedEvent != Keyboard.GotKeyboardFocusEvent && f.RoutedEvent != Keyboard.LostKeyboardFocusEvent))
            return;
        bool editing = ShortcutFocus.IsEditor(Keyboard.FocusedElement);
        if (editingInput == editing) return;
        editingInput = editing;
        // A registered system chord consumes input before WPF can handle a PreviewKeyDown.
        trainer?.SetEditingFocus(editing);
        TranslationPanel.SetEditingFocus(editing);
    }

    public static string ProductVersion => typeof(MainWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(MainWindow).Assembly.GetName().Version!.ToString(3);

    internal static string FormatBuildLabel(string version, string? buildTag, string? buildId)
    {
        var release = version.Split("-dev.", 2, StringSplitOptions.None);
        string tag = string.IsNullOrWhiteSpace(buildTag) ? "" : $" [{buildTag.Trim()}]";
        if (release.Length == 2)
            return $"开发版 · 构建 {release[1].Split('.')[0]}{tag}";
        if (tag.Length > 0)
            return $"{version}{tag}";
        return buildId is { Length: >= 8 } ? $"{version} · {buildId[..8]}" : version;
    }

    public MainWindow()
    {
        var (code, _) = UiLanguageService.LoadSavedOrDefault(Environment.GetCommandLineArgs());
        PanelLanguage.Current.Select(code);
        InitializeComponent();
        InputManager.Current.PostProcessInput += TrackEditorFocus;
        Closed += (_, _) => InputManager.Current.PostProcessInput -= TrackEditorFocus;
        InitializeCustomTable();
        InitializeSaveEditor();
        InitializeDiagnosticSharing();
        InitializeLanguagePicker(code);
        string? experiencePath = null;
        ConfigureExperienceStorePath(ref experiencePath);
        localExperienceStore = new(experiencePath);
        InitializeDecisionLayer();
        var assembly = typeof(MainWindow).Assembly;
        string version = ProductVersion;
        var release = version.Split("-dev.", 2, StringSplitOptions.None);
        applicationBuildId = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "CheatLBuildId")?.Value;
        string? buildTag = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "CheatLBuildTag")?.Value?.Trim();
        BuildLabel.Text = FormatBuildLabel(version, buildTag, applicationBuildId);
        Title = release.Length == 2 ? $"TTC · {release[0]} {BuildLabel.Text}" : $"TTC · {BuildLabel.Text}";
        if (!string.IsNullOrEmpty(buildTag) && !string.IsNullOrEmpty(applicationBuildId))
            BuildLabel.ToolTip = $"{buildTag} · {applicationBuildId}";
        else if (!string.IsNullOrEmpty(applicationBuildId))
            BuildLabel.ToolTip = applicationBuildId;
        else if (!string.IsNullOrEmpty(buildTag))
            BuildLabel.ToolTip = buildTag;
        WindowViewport.Attach(this);
        ModeTabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, ModeTabs)) RefreshVisibleMainView();
        };
        StateChanged += (_, _) => RefreshVisibleMainView();
        IsVisibleChanged += (_, _) => RefreshVisibleMainView();
        timer.Tick += (_, _) => { RefreshView(); RefreshResidentStatus(); };
        timer.Start();
        Loaded += async (_, _) =>
        {
            var args = Environment.GetCommandLineArgs();
            Func<Task>? selfTest = null;
            ConfigureSelfTests(ref selfTest);
            bool offline = selfTest != null;
            InitializeAssistant(offline);
            InitializeFirstRunUxPrefs(offline);
            if (offline)
                trainerOffline = true;
            else
            {
                _ = RefreshLocalAiOnStartupAsync();
                _ = CheckForUpdateSilentlyAsync();
                await Guard(RefreshProcesses);
            }
            if (selfTest != null)
            {
                await selfTest();
                return;
            }
            if (args.Length >= 4 && args[1] == "--engine-smoke")
            {
                try
                {
                    await EngineSmokeTest(int.Parse(args[2]), args[3]);
                }
                catch (Exception ex) { File.WriteAllText(args[3] + ".error.txt", ex.ToString()); Environment.ExitCode = 1; }
                Close();
                return;
            }
            if (args.Length >= 3 && args[1] == "--connect-game")
            {
                await Guard(() => ConnectProcess(int.Parse(args[2])));
            }
            if (args.Length >= 4 && args[1] == "--find")
            {
                await Guard(async () =>
                {
                    var source = new NativeMemorySource(int.Parse(args[2]));
                    string detected;
                    try
                    {
                        await Release();
                        detected = await Task.Run(() => InspectEngine(source));
                        if (closing) { source.Dispose(); return; }
                        AttachInspectedConnection(source, detected);
                    }
                    catch
                    {
                        source.Dispose();
                        throw;
                    }
                    Processes.SelectedItem = (Processes.ItemsSource as IEnumerable<ProcessChoice>)?.FirstOrDefault(p => p.Id == source.ProcessId);
                    FilterValue.Text = args[3];
                    if (args.Length >= 5)
                        diagnosticStatus = args[4];
                    await StartNumericExact(args[3]);
                });
            }
            if (args.Length >= 3 && args[1] == "--render-preview")
            {
                await Task.Delay(400);
                UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(this);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(args[2]))
                    encoder.Save(stream);
                Close();
                return;
            }
            bool hasAutomationArgs = args.Skip(1).Any(a =>
                !a.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase));
            MaybePromptFirstRunLanguage(offline || hasAutomationArgs);
        };
        Closing += OnClosing;
    }
    async Task RefreshLocalAiOnStartupAsync()
    {
        try
        {
            await RefreshLocalAiInventoryAsync();
        }
        catch { /* loop-back probe failures map to Offline cleanly */ }
    }
    partial void ConfigureExperienceStorePath(ref string? path);
    partial void ConfigureSelfTests(ref Func<Task>? selfTest);

    async Task Guard(Func<Task> action)
    {
        if (busy || closing || handlingProcessExit)
            return;
        busy = true;
        try
        {
            await action();
        }
        catch (Exception ex) { Tell(ex.Message); }
        finally { busy = false; RefreshView(); }
    }
    void Action(Action action)
    {
        if (busy || closing || handlingProcessExit)
            return;
        hudObservation?.Sequence.Interrupt();
        try
        {
            action();
        }
        catch (Exception ex) { Tell(ex.Message); }
        RefreshView();
    }
    void Tell(string text)
    {
        notice = text;
        noticeUntil = DateTime.Now.AddSeconds(12);
        StatusText.Text = text;
    }
    internal AuthorSupportWindow? authorSupportWindow;
    void AuthorSupport_Click(object sender, RoutedEventArgs e)
    {
        if (authorSupportWindow is { IsVisible: true })
        {
            authorSupportWindow.Activate();
            return;
        }
        authorSupportWindow = new AuthorSupportWindow { Owner = this };
        authorSupportWindow.Closed += (_, _) => authorSupportWindow = null;
        authorSupportWindow.Show();
    }

    Scanner Connected() => scanner ?? throw new InvalidOperationException("请先连接游戏进程或打开练习场。");
    string Selected() => selectedId == null ? throw new InvalidOperationException("请先选择一条候选。")
        : chosenTypeId == selectedId ? selectedId : throw new InvalidOperationException("该地址存在多种类型解释，请先在存储类型中明确选择，再确认数值。");
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern int GetWindowTextLength(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct NativeRect { public int Left, Top, Right, Bottom; }
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    static Dictionary<int, string> CollectVisibleWindowTitlesByPid()
    {
        var map = new Dictionary<int, string>();
        EnumWindows((hwnd, lParam) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return true;
            int len = GetWindowTextLength(hwnd);
            string title = "";
            if (len > 0)
            {
                var sb = new System.Text.StringBuilder(Math.Min(len + 1, 256));
                if (GetWindowText(hwnd, sb, sb.Capacity) > 0)
                    title = sb.ToString().Trim();
            }
            if (title.Length == 0)
            {
                // Still include titleless/borderless fullscreen or OpenGL game windows >= 200x150
                if (!GetWindowRect(hwnd, out var rc) || (rc.Right - rc.Left) < 200 || (rc.Bottom - rc.Top) < 150)
                    return true;
            }
            if (!map.TryGetValue((int)pid, out var prev) || title.Length > prev.Length)
                map[(int)pid] = title;
            return true;
        }, IntPtr.Zero);
        return map;
    }

    bool refreshingProcesses;

    async Task RefreshProcesses()
    {
        if (refreshingProcesses || closing) return;
        refreshingProcesses = true;
        try
        {
            bool all = AllProcesses.IsChecked == true;
            var items = await Task.Run(() =>
            {
                var visibleWindows = CollectVisibleWindowTitlesByPid();
                var ranked = new List<(int Priority, long WorkingSet, ProcessChoice Choice)>();
                var icons = new Dictionary<string, BitmapSource?>(StringComparer.OrdinalIgnoreCase);
                foreach (var process in Process.GetProcesses())
                {
                    using (process)
                    {
                        try
                        {
                            int id = process.Id;
                            bool hasVisibleWindow = process.MainWindowHandle != IntPtr.Zero || visibleWindows.ContainsKey(id);
                            if (id == Environment.ProcessId || (!all && !hasVisibleWindow))
                                continue;
                            string title = !string.IsNullOrWhiteSpace(process.MainWindowTitle)
                                ? process.MainWindowTitle
                                : visibleWindows.GetValueOrDefault(id, "");
                            int priority = ClassifyProcessPriority(process);
                            long workingSet = 0;
                            try { workingSet = process.WorkingSet64; } catch { }
                            string prefix = priority == 0 ? "🎮 " : "";
                            string label = $"{prefix}{process.ProcessName}  ·  PID {id}  ·  {title}";
                            ranked.Add((priority, workingSet, new ProcessChoice(id, label, ReadProcessIcon(id, icons))));
                        }
                        catch (Win32Exception) { }
                        catch (InvalidOperationException) { }
                    }
                }
                return ranked
                    .OrderBy(x => x.Priority)
                    .ThenByDescending(x => x.WorkingSet)
                    .ThenBy(x => x.Choice.Label, StringComparer.OrdinalIgnoreCase)
                    .Select(x => x.Choice)
                    .ToArray();
            });
            if (closing) return;
            allProcessesCache = items;
            lastProcessRefreshTick = Environment.TickCount64;
            ApplyProcessFilter();
        }
        finally
        {
            refreshingProcesses = false;
        }
    }
    async Task Release()
    {
        StopBisectSession(clearUi: true);
        try { page2ScanCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { autoNativeBlueprintCts?.Cancel(); } catch (ObjectDisposedException) { }
        DisposeThirdPartyState();
        assistantToolDispatcher.ResetTurnBudget();
        boundProposalContexts.Clear();
        currentGameFingerprintId = null;
        currentGameEngineFamily = "generic";
        AiPanel.ClearPendingToolState();
        importedThirdPartyEntries.Clear();
        thirdPartyLastStatus.Clear();
        stagedExportPool.Clear();
        starredCandidateIds.Clear();
        starredCandidateSnapshots.Clear();
        starredCandidatePid = 0;
        SaveAutoTableSnapshotIfApplicable();
        HideAutoTableBanner();
        await ReleaseCodePatchClientAsync();
        ResetConnectedSaveLookup();
        connectedTableDirectory = null;
        dataTableDiscoveryGeneration++;
        foregroundHudConnection = null;
        DetachNumericTrainer();
        await StopEngine("等待连接游戏。");
        DetachNumericTrainer();
        if (scanner != null)
        {
            await scanner.DisposeAsync();
            scanner = null;
        }
        await ReleaseStaticEngineProfile();
        connectionInspection = null;
        RoundObservedValues.IsChecked = false;
        scope = null;
        offset = 0;
        selectedId = null;
        if (practice != null)
        {
            practice.AllowClose = true;
            practice.Close();
            practice = null;
        }
    }
    async void Refresh_Click(object sender, RoutedEventArgs e) => await Guard(RefreshProcesses);
    async void Connect_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var item = Processes.SelectedItem as ProcessChoice ?? throw new InvalidOperationException("请选择游戏进程。");
        await ConnectProcess(item.Id, allowForegroundHud: true);
    });

    async Task ConnectProcess(int processId, bool allowForegroundHud = false)
    {
        HideProcessAlertBanner();
        NativeMemorySource source;
        try
        {
            source = await Task.Run(() => new NativeMemorySource(processId));
        }
        catch (Exception ex) when (IsAccessDeniedException(ex))
        {
            ShowAccessDeniedBanner();
            throw new InvalidOperationException(PanelLanguage.Current["Ux.AdminPrompt"]);
        }
        string detected;
        bool redirectedToRenderer = false;
        try
        {
            ++compatibilityRevision;
            var inspection = await Task.Run(() => (
                Preflight: AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules),
                Engine: InspectEngine(source)));
            detected = inspection.Engine;
            if (EngineDetector.IsChromiumV8(detected))
            {
                int rendererPid = await Task.Run(() => ChromiumV8Inspector.TryResolveRendererProcess(source.ProcessId, source.ExecutablePath, out _));
                if (rendererPid != source.ProcessId)
                {
                    try
                    {
                        var rendererSource = await Task.Run(() => new NativeMemorySource(rendererPid));
                        source.Dispose();
                        source = rendererSource;
                        redirectedToRenderer = true;
                        inspection = await Task.Run(() => (
                            Preflight: AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules),
                            Engine: InspectEngine(source)));
                        detected = inspection.Engine;
                    }
                    catch { }
                }
            }
            if (closing) { source.Dispose(); return; }
            ShowCompatibility(inspection.Preflight);
            await Release();
            if (closing) { source.Dispose(); return; }
            AttachInspectedConnection(source, redirectedToRenderer ? detected + " · 渲染进程" : detected);
            if (allowForegroundHud && inspection.Preflight.Level == AntiCheatEvidenceLevel.NotObserved)
                foregroundHudConnection = scanner;
        }
        catch
        {
            source.Dispose();
            throw;
        }

        Processes.SelectedItem = (Processes.ItemsSource as IEnumerable<ProcessChoice>)?.FirstOrDefault(p => p.Id == processId);
        CheckAutoTableBannerFor(source.ExecutablePath);
        _ = DiscoverConnectedSaves(source.ExecutablePath);
        _ = DiscoverConnectedDataTables(source.ExecutablePath);
        await StartConnectedObservation(Connected(), detected);
    }

    static string InspectEngine(IMemorySource source) => EngineDetector.Detect(source.ExecutablePath,
        source.Modules.Select(module => string.IsNullOrEmpty(module.Path) ? module.Name : module.Path));

    void AttachInspectedConnection(IMemorySource source, string engine)
    {
        ClearFieldNameHints();
        scanner = new(source, new ScanOptions(MaxCandidates: 8192, MaxTracked: 1024));
        connectionInspection = (source, engine);
        var engineLabel = engine.StartsWith("引擎未知", StringComparison.Ordinal) ? "引擎未识别" : engine;
        EngineText.Text = $"已连接 {Path.GetFileName(source.ExecutablePath)} · PID {source.ProcessId}  |  {engineLabel}";
        TouchCurrentGameExperience(source, engine);
    }

    void ClearFieldNameHints()
    {
        fieldNameHintConnection = null;
        fieldNameHintIdentity = null;
        fieldNameHintSource = null;
        quickFieldNameHints = [];
        trainer?.ShowNumericFieldHints(quickFieldNameHints);
        FieldNameHintItems.ItemsSource = null;
        FieldNameHintsSummary.Text = "";
        FieldNameHintsPanel.IsExpanded = false;
        FieldNameHintsPanel.Visibility = Visibility.Collapsed;
        EngineFieldNameHintItems.ItemsSource = null;
        EngineFieldNameHintsSummary.Text = "";
        EngineFieldNameHintsPanel.IsExpanded = false;
        EngineFieldNameHintsPanel.Visibility = Visibility.Collapsed;
    }

    void ShowFieldNameHints(EngineSnapshot snapshot, Scanner connected)
    {
        var target = connected.Memory;
        if (!ReferenceEquals(scanner, connected) || !target.IsAlive
            || snapshot.ProcessId != target.ProcessId || snapshot.StartTicks != target.StartTicks)
            return; // A late result must not replace the current connection's hints.
        var hints = (snapshot.FieldNameHints ?? []).Where(hint => hint != null
            && hint.Name is { Length: > 0 and <= 256 } && !hint.Name.Any(char.IsControl)
            && hint.Label is { Length: <= 160 } && hint.Reason is { Length: <= 512 })
            .DistinctBy(hint => hint.Name, StringComparer.Ordinal).ToArray();
        if (hints.Length == 0) { ClearFieldNameHints(); return; }
        var identity = (snapshot.ProcessId, snapshot.StartTicks);
        bool newScope = !ReferenceEquals(fieldNameHintConnection, connected) || fieldNameHintIdentity != identity;
        string engine = PriorContext(snapshot.Engine, "").EngineFamily;
        string description = profileGameplayConfirmed && profileToken == $"{snapshot.ProcessId}:{snapshot.StartTicks}"
            ? gameProfile.Gameplay : "";
        if (!trainerOffline) RefreshTrainerPriors();
        if (!newScope && fieldNameHintSource is { } previous && previous.Engine == engine
            && previous.Gameplay == snapshot.GameplayHint && previous.Description == description
            && previous.Hints.AsSpan().SequenceEqual(hints)) return;
        fieldNameHintConnection = connected;
        fieldNameHintIdentity = identity;
        fieldNameHintSource = (engine, snapshot.GameplayHint, description, hints);
        DisplayFieldNameHints(newScope);
    }

    void DisplayFieldNameHints(bool newScope)
    {
        if (fieldNameHintSource is not { } source || fieldNameHintConnection is not { } connected
            || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive
            || fieldNameHintIdentity != (connected.Memory.ProcessId, connected.Memory.StartTicks)) return;
        var ranked = RankFieldNameHints(source.Hints, source.Engine, source.Description, source.Gameplay, trainerRankingPriors);
        var displayed = ranked.Length > 64 ? ranked[..64] : ranked;
        if (newScope || FieldNameHintItems.ItemsSource is not EngineFieldNameHint[] current
            || !ReferenceEquals(EngineFieldNameHintItems.ItemsSource, current)
            || !current.AsSpan().SequenceEqual(displayed))
        {
            quickFieldNameHints = displayed.Length > 16 ? displayed[..16] : displayed;
            FieldNameHintItems.ItemsSource = displayed;
            EngineFieldNameHintItems.ItemsSource = displayed;
        }
        if (newScope)
        {
            FieldNameHintsPanel.IsExpanded = true;
            EngineFieldNameHintsPanel.IsExpanded = true;
        }
        string basis = trainerRankingPriors?.Status == CheatL.Assistant.L0PriorStatus.Available
            ? "内置词表与本地 L0 先验" : "内置词表";
        FieldNameHintsSummary.Text = $"本次回包有 {ranked.Length} 个有效唯一声明，显示 {displayed.Length} 项。"
            + $"按{basis}排序。未读取数值、未确认玩家归属，不能据此修改或锁定。";
        FieldNameHintsPanel.Visibility = Visibility.Visible;
        EngineFieldNameHintsSummary.Text = FieldNameHintsSummary.Text;
        EngineFieldNameHintsPanel.Visibility = Visibility.Visible;
    }

    Task StartConnectedObservation(Scanner connected, string detected)
    {
        if (!detected.StartsWith("Godot 3.", StringComparison.OrdinalIgnoreCase)
            && !detected.StartsWith("Godot 4.", StringComparison.OrdinalIgnoreCase)
            && !detected.StartsWith("Unity /", StringComparison.OrdinalIgnoreCase)
            && !detected.StartsWith("Unity（", StringComparison.OrdinalIgnoreCase)
            && !EngineDetector.SupportsUnrealReflection(detected)
            && !EngineDetector.IsGameMaker(detected)
            && !EngineDetector.SupportsDotNetClrReflection(detected)
            && !EngineDetector.IsChromiumV8(detected)
            && !EngineDetector.SupportsNativePeReflection(detected)
            && !detected.StartsWith(EmbeddedLua546Evidence.EnginePrefix + "（", StringComparison.Ordinal))
            return BeginNumericObservation(connected, "可按前后值筛选候选，或用「新建查找」查已知数值。尚无具名字段时，可从「起草 TTC 待核清单」记录要观察的属性。");

        ModeTabs.SelectedIndex = 0;
        return StartEngine(connected, automatic: true);
    }

    Task BeginNumericObservation(Scanner connected, string message, bool switchTab = true)
    {
        if (switchTab) ModeTabs.SelectedIndex = 1;
        ShowOther.IsChecked = true;
        return BeginNumericObservationCore(connected, message);
    }

    async Task BeginNumericObservationCore(Scanner connected, string message)
    {
        bool willRunBlueprintPass = connected.Memory is NativeMemorySource
            && !string.IsNullOrWhiteSpace(connected.Memory.ExecutablePath)
            && !trainerOffline;
        if (willRunBlueprintPass)
            BeginNativeBlueprintPass();
        await StartNumericScan(connected, () => connected.StartAsync(offset, scope));
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
        BeginHudObservation(connected);
        Tell(willRunBlueprintPass ? "正在自动反演活体代码结构、最新存档与数据表，完成后打开快捷修改面板…" : message);
        if (willRunBlueprintPass)
            _ = RunAutomaticNativeBlueprintPassAsync(connected);
    }
    async void Practice_Click(object sender, RoutedEventArgs e) => await Guard(OpenPractice);
    async Task OpenPractice()
    {
        await Release();
        ModeTabs.SelectedIndex = 1;
        practice = new PracticeWindow { Owner = this };
        Processes.SelectedIndex = -1;
        scope = [new(practice.Address, 4096)];
        scanner = new(new NativeMemorySource(Environment.ProcessId));
        practice.Show();
        EngineText.Text = "练习场 · 真实 Win32 内存读写，数据由本工具模拟；不是游戏识别成绩";
        await StartNumericScan(scanner, () => scanner.StartAsync(0, scope));
        Tell("练习场已开始观察。先等一秒，再点击受伤、购买或使用道具。");
    }
    async void Start_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        await StopEngine();
        offset = 0;
        await BeginNumericObservation(Connected(), "已开始通用变化观察。");
    });
    async void Pause_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        StopBisectSession(clearUi: true);
        EndHudObservation();
        await StopEngine();
        await Connected().StopAsync();
    });
    async void Next_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (scope != null)
            throw new InvalidOperationException("练习场只有一个范围。真实游戏可使用下一范围。");
        var connected = Connected();
        await StopEngine();
        offset += 16L * 1024 * 1024;
        await StartNumericScan(connected, () => connected.StartAsync(offset));
    });
    async void Filter_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var result = await FilterNumericCandidates(Connected(), FilterValue.Text, RoundObservedValues.IsChecked == true);
        Tell(result.Status);
    });

    async Task<(string Status, bool ResetPage)> FilterNumericCandidates(Scanner connected, string value, bool roundUp)
    {
        hudObservation?.Sequence.Interrupt();
        string? selectedTag = (ExactNumberType?.SelectedItem as ComboBoxItem)?.Tag as string;
        if (selectedTag is "Aob" or "Utf8" or "Utf16"
            || connected.ExactState.QueryKind is ExactQueryKind.Aob or ExactQueryKind.Utf8String or ExactQueryKind.Utf16String)
        {
            if (selectedTag is "Aob" or "Utf8" or "Utf16")
            {
                await TryStartPatternOrStringScanAsync();
                return (connected.Stats.Status, true);
            }
            throw new InvalidOperationException("当前结果来自 AOB / 文本扫描，不支持按数值条件缩窄；请点击「新建查找」重新搜索。");
        }
        var (compareHandled, compareStatus, compareReset) = await TryFilterByCompareModeAsync(connected, value);
        if (compareHandled) return (compareStatus, compareReset);
        var exactState = connected.ExactState;
        if (value.Split(["→", "->"], StringSplitOptions.None) is [var before, var after])
        {
            if (exactState.Complete || exactState.Searching)
            {
                await StartNumericExact(after.Trim(), refine: true, rounded: roundUp);
                return (connected.Stats.Status, true);
            }
            return connected.FilterObservedPair(before, after, roundUp);
        }
        if (exactState.Complete || exactState.Searching)
        {
            await StartNumericExact(value, refine: true, rounded: roundUp);
            return (connected.Stats.Status, true);
        }
        var current = connected.FilterCurrent(value, roundUp, keepWatchingOnMiss: true);
        return (current.Status, current.Matched);
    }

    async Task StartNumericExact(string value, bool refine = false, NumberKind? kind = null, bool? rounded = null)
    {
        var connected = Connected();
        await EndAutomaticHudSearch(connected, stopSearching: !refine);
        bool roundUp = rounded ?? (RoundObservedValues.IsChecked == true);
        var floatMode = roundUp ? FloatMatchMode.Exact : SelectedFloatMatchMode();
        int? align = SelectedScanAlignment();
        bool hex = IsHexScanInput();
        connected.ValidateExactSearch(value, refine, kind, roundUp, floatMode, align, hex);
        await StopEngine();
        ModeTabs.SelectedIndex = 1;
        noticeUntil = DateTime.MinValue;
        await StartNumericScan(connected, () => connected.StartExactAsync(value, refine, scope, kind, roundUp,
            floatMode: floatMode, alignmentOverride: align, hexInput: hex), preserveCandidateSelection: refine);
    }
    async void Exact_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (await TryStartPatternOrStringScanAsync()) return;
        await StartNumericExact(NormalizeNewScanInput(FilterValue.Text), kind: SelectedExactNumberKind());
    });
    async void Refine_Click(object sender, RoutedEventArgs e) => await Guard(() => StartNumericExact(FilterValue.Text, refine: true));
    async void Decrease_Click(object sender, RoutedEventArgs e) => await Guard(() =>
        HandleDirectionalRefineAsync(ScanCompareMode.Decreased, "减小的属性", legacyIncreased: false));
    async void Increase_Click(object sender, RoutedEventArgs e) => await Guard(() =>
        HandleDirectionalRefineAsync(ScanCompareMode.Increased, "增加的属性", legacyIncreased: true));
    void Confirm_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        string id = Selected();
        if (CandidateGrid.SelectedItem is not CandidateView shown || shown.Id != id)
            throw new InvalidOperationException("请重新选择当前数值后再确认。");
        Connected().Confirm(id, NameValue.Text, shown.Current);
        if (shown.RequiresReconfirmation)
        {
            WriteValue.Clear();
            Tell("已重新确认当前读数。请重新填写目标值，可在快捷窗应用。");
        }
        else Tell("已确认候选。填写目标值后可应用。");
    });
    void Write_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        string id = SelectedOrPrimary();
        var connected = Connected();
        var result = connected.WriteManualDirect(id, WriteValue.Text);
        if (ReferenceEquals(connected, numericTrainer))
        {
            var (_, numbers) = connected.ReadConfirmedNumbers();
            if (numbers.FirstOrDefault(n => n.Id == id) is { } updated)
                NotifyNumericReadback(connected, updated.Id, updated.Kind.ToString(), updated.StorageBinding, result.PriorValue, updated.Value);
        }
        Tell(result.ReadbackMatched
            ? $"已直接写入 {result.TargetValue}（原值 {result.PriorValue} → 回读一致）；可直接锁定或继续查其他值。"
            : $"已写入 {result.TargetValue}（原值 {result.PriorValue}），当前回读 {result.ReadbackValue}（游戏可能动态覆盖，可直接点锁定）。");
    });
    void Verify_Click(object sender, RoutedEventArgs e) => Action(() => { Connected().Verify(SelectedOrPrimary()); Tell("已记录你的效果确认，可用于导出已验证方案。"); });
    void Lock_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        string id = SelectedOrPrimary();
        bool locked = Connected().ToggleManualDirectLock(id, WriteValue.Text, SelectedScalarLockMode());
        Tell(locked ? "已直接开启高频锁定（2ms 保活，锁定期间可继续扫描其他数值）。" : "已解除该项锁定。");
    });
    string SelectedOrPrimary()
    {
        if (selectedId != null) return selectedId;
        if (CandidateGrid.SelectedItem is CandidateView row) return row.Id;
        throw new InvalidOperationException("请先选择一条候选。");
    }
    void Reject_Click(object sender, RoutedEventArgs e) => Action(() => { Connected().Reject(Selected()); selectedId = null; });
    async void Save_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var connected = Connected();
        var dialog = new SaveFileDialog { Filter = "Cheat L 方案|*.cheatl.json", FileName = "我的修改方案.cheatl.json", DefaultExt = ".cheatl.json" };
        if (dialog.ShowDialog(this) != true)
            return;
        var entries = await Task.Run(() => { var items = connected.ExportEntries(); Profiles.Save(dialog.FileName, connected.Memory, items); return items; });
        int sessions = entries.Count(x => x.Locator == "session");
        Tell($"已保存 {entries.Count} 项。{sessions} 项只适用于本次进程；模块定位项可在相同版本复用。此格式不是 CT。");
    });
    async void Load_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var connected = Connected();
        var dialog = new OpenFileDialog { Filter = "Cheat L 方案|*.cheatl.json" };
        if (dialog.ShowDialog(this) != true)
            return;
        string path = dialog.FileName;
        int count = await Task.Run(() =>
        {
            var entries = Profiles.Load(path, connected.Memory);
            connected.ImportEntries(entries);
            return entries.Count;
        });
        Tell($"已导入 {count} 项；没有写入或自动锁定，请在观察运行时重新验证。");
    });
    void RefreshView()
    {
        _ = CheckLiveProcessExitAsync();
        PollForegroundHud();
        RefreshCustomTable();
        CheckSaveDiskChanged();
        if (fieldNameHintConnection is { } hintOwner && (!ReferenceEquals(scanner, hintOwner)
            || !hintOwner.Memory.IsAlive || fieldNameHintIdentity != (hintOwner.Memory.ProcessId, hintOwner.Memory.StartTicks)))
            ClearFieldNameHints();
        ObserveGameProfile();
        AiPanel.ObserveTarget(AssistantTarget());
        if (scanner != null && numericTrainer != null) RefreshTrainer(autoOpen: true);
        RefreshMainView();
    }
    bool MainViewIsVisible => IsVisible && WindowState != WindowState.Minimized;
    void RefreshVisibleMainView()
    {
        if (IsLoaded && MainViewIsVisible && !closing) RefreshMainView();
    }
    void RefreshMainView()
    {
        UpdateCeParityControls();
        if (scanner is not { } connected)
        {
            UpdateScanReadyHint(0);
            ResetNumericCandidateDisplay();
            EmptyText.Visibility = Visibility.Visible;
            EmptyText.Text = PanelLanguage.Current["Ux.EmptyOnboarding"];
            NumericActivityText.Text = "等待开始观察";
            NumericActivityBar.IsIndeterminate = false;
            NumericActivityBar.Visibility = Visibility.Collapsed;
            return;
        }
        bool visible = MainViewIsVisible;
        bool engineTab = ModeTabs.SelectedIndex == 0;
        if (visible && engineTab)
        {
            StatusText.Text = EngineStatus.Text;
            ResourceText.Text = engineLoop is { IsCompleted: false }
                ? "结构读取中 · 每秒刷新 · 发现阶段上限 64 MiB / 25 秒 · 页缓存 ≤16 MiB · 通用扫描已暂停"
                : "结构读取未运行 · 点击识别可重新查找";
        }
        if ((!visible || engineTab) && diagnosticStatus == null) return;

        bool showNumeric = visible && ModeTabs.SelectedIndex == 1;
        var exact = connected.ExactState;
        var stats = connected.Stats;
        string groups = "";
        if (showNumeric || diagnosticStatus != null)
        {
            bool includeOther = ShowOther.IsChecked == true || exact.Searching || exact.Complete || exact.Overflow;
            if (showNumeric)
            {
                var filter = CandidateDisplayFilter();
                var displayed = connected.Views(true, selectedId, includeOther, filter, CurrentHudFrame(connected), maxRows: 2000);
                DisplayNumericCandidates(displayed, includeOther, stats, exact.Progress, exact.Searching, filter);
                UpdateScanReadyHint(displayed.Count);
                groups = $" · 显示 {displayed.Count} 组";
            }
            if (diagnosticStatus is { } path)
            {
                try
                {
                    var views = connected.Views(true, selectedId, includeOther, maxRows: 2000);
                    File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
                    {
                        Time = DateTimeOffset.Now,
                        GamePid = connected.Memory.ProcessId,
                        Exact = exact,
                        Stats = stats,
                        Visible = views
                    }));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        if (!visible || engineTab) return;
        StatusText.Text = !exact.Searching && DateTime.Now < noticeUntil ? notice : "";
        string snapshot = stats.SnapshotBytes < 1048576 ? $"{stats.SnapshotBytes / 1024} KiB" : $"{stats.SnapshotBytes / 1048576.0:F1} MiB";
        ResourceText.Text = $"快照 {snapshot} / 16 MiB  ·  类型候选 {stats.Candidates:N0}  ·  {groups.TrimStart(' ', '·', ' ')}  ·  锁定 {stats.Locks}  ·  累计读取 {stats.ReadBytes / 1048576.0:F1} MiB  ·  读取失败 {stats.Failures}  ·  范围起点 {stats.WindowOffset / 1048576} MiB";
        if (exact.Searching || exact.Complete || exact.Overflow)
            ResourceText.Text = $"CE 扫描 · 检查 {exact.VisitedBytes / 1048576.0:F1} MiB · 命中 {exact.Matches:N0}{(exact.Truncated ? "（已达预览上限）" : "")}{groups} · 缩小检查全部命中 · 读取失败 {stats.Failures} · 锁定 {stats.Locks}";
    }
    void ShowOther_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
            RefreshView();
    }
    void CandidateGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AddNumericBatch != null) AddNumericBatch.IsEnabled = CandidateGrid.SelectedItems.Count > 1;
        if (refreshing) return;
        refreshing = true;
        try
        {
            if (CandidateGrid.SelectedItem is not CandidateView selected)
            {
                ClearCandidateDetails();
                return;
            }
            if (selectedId != selected.Id)
            {
                selectedId = selected.Id;
                chosenTypeId = null;
                FillNumericInputs(selected);
            }
            RefreshCandidateTypes(selected);
            DetailText.Text = selected.Evidence + "  |  " + selected.Storage;
            codePatchDirectTarget = null;
            codePatchEngineTarget = null;
            UpdateCodePatchUi();
        }
        finally { refreshing = false; }
    }
    void TypeChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing || TypeChoice.SelectedItem is not CandidateType type)
            return;
        selectedId = chosenTypeId = type.Id;
        RefreshView();
        if (CandidateGrid.SelectedItem is CandidateView selected && selected.Id == type.Id)
            FillNumericInputs(selected);
    }
    void FillNumericInputs(CandidateView selected)
    {
        NameValue.Text = selected.Name;
        WriteValue.Text = selected.RequiresReconfirmation || selected.Current.StartsWith('—') ? "" : selected.Current;
    }
    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closeReady)
            return;
        e.Cancel = true;
        if (closing)
            return;
        if (busy || saveEditorBusy || dataTableBusy || handlingProcessExit)
        {
            Tell(PanelLanguage.Current["Main.CloseBusyNotice"]);
            return;
        }
        closing = true;
        try
        {
            static void SafeCleanup(Action action) { try { action(); } catch { } }
            SafeCleanup(() => StopBisectSession(clearUi: false));
            SafeCleanup(DisposeThirdPartyState);
            SafeCleanup(() => thirdPartyRuntime.Dispose());
            SafeCleanup(() => CheatL.Assistant.LocalAiCacheStore.Default.Flush());
            SafeCleanup(() => candidateDisambiguator?.Dispose());
            SafeCleanup(() => AiPanel.Stop());
            SafeCleanup(() => TranslationPanel.Shutdown());
            SafeCleanup(() => { healthLifetime.Cancel(); healthLifetime.Dispose(); });
            SafeCleanup(() => localModelEndpoint.Dispose());
            SafeCleanup(DisposeLocalAiProcess);
            SafeCleanup(() => trainer?.Close());
            SafeCleanup(DisposeLanRemoteControl);
            SafeCleanup(() => updateWindow?.Close());
            SafeCleanup(() => periodicUpdateTimer?.Stop());
            SafeCleanup(() => timer.Stop());
            try { await Release(); } catch { }
        }
        finally
        {
            closeReady = true;
            // Even an already completed Release must unwind this Closing event before the next Close.
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

}
