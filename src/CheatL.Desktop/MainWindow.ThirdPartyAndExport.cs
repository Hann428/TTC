using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CheatL.Core;
using CheatL.Core.Standalone;
using CheatL.Core.ThirdParty;
using Microsoft.Win32;

namespace CheatL.Desktop;

public partial class MainWindow
{
    readonly ThirdPartyPatchRuntime thirdPartyRuntime = new();
    readonly List<ThirdPartyTrainerEntry> importedThirdPartyEntries = [];
    readonly Dictionary<string, string> thirdPartyLastStatus = new(StringComparer.Ordinal);
    readonly Dictionary<string, StagedExportRecord> stagedExportPool = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim thirdPartyOpGate = new(1, 1);
    long thirdPartySessionGen;
    NativeMemorySource? thirdPartyOwnedMemory;
    int thirdPartyOwnedPid;
    bool thirdPartyActionBusy;

    async Task RunThirdPartyPatchActionAsync(IMemorySource mem, ThirdPartyTrainerEntry entry, bool wantEnable, string? caveInputValue)
    {
        if (thirdPartyActionBusy || closing) return;
        thirdPartyActionBusy = true;
        long myGen = Volatile.Read(ref thirdPartySessionGen);
        int expectedPid = mem.ProcessId;
        long expectedTicks = mem.StartTicks;
        bool useDedicatedHandle = mem is NativeMemorySource;
        trainer?.Say($"{entry.Name}：正在后台定位并{(wantEnable ? "应用" : "还原")}三方补丁…");
        try
        {
            if (closing || Volatile.Read(ref thirdPartySessionGen) != myGen) return;
            string resMessage = await Task.Run(async () =>
            {
                await thirdPartyOpGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref thirdPartySessionGen) != myGen)
                        return "三方条目已清空，已中止操作。";
                    IMemorySource activeMem = mem;
                    NativeMemorySource? dedicated = null;
                    try
                    {
                        if (useDedicatedHandle)
                        {
                            dedicated = new NativeMemorySource(expectedPid);
                            activeMem = dedicated;
                        }
                        if (!activeMem.IsAlive || activeMem.ProcessId != expectedPid || activeMem.StartTicks != expectedTicks)
                            return "目标进程已退出或切换，已中止操作。";
                        if (caveInputValue != null)
                            return thirdPartyRuntime.ApplyCaveInputValue(activeMem, entry, caveInputValue).Message;
                        return (wantEnable
                            ? thirdPartyRuntime.Enable(activeMem, entry)
                            : thirdPartyRuntime.Disable(activeMem, entry.Id)).Message;
                    }
                    finally
                    {
                        dedicated?.Dispose();
                    }
                }
                finally
                {
                    thirdPartyOpGate.Release();
                }
            });
            if (closing || Volatile.Read(ref thirdPartySessionGen) != myGen) return;
            if (wantEnable && thirdPartyRuntime.IsActive(entry.Id)) TrainerSoundEffects.PlayLockOn();
            else if (!wantEnable && !thirdPartyRuntime.IsActive(entry.Id)) TrainerSoundEffects.PlayLockOff();
            thirdPartyLastStatus[entry.Id] = resMessage;
            trainer?.Say($"{entry.Name}：{resMessage}");
            Tell($"{entry.Name}：{resMessage}");
            RefreshTrainer();
        }
        catch (Exception ex)
        {
            if (closing || Volatile.Read(ref thirdPartySessionGen) != myGen) return;
            string errMsg = $"三方补丁执行失败：{ex.Message}";
            thirdPartyLastStatus[entry.Id] = errMsg;
            trainer?.Say($"{entry.Name}：{errMsg}");
            Tell($"{entry.Name}：{errMsg}");
            RefreshTrainer();
        }
        finally
        {
            thirdPartyActionBusy = false;
        }
    }

    async Task RestoreAllThirdPartySerializedAsync(bool clearImportedAfterRestore, Action? onCompletedUi = null)
    {
        if (clearImportedAfterRestore)
            Interlocked.Increment(ref thirdPartySessionGen);
        int fallbackPid = engineSnapshot?.ProcessId ?? 0;
        long fallbackTicks = engineSnapshot?.StartTicks ?? 0;
        IMemorySource? sharedMem = scanner is { Memory.IsAlive: true } ? scanner.Memory
            : numericTrainer is { Memory.IsAlive: true } ? numericTrainer.Memory
            : null;
        int sharedPid = sharedMem?.ProcessId ?? 0;
        long sharedTicks = sharedMem?.StartTicks ?? 0;
        bool sharedIsNative = sharedMem is NativeMemorySource;
        try
        {
            int restored = await Task.Run(async () =>
            {
                await thirdPartyOpGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    NativeMemorySource? dedicated = null;
                    try
                    {
                        IMemorySource? mem = sharedIsNative ? null : sharedMem;
                        int openPid = sharedIsNative ? sharedPid : (mem == null ? fallbackPid : 0);
                        long openTicks = sharedIsNative ? sharedTicks : fallbackTicks;
                        if (mem == null && openPid > 0)
                        {
                            try
                            {
                                dedicated = new NativeMemorySource(openPid);
                                if (openTicks == 0 || dedicated.StartTicks == openTicks)
                                    mem = dedicated;
                            }
                            catch { }
                        }
                        return thirdPartyRuntime.RestoreAll(mem);
                    }
                    finally
                    {
                        dedicated?.Dispose();
                    }
                }
                finally
                {
                    thirdPartyOpGate.Release();
                }
            });
            if (closing) return;
            if (restored > 0)
                Tell($"已还原 {restored} 项三方修改器代码补丁/联锁洞。");
            onCompletedUi?.Invoke();
            RefreshTrainer();
        }
        catch (Exception ex)
        {
            if (!closing) Tell($"还原三方补丁失败：{ex.Message}");
        }
    }

    sealed class StagedExportRecord
    {
        public required StandaloneTrainerEntry Entry { get; set; }
        public required string SourceBucket { get; set; } // "auto" | "imported" | "ce"
        public bool IsSelected { get; set; }
        public long Sequence { get; init; }
    }
    long stagedExportSeq;

    IMemorySource? AcquireLiveMemoryForThirdParty()
    {
        if (scanner is { Memory.IsAlive: true }) return scanner.Memory;
        if (numericTrainer is { Memory.IsAlive: true }) return numericTrainer.Memory;

        int pid = engineSnapshot?.ProcessId ?? 0;
        if (pid <= 0) return null;
        if (thirdPartyOwnedMemory != null && thirdPartyOwnedPid == pid && thirdPartyOwnedMemory.IsAlive)
            return thirdPartyOwnedMemory;

        thirdPartyOwnedMemory?.Dispose();
        thirdPartyOwnedMemory = null;
        thirdPartyOwnedPid = 0;
        try
        {
            thirdPartyOwnedMemory = new NativeMemorySource(pid);
            thirdPartyOwnedPid = pid;
            return thirdPartyOwnedMemory;
        }
        catch
        {
            return null;
        }
    }

    void DisposeThirdPartyState()
    {
        Interlocked.Increment(ref thirdPartySessionGen);
        bool locked = false;
        try
        {
            locked = thirdPartyOpGate.Wait(TimeSpan.FromSeconds(2));
            var mem = scanner?.Memory ?? numericTrainer?.Memory ?? thirdPartyOwnedMemory;
            thirdPartyRuntime.RestoreAll(mem);
        }
        catch { }
        finally
        {
            thirdPartyOwnedMemory?.Dispose();
            thirdPartyOwnedMemory = null;
            thirdPartyOwnedPid = 0;
            thirdPartyActionBusy = false;
            if (locked)
                thirdPartyOpGate.Release();
        }
    }

    EnginePlayer? AugmentPlayerWithThirdPartyEntries(EnginePlayer? player)
    {
        if (importedThirdPartyEntries.Count == 0) return player;
        var mem = AcquireLiveMemoryForThirdParty();
        var effectivePlayer = player ?? new EnginePlayer("third-party", 1, [], "三方载入修改项");
        var merged = new List<EngineAttribute>(effectivePlayer.Fields.Count + importedThirdPartyEntries.Count);
        merged.AddRange(effectivePlayer.Fields);

        foreach (var entry in importedThirdPartyEntries)
        {
            string fieldName = "tp:" + entry.Id;
            string note = thirdPartyLastStatus.TryGetValue(entry.Id, out string? recent) && !string.IsNullOrWhiteSpace(recent)
                ? recent
                : entry.StatusNote;

            if (entry.Kind is ThirdPartyEntryKind.AobBytePatch or ThirdPartyEntryKind.AutoAssemblerScript)
            {
                bool active = thirdPartyRuntime.IsActive(entry.Id);
                merged.Add(new EngineAttribute(
                    Name: fieldName,
                    Value: active ? "true" : "false",
                    Type: "Bool",
                    Label: $"{entry.SourceBadge} {entry.Name}",
                    Note: note,
                    CanTrialWrite: entry.CanExecute,
                    SourceName: entry.Name,
                    Group: TrainerRow.ThirdPartyCategory,
                    EditScope: "游戏开关",
                    EvidenceRank: 96,
                    WriteUnavailableReason: entry.CanExecute ? "" : note,
                    CanLock: false)
                {
                    StorageBinding = $"tp-patch:{entry.Id}"
                });
            }
            else if (entry.Kind == ThirdPartyEntryKind.PointerValue)
            {
                string valText = "—";
                bool readable = false;
                if (mem != null && ThirdPartyPatchRuntime.TryResolvePointerEntry(mem, entry, out ulong addr))
                {
                    var buf = new byte[Numbers.Size(entry.ValueKind)];
                    if (mem.Read(addr, buf, buf.Length))
                    {
                        valText = Numbers.Format(buf, entry.ValueKind);
                        readable = true;
                    }
                }
                merged.Add(new EngineAttribute(
                    Name: fieldName,
                    Value: valText,
                    Type: entry.ValueKind.ToString(),
                    Label: $"{entry.SourceBadge} {entry.Name}",
                    Note: note,
                    CanTrialWrite: entry.CanExecute && readable,
                    SourceName: entry.Name,
                    Group: TrainerRow.ThirdPartyCategory,
                    EvidenceRank: 95,
                    WriteUnavailableReason: readable ? "" : "指针链当前未命中有效地址",
                    CanLock: false)
                {
                    StorageBinding = $"tp-ptr:{entry.Id}"
                });
            }
            else if (entry.Kind == ThirdPartyEntryKind.CaveInputValue)
            {
                bool hasLiveSlot = thirdPartyRuntime.TryReadCaveSlotValue(mem, entry.Id, out string liveVal);
                string displayVal = hasLiveSlot
                    ? liveVal
                    : (!string.IsNullOrWhiteSpace(entry.DefaultValue) ? entry.DefaultValue : "1000");
                merged.Add(new EngineAttribute(
                    Name: fieldName,
                    Value: displayVal,
                    Type: entry.ValueKind.ToString(),
                    Label: $"{entry.SourceBadge} {entry.Name}",
                    Note: note,
                    CanTrialWrite: entry.CanExecute,
                    SourceName: entry.Name,
                    Group: TrainerRow.ThirdPartyCategory,
                    EditScope: hasLiveSlot ? "洞槽生效" : "写入型槽",
                    EvidenceRank: 95,
                    WriteUnavailableReason: entry.CanExecute ? "" : note,
                    CanLock: false)
                {
                    StorageBinding = $"tp-cave-input:{entry.Id}"
                });
            }
            else
            {
                merged.Add(new EngineAttribute(
                    Name: fieldName,
                    Value: "—",
                    Type: "String",
                    Label: $"{entry.SourceBadge} {entry.Name}",
                    Note: note,
                    CanTrialWrite: false,
                    SourceName: entry.Name,
                    Group: "其它已识别",
                    EvidenceRank: 5,
                    WriteUnavailableReason: note,
                    CanLock: false));
            }
        }

        return effectivePlayer with { Fields = merged };
    }

    bool TryHandleThirdPartyTrainerAction(TrainerAction action)
    {
        if (action.Action == "disable-all")
        {
            if (thirdPartyRuntime.ActiveCount > 0 || thirdPartyRuntime.DeployedCaveCount > 0 || thirdPartyActionBusy)
            {
                _ = RestoreAllThirdPartySerializedAsync(clearImportedAfterRestore: false);
            }
            return false; // let normal disable-all continue for TTC locks too
        }

        if (!action.Field.StartsWith("tp:", StringComparison.Ordinal))
            return false;

        string entryId = action.Field[3..];
        var entry = importedThirdPartyEntries.FirstOrDefault(e => e.Id == entryId);
        if (entry == null)
        {
            trainer?.Say("该三方修改条目已不存在。");
            return true;
        }

        var mem = AcquireLiveMemoryForThirdParty();
        if (mem == null || !mem.IsAlive)
        {
            trainer?.Say("请先连接正在运行的目标游戏进程后再启用三方功能。");
            return true;
        }

        if (entry.Kind is ThirdPartyEntryKind.AobBytePatch or ThirdPartyEntryKind.AutoAssemblerScript)
        {
            if (thirdPartyActionBusy)
            {
                trainer?.Say($"{entry.Name}：上一项三方补丁正在定位中，请稍候…");
                return true;
            }
            bool wantEnable = action.Action == "apply"
                ? action.Target.Equals("true", StringComparison.OrdinalIgnoreCase) || action.Target == "1"
                : !thirdPartyRuntime.IsActive(entry.Id);
            _ = RunThirdPartyPatchActionAsync(mem, entry, wantEnable, caveInputValue: null);
            return true;
        }

        if (entry.Kind == ThirdPartyEntryKind.CaveInputValue)
        {
            if (thirdPartyActionBusy)
            {
                trainer?.Say($"{entry.Name}：上一项三方补丁正在定位中，请稍候…");
                return true;
            }
            string valText = string.IsNullOrWhiteSpace(action.Target)
                ? (!string.IsNullOrWhiteSpace(entry.DefaultValue) ? entry.DefaultValue : "1000")
                : action.Target.Trim();
            bool wantDisable = action.Action == "disable";
            _ = RunThirdPartyPatchActionAsync(mem, entry, !wantDisable, caveInputValue: wantDisable ? null : valText);
            return true;
        }

        if (entry.Kind == ThirdPartyEntryKind.PointerValue)
        {
            if (!ThirdPartyPatchRuntime.TryResolvePointerEntry(mem, entry, out ulong addr))
            {
                trainer?.Say($"{entry.Name}：当前指针链尚未解析到有效地址，未写入。");
                return true;
            }
            try
            {
                var bytes = Numbers.Encode(action.Target, entry.ValueKind);
                if (!mem.Write(addr, bytes))
                {
                    trainer?.Say($"{entry.Name}：写入失败（可能需要管理员权限）。");
                    return true;
                }
                var readback = new byte[bytes.Length];
                string rb = mem.Read(addr, readback, readback.Length) ? Numbers.Format(readback, entry.ValueKind) : "?";
                string msg = $"已写入 {action.Target} @ 0x{addr:X}（回读 {rb}）";
                thirdPartyLastStatus[entry.Id] = msg;
                TrainerSoundEffects.PlayApply();
                trainer?.Say($"{entry.Name}：{msg}");
                RefreshTrainer();
            }
            catch (Exception ex)
            {
                trainer?.Say($"{entry.Name}：数值格式无效（{ex.Message}）。");
            }
            return true;
        }

        trainer?.Say($"{entry.Name}：{entry.StatusNote}");
        return true;
    }

    void OpenThirdPartyImportDialog()
    {
        var dialog = new Window
        {
            Title = "载入三方修改器（静态只读解析 · 不执行外部程序）",
            Width = 680,
            Height = 520,
            MinWidth = 540,
            MinHeight = 400,
            Owner = trainer ?? (Window)this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("ThemeCanvas"),
            Foreground = (Brush)FindResource("ThemeText"),
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        dialog.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("WorkbenchStyles.xaml", UriKind.Relative) });

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var intro = new TextBlock
        {
            Text = "选择单个三方修改器（.CT 表 / 非加壳 .exe / .cheatl.json）或包含修改器的目录。\n全程严格只读静态提取特征码、AA脚本与指针链，绝不运行任何第三方可执行文件；加壳/受保护程序将如实提示并跳过。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = (Brush)FindResource("ThemeMuted"),
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(intro, 0);
        root.Children.Add(intro);

        var pickerBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var pickFileBtn = new Button { Content = "选择文件 (.CT / .exe / .json)", Style = (Style)FindResource("WorkbenchButton") };
        var pickFolderBtn = new Button { Content = "选择修改器目录（吞噬目录）", Style = (Style)FindResource("WorkbenchButton") };
        var clearImportedBtn = new Button { Content = "清空已载入三方项", Style = (Style)FindResource("WorkbenchButton") };
        pickerBar.Children.Add(pickFileBtn);
        pickerBar.Children.Add(pickFolderBtn);
        var catalogButton = new Button { Content = PanelLanguage.Current["Catalog.Open"],
            Style = (Style)FindResource("WorkbenchButton"), ToolTip = PanelLanguage.Current["Catalog.Guide"] };
        pickerBar.Children.Add(catalogButton);
        pickerBar.Children.Add(clearImportedBtn);
        Grid.SetRow(pickerBar, 1);
        root.Children.Add(pickerBar);

        var listBox = new ListBox
        {
            Background = (Brush)FindResource("ThemeSurface"),
            Foreground = (Brush)FindResource("ThemeText"),
            BorderBrush = (Brush)FindResource("ThemeLine"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(listBox, 2);
        root.Children.Add(listBox);

        var footer = new DockPanel();
        var applyBtn = new Button
        {
            Content = "复刻到 TTC 快捷窗",
            Style = (Style)FindResource("WorkbenchButton"),
            Background = (Brush)FindResource("ThemeAccentFill"),
            Foreground = (Brush)FindResource("ThemeAccentOn"),
            IsEnabled = false
        };
        DockPanel.SetDock(applyBtn, Dock.Right);
        var cancelBtn = new Button { Content = "关闭", Style = (Style)FindResource("WorkbenchButton") };
        DockPanel.SetDock(cancelBtn, Dock.Right);
        var summaryText = new TextBlock
        {
            Text = importedThirdPartyEntries.Count > 0 ? $"当前已载入 {importedThirdPartyEntries.Count} 项三方功能" : "尚未选择文件或目录",
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = (Brush)FindResource("ThemeMuted")
        };
        footer.Children.Add(applyBtn);
        footer.Children.Add(cancelBtn);
        footer.Children.Add(summaryText);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        ThirdPartyImportReport? lastReport = null;

        void PopulateList(IReadOnlyList<ThirdPartyTrainerEntry> items)
        {
            listBox.Items.Clear();
            foreach (var item in items)
            {
                string tag = item.CanExecute ? "✔ 可启用" : "○ 仅参考";
                listBox.Items.Add($"{item.SourceBadge} [{tag}] {item.Name}  —  {item.StatusNote}");
            }
        }

        if (importedThirdPartyEntries.Count > 0)
            PopulateList(importedThirdPartyEntries);

        bool dialogClosed = false;
        dialog.Closed += (_, _) => dialogClosed = true;
        int loadGeneration = 0;

        async void LoadFromPath(string path, bool fromCatalog = false)
        {
            if (dialogClosed) return;
            int gen = ++loadGeneration;
            lastReport = null;
            listBox.Items.Clear();
            summaryText.Text = PanelLanguage.Current["Catalog.Read"];
            applyBtn.IsEnabled = false;
            try
            {
                ThirdPartyImportReport report;
                if (fromCatalog)
                {
                    var index=await Task.Run(()=>TrainerCatalogIndex.Read(path));
                    if (dialogClosed || gen!=loadGeneration) return;
                    var preview=new TrainerCatalogPreview(index) { Owner=dialog };
                    summaryText.Text=PanelLanguage.Current["Catalog.Guide"];
                    if (preview.ShowDialog()!=true || preview.Chosen is not { } row || dialogClosed || gen!=loadGeneration) return;
                    var folder=new OpenFolderDialog { Title=PanelLanguage.Current["Catalog.Preview"] };
                    if (folder.ShowDialog(dialog)!=true || dialogClosed || gen!=loadGeneration) return;
                    string rootPath=folder.FolderName;
                    summaryText.Text=PanelLanguage.Current["Catalog.Read"];
                    report=await Task.Run(()=>TrainerCatalogIndex.Preview(rootPath,row));
                }
                else report=await Task.Run(()=>ThirdPartyTrainerImporter.ImportPath(path));
                if (dialogClosed || gen != loadGeneration) return;
                lastReport = report;
                PopulateList(lastReport.Entries);
                summaryText.Text = lastReport.Summary;
                summaryText.Foreground = (Brush)FindResource(lastReport.IsPackedOrProtected ? "ThemeWarn" : "ThemeGood");
                applyBtn.IsEnabled = lastReport.Entries.Count > 0;
            }
            catch (Exception)
            {
                if (dialogClosed || gen != loadGeneration) return;
                summaryText.Text = PanelLanguage.Current[fromCatalog ? "Catalog.Changed" : "Ttc.InvalidPack"];
                summaryText.Foreground = (Brush)FindResource("ThemeError");
            }
        }

        catalogButton.Click += (_, _) =>
        {
            string caption=PanelLanguage.Current["Catalog.Open"];
            var picker=new OpenFileDialog { Title=caption, Filter=caption+" (*.json)|*.json", CheckFileExists=true };
            if (picker.ShowDialog(dialog)==true) LoadFromPath(picker.FileName,true);
        };

        pickFileBtn.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择三方修改器文件（只读静态解析）",
                Filter = "三方修改器与表 (*.ct;*.exe;*.cheatl.json)|*.ct;*.exe;*.cheatl.json|Cheat Engine 表 (*.ct)|*.ct|非加壳修改器 (*.exe)|*.exe|所有文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog(dialog) == true) LoadFromPath(dlg.FileName);
        };

        pickFolderBtn.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "选择包含三方修改器的目录（只读静态解析）" };
            if (dlg.ShowDialog(dialog) == true) LoadFromPath(dlg.FolderName);
        };

        clearImportedBtn.Click += (_, _) =>
        {
            int clearingGeneration = ++loadGeneration;
            lastReport = null;
            applyBtn.IsEnabled = false;
            importedThirdPartyEntries.Clear();
            thirdPartyLastStatus.Clear();
            foreach (string k in stagedExportPool.Where(kv => kv.Value.SourceBucket == "imported").Select(kv => kv.Key).ToArray())
                stagedExportPool.Remove(k);
            listBox.Items.Clear();
            summaryText.Text = "正在还原所有三方补丁并清空条目…";
            _ = RestoreAllThirdPartySerializedAsync(clearImportedAfterRestore: true, onCompletedUi: () =>
            {
                if (!dialogClosed && clearingGeneration == loadGeneration) summaryText.Text = "已清空三方修改条目并还原所有三方补丁。";
            });
        };

        applyBtn.Click += (_, _) =>
        {
            if (dialogClosed || !applyBtn.IsEnabled || lastReport == null || lastReport.Entries.Count == 0) return;
            foreach (var entry in lastReport.Entries)
            {
                if (!importedThirdPartyEntries.Any(e => e.Id == entry.Id))
                    importedThirdPartyEntries.Add(entry);
            }
            RefreshTrainer();
            trainer?.Say($"已载入 {lastReport.Entries.Count} 项三方功能至快捷窗（{lastReport.Entries.Count(e => e.CanExecute)} 项可直接启用）。");
            Tell(lastReport.Summary);
            dialog.DialogResult = true;
        };

        cancelBtn.Click += (_, _) => dialog.Close();
        dialog.Content = root;
        dialog.ShowDialog();
    }

    void SendAutoToExport_Click(object sender, RoutedEventArgs e)
    {
        var selectedRows = EngineFields.SelectedItems.OfType<EngineFieldRow>().ToArray();
        var explicitIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mem = AcquireLiveMemoryForThirdParty();
        foreach (var row in selectedRows)
        {
            var entry = ConvertEngineFieldToExportEntry(mem, row.Field,
                !string.IsNullOrWhiteSpace(row.Guess) && row.Guess != "待判断" ? row.Guess : row.DisplayName,
                row.Field.Value);
            UpsertStagedExport(entry, "auto", selectByDefault: true, forceSelect: true);
            explicitIds.Add(entry.Id);
        }

        if (explicitIds.Count > 0)
        {
            Tell($"已将 {explicitIds.Count} 项自动识别属性送入 TTC 独立修改器生成中心。");
            OpenStandaloneExportDialog(trainer?.PinnedRows ?? [], initialFilter: "auto", explicitSelectedIds: explicitIds, focusExplicitOnly: true);
        }
        else
        {
            OpenStandaloneExportDialog(trainer?.PinnedRows ?? [], initialFilter: "auto");
        }
    }

    void SendCandidatesToExport_Click(object sender, RoutedEventArgs e)
    {
        var selectedViews = CandidateGrid.SelectedItems.OfType<CandidateView>().DistinctBy(v => v.Id).ToArray();
        var mem = AcquireLiveMemoryForThirdParty();
        var explicitIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skippedHeap = 0;

        foreach (var v in selectedViews)
        {
            if (TryConvertCandidateToExportEntry(mem, v.Id, v.DisplayName, v.Current, out var entry) && entry != null)
            {
                UpsertStagedExport(entry, "ce", selectByDefault: true, forceSelect: true);
                explicitIds.Add(entry.Id);
            }
            else
            {
                skippedHeap++;
            }
        }

        if (selectedViews.Length > 0 && explicitIds.Count == 0 && skippedHeap > 0)
            Tell($"所选 {skippedHeap} 项类 CE 变化候选均为本局动态堆裸地址（重开游戏地址会变动），请改用静态偏移/指针链后再导出。");
        else if (explicitIds.Count > 0)
            Tell($"已将 {explicitIds.Count} 项类 CE 候选送入 TTC 独立修改器生成中心{(skippedHeap > 0 ? $"（另有 {skippedHeap} 项动态堆裸地址未纳入）" : "")}。");

        OpenStandaloneExportDialog(
            trainer?.PinnedRows ?? [],
            initialFilter: "ce",
            explicitSelectedIds: explicitIds.Count > 0 ? explicitIds : null,
            focusExplicitOnly: explicitIds.Count > 0,
            extraSkippedHeapCount: skippedHeap);
    }

    void OpenStandaloneExportFromCustomTable() => RunCustomTableAction(PrepareCustomTableExport);

    void PrepareCustomTableExport()
    {
        var selectedRows = customTablePanel.CustomTableGrid.SelectedItems.OfType<CustomTableRow>().ToArray();
        var mem = AcquireLiveMemoryForThirdParty();
        var explicitIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skippedHeap = 0;

        foreach (var ceRow in selectedRows)
        {
            if (TryConvertCustomTableRowToExportEntry(mem, ceRow, out var entry) && entry != null)
            {
                UpsertStagedExport(entry, "ce", selectByDefault: true, forceSelect: true);
                explicitIds.Add(entry.Id);
            }
            else
            {
                skippedHeap++;
            }
        }

        if (explicitIds.Count > 0)
            Tell($"已将选中的 {explicitIds.Count} 项类 CE 表属性送入 TTC 独立修改器生成中心{(skippedHeap > 0 ? $"（另有 {skippedHeap} 项本局裸地址已过滤）" : "")}。");

        OpenStandaloneExportDialog(
            trainer?.PinnedRows ?? [],
            initialFilter: selectedRows.Length > 0 ? "ce" : "all",
            explicitSelectedIds: explicitIds.Count > 0 ? explicitIds : null,
            focusExplicitOnly: explicitIds.Count > 0,
            extraSkippedHeapCount: skippedHeap);
    }

    void UpsertStagedExport(StandaloneTrainerEntry entry, string sourceBucket, bool selectByDefault, bool forceSelect = false)
    {
        if (stagedExportPool.TryGetValue(entry.Id, out var existing))
        {
            existing.Entry = entry;
            if (forceSelect) existing.IsSelected = true;
            return;
        }
        stagedExportPool[entry.Id] = new StagedExportRecord
        {
            Entry = entry,
            SourceBucket = sourceBucket,
            IsSelected = selectByDefault || forceSelect,
            Sequence = ++stagedExportSeq
        };
    }

    StandaloneTrainerEntry ConvertEngineFieldToExportEntry(IMemorySource? mem, EngineAttribute field, string title, string target)
    {
        string cleanTarget = !string.IsNullOrWhiteSpace(target) && target != "—"
            ? target
            : (field.Type == "Bool" ? "true" : field.Value);

        if (field.EditScale==1 && field.EditUnit.Length==0 && scanner != null && mem != null && scanner.TryGetCandidateTarget(field.Name, out ulong addr, out NumberKind nk, out _))
        {
            var ownerMod = mem.Modules.FirstOrDefault(m => addr >= m.Address && addr < m.Address + (ulong)m.Length);
            if (ownerMod != null)
            {
                return new StandaloneTrainerEntry(
                    Id: field.Name,
                    Name: title,
                    Kind: "pointer_scalar",
                    ModuleName: ownerMod.Name,
                    StaticOffset: addr - ownerMod.Address,
                    ValueKind: nk.ToString(),
                    TargetValue: cleanTarget);
            }
        }

        return new StandaloneTrainerEntry(
            Id: field.Name,
            Name: title,
            Kind: "engine_field",
            ValueKind: field.Type,
            TargetValue: cleanTarget,
            EngineFieldName: field.Name,
            EngineFieldType: field.Type) { EditScale=field.EditScale, EditUnit=field.EditUnit };
    }

    StandaloneTrainerEntry? ConvertThirdPartyToExportEntry(IMemorySource? mem, ThirdPartyTrainerEntry tp, string? overrideTarget)
    {
        if (!tp.CanExecute) return null;
        string target = !string.IsNullOrWhiteSpace(overrideTarget) && overrideTarget != "—"
            ? overrideTarget
            : (!string.IsNullOrWhiteSpace(tp.DefaultValue) ? tp.DefaultValue : "true");

        if (tp.Kind == ThirdPartyEntryKind.PointerValue)
        {
            return new StandaloneTrainerEntry(
                Id: tp.Id,
                Name: tp.Name,
                Kind: "pointer_scalar",
                ModuleName: tp.ModuleName,
                StaticOffset: tp.StaticOffset,
                PointerOffsets: tp.PointerOffsets,
                ValueKind: tp.ValueKind.ToString(),
                TargetValue: target);
        }

        if (tp.Kind == ThirdPartyEntryKind.AobBytePatch)
        {
            if (tp.Variants is { Count: > 0 })
            {
                if (ThirdPartyPatchRuntime.TryResolveVariantForStandaloneExport(mem, tp, out var rv) && rv != null)
                {
                    return new StandaloneTrainerEntry(
                        Id: tp.Id,
                        Name: tp.Name,
                        Kind: rv.IsCodeCave ? "aob_cave" : "aob_patch",
                        ModuleName: tp.ModuleName,
                        AobPattern: rv.AobPattern,
                        PatchOffset: rv.PatchOffset,
                        PatchHex: rv.PatchHex,
                        CaveHex: rv.CaveHex,
                        CaveReturnRelOffset: rv.CaveReturnRelOffset);
                }

                return new StandaloneTrainerEntry(
                    Id: tp.Id,
                    Name: tp.Name,
                    Kind: "fling_multi_switch",
                    ModuleName: tp.ModuleName,
                    AobPattern: tp.AobPattern,
                    TargetValue: "true",
                    FlingVariants: tp.Variants,
                    ThirdPartyEntry: tp);
            }

            if (tp.PatchBytes is { Length: > 0 } pb)
            {
                return new StandaloneTrainerEntry(
                    Id: tp.Id,
                    Name: tp.Name,
                    Kind: "aob_patch",
                    ModuleName: tp.ModuleName,
                    AobPattern: tp.AobPattern,
                    PatchOffset: tp.PatchOffset,
                    PatchHex: BitConverter.ToString(pb).Replace("-", " "));
            }
            if (ThirdPartyPatchRuntime.TryMeasureDynamicNopHex(mem, tp, out string measuredNopHex))
            {
                return new StandaloneTrainerEntry(
                    Id: tp.Id,
                    Name: tp.Name,
                    Kind: "aob_patch",
                    ModuleName: tp.ModuleName,
                    AobPattern: tp.AobPattern,
                    PatchOffset: tp.PatchOffset,
                    PatchHex: measuredNopHex);
            }
            // Never fabricate a fixed 5-byte NOP without measuring the live instruction width: defer to Scheme B runtime measurement.
            return new StandaloneTrainerEntry(
                Id: tp.Id,
                Name: tp.Name,
                Kind: "third_party_switch",
                ModuleName: tp.ModuleName,
                AobPattern: tp.AobPattern,
                PatchOffset: tp.PatchOffset,
                TargetValue: "true",
                ThirdPartyEntry: tp);
        }

        if (tp.Kind == ThirdPartyEntryKind.CaveInputValue)
        {
            int primarySlot = tp.CaveInput?.FallbackChains is { Count: > 0 } chs ? chs[0].SlotOffset : 0;
            return new StandaloneTrainerEntry(
                Id: tp.Id,
                Name: tp.Name,
                Kind: "fling_cave_input",
                ModuleName: tp.ModuleName,
                AobPattern: tp.AobPattern,
                ValueKind: tp.ValueKind.ToString(),
                TargetValue: target,
                SlotOffset: primarySlot,
                ThirdPartyEntry: tp);
        }

        if (tp.Kind == ThirdPartyEntryKind.AutoAssemblerScript)
        {
            var parsed = AutoAssemblerCompiler.ParseScript(tp.AssemblerScript);
            if (parsed.IsSupported && parsed.AllocName == null && mem != null)
            {
                var hits = ThirdPartyPatchRuntime.FindAobMatches(mem, parsed.AobPattern!, parsed.AobModule, maxHits: 2);
                if (hits.Count == 1)
                {
                    ulong site = unchecked((ulong)((long)hits[0].Address + parsed.PatchOffset));
                    var win = new byte[32];
                    if (mem.Read(site, win, win.Length)
                        && AutoAssemblerCompiler.TryCompileForLiveTarget(parsed, site, win, 0, out var patch, out _, out _, out _))
                    {
                        return new StandaloneTrainerEntry(
                            Id: tp.Id,
                            Name: tp.Name,
                            Kind: "aob_patch",
                            ModuleName: tp.ModuleName,
                            AobPattern: tp.AobPattern,
                            PatchOffset: tp.PatchOffset,
                            PatchHex: BitConverter.ToString(patch).Replace("-", " "));
                    }
                }
            }

            return new StandaloneTrainerEntry(
                Id: tp.Id,
                Name: tp.Name,
                Kind: "third_party_switch",
                ModuleName: tp.ModuleName,
                AobPattern: tp.AobPattern,
                TargetValue: "true",
                ThirdPartyEntry: tp);
        }

        return null;
    }

    bool TryConvertCustomTableRowToExportEntry(IMemorySource? mem, CustomTableRow ceRow, out StandaloneTrainerEntry? entry)
    {
        string targetVal = !string.IsNullOrWhiteSpace(ceRow.Target) ? ceRow.Target : ceRow.Reading.Value;
        if (targetVal == "—") targetVal = "";

        if (!ceRow.Entry.SessionOnly && !string.IsNullOrWhiteSpace(ceRow.Entry.EngineField))
        {
            entry = new StandaloneTrainerEntry(
                Id: ceRow.Entry.EngineField,
                Name: ceRow.Label,
                Kind: "engine_field",
                ValueKind: ceRow.Entry.ValueType,
                TargetValue: ceRow.Entry.Scaled && !string.IsNullOrWhiteSpace(ceRow.Target)
                    ? EngineValueFormat.Raw(ceRow.Entry.AsField(""),ceRow.Target) ?? throw new InvalidDataException(PanelLanguage.Current["Scale.Invalid"])
                    : targetVal,
                EngineFieldName: ceRow.Entry.EngineField,
                EngineFieldType: ceRow.Entry.ValueType) { EditScale=ceRow.Entry.EditScale, EditUnit=ceRow.Entry.EditUnit };
            return true;
        }

        string candId = ceRow.NumericLink?.Field ?? ceRow.Entry.Id;
        if (ceRow.NumericLink is { } link && mem != null
            && link.Scanner.TryGetCandidateTarget(link.Field, out ulong addr, out NumberKind nk, out _))
        {
            var ownerMod = mem.Modules.FirstOrDefault(m => addr >= m.Address && addr < m.Address + (ulong)m.Length);
            if (ownerMod != null)
            {
                entry = new StandaloneTrainerEntry(
                    Id: candId,
                    Name: ceRow.Label,
                    Kind: "pointer_scalar",
                    ModuleName: ownerMod.Name,
                    StaticOffset: addr - ownerMod.Address,
                    ValueKind: nk.ToString(),
                    TargetValue: targetVal);
                return true;
            }
        }

        entry = null;
        return false;
    }

    bool TryConvertCandidateToExportEntry(IMemorySource? mem, string candId, string label, string currentVal, out StandaloneTrainerEntry? entry)
    {
        string curVal = currentVal is { Length: > 0 } c && c != "—" ? c : "";
        if (scanner != null && mem != null && scanner.TryGetCandidateTarget(candId, out ulong addr, out NumberKind nk, out _))
        {
            var ownerMod = mem.Modules.FirstOrDefault(m => addr >= m.Address && addr < m.Address + (ulong)m.Length);
            if (ownerMod != null)
            {
                entry = new StandaloneTrainerEntry(
                    Id: candId,
                    Name: string.IsNullOrWhiteSpace(label) ? candId : label,
                    Kind: "pointer_scalar",
                    ModuleName: ownerMod.Name,
                    StaticOffset: addr - ownerMod.Address,
                    ValueKind: nk.ToString(),
                    TargetValue: curVal);
                return true;
            }
        }
        entry = null;
        return false;
    }

    static string ScaledExportTarget(TrainerRow row)
    {
        var field=row.Mode.Field;
        string shown=row.On ? row.EditorTarget : row.Target;
        if (string.IsNullOrWhiteSpace(shown) || shown=="—") return field.Value;
        return EngineValueFormat.Raw(field,shown) ?? throw new InvalidDataException(PanelLanguage.Current["Scale.Invalid"]);
    }

    int SyncAllSourcesIntoExportPool(IReadOnlyList<TrainerRow> pinnedRows)
    {
        var mem = AcquireLiveMemoryForThirdParty();
        int skippedHeap = 0;
        var pinnedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Quick Panel starred (★) rows -> split cleanly into "auto" vs "imported"
        foreach (var row in pinnedRows)
        {
            string fieldName = row.Mode.Field.Name;
            string target = !string.IsNullOrWhiteSpace(row.Target) && row.Target != "—"
                ? row.Target
                : (row.Mode.Field.Type == "Bool" ? "true" : row.Mode.Field.Value);

            if (fieldName.StartsWith("tp:", StringComparison.Ordinal))
            {
                string tpId = fieldName[3..];
                var tp = importedThirdPartyEntries.FirstOrDefault(e => e.Id == tpId);
                if (tp == null) continue;
                var converted = ConvertThirdPartyToExportEntry(mem, tp, target);
                if (converted != null)
                {
                    pinnedIds.Add(converted.Id);
                    UpsertStagedExport(converted, "imported", selectByDefault: true);
                }
            }
            else
            {
                if (row.Mode.Field.EditScale!=1 || row.Mode.Field.EditUnit.Length>0)
                    target=ScaledExportTarget(row);
                var converted = ConvertEngineFieldToExportEntry(mem, row.Mode.Field, row.DisplayTitle, target);
                pinnedIds.Add(converted.Id);
                UpsertStagedExport(converted, "auto", selectByDefault: true);
            }
        }

        // 2. All executable imported third-party items also enter the "imported" pool (starred checked by default, unstarred available to check!)
        foreach (var tp in importedThirdPartyEntries.Where(e => e.CanExecute))
        {
            if (pinnedIds.Contains(tp.Id)) continue;
            var converted = ConvertThirdPartyToExportEntry(mem, tp, null);
            if (converted != null)
                UpsertStagedExport(converted, "imported", selectByDefault: false);
        }

        // 3. Page 2 (类CE) 我的TTC表 starred / locked / tested items -> "ce" bucket
        foreach (var ceRow in customTableRows)
        {
            bool shouldSurface = ceRow.IsStarred || ceRow.IsLocked || !string.IsNullOrWhiteSpace(ceRow.Target);
            if (!shouldSurface) continue;
            if (TryConvertCustomTableRowToExportEntry(mem, ceRow, out var entry) && entry != null)
                UpsertStagedExport(entry, "ce", selectByDefault: ceRow.IsStarred || ceRow.IsLocked);
            else if (ceRow.IsStarred)
                skippedHeap++;
        }

        // 4. Page 2 (类CE) 变化候选 starred items -> "ce" bucket
        foreach (string candId in starredCandidateIds)
        {
            starredCandidateSnapshots.TryGetValue(candId, out var snap);
            if (TryConvertCandidateToExportEntry(mem, candId, snap?.DisplayName ?? candId, snap?.Current ?? "", out var entry) && entry != null)
                UpsertStagedExport(entry, "ce", selectByDefault: true);
            else
                skippedHeap++;
        }

        return skippedHeap;
    }

    static string FormatKindLabel(string kind) => kind switch
    {
        "aob_patch" => "单点代码补丁",
        "aob_cave" => "单点代码洞",
        "pointer_scalar" => "静态指针数值",
        "fling_multi_switch" => "三方多点开关",
        "fling_cave_input" => "三方联锁洞数值",
        "engine_field" => "引擎动态反射",
        "third_party_switch" => "三方脚本开关",
        _ => kind
    };

    // File export has a narrower contract than the workbench. Refuse an
    // unrepresentable selection before opening or replacing a destination.
    internal static CustomTablePack MakeFileExport(IReadOnlyList<StandaloneTrainerEntry> chosen,
        string title, string processName, DateTimeOffset now)
    {
        if (chosen.Count is 0 or > CustomTablePack.MaximumEntries)
            throw new InvalidDataException("文件版每次导出 1 至 256 项，请分批选择。");
        var entries = new List<CustomTableEntry>();
        var byName = new Dictionary<string,CustomTableEntry>(StringComparer.OrdinalIgnoreCase);
        var bindings = new HashSet<string>(StringComparer.Ordinal);
        string proc = processName.Trim();
        foreach (var source in chosen)
        {
            if (source == null || string.IsNullOrWhiteSpace(source.Kind) || string.IsNullOrWhiteSpace(source.Name)
                || string.IsNullOrWhiteSpace(source.ValueKind) || source.TargetValue == null)
                throw new InvalidDataException("文件版条目缺少名称、类型或目标。");
            string label = StandaloneTrainerExporter.CleanStandaloneDisplayName(source.Name).Trim().Normalize();
            bool engine = source.Kind.Equals("engine_field",StringComparison.OrdinalIgnoreCase);
            if (engine && string.IsNullOrWhiteSpace(source.EngineFieldName))
                throw new InvalidDataException("引擎条目缺少字段标识。");
            string identity = string.Join("\n",proc.ToUpperInvariant(),source.Kind,label.ToUpperInvariant(),
                engine ? source.EngineFieldName : "");
            string id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
            var entry = new CustomTableEntry(id,label,
                engine ? CustomTableBindingKind.EngineField : CustomTableBindingKind.SessionAddress,
                source.ValueKind, source.TargetValue, EngineField:engine ? source.EngineFieldName : null,
                Group:FormatKindLabel(source.Kind));
            if (engine)
                entry=entry.BindUnits(new(source.EngineFieldName,source.TargetValue,source.ValueKind,
                    EditScale:source.EditScale,EditUnit:source.EditUnit));
            if (byName.TryGetValue(label,out var previous))
            {
                if (previous == entry) continue;
                throw new InvalidDataException("同名修改项存在不同绑定或目标，请先处理冲突。");
            }
            if (engine && !bindings.Add(source.EngineFieldName))
                throw new InvalidDataException("同一字段存在多个修改项，请先处理冲突。");
            byName.Add(label,entry);
            entries.Add(entry);
        }
        var pack = new CustomTablePack(string.IsNullOrWhiteSpace(title) ? "TTC 文件版修改器" : title.Trim(),now,
            new CustomTableGameHint(proc),entries.AsReadOnly(),proc,"TTC 文件版修改器");
        pack.Write(Stream.Null);
        return pack;
    }

    void OpenStandaloneExportDialog(IReadOnlyList<TrainerRow> pinnedRows) =>
        OpenStandaloneExportDialog(pinnedRows, "all", null, false, 0);

    void OpenStandaloneExportDialog(
        IReadOnlyList<TrainerRow> pinnedRows,
        string initialFilter,
        HashSet<string>? explicitSelectedIds = null,
        bool focusExplicitOnly = false,
        int extraSkippedHeapCount = 0)
    {
        int skippedUnexportable;
        try { skippedUnexportable = SyncAllSourcesIntoExportPool(pinnedRows) + extraSkippedHeapCount; }
        catch (InvalidDataException error) { Tell(error.Message); return; }

        if (focusExplicitOnly && explicitSelectedIds is { Count: > 0 })
        {
            foreach (var rec in stagedExportPool.Values)
                rec.IsSelected = explicitSelectedIds.Contains(rec.Entry.Id);
        }

        var memForMeta = AcquireLiveMemoryForThirdParty();
        string exePathMeta = memForMeta?.ExecutablePath ?? "";
        string defaultGameTitle = !string.IsNullOrWhiteSpace(exePathMeta)
            ? Path.GetFileNameWithoutExtension(exePathMeta)
            : "我的游戏";
        string defaultProcName = !string.IsNullOrWhiteSpace(exePathMeta)
            ? Path.GetFileName(exePathMeta)
            : "";

        var dialog = new Window
        {
            Title = "TTC 修改器导出中心（EXE 独立版 · 文件版）",
            Width = 860,
            Height = 690,
            MinWidth = 680,
            MinHeight = 520,
            Owner = trainer?.IsVisible == true ? (Window)trainer : this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            UseLayoutRounding = true,
            Background = (Brush)FindResource("ThemeCanvas"),
            Foreground = (Brush)FindResource("ThemeText"),
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        dialog.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("WorkbenchStyles.xaml", UriKind.Relative) });

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: header + meta
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: source filter & quick-select bar
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: live EXE vs File comparison card
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 3: interactive checklist
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 4: export buttons & status

        var headerPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        headerPanel.Children.Add(new TextBlock
        {
            Text = "自动识别、三方导入与类 CE 修改项均汇集于此，支持直接导出 2 类修改器：① EXE 独立修改器（单文件或便携目录，脱离主程序运行）；② 文件版修改器（.ttc.json，轻量易分享，可在 TTC 中一键导入复用）。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = (Brush)FindResource("ThemeMuted"),
            Margin = new Thickness(0, 0, 0, 8)
        });

        var metaGrid = new Grid();
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var titleBox = new TextBox { Text = defaultGameTitle, Style = (Style)FindResource("WorkbenchTextBox"), Margin = new Thickness(6, 0, 12, 0) };
        var procBox = new TextBox { Text = defaultProcName, Style = (Style)FindResource("WorkbenchTextBox"), Margin = new Thickness(6, 0, 0, 0) };
        var l1 = new TextBlock { Text = "显示名称", VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("ThemeMuted") };
        var l2 = new TextBlock { Text = "目标进程", VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("ThemeMuted") };
        Grid.SetColumn(l1, 0); Grid.SetColumn(titleBox, 1); Grid.SetColumn(l2, 2); Grid.SetColumn(procBox, 3);
        metaGrid.Children.Add(l1); metaGrid.Children.Add(titleBox); metaGrid.Children.Add(l2); metaGrid.Children.Add(procBox);
        headerPanel.Children.Add(metaGrid);
        Grid.SetRow(headerPanel, 0);
        root.Children.Add(headerPanel);

        // Row 1: Source filter & 1-click scope selection toolbar
        var scopePanel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var filterBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var btnFilterAll = new Button { Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 4, 10, 4) };
        var btnFilterAuto = new Button { Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 4, 10, 4) };
        var btnFilterImp = new Button { Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 4, 10, 4) };
        var btnFilterCe = new Button { Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 12, 4), Padding = new Thickness(10, 4, 10, 4) };
        filterBar.Children.Add(btnFilterAll);
        filterBar.Children.Add(btnFilterAuto);
        filterBar.Children.Add(btnFilterImp);
        filterBar.Children.Add(btnFilterCe);

        var btnOnlyAuto = new Button { Content = "仅用自动", Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(8, 4, 8, 4), ToolTip = "只勾选「自动识别」来源的项，单独生成" };
        var btnOnlyImp = new Button { Content = "仅用导入", Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(8, 4, 8, 4), ToolTip = "只勾选「三方导入」来源的项，单独生成" };
        var btnOnlyCe = new Button { Content = "仅用类CE", Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(8, 4, 8, 4), ToolTip = "只勾选「类CE」来源的项，单独生成" };
        var btnCheckAll = new Button { Content = "合并全选", Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(8, 4, 8, 4), ToolTip = "勾选当前全部三路候选，合并生成一个修改器" };
        var btnCheckNone = new Button { Content = "清空勾选", Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(8, 4, 8, 4) };
        var btnClearPool = new Button { Content = "清空候选池", Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0, 0, 0, 4), Padding = new Thickness(8, 4, 8, 4) };
        filterBar.Children.Add(btnOnlyAuto);
        filterBar.Children.Add(btnOnlyImp);
        filterBar.Children.Add(btnOnlyCe);
        filterBar.Children.Add(btnCheckAll);
        filterBar.Children.Add(btnCheckNone);
        filterBar.Children.Add(btnClearPool);
        scopePanel.Children.Add(filterBar);

        var capSummary = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 2)
        };
        scopePanel.Children.Add(capSummary);
        Grid.SetRow(scopePanel, 1);
        root.Children.Add(scopePanel);

        // Row 2: Live Scheme A vs Scheme B Comparison Card
        var compareBox = new Border
        {
            Background = (Brush)FindResource("ThemeRaised"),
            BorderBrush = (Brush)FindResource("ThemeLine"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var compareStack = new StackPanel();
        var schemeALine = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)FindResource("ThemeText"), Margin = new Thickness(0, 0, 0, 4) };
        var schemeBLine = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)FindResource("ThemeText"), Margin = new Thickness(0, 0, 0, 4) };
        var fileModeLine = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)FindResource("ThemeText") };
        compareStack.Children.Add(schemeALine);
        compareStack.Children.Add(schemeBLine);
        compareStack.Children.Add(fileModeLine);
        compareBox.Child = compareStack;
        Grid.SetRow(compareBox, 2);
        root.Children.Add(compareBox);

        // Row 3: Interactive CheckBox list of staged candidates
        var listScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = (Brush)FindResource("ThemeSurface"),
            BorderBrush = (Brush)FindResource("ThemeLine"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var itemsHost = new StackPanel { Margin = new Thickness(6) };
        listScroll.Content = itemsHost;
        Grid.SetRow(listScroll, 3);
        root.Children.Add(listScroll);

        // Row 4: Footer export buttons & status
        var footer = new StackPanel();
        var statusLine = new TextBlock
        {
            Text = "",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = (Brush)FindResource("ThemeMuted"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var btnBar = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var exportABtn = new Button
        {
            Style = (Style)FindResource("WorkbenchButton"),
            Background = (Brush)FindResource("ThemeAccentFill"),
            Foreground = (Brush)FindResource("ThemeAccentOn")
        };
        var exportBBtn = new Button { Style = (Style)FindResource("WorkbenchButton") };
        var exportFileBtn = new Button { Style = (Style)FindResource("WorkbenchButton") };
        var closeBtn = new Button { Content = "关闭", Style = (Style)FindResource("WorkbenchButton"), Margin = new Thickness(0) };
        btnBar.Children.Add(exportABtn);
        btnBar.Children.Add(exportBBtn);
        btnBar.Children.Add(exportFileBtn);
        btnBar.Children.Add(closeBtn);
        footer.Children.Add(statusLine);
        footer.Children.Add(btnBar);
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        string activeFilter = initialFilter is "auto" or "imported" or "ce" ? initialFilter : "all";

        List<StandaloneTrainerEntry> CurrentCheckedEntries() =>
            stagedExportPool.Values
                .OrderBy(r => r.Sequence)
                .Where(r => r.IsSelected)
                .Select(r => r.Entry)
                .ToList();

        static string FormatSourceLabel(string bucket) => bucket switch
        {
            "auto" => "自动识别",
            "imported" => "三方导入",
            "ce" => "类CE",
            _ => "其他"
        };

        void StyleFilterButton(Button btn, bool active)
        {
            btn.Background = (Brush)FindResource(active ? "ThemeAccentFill" : "ThemeButtonFace");
            btn.Foreground = (Brush)FindResource(active ? "ThemeAccentOn" : "ThemeText");
        }

        void RefreshWorkbench()
        {
            var allRecords = stagedExportPool.Values.OrderBy(r => r.Sequence).ToList();
            int autoCnt = allRecords.Count(r => r.SourceBucket == "auto");
            int impCnt = allRecords.Count(r => r.SourceBucket == "imported");
            int ceCnt = allRecords.Count(r => r.SourceBucket == "ce");

            btnFilterAll.Content = $"全部 ({allRecords.Count})";
            btnFilterAuto.Content = $"自动识别 ({autoCnt})";
            btnFilterImp.Content = $"三方导入 ({impCnt})";
            btnFilterCe.Content = $"类CE ({ceCnt})";
            StyleFilterButton(btnFilterAll, activeFilter == "all");
            StyleFilterButton(btnFilterAuto, activeFilter == "auto");
            StyleFilterButton(btnFilterImp, activeFilter == "imported");
            StyleFilterButton(btnFilterCe, activeFilter == "ce");

            var checkedList = allRecords.Where(r => r.IsSelected).ToList();
            var assignedChecked = StandaloneTrainerExporter.AssignHotkeys(checkedList.Select(r => r.Entry).ToArray());
            var hotkeyById = new Dictionary<string, (string Num, string Main)>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < checkedList.Count && i < assignedChecked.Count; i++)
                hotkeyById[checkedList[i].Entry.Id] = (assignedChecked[i].HotkeyLabel, assignedChecked[i].MainKeyLabel);

            int checkedCount = checkedList.Count;
            int schemeACount = checkedList.Count(r => r.Entry.SupportsSchemeA);
            int schemeBOnlyCount = checkedCount - schemeACount;
            int chkAuto = checkedList.Count(r => r.SourceBucket == "auto");
            int chkImp = checkedList.Count(r => r.SourceBucket == "imported");
            int chkCe = checkedList.Count(r => r.SourceBucket == "ce");

            string skippedNote = skippedUnexportable > 0
                ? $"\n注：另有 {skippedUnexportable} 项类 CE 动态堆裸地址无法跨重启复用，已安全跳过（请先捕获写入指令打补丁或转静态指针）。"
                : "";
            capSummary.Text = allRecords.Count == 0
                ? "候选池暂无项：可在 2 窗点星标（★）、第 1 页自动识别多选送入，或在类 CE 多选已测好属性送入。" + skippedNote
                : $"已勾选 {checkedCount} / {allRecords.Count} 项（自动识别 {chkAuto} · 三方导入 {chkImp} · 类CE {chkCe}）" + skippedNote;
            capSummary.Foreground = (Brush)FindResource(checkedCount == 0 ? "ThemeWarn" : "ThemeGood");

            schemeALine.Text = $"• EXE 版（单文件原生 ~345 KiB · 零 .NET 依赖，将导出 {schemeACount} 项）：✅ 单点补丁/跳板、FLiNG 多点开关、联锁洞数值编辑与静态指针；❌ 不含动态反射项（跳过 {schemeBOnlyCount} 项）。";
            schemeBLine.Text = $"• EXE 版（便携独立目录 · 含轻量探针，将导出全部 {checkedCount} 项）：✅ 完整支持 EXE 单文件全部项 + Godot/Unity/Unreal/RTTI 动态反射与复杂脚本。";
            fileModeLine.Text = $"• 文件版（.ttc.json 修改器文件 · 体积仅数 KB，将导出全部 {checkedCount} 项）：✅ 便于分享与备份，在 TTC 中导入即可续接引擎字段与目标配置。";

            exportABtn.Content = $"导出 EXE 单文件 ({schemeACount}项)";
            exportABtn.IsEnabled = schemeACount > 0;
            exportABtn.ToolTip = $"将当前勾选的 {schemeACount} 项打包为带 TTC 图标的单文件原生 EXE（将跳过 {schemeBOnlyCount} 项动态反射项）。";

            exportBBtn.Content = $"导出 EXE 便携版 ({checkedCount}项)";
            exportBBtn.IsEnabled = checkedCount > 0;
            exportBBtn.ToolTip = $"将当前勾选的全部 {checkedCount} 项导出为带 TTC 图标的便携独立修改器目录。";

            exportFileBtn.Content = $"导出文件版 .ttc.json ({checkedCount}项)";
            exportFileBtn.IsEnabled = checkedCount > 0;
            exportFileBtn.ToolTip = $"将当前勾选的全部 {checkedCount} 项导出为轻量文件版修改器（.ttc.json），便于分享或在 TTC 中重新导入。";

            itemsHost.Children.Clear();
            var visible = activeFilter == "all"
                ? allRecords
                : allRecords.Where(r => r.SourceBucket == activeFilter).ToList();

            if (visible.Count == 0)
            {
                itemsHost.Children.Add(new TextBlock
                {
                    Text = "当前筛选分类下暂无候选项。",
                    Foreground = (Brush)FindResource("ThemeMuted"),
                    Margin = new Thickness(8, 12, 8, 12)
                });
                return;
            }

            foreach (var rec in visible)
            {
                var rowBorder = new Border
                {
                    Background = (Brush)FindResource(rec.IsSelected ? "ThemeRaised" : "ThemeSurface"),
                    BorderBrush = (Brush)FindResource(rec.IsSelected ? "ThemeAccent" : "ThemeLine"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 5, 8, 5),
                    Margin = new Thickness(0, 0, 0, 4)
                };

                var rowDock = new DockPanel();
                var removeBtn = new Button
                {
                    Content = "移出",
                    Style = (Style)FindResource("WorkbenchButton"),
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(6, 0, 0, 0),
                    FontSize = 11
                };
                DockPanel.SetDock(removeBtn, Dock.Right);
                removeBtn.Click += (_, _) =>
                {
                    stagedExportPool.Remove(rec.Entry.Id);
                    RefreshWorkbench();
                };

                string hkText = hotkeyById.TryGetValue(rec.Entry.Id, out var hk)
                    ? $"[{hk.Num} / {hk.Main}]"
                    : "[未勾选]";
                string modeTag = rec.Entry.SupportsSchemeA ? "方案A+B" : "仅方案B";
                string cleanTitle = StandaloneTrainerExporter.CleanStandaloneDisplayName(rec.Entry.Name);
                string valNote = rec.Entry.Kind is "fling_cave_input" or "pointer_scalar" && !string.IsNullOrWhiteSpace(rec.Entry.TargetValue)
                    ? $" · 默认 {rec.Entry.TargetValue}"
                    : "";

                var cb = new CheckBox
                {
                    IsChecked = rec.IsSelected,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)FindResource("ThemeText"),
                    Content = $"{hkText} [{FormatSourceLabel(rec.SourceBucket)}] {cleanTitle}   ({modeTag} · {FormatKindLabel(rec.Entry.Kind)}{valNote})"
                };
                cb.Checked += (_, _) => { rec.IsSelected = true; RefreshWorkbench(); };
                cb.Unchecked += (_, _) => { rec.IsSelected = false; RefreshWorkbench(); };

                rowDock.Children.Add(removeBtn);
                rowDock.Children.Add(cb);
                rowBorder.Child = rowDock;
                itemsHost.Children.Add(rowBorder);
            }
        }

        btnFilterAll.Click += (_, _) => { activeFilter = "all"; RefreshWorkbench(); };
        btnFilterAuto.Click += (_, _) => { activeFilter = "auto"; RefreshWorkbench(); };
        btnFilterImp.Click += (_, _) => { activeFilter = "imported"; RefreshWorkbench(); };
        btnFilterCe.Click += (_, _) => { activeFilter = "ce"; RefreshWorkbench(); };

        btnOnlyAuto.Click += (_, _) =>
        {
            foreach (var r in stagedExportPool.Values) r.IsSelected = r.SourceBucket == "auto";
            activeFilter = "auto";
            RefreshWorkbench();
        };
        btnOnlyImp.Click += (_, _) =>
        {
            foreach (var r in stagedExportPool.Values) r.IsSelected = r.SourceBucket == "imported";
            activeFilter = "imported";
            RefreshWorkbench();
        };
        btnOnlyCe.Click += (_, _) =>
        {
            foreach (var r in stagedExportPool.Values) r.IsSelected = r.SourceBucket == "ce";
            activeFilter = "ce";
            RefreshWorkbench();
        };
        btnCheckAll.Click += (_, _) =>
        {
            foreach (var r in stagedExportPool.Values) r.IsSelected = true;
            activeFilter = "all";
            RefreshWorkbench();
        };
        btnCheckNone.Click += (_, _) =>
        {
            foreach (var r in stagedExportPool.Values) r.IsSelected = false;
            RefreshWorkbench();
        };
        btnClearPool.Click += (_, _) =>
        {
            stagedExportPool.Clear();
            RefreshWorkbench();
        };

        exportABtn.Click += (_, _) =>
        {
            var chosen = CurrentCheckedEntries();
            if (chosen.Count == 0) return;
            var dlg = new SaveFileDialog
            {
                Title = "保存 TTC 独立修改器（方案 A · 单文件 EXE）",
                Filter = "TTC 独立修改器 (*.exe)|*.exe",
                FileName = $"{StandaloneTrainerExporter.SanitizeFileName(titleBox.Text)}-TTC独立修改器.exe",
                DefaultExt = ".exe"
            };
            if (dlg.ShowDialog(dialog) != true) return;
            try
            {
                var res = StandaloneTrainerExporter.ExportSchemeAExe(titleBox.Text, procBox.Text, chosen, dlg.FileName);
                statusLine.Text = res.Summary;
                statusLine.Foreground = (Brush)FindResource(res.Success ? "ThemeGood" : "ThemeWarn");
                if (res.Success)
                {
                    Tell(res.Summary);
                    trainer?.Say(res.Summary);
                }
            }
            catch (Exception ex)
            {
                statusLine.Text = $"导出失败：{ex.Message}";
                statusLine.Foreground = (Brush)FindResource("ThemeError");
            }
        };

        exportBBtn.Click += (_, _) =>
        {
            var chosen = CurrentCheckedEntries();
            if (chosen.Count == 0) return;
            var dlg = new OpenFolderDialog { Title = "选择 TTC 便携独立修改器输出目录（方案 B）" };
            if (dlg.ShowDialog(dialog) != true) return;
            try
            {
                string safeTitle = StandaloneTrainerExporter.SanitizeFileName(titleBox.Text);
                string outSub = Path.Combine(dlg.FolderName, $"{safeTitle}-TTC独立修改器");
                var res = StandaloneTrainerExporter.ExportSchemeBPortableFolder(
                    titleBox.Text, procBox.Text, chosen, outSub, AppContext.BaseDirectory);
                statusLine.Text = res.Summary;
                statusLine.Foreground = (Brush)FindResource(res.Success ? "ThemeGood" : "ThemeWarn");
                if (res.Success)
                {
                    Tell(res.Summary);
                    trainer?.Say(res.Summary);
                }
            }
            catch (Exception ex)
            {
                statusLine.Text = $"导出失败：{ex.Message}";
                statusLine.Foreground = (Brush)FindResource("ThemeError");
            }
        };

        exportFileBtn.Click += (_, _) =>
        {
            var chosen = CurrentCheckedEntries();
            if (chosen.Count == 0) return;
            CustomTablePack pack;
            try { pack = MakeFileExport(chosen,titleBox.Text,procBox.Text,DateTimeOffset.UtcNow); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                statusLine.Text = ex.Message;
                statusLine.Foreground = (Brush)FindResource("ThemeError");
                return;
            }
            var dlg = new SaveFileDialog
            {
                Title = "保存文件版修改器 (.ttc.json)",
                Filter = "TTC 修改器文件 (*.ttc.json)|*.ttc.json",
                FileName = $"{StandaloneTrainerExporter.SanitizeFileName(titleBox.Text)}-修改器.ttc.json",
                DefaultExt = ".ttc.json",
                OverwritePrompt = true
            };
            if (dlg.ShowDialog(dialog) != true) return;
            try
            {
                string targetPath = Path.GetFullPath(dlg.FileName);
                if (!targetPath.EndsWith(".ttc.json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("请以 .ttc.json 后缀保存文件版修改器。");
                WriteCustomTablePackAtomically(pack, targetPath);
                string okMsg = $"已导出文件版修改器（{pack.Entries.Count} 项）：{targetPath}";
                statusLine.Text = okMsg;
                statusLine.Foreground = (Brush)FindResource("ThemeGood");
                Tell(okMsg);
                trainer?.Say(okMsg);
            }
            catch (Exception ex)
            {
                statusLine.Text = $"文件版导出失败：{ex.Message}";
                statusLine.Foreground = (Brush)FindResource("ThemeError");
            }
        };

        closeBtn.Click += (_, _) => dialog.Close();
        RefreshWorkbench();
        dialog.Content = root;
        dialog.ShowDialog();
    }

    List<StandaloneTrainerEntry> BuildStandaloneExportEntries(IReadOnlyList<TrainerRow> pinnedRows)
    {
        SyncAllSourcesIntoExportPool(pinnedRows);
        return stagedExportPool.Values
            .OrderBy(r => r.Sequence)
            .Where(r => r.IsSelected)
            .Select(r => r.Entry)
            .ToList();
    }
}
