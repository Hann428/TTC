using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    static readonly HashSet<string> KnownNonGameProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "iexplore",
        "explorer", "code", "devenv", "rider64", "idea64", "pycharm64", "cursor", "windsurf", "trae",
        "wechat", "weixin", "qq", "tim", "discord", "telegram", "slack", "teams", "feishu", "dingtalk",
        "steam", "steamwebhelper", "epicgameslauncher", "galaxyclient", "battle.net", "ea", "eadesktop",
        "windowsterminal", "powershell", "pwsh", "cmd", "conhost", "notepad", "notepad++",
        "taskmgr", "mmc", "regedit", "obs64", "antigravity", "cheatl",
        "cheatengine-x86_64", "cheatengine-x86_64-sse4-avx2", "cheatengine-i386",
        "wemod", "wand", "flingtrainer", "yixiu",
        "geekspeed", "uu", "leigod", "biubiu", "xunyou", "qiyou", "nn", "akaccelerator", "golink", "bohe",
        "clash", "clash-verge", "flclash", "v2rayn", "mihomo", "nekoray",
        "baidunetdisk", "quarkclouddrive", "aliyundrive", "xunlei", "thunder",
        "sunloginclient", "todesk", "parsec", "moonlight",
        "nvidia overlay", "nvcontainer", "geforceexperience", "msiafterburner", "rtss",
        "everything", "snipaste", "potplayer", "potplayermini64", "vlc",
        "spotify", "cloudmusic", "qqmusic", "kugou", "kuwo", "bilibili",
        "wps", "winword", "excel", "powerpnt", "obsidian", "notion", "typora",
        "ollama", "ollama app", "lm studio", "claude", "codex",
        "applicationframehost", "systemsettings", "shellexperiencehost", "textinputhost", "searchhost", "lockapp"
    };

    static readonly string[] GamePathMarkers =
    [
        @"\steamapps\common\",
        @"\epic games\",
        @"\gog galaxy\games\",
        @"\gog games\",
        @"\xboxgames\",
        @"\riot games\",
        @"\ubisoft game launcher\games\",
        @"\games\"
    ];

    static readonly string[] StrongGameModuleHints =
    [
        "unityplayer.dll", "gameassembly.dll", "mono-2.0-bdwgc.dll", "mono-2.0-sgen.dll",
        "libgodot.dll", "godot.dll", "steam_api64.dll", "steam_api.dll",
        "eossdk-win64-shipping.dll", "galaxylib64.dll", "fmodstudio.dll", "fmod.dll", "bink2w64.dll"
    ];

    static readonly string[] GraphicsModuleHints =
    [
        "d3d11.dll", "d3d12.dll", "vulkan-1.dll", "opengl32.dll",
        "sdl2.dll", "sdl3.dll", "xinput1_4.dll", "xinput1_3.dll"
    ];

    ProcessChoice[] allProcessesCache = [];
    long lastProcessRefreshTick;
    bool handlingProcessExit;
    string? pendingAutoTablePath;
    string? pendingAutoTableGameName;
    bool suppressAdvancedScanPrefSave;

    static string UiPrefsPath => Path.Combine(CheatL.Assistant.UserDataPaths.Root, "ui-prefs.json");
    static string AutoTableDir => Path.Combine(CheatL.Assistant.UserDataPaths.Root, "auto-tables");

    internal static bool? ReadScanPreference(string file)
    {
        if (!File.Exists(file) || new FileInfo(file).Length > 65536 ||
            (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return null;
        var bytes = File.ReadAllBytes(file);
        try
        {
            using var doc = JsonDocument.Parse(bytes.AsMemory(bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            if (doc.RootElement.TryGetProperty("Version", out var v)
                && (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int ver) || ver != 1)) return null;
            bool? value = null;
            foreach (var item in doc.RootElement.EnumerateObject())
            {
                if (item.Name is not ("advanced_scan_expanded" or "AdvancedScanExpanded")) continue;
                if (value.HasValue || item.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new JsonException();
                value = item.Value.GetBoolean();
            }
            return value;
        }
        catch (JsonException)
        {
            if (File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes))
                File.Move(file, file + ".corrupt-" + Guid.NewGuid().ToString("N") + ".bak");
            return null;
        }
    }

    internal static bool CanSaveScanPreference(string file)
    {
        if (!File.Exists(file)) return true;
        if (new FileInfo(file).Length > 65536 || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            return false;
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        return doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.EnumerateObject().All(p => p.Name is "advanced_scan_expanded" or "AdvancedScanExpanded"
                || p.Name == "Version" && p.Value.ValueKind == JsonValueKind.Number &&
                p.Value.TryGetInt32(out int version) && version == 1);
    }

    void InitializeFirstRunUxPrefs(bool offline)
    {
        if (offline || AdvancedScanExpander == null) return;
        suppressAdvancedScanPrefSave = true;
        try
        {
            if (ReadScanPreference(UiPrefsPath) is { } expanded) AdvancedScanExpander.IsExpanded = expanded;
        }
        catch { }
        finally { suppressAdvancedScanPrefSave = false; }
    }

    void AdvancedScanExpander_Toggled(object sender, RoutedEventArgs e)
    {
        CompatibilityLayout_Changed(sender, e);
        if (suppressAdvancedScanPrefSave || trainerOffline || AdvancedScanExpander == null) return;
        string? tmp = null;
        try
        {
            if (!CanSaveScanPreference(UiPrefsPath)) return;
            string? dir = Path.GetDirectoryName(UiPrefsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tmp = UiPrefsPath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new
            {
                advanced_scan_expanded = AdvancedScanExpander.IsExpanded
            }));
            File.Move(tmp, UiPrefsPath, overwrite: true);
            tmp = null;
        }
        catch { }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch { } }
        }
    }

    internal static bool IsKnownNonGameProcess(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return true;
        if (KnownNonGameProcesses.Contains(processName)) return true;
        if (processName.Contains("trainer", StringComparison.OrdinalIgnoreCase)
            && !processName.Contains("cheatl", StringComparison.OrdinalIgnoreCase))
            return true;
        if (processName.Contains("accelerator", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    internal static int ClassifyProcessPriority(string processName, string? exePath, IEnumerable<string>? moduleNames)
    {
        if (IsKnownNonGameProcess(processName)) return 3;

        if (!string.IsNullOrEmpty(exePath))
        {
            foreach (string marker in GamePathMarkers)
                if (exePath.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return 0;
        }

        if (processName.EndsWith("-Win64-Shipping", StringComparison.OrdinalIgnoreCase)
            || processName.EndsWith("-WinGDK-Shipping", StringComparison.OrdinalIgnoreCase)
            || processName.EndsWith("-Win32-Shipping", StringComparison.OrdinalIgnoreCase)
            || processName.EndsWith("-Win64-Test", StringComparison.OrdinalIgnoreCase))
            return 0;

        bool hasGraphicsHint = false;
        if (moduleNames != null)
        {
            int checkedMods = 0;
            foreach (string rawMod in moduleNames)
            {
                if (++checkedMods > 96) break;
                if (string.IsNullOrEmpty(rawMod)) continue;
                foreach (string strong in StrongGameModuleHints)
                    if (rawMod.Equals(strong, StringComparison.OrdinalIgnoreCase))
                        return 0;
                if (!hasGraphicsHint)
                {
                    foreach (string gfx in GraphicsModuleHints)
                        if (rawMod.Equals(gfx, StringComparison.OrdinalIgnoreCase))
                        {
                            hasGraphicsHint = true;
                            break;
                        }
                }
            }
        }

        return hasGraphicsHint ? 1 : 2;
    }

    static int ClassifyProcessPriority(Process process)
    {
        string name = process.ProcessName;
        if (IsKnownNonGameProcess(name)) return 3;

        string? exePath = null;
        try { exePath = process.MainModule?.FileName; } catch { }

        List<string>? modules = null;
        try
        {
            modules = new List<string>(32);
            int checkedMods = 0;
            foreach (ProcessModule mod in process.Modules)
            {
                if (++checkedMods > 96) break;
                if (!string.IsNullOrEmpty(mod.ModuleName))
                    modules.Add(mod.ModuleName);
            }
        }
        catch { }

        return ClassifyProcessPriority(name, exePath, modules);
    }

    void ApplyProcessFilter()
    {
        if (Processes == null) return;
        int? prevPid = (Processes.SelectedItem as ProcessChoice)?.Id;
        string kw = (ProcessFilterBox?.Text ?? "").Trim();
        var filtered = kw.Length == 0
            ? allProcessesCache
            : allProcessesCache.Where(p => p.Label.Contains(kw, StringComparison.OrdinalIgnoreCase)).ToArray();
        Processes.ItemsSource = filtered;
        if (prevPid is { } pid && filtered.FirstOrDefault(p => p.Id == pid) is { } keep)
            Processes.SelectedItem = keep;
        else if (filtered.Length > 0)
            Processes.SelectedIndex = 0;
    }

    void ProcessFilterBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyProcessFilter();

    async void Processes_DropDownOpened(object? sender, EventArgs e)
    {
        if (busy || closing || trainerOffline || refreshingProcesses || handlingProcessExit) return;
        if (Environment.TickCount64 - lastProcessRefreshTick < 1500) return;
        try { await RefreshProcesses(); } catch { }
    }

    // Item 2: Natural keyboard flow (Enter to Scan/Refine/Apply, Ctrl+Z to Undo Scan)
    void FilterValue_KeyDown(object sender, KeyEventArgs e)
    {
        if (!ShortcutFocus.PlainEnter(e, allowControl: true)) return;
        e.Handled = true;
        bool forceNew = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        string? selectedTag = (ExactNumberType?.SelectedItem as ComboBoxItem)?.Tag as string;
        bool patternModeSelected = selectedTag is "Aob" or "Utf8" or "Utf16";
        bool activeIsPattern = scanner is { } current
            && current.ExactState.QueryKind is ExactQueryKind.Aob or ExactQueryKind.Utf8String or ExactQueryKind.Utf16String;
        bool canRefine = !forceNew && !patternModeSelected && !activeIsPattern && scanner is { } active
            && (active.HasActiveScanForCompareRefine || active.ExactState.Complete);
        if (canRefine) Filter_Click(sender, new RoutedEventArgs());
        else Exact_Click(sender, new RoutedEventArgs());
    }

    void WriteValue_KeyDown(object sender, KeyEventArgs e)
    {
        if (!ShortcutFocus.PlainEnter(e)) return;
        e.Handled = true;
        Write_Click(sender, new RoutedEventArgs());
    }

    void EngineValue_KeyDown(object sender, KeyEventArgs e)
    {
        if (!ShortcutFocus.PlainEnter(e) || EngineTrial == null || !EngineTrial.IsEnabled) return;
        e.Handled = true;
        EngineTrial_Click(sender, new RoutedEventArgs());
    }

    void ManualScanTab_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ShortcutFocus.CanUndo(e.Key, Keyboard.Modifiers, e.OriginalSource, Keyboard.FocusedElement)
            && UndoScanButton is { IsEnabled: true })
        {
            e.Handled = true;
            UndoScan_Click(sender, new RoutedEventArgs());
        }
    }

    // Item 3: Context menu & narrow-down ready hint
    void CandidateCtxCaptureWrite_Click(object sender, RoutedEventArgs e)
    {
        if (CandidateEditDetails != null) CandidateEditDetails.IsExpanded = true;
        CodePatchObserve_Click(sender, e);
    }

    void CandidateCtxReverseHost_Click(object sender, RoutedEventArgs e)
    {
        if (CandidateEditDetails != null) CandidateEditDetails.IsExpanded = true;
        ReverseDissectHost_Click(sender, e);
    }

    // The limit describes what fits a short review. It never authorizes an edit.
    void UpdateScanReadyHint(int displayedCount)
    {
        if (ScanReadyHintBanner == null || ScanReadyHintText == null) return;
        var state = scanner?.ExactState;
        RenderScanAdvice(displayedCount, state, scanner?.HasActiveScanForCompareRefine == true,
            page2ManualScanActive || scanner?.Stats.Searching == true);
    }

    void RenderScanAdvice(int displayed, ExactSearchState? exact, bool observing, bool busy)
    {
        bool finished = !busy && exact?.Searching != true &&
            (observing || exact is { Complete: true } or { Overflow: true });
        string? hint = !finished ? null :
            exact?.Overflow == true ? "PlayerScan.Overflow" :
            displayed == 0 ? null :
            displayed <= 5 && !(exact is { Complete:true,Matches:>5 }) ? "Ux.ReadyHintFmt" : "PlayerScan.Many";
        ScanReadyHintBanner.Visibility = hint == null ? Visibility.Collapsed : Visibility.Visible;
        if (hint=="Ux.ReadyHintFmt") PanelLanguage.Bind(ScanReadyHintText,TextBlock.TextProperty,hint,displayed);
        else if (hint!=null) PanelLanguage.Bind(ScanReadyHintText,TextBlock.TextProperty,hint);
    }

    // Item 5: Per-game auto-saved TTC table snapshot & 1-click restore banner
    static string? AutoTablePathFor(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        string exeName = Path.GetFileNameWithoutExtension(executablePath).Trim();
        if (exeName.Length == 0) return null;
        var invalid = Path.GetInvalidFileNameChars();
        string safe = new string(exeName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        if (safe.Length > 64) safe = safe[..64];
        return Path.Combine(AutoTableDir, safe.ToLowerInvariant() + ".auto.ttc.json");
    }

    void SaveAutoTableSnapshotIfApplicable()
    {
        if (trainerOffline || practice != null || customTableRows.Count == 0) return;
        string? exePath = scanner?.Memory.ExecutablePath;
        string? path = AutoTablePathFor(exePath);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            CommitCustomTableEdits();
            var pack = MakeCustomTablePack();
            Directory.CreateDirectory(AutoTableDir);
            using var ms = new MemoryStream();
            pack.Write(ms);
            File.WriteAllBytes(path, ms.ToArray());
        }
        catch { }
    }

    void CheckAutoTableBannerFor(string? executablePath)
    {
        HideAutoTableBanner();
        if (trainerOffline || practice != null || customTableRows.Count > 0) return;
        string? path = AutoTablePathFor(executablePath);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try
        {
            using var fs = File.OpenRead(path);
            var pack = CustomTablePack.Read(fs);
            if (pack.Entries.Count == 0) return;
            pendingAutoTablePath = path;
            pendingAutoTableGameName = Path.GetFileName(executablePath) ?? "Game";
            if (AutoTableBannerText != null && AutoTableBanner != null)
            {
                AutoTableBannerText.Text = string.Format(
                    PanelLanguage.Current["Ux.AutoTableBannerFmt"],
                    pendingAutoTableGameName,
                    pack.Entries.Count);
                AutoTableBanner.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    void HideAutoTableBanner()
    {
        pendingAutoTablePath = null;
        pendingAutoTableGameName = null;
        if (AutoTableBanner != null) AutoTableBanner.Visibility = Visibility.Collapsed;
    }

    void AutoTableLoad_Click(object sender, RoutedEventArgs e) => RunCustomTableAction(() =>
    {
        string? path = pendingAutoTablePath;
        HideAutoTableBanner();
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        using var fs = File.OpenRead(path);
        var pack = CustomTablePack.Read(fs);
        if (pack.Entries.Count == 0) return;
        RecordTableEdit();
        var existingIds = customTableRows.Select(r => r.Entry.Id).ToHashSet(StringComparer.Ordinal);
        int added = 0;
        foreach (var entry in pack.Entries)
        {
            if (customTableRows.Count >= CustomTablePack.MaximumEntries) break;
            var safeEntry = entry;
            if (!existingIds.Add(safeEntry.Id))
            {
                int suffix = 2;
                string candidateId;
                do { candidateId = $"{entry.Id}_{suffix++}"; } while (!existingIds.Add(candidateId));
                safeEntry = entry with { Id = candidateId };
            }
            customTableRows.Add(NewCustomTableRow(safeEntry, pack.GameHint));
            added++;
        }
        WriteTableNotes(new(pack.PackName, pack.GameNote, pack.AuthorVersionNote));
        UpdateTableGroupOptions();
        RefreshCustomTable();
        TellTable($"已一键载入上次保存的 {added} 项修改器文件。引擎字段将自动续接，本局地址可重新搜值替换。");
    });

    void AutoTableDismiss_Click(object sender, RoutedEventArgs e) => HideAutoTableBanner();

    // Item 6: Human-friendly Access-Denied elevation helper & graceful game-exit cleanup
    static bool IsCurrentProcessElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    static bool IsAccessDeniedException(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is UnauthorizedAccessException) return true;
            if (cur is Win32Exception w32 && w32.NativeErrorCode == 5) return true;
            if (cur.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
                || cur.Message.Contains("拒绝访问", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    void ShowAccessDeniedBanner()
    {
        if (ProcessAlertBanner == null || ProcessAlertText == null) return;
        ProcessAlertText.Text = PanelLanguage.Current["Ux.AdminPrompt"];
        if (RestartAsAdminButton != null)
            RestartAsAdminButton.Visibility = IsCurrentProcessElevated() ? Visibility.Collapsed : Visibility.Visible;
        ProcessAlertBanner.Visibility = Visibility.Visible;
    }

    void HideProcessAlertBanner()
    {
        if (ProcessAlertBanner != null) ProcessAlertBanner.Visibility = Visibility.Collapsed;
    }

    void DismissProcessAlert_Click(object sender, RoutedEventArgs e) => HideProcessAlertBanner();

    void RestartAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
            };
            Process.Start(psi);
            Close();
        }
        catch (Win32Exception)
        {
            Tell("已取消管理员提权重启。");
        }
        catch (Exception ex)
        {
            Tell(ex.Message);
        }
    }

    async Task CheckLiveProcessExitAsync()
    {
        if (trainerOffline || busy || closing || handlingProcessExit) return;
        if (scanner?.Memory is not NativeMemorySource live || live.IsAlive) return;
        handlingProcessExit = true;
        busy = true;
        try
        {
            await Release();
            if (closing) return;
            Tell(PanelLanguage.Current["Ux.ProcessExitedNotice"]);
            EngineText.Text = PanelLanguage.Current["Main.SelectProcess"];
            await RefreshProcesses();
        }
        catch { }
        finally
        {
            busy = false;
            handlingProcessExit = false;
            if (!closing) RefreshView();
        }
    }
}


internal static class ShortcutFocus
{
    internal static bool IsEditor(object? target)
    {
        for (var node = target as DependencyObject; node != null;)
        {
            if (node is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox or ComboBox or ComboBoxItem)
                return true;
            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    internal static bool CanUndo(Key key, ModifierKeys modifiers, object? source, object? focused) =>
        key == Key.Z && modifiers == ModifierKeys.Control && !IsEditor(source) && !IsEditor(focused);

    internal static bool PlainEnter(KeyEventArgs e, bool allowControl = false) =>
        e.Key == Key.Enter && !e.IsRepeat && (Keyboard.Modifiers == ModifierKeys.None
            || allowControl && Keyboard.Modifiers == ModifierKeys.Control);
}
