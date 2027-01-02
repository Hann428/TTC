using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using CheatL.Assistant;
using CheatL.Core;
using CheatL.Core.SaveFiles;
using Microsoft.Win32;

namespace CheatL.Desktop;

public partial class MainWindow
{
    List<SaveEditRow> saveRows = [];
    SaveDraftSet<SaveEditRow> saveDrafts = new();
    readonly DraftHistory<SaveEditRow> saveHistory = new();
    readonly OpeningBackup saveOpening = new();
    SaveFieldQuery saveQuery = new("");
    int saveEditableCount, saveUnresolvedCount, saveStatusFilter;
    bool saveHasClues, showSaveClues;
    SaveDocument? saveDocument;
    SavePreview? savePreview;
    SaveBackupInfo? comparedSaveBackup;
    SaveBackupManager? saveBackups;
    UnityPlayerPrefsDocument? playerPrefsDocument;
    UnityPlayerPrefsPreview? playerPrefsPreview;
    UnityPlayerPrefsStore? playerPrefsStore;
    ICollectionView? saveFieldView;
    HashSet<SaveFieldNode>? saveNodeScope;
    IReadOnlyList<SaveClusterMatch> lastSaveClusters = [];
    BinarySaveSchema? activeBinarySchema;
    bool activeBinarySchemaEphemeral;
    string? activeBinarySchemaFilePath;
    SaveDecryptionOptions? activeSaveDecryptionOptions;
    string? activeSaveDecryptionFilePath;
    List<BinaryScalarFieldSpec> lastBinaryDiffSpecs = [];
    bool saveEditorBusy;
    bool suppressingSaveCandidateSelection;
    bool readingSelectedSave, resettingSaveDrafts;
    string? queuedSavePath;
    CancellationTokenSource? automaticSaveLookup;
    string? automaticSavePath;
    string? activeMatchedSavePath;
    bool automaticSaveList;

    sealed class SaveBackupChoice(SaveBackupInfo backup) : INotifyPropertyChanged
    {
        public SaveBackupInfo Backup { get; } = backup;
        public string Created => $"{Backup.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        public string Fingerprint => Backup.Sha256;
        public string BackupPath => Backup.BackupPath;
        public string Label => $"{Created} · {Fingerprint[..8]}";
        public string Verification { get; private set; } = PanelLanguage.Current["SaveUi.Unchecked"];
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetVerification(string status)
        {
            Verification = status;
            PropertyChanged?.Invoke(this, new(nameof(Verification)));
        }
    }

    sealed record PlayerPrefsBackupChoice(UnityPlayerPrefsBackup Backup, bool ExactHashMatch = true)
    {
        public string Created => $"{Backup.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        public string Fingerprint => Backup.Sha256;
        public string BackupPath => Backup.BackupPath;
        public string Label => ExactHashMatch
            ? $"{Created} · {Fingerprint[..8]}"
            : $"{Created} · {Fingerprint[..8]} (历史版本)";
        public string Verification => ExactHashMatch
            ? PanelLanguage.Current["SaveUi.CheckAtRestore"]
            : "版本与当前不同（可历史还原）";
    }

    sealed record SaveDiffRow(string Field, string Path, string Before, string After,
        string ChangeKey = "SaveUi.Modified", int? FileOffset = null)
    {
        public string Change => Delta ?? PanelLanguage.Current[ChangeKey];
        public string? Delta { get; init; }
        public bool NumericChange { get; init; }
    }

    sealed record SaveCandidateChoice(string Path, string? CustomLabel = null)
    {
        public string Label { get; } = CustomLabel ?? FormatCandidateLabel(Path);

        static string FormatCandidateLabel(string filePath)
        {
            string file = System.IO.Path.GetFileName(filePath);
            string dir = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(filePath)) ?? "";
            try
            {
                var info = new FileInfo(filePath);
                if (info.Exists)
                {
                    string size = info.Length >= 1024 * 1024
                        ? $"{info.Length / (1024d * 1024d):0.0} MB"
                        : info.Length >= 1024
                            ? $"{info.Length / 1024d:0.0} KB"
                            : $"{info.Length} B";
                    string modified = info.LastWriteTime.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                    return string.IsNullOrEmpty(dir)
                        ? $"{file} · {size} · {modified}"
                        : $"{file} · {size} · {modified} · {dir}";
                }
            }
            catch { }
            return string.IsNullOrEmpty(dir) ? file : $"{file} · {dir}";
        }
    }

    sealed class SaveEditRow(SaveFieldNode node, string label, IReadOnlyDictionary<string,string>? owners = null) : INotifyPropertyChanged
    {
        string labelText = label;
        string target = node.RawValue;
        bool included;
        public IReadOnlyDictionary<string,string>? Owners => owners;
        public SaveFieldNode Node => node;
        public string Label => labelText;
        public void UpdateLabel(string newLabel)
        {
            if (string.IsNullOrWhiteSpace(newLabel) || string.Equals(labelText, newLabel, StringComparison.Ordinal)) return;
            labelText = newLabel;
            Notify(nameof(Label));
        }
        public string DisplayKey => node.DisplayKey;
        public string Path => node.Path;
        public string ValueType => node.ValueType;
        public string TypeHelp => SaveEditorPanel.ExplainType(ValueType, CanEdit);
        bool? playerOrCore;
        public bool PlayerOrCore => playerOrCore ??= SaveFieldTranslator.IsPlayerOrCoreEditable(node, owners);
        public bool MatchesStatus(int status) => status switch
        {
            1 => CanEdit,
            2 => IsEdited,
            3 => PlayerOrCore,
            _ => true
        };
        public string RawValue => node.RawValue;
        public string ReadOnlyReason => node.CanEdit ? PanelLanguage.Current["SaveUi.KeepFormat"]
            : string.IsNullOrEmpty(node.ReadOnlyReason) ? PanelLanguage.Current["SaveUi.ReadOnlyHint"] : node.ReadOnlyReason;
        public bool CanEdit => node.CanEdit;
        public string Editability => CanEdit ? PanelLanguage.Current["SaveUi.Editable"] : PanelLanguage.Current["SaveUi.ReadOnly"];
        public bool HasDraft => CanEdit && RawValue != Target;
        public bool IsEdited => HasDraft && Included;
        public bool Included
        {
            get => included;
            set
            {
                if (!CanEdit || value == included) return;
                included = value;
                Notify();
                Notify(nameof(IsEdited));
            }
        }
        public bool IsBooleanField => CanEdit && ValueType.Equals("Boolean", StringComparison.OrdinalIgnoreCase)
            || (CanEdit && ValueType.Equals("Bool", StringComparison.OrdinalIgnoreCase));
        public bool BoolTarget
        {
            get => Target.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || Target.Trim() == "1";
            set
            {
                if (!CanEdit) return;
                bool useDigit = RawValue is "0" or "1";
                Target = useDigit ? (value ? "1" : "0") : (value ? "true" : "false");
            }
        }
        public string Target
        {
            get => target;
            set
            {
                if (!CanEdit || value == target) return;
                target = value;
                Included = target != RawValue;
                Notify();
                Notify(nameof(BoolTarget));
                Notify(nameof(HasDraft));
                Notify(nameof(IsEdited));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        void Notify([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
    }

    SaveBackupManager SaveBackups
    {
        get
        {
            if (saveBackups != null) return saveBackups;
            return saveBackups = new(LocalSaveBackupPath());
        }
    }

    UnityPlayerPrefsStore PlayerPrefsStore => playerPrefsStore ??= new(LocalSaveBackupPath());

    static string LocalSaveBackupPath()
    {
        return Path.Combine(UserDataPaths.Root, "backups");
    }

    static partial void ConfigureSaveSchemaPath(ref string path);
    partial void OnSaveFileRead(string path);

    static string LocalSaveSchemaPath()
    {
        string path = Path.Combine(UserDataPaths.Root, "save-schemas");
        ConfigureSaveSchemaPath(ref path);
        return path;
    }

    void InitializeSaveEditor()
    {
        InitializeDataTableEditor();
        BindSaveFields();
        SaveEditor.FilterChanged += RefreshSaveFilter;
        SaveEditor.SaveFields.RowEditEnding += (_, _) => QueueLargeSaveRefresh();
        SaveEditor.StructureSelected += SelectSaveStructure;
        SaveEditor.SaveFields.SelectionChanged += (_, _) => RefreshSaveLocator();
        SaveEditor.BackupSelected += SelectSaveBackup;
        SaveEditor.Command += SaveCommandRequested;
        SaveEditor.FileDropped += async droppedPath =>
        {
            if (closing) return;
            try
            {
                if (Directory.Exists(droppedPath))
                    await RunSaveCommand("folder", droppedPath);
                else if (File.Exists(droppedPath))
                    await RunSaveCommand("open", droppedPath);
            }
            catch (Exception ex) { if (!closing) SaveEditor.SaveStatus.Text = ex.Message; }
        };
        SaveEditor.BatchRequested += async (operation, value) => await RunSaveCommand("batch-" + operation, value);
        SaveEditor.ApplyRow += async item =>
        {
            if (item is not SaveEditRow row) return;
            try { await RunSaveCommand("write-row", singleRow: row); }
            catch (Exception ex) { if (!closing) SaveEditor.SaveStatus.Text = ex.Message; }
        };
        SaveEditor.SaveCandidateSelected += () =>
        {
            if (suppressingSaveCandidateSelection || closing) return;
            if (SaveEditor.SaveCandidates.SelectedItem is not SaveCandidateChoice picked) return;
            if (saveEditorBusy || dataTableBusy)
            {
                if (readingSelectedSave) queuedSavePath = picked.Path;
                else SyncSaveCandidateSelectionToCurrentDocument();
                return;
            }
            if (HasPendingSaveEditorDraft)
            {
                SyncSaveCandidateSelectionToCurrentDocument();
                PanelLanguage.Bind(SaveEditor.SaveStatus, TextBlock.TextProperty, "SaveUi.Pending");
                return;
            }
            // Invalidate any in-flight background auto-open BEFORE the same-path short-circuit (A -> B -> A race).
            saveOpenEpoch++;
            automaticSaveLookup?.Cancel();
            SaveEditor.SaveDirectoryPath.Text = Path.GetDirectoryName(picked.Path) ?? "";
            if (saveDocument != null && string.Equals(saveDocument.FilePath, picked.Path, StringComparison.OrdinalIgnoreCase)) return;
            _ = RunSaveCommand("candidate");
        };
        SaveEditor.SaveDiff.SelectionChanged += (_, _) => RefreshSaveClusterActions();
        SaveEditor.IsVisibleChanged += (_, _) =>
        {
            if (SaveEditor.IsVisible && scanner != null && connectionInspection.HasValue)
            {
                _ = DiscoverConnectedSaves(scanner.Memory.ExecutablePath);
                _ = DiscoverConnectedDataTables(scanner.Memory.ExecutablePath);
            }
        };
    }

    void BindSaveFields()
    {
        ResetSlotDiff();
        ClearBridgeResults();
        saveDrafts = new();
        saveHistory.Clear();
        saveEditableCount = saveRows.Count(row => row.CanEdit);
        saveUnresolvedCount = saveRows.Count(row => row.CanEdit && SaveFieldTranslator.IsUnresolvedLabel(row.Label));
        saveHasClues = saveRows.Any(IsRawBinaryClueRow);
        ReadSaveFilter();
        var view = CollectionViewSource.GetDefaultView(saveRows);
        // Live shaping subscribes to three properties on every row on each filter reset.
        // Large grids already track edits via SaveEditChanged; refresh only when membership may change.
        if (saveRows.Count > SaveEditorPanel.LargeThreshold) RefreshLargeSaveView(view);
        else view.Filter = item => item is SaveEditRow row && MatchesSaveFilter(row);
        if (saveRows.Count <= SaveEditorPanel.LargeThreshold && view is ICollectionViewLiveShaping { CanChangeLiveFiltering: true } live)
        {
            live.LiveFilteringProperties.Add(nameof(SaveEditRow.IsEdited));
            live.LiveFilteringProperties.Add(nameof(SaveEditRow.Target));
            live.LiveFilteringProperties.Add(nameof(SaveEditRow.Label));
            live.IsLiveFiltering = true;
        }
        saveFieldView = view;
        SaveEditor.SaveFields.ItemsSource = view;
        RefreshSaveActions();
    }

    bool largeRefreshQueued;

    void QueueLargeSaveRefresh()
    {
        if (largeRefreshQueued || saveRows.Count <= SaveEditorPanel.LargeThreshold ||
            (saveQuery.Text.Length == 0 && saveStatusFilter != 2)) return;
        var view = saveFieldView;
        largeRefreshQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            largeRefreshQueued = false;
            if (view != null && view == saveFieldView && view is not IEditableCollectionView { IsEditingItem: true })
                RefreshLargeSaveView(view);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    void RefreshLargeSaveView(ICollectionView view)
    {
        if (saveQuery.Text.Length == 0 && saveNodeScope == null && saveStatusFilter <= 0 && !changesOnly
            && (!IsUnknownReadOnlySave() || showSaveClues))
        {
            if (view.Filter != null) view.Filter = null;
        }
        else if (view.Filter == null) view.Filter = item => item is SaveEditRow row && MatchesSaveFilter(row);
        else view.Refresh();
    }

    void ReadSaveFilter()
    {
        string text = SaveEditor.SaveFieldFilter.Text.Trim();
        if (text != saveQuery.Text) saveQuery = new(text);
        changesOnly=SaveEditor.SlotOnly.IsChecked==true;
        saveStatusFilter = SaveEditor.SaveFieldStatus.SelectedIndex;
        showSaveClues = SaveEditor.ShowRawBinaryClues.IsChecked == true;
    }

    void RefreshSaveFilter()
    {
        SaveEditor.SaveFields.CommitEdit(DataGridEditingUnit.Cell, true);
        SaveEditor.SaveFields.CommitEdit(DataGridEditingUnit.Row, true);
        ReadSaveFilter();
        if (saveFieldView != null && saveRows.Count > SaveEditorPanel.LargeThreshold) RefreshLargeSaveView(saveFieldView);
        else saveFieldView?.Refresh();
        UpdateUnknownBinarySurface();
    }

    void UpdateUnknownBinarySurface()
    {
        bool showGuide = IsUnknownReadOnlySave()
            && SaveEditor.ShowRawBinaryClues.IsChecked != true
            && string.IsNullOrWhiteSpace(SaveEditor.SaveFieldFilter.Text)
            && saveNodeScope == null;
        SaveEditor.ShowBinaryGuidance(showGuide, encrypted: saveDocument?.IsEncryptedReadOnly == true);
    }

    static bool IsRawBinaryClueRow(SaveEditRow row) =>
        !row.CanEdit && (row.Path.StartsWith("/raw/", StringComparison.Ordinal)
            || row.Path.StartsWith("/info/", StringComparison.Ordinal)
            || string.Equals(row.ValueType, "相邻数值候选", StringComparison.Ordinal));

    bool IsUnknownReadOnlySave() =>
        saveDocument != null && saveEditableCount == 0
        && (saveDocument.Format == SaveFormat.Unknown || saveHasClues);

    bool MatchesSaveFilter(SaveEditRow row)
    {
        if (saveNodeScope != null && !saveNodeScope.Contains(row.Node)) return false;
        if (changesOnly && !changedPaths.Contains(row.Path)) return false;
        if (!row.MatchesStatus(saveStatusFilter)) return false;
        if (saveQuery.Text.Length == 0 && saveNodeScope == null && IsUnknownReadOnlySave()
            && !showSaveClues && IsRawBinaryClueRow(row)) return false;
        return saveQuery.Matches(row.Node, row.Label, row.Target);
    }

    void SelectSaveStructure()
    {
        saveNodeScope = SaveEditor.SelectedStructure is { Path.Length: > 0 } selected
            ? new HashSet<SaveFieldNode>(SaveLeafFields([selected]), ReferenceEqualityComparer.Instance) : null;
        RefreshSaveFilter();
        if (SaveEditor.SelectedStructure is not { Children.Count: 0 } field) return;
        var row = SaveEditor.SaveFields.Items.OfType<SaveEditRow>().FirstOrDefault(candidate => ReferenceEquals(candidate.Node, field));
        if (row == null) return;
        SaveEditor.SaveFields.SelectedItem = row;
        SaveEditor.SaveFields.ScrollIntoView(row);
    }

    void SelectSaveBackup()
    {
        if (comparedSaveBackup != null
            && (SaveEditor.SaveBackupHistory.SelectedItem as SaveBackupChoice)?.Backup != comparedSaveBackup)
        {
            InvalidateSavePreview();
            SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.BackChanged"];
        }
        RefreshSaveActions();
    }

    async void SaveCommandRequested(string command)
    {
        if (closing) return;
        try
        {
            if (!command.StartsWith("table-", StringComparison.Ordinal)) await RunSaveCommand(command);
        }
        catch (Exception ex)
        {
            if (!closing) SaveEditor.SaveStatus.Text = ex.Message;
        }
    }

    async Task RunSaveCommand(string command, string? selectedPath = null, Action<string>? copyText = null, SaveEditRow? singleRow = null)
    {
        if (saveEditorBusy || dataTableBusy || closing) return;
        if (command == "slot-locate") {LocateSlotChange();return;}
        if (command == "save-bridge") { await FindSaveBridge(); return; }
        if (command == "bridge-next") { SelectBridgeMatch(bridgeIndex+1); return; }
        if (command == "bridge-close") { ClearBridgeResults(); return; }
        if (command == "save-help")
        {
            ModeTabs.SelectedItem = AssistantModeTab;
            AssistantTabs.SelectedIndex = 0;
            if (AiPanel.Question.Text.Length == 0 && !AiPanel.Question.IsReadOnly)
            {
                AiPanel.TaskChoice.SelectedIndex = 1;
                AiPanel.Question.Text = PanelLanguage.Message("Save.HelpDraft",SaveEditor.SaveHelpText.Text);
            }
            AiPanel.Question.Focus();
            return;
        }
        if (command == "write-row" && (singleRow is not { IsEdited: true } || !saveRows.Contains(singleRow))) return;
        if (command is "undo" or "redo")
        {
            ReplaySaveEdit(command == "redo");
            return;
        }
        if (command is "reset-one" or "reset-all")
        {
            ResetSaveDrafts(command == "reset-all");
            return;
        }
        if (command is ("restore" or "restore-original") && HasPendingSaveEditorDraft)
        {
            PanelLanguage.Bind(SaveEditor.SaveStatus, TextBlock.TextProperty, "Draft.BeforeRestore");
            return;
        }
        if (command is ("open" or "candidate" or "playerprefs") && HasPendingSaveEditorDraft)
        {
            SyncSaveCandidateSelectionToCurrentDocument();
            PanelLanguage.Bind(SaveEditor.SaveStatus, TextBlock.TextProperty, "SaveUi.Pending");
            return;
        }
        if (command is "open" or "candidate" or "folder" or "discover" or "playerprefs"
            or "write" or "quick-write" or "write-row" or "restore" or "restore-original"
            or "binary-load-schema" or "binary-promote-diff" or "binary-guide-values" or "binary-guide-peer-diff")
        {
            saveOpenEpoch++;
            automaticSaveLookup?.Cancel();
        }
        saveEditorBusy = true;
        SaveEditor.IsEnabled = false;
        string? completedChange = null;
        SaveBackupChoice? checkedBackup = null;
        try
        {
            switch (command)
            {
                case "batch-set":
                case "batch-add":
                case "batch-multiply":
                    ApplyFilteredDrafts(command, selectedPath ?? "");
                    break;
                case "structured-compare" when saveDocument is { } source && source.Fields.Count > 0:
                    var peer = selectedPath;
                    if (peer == null)
                    {
                        var picker = new OpenFileDialog { Title = PanelLanguage.Current["Wave18.Choose"] };
                        if (picker.ShowDialog(this) != true) return;
                        peer = picker.FileName;
                    }
                    await CompareSlots(source,peer);
                    break;
                case "binary-compare" when saveDocument is { } first && SaveEditor.BinaryReviewPanel.Visibility == Visibility.Visible:
                    await RunBinaryComparePickerAsync(first, selectedPath);
                    break;
                case "binary-hud-values" when saveDocument != null:
                    var numbers = CurrentPanelReadings().Select(r => r.Current)
                        .Where(n => n == decimal.Truncate(n) && n >= long.MinValue && n <= long.MaxValue).Distinct().Take(16).ToArray();
                    if (numbers.Length < 2) throw new InvalidOperationException(PanelLanguage.Current["SaveUi.TwoReadings"]);
                    SaveEditor.BinaryClusterValues.Text = string.Join(", ", numbers.Select(n => n.ToString("0", System.Globalization.CultureInfo.InvariantCulture)));
                    SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.ReadingsFilled"];
                    break;
                case "binary-cluster" when saveDocument is { } clusterDoc && SaveEditor.BinaryReviewPanel.Visibility == Visibility.Visible:
                    await FindSaveValueClusters(clusterDoc);
                    break;
                case "binary-cross-memory" when saveDocument is { } crossDoc && lastSaveClusters.Count > 0:
                    await CrossMatchSaveClusterToLiveMemory(crossDoc);
                    break;
                case "binary-send-page2-anchor" when saveDocument is { } anchorDoc:
                    await SendSaveValuesToPage2AnchorAsync(anchorDoc);
                    break;
                case "binary-expand-tools":
                    SaveEditor.SaveToolsExpander.IsExpanded = !SaveEditor.SaveToolsExpander.IsExpanded;
                    break;
                case "binary-load-schema" when saveDocument != null:
                    await LoadBinarySaveSchemaAsync(selectedPath);
                    break;
                case "binary-save-schema" when activeBinarySchema != null:
                    ExportBinarySaveSchema(selectedPath);
                    break;
                case "binary-promote-diff" when saveDocument != null && lastBinaryDiffSpecs.Count > 0:
                    await PromoteBinaryDiffOffsetsToEditableAsync();
                    break;
                case "binary-guide-values" when saveDocument != null:
                    await LocateGuideBinaryValuesToEditableAsync();
                    break;
                case "binary-guide-peer-diff" when saveDocument != null:
                    await CompareWithGuidePeerAndPromoteAsync();
                    break;
                case "ai-translate-fields":
                    await TranslateUnknownSaveFieldsAsync();
                    break;
                case "binary-scan" when saveDocument != null:
                    CandidateKeyword.Text = SaveEditor.SaveFieldFilter.Text;
                    ModeTabs.SelectedItem = ManualScanTab;
                    break;
                case "binary-review" when saveDocument is { } evidence:
                    string description = SaveFileBinaryDiff.Describe(evidence);
                    ShowLocalDraft(description, table: false);
                    SaveEditor.SaveStatus.Text = PanelLanguage.Message("SaveUi.FileHeader", SaveFileBinaryDiff.LocalHeaderHex(evidence));
                    break;
                case "open":
                    var file = selectedPath;
                    if (file == null)
                    {
                        var dialog = new OpenFileDialog
                        {
                            Title = PanelLanguage.Current["SaveUi.ChooseFile"],
                            Filter = $"{PanelLanguage.Current["SaveUi.AllFiles"]} (*.*)|*.*|{PanelLanguage.Current["SaveUi.Common"]}|*.json;*.sjson;*.jsonc;*.res;*.scn;*.asset;*.unity;*.prefab;*.pb;*.odin;*.odin8;*.lz4;*.lz4b;*.pbdata;*.protobuf;*.es3;*.jsonl;*.ndjson;*.sol;*.pkl;*.pickle;*.properties;*.ini;*.cfg;*.save;*.sav;*.dat;*.gvas;*.tres;*.tscn;*.godot;*.res;*.xml;*.plist;*.rpgsave;*.rmmzsave;*.sqlite;*.sqlite3;*.db;*.s3db;*.b64;*.base64;*.txt;*.gz;*.gzip;*.deflate;*.zlib;*.zip;*.zst;*.zstd;*.lz4;*.cs;*.msgpack;*.mpack;*.mpk;*.bson;*.cbor;*.nbt;*.nrbf;*.variant;*.rxdata;*.rvdata;*.rvdata2;*.kv;*.kv1;*.vdf;*.gamestate;gamestate;*.ck3;*.eu4;*.hoi4;*.v3;*.lua;*.bplist;*.toml;*.yaml;*.yml;*.csv;*.tsv;*.ser;*.serialized"
                        };
                        if (dialog.ShowDialog(this) != true) return;
                        file = dialog.FileName;
                    }
                    await OpenSaveDocument(file);
                    break;
                case "folder":
                    var directory = selectedPath;
                    if (directory == null)
                    {
                        var dialog = new OpenFolderDialog { Title = PanelLanguage.Current["SaveUi.ChooseFolder"] };
                        if (dialog.ShowDialog(this) != true) return;
                        directory = dialog.FolderName;
                    }
                    await DiscoverSaveCandidates(directory);
                    break;
                case "discover":
                    await DiscoverSaveCandidates(null);
                    break;
                case "reload":
                    SaveEditor.SaveDiskChangedBanner.Visibility = Visibility.Collapsed;
                    if (saveDocument is { } reloadDoc)
                        await OpenSaveDocument(reloadDoc.FilePath, decryptionOptions: activeSaveDecryptionOptions);
                    else if (playerPrefsDocument is { } reloadPrefs)
                        await OpenPlayerPrefs(reloadPrefs.Target);
                    break;
                case "open-folder":
                    {
                        string? openTarget = saveDocument?.FilePath;
                        string? folderPath = !string.IsNullOrWhiteSpace(openTarget) && File.Exists(openTarget)
                            ? openTarget
                            : !string.IsNullOrWhiteSpace(SaveEditor.SaveDirectoryPath.Text) && Directory.Exists(SaveEditor.SaveDirectoryPath.Text)
                                ? SaveEditor.SaveDirectoryPath.Text
                                : null;
                        if (folderPath == null)
                        {
                            SaveEditor.SaveStatus.Text = "当前尚未打开存档或定位到有效目录。";
                            break;
                        }
                        if (File.Exists(folderPath))
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{folderPath}\"") { UseShellExecute = true });
                        else
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folderPath}\"") { UseShellExecute = true });
                    }
                    break;
                case "snapshot-diff":
                    if (saveDocument is { Fields.Count: > 0 } snapSource)
                        await CompareSameFileWithDisk(snapSource);
                    break;
                case "rescue-backup":
                    await RescueSaveBackupInteractive();
                    break;
                case "candidate":
                    if (SaveEditor.SaveCandidates.SelectedItem is SaveCandidateChoice candidate)
                        await ReadSelectedSave(candidate.Path);
                    break;
                case "playerprefs":
                    await OpenPlayerPrefs(new(SaveEditor.PlayerPrefsCompany.Text, SaveEditor.PlayerPrefsProduct.Text));
                    break;
                case "open-quick-panel":
                    OpenTrainer();
                    break;
                case "send-to-ai-format":
                    if (saveDocument is { } opaqueDoc)
                    {
                        string fingerprint = SaveFormatDetector.BuildRedactedFingerprint(opaqueDoc);
                        ModeTabs.SelectedItem = AssistantModeTab;
                        AssistantTabs.SelectedIndex = 0;
                        AiPanel.PrefillFormatInquiry(PanelLanguage.Current["SaveUi.AiFormatPrompt"], fingerprint);
                    }
                    break;
                case "unlock-encrypted-save":
                    if (saveDocument is { } lockedDoc)
                    {
                        string secret = SaveEditor.SaveDecryptPassword.Text.Trim();
                        string ivHex = SaveEditor.SaveDecryptIv.Text.Trim();
                        if (string.IsNullOrEmpty(secret))
                        {
                            SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.DecryptNeedKey"];
                            break;
                        }
                        var scheme = SaveEditor.SaveDecryptScheme.SelectedIndex switch
                        {
                            1 => SaveCryptoScheme.EasySave3,
                            2 => SaveCryptoScheme.GodotGdec,
                            3 => SaveCryptoScheme.GenericAes,
                            4 => SaveCryptoScheme.EncryptedZip,
                            _ => SaveCryptoScheme.Auto
                        };
                        string? hexKey = LooksLikeAesHexKey(secret) ? secret : null;
                        var opts = new SaveDecryptionOptions(
                            Scheme: scheme,
                            Password: secret,
                            HexKey: hexKey,
                            HexIv: string.IsNullOrEmpty(ivHex) ? null : ivHex);
                        await OpenSaveDocument(lockedDoc.FilePath, decryptionOptions: opts);
                    }
                    break;
                case "preview":
                    await PreviewSaveEdits();
                    break;
                case "locate-field":
                    if (SaveEditor.SaveFields.SelectedItem is SaveEditRow row && !await SaveEditor.LocateField(row.Node))
                        SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.NodeLost"];
                    break;
                case "copy-diff":
                    if (!HasSaveWritePreview) break;
                    await PreviewSaveEdits();
                    var changes = savePreview?.Changes ?? playerPrefsPreview?.Changes;
                    if (closing || changes is not { Count: > 0 }) break;
                    try
                    {
                        (copyText ?? Clipboard.SetText)(FormatSaveChanges(changes));
                        SaveEditor.SaveStatus.Text = PanelLanguage.Message("SaveUi.CopiedDiff", changes.Count);
                    }
                    catch (System.Runtime.InteropServices.ExternalException)
                    {
                        SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.CopyDiffError"];
                    }
                    break;
                case "preview-restore":
                    if (saveDocument is { } opened && SaveEditor.SaveBackupHistory.SelectedItem is SaveBackupChoice selectedBackup)
                    {
                        checkedBackup = selectedBackup;
                        await PreviewSaveRestore(opened, selectedBackup);
                    }
                    break;
                case "write-row":
                case "quick-write":
                    SaveEditRow[]? quickScopeRows = null;
                    if (singleRow == null && saveDrafts.SelectedCount > 0)
                    {
                        ReadSaveFilter();
                        var allSelected = saveDrafts.DraftRows().Where(r => r.Included).ToArray();
                        var visibleSelected = allSelected.Where(MatchesSaveFilter).ToArray();
                        int hiddenCount = allSelected.Length - visibleSelected.Length;
                        if (hiddenCount > 0 && !trainerOffline)
                        {
                            string activeName = saveDocument != null ? Path.GetFileName(saveDocument.FilePath)
                                : playerPrefsDocument?.Target.DisplayPath ?? "当前存档";
                            var ask = MessageBox.Show(this,
                                $"正在写入「{activeName}」。\n当前共勾选了 {allSelected.Length} 项改动，其中有 {hiddenCount} 项被当前筛选条件隐藏在屏幕外。\n\n"
                                + $"· 点「是」：仅写入当前可见的 {visibleSelected.Length} 项（保留其余隐藏草稿）\n"
                                + $"· 点「否」：写入全部 {allSelected.Length} 项\n"
                                + "· 点「取消」：先查看完整差异预览",
                                "写入范围确认",
                                MessageBoxButton.YesNoCancel,
                                MessageBoxImage.Question);
                            if (ask == MessageBoxResult.Cancel)
                            {
                                await PreviewSaveEdits();
                                break;
                            }
                            if (ask == MessageBoxResult.Yes)
                            {
                                if (visibleSelected.Length == 0)
                                {
                                    SaveEditor.SaveStatus.Text = "当前筛选下没有可见的已勾选改动，已取消写入。";
                                    break;
                                }
                                quickScopeRows = visibleSelected;
                            }
                        }
                    }
                    var parked = singleRow != null
                        ? saveDrafts.DraftRows().Where(r => r != singleRow).ToArray()
                        : quickScopeRows != null
                            ? saveDrafts.DraftRows().Where(r => !quickScopeRows.Contains(r)).ToArray()
                            : saveDrafts.DraftRows().Where(r => !r.Included).ToArray();
                    await PreviewSaveEdits(singleRow, quickScopeRows);
                    if (singleRow != null)
                    {
                        var one = savePreview?.Changes ?? playerPrefsPreview?.Changes;
                        if (one is not [{ Path: var onlyPath }] || onlyPath != singleRow.Path)
                        {
                            InvalidateSavePreview();
                            break;
                        }
                    }
                    if (savePreview is { Changes.Count: > 0 } quickPreview)
                    {
                        InvalidateSavePreview();
                        var receipt = await Task.Run(() => SaveBackups.Write(quickPreview));
                        string fileName = Path.GetFileName(receipt.FilePath);
                        string csNote = string.IsNullOrEmpty(quickPreview.RecalculatedChecksumSummary) ? "" : $"（{quickPreview.RecalculatedChecksumSummary}）";
                        completedChange = PanelLanguage.Message("SaveUi.QuickWritten", fileName, csNote, fileName, receipt.Backup.BackupPath)
                            + RetainedSaveFile(receipt);
                        await OpenSaveDocument(receipt.FilePath, completedChange, afterWrite:true, commit:receipt);
                    }
                    else if (playerPrefsPreview is { Changes.Count: > 0 } quickPrefs && playerPrefsDocument is { } quickTarget)
                    {
                        InvalidateSavePreview();
                        var backup = await Task.Run(() => PlayerPrefsStore.Apply(quickPrefs));
                        completedChange = PanelLanguage.Message("SaveUi.PrefsApplied", backup.BackupPath);
                        await OpenPlayerPrefs(quickTarget.Target, completedChange);
                    }
                    if (!closing && completedChange != null && parked.Length > 0) ResumeOtherDrafts(parked);
                    break;
                case "write":
                    var unselected = saveDrafts.DraftRows().Where(row => !row.Included).ToArray();
                    if (savePreview is { } preview)
                    {
                        InvalidateSavePreview();
                        var receipt = await Task.Run(() => SaveBackups.Write(preview));
                        string fileName = Path.GetFileName(receipt.FilePath);
                        string csNote = string.IsNullOrEmpty(preview.RecalculatedChecksumSummary) ? "" : $"（{preview.RecalculatedChecksumSummary}）";
                        completedChange = PanelLanguage.Message("SaveUi.Written", fileName, csNote, fileName, receipt.Backup.BackupPath)
                        + RetainedSaveFile(receipt);
                        await OpenSaveDocument(receipt.FilePath, completedChange, afterWrite:true, commit:receipt);
                    }
                    else if (playerPrefsPreview is { } registryPreview && playerPrefsDocument is { } selected)
                    {
                        InvalidateSavePreview();
                        var backup = await Task.Run(() => PlayerPrefsStore.Apply(registryPreview));
                        completedChange = PanelLanguage.Message("SaveUi.PrefsApplied", backup.BackupPath);
                        await OpenPlayerPrefs(selected.Target, completedChange);
                    }
                    if (!closing && completedChange != null && unselected.Length != 0) ResumeOtherDrafts(unselected);
                    break;
                case "restore-original":
                case "restore":
                    var restoreFrom = command == "restore" ? SaveEditor.SaveBackupHistory.SelectedItem
                        : saveOpening.Original is { } original ? new SaveBackupChoice(original) : null;
                    if (saveDocument is { ReadOnlyReason.Length: 0 } current
                        && (current.Format != SaveFormat.Unknown || activeBinarySchema != null)
                        && restoreFrom is SaveBackupChoice choice)
                    {
                        checkedBackup = choice;
                        InvalidateSavePreview();
                        var receipt = await Task.Run(() => SaveBackups.RestoreBackup(current, choice.Backup));
                        completedChange = PanelLanguage.Message("SaveUi.Restored", receipt.Backup.BackupPath) + RetainedSaveFile(receipt);
                        await OpenSaveDocument(receipt.FilePath, completedChange, choice.Backup, afterWrite:true, commit:receipt);
                    }
                    else if (playerPrefsDocument is { } currentPrefs
                        && restoreFrom is PlayerPrefsBackupChoice registryBackup)
                    {
                        InvalidateSavePreview();
                        var backup = await Task.Run(() => registryBackup.ExactHashMatch
                            ? PlayerPrefsStore.Restore(currentPrefs, registryBackup.Backup)
                            : PlayerPrefsStore.RestoreHistorical(currentPrefs, registryBackup.Backup));
                        completedChange = PanelLanguage.Message("SaveUi.PrefsRestored", backup.BackupPath);
                        await OpenPlayerPrefs(currentPrefs.Target, completedChange);
                    }
                    break;
            }
        }
        catch (ExternalException) when (command == "copy-diff")
        {
            SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.CopyError"];
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or FormatException or OverflowException
            or System.Text.Json.JsonException or NotSupportedException
            or System.ComponentModel.Win32Exception or ExternalException or System.Security.SecurityException)
        {
            InvalidateSavePreview();
            if (completedChange == null)
            {
                checkedBackup?.SetVerification(PanelLanguage.Current["SaveUi.Bad"]);
                if (command is "open" or "candidate") ClearSaveDocument();
                SaveEditor.SaveStatus.Text = error.Message;
            }
            else
            {
                ClearSaveDocument();
                SaveEditor.SaveStatus.Text = PanelLanguage.Message("SaveUi.Error", completedChange, error.Message);
            }
        }
        finally
        {
            saveEditorBusy = false;
            SaveEditor.IsEnabled = true;
            RefreshSaveActions();
        }
    }

    static string RetainedSaveFile(SaveWriteReceipt receipt) => receipt.RetainedDisplacedPath.Length == 0
        ? "" : PanelLanguage.Message("SaveUi.Retained", receipt.RetainedDisplacedPath);

    async Task CompareSaveFiles(SaveDocument first, string other)
    {
        var type = (SaveScalarType)SaveEditor.BinaryScalar.SelectedIndex;
        var order = (SaveByteOrder)SaveEditor.BinaryOrder.SelectedIndex;
        string before = SaveEditor.BinaryBefore.Text, after = SaveEditor.BinaryAfter.Text;
        var result = await Task.Run(() => SaveFileBinaryDiff.Compare(first, other, type, order, before, after));
        if (closing || !ReferenceEquals(first, saveDocument)) return;
        InvalidateSavePreview();
        var kind = BinarySaveSchema.FromSaveScalarType(type);
        lastBinaryDiffSpecs = result.Changes.Take(64)
            .Select(x => new BinaryScalarFieldSpec(
                $"diff_0x{x.FileOffset:X}",
                PanelLanguage.Message("SaveUi.Compared", x.FileOffset, x.Before, x.After),
                x.FileOffset, kind, order))
            .ToList();
        var rows = result.Changes.Select(x => new SaveDiffRow(type.ToString(),
            PanelLanguage.Message("SaveUi.FileOffset", x.FileOffset), x.Before, x.After, "SaveUi.Observation", x.FileOffset)).ToArray();
        SaveEditor.ShowDiff(rows.Length == 0 ? null : rows, openView: rows.Length != 0);
        SaveEditor.PromoteBinaryDiffButton.Visibility = lastBinaryDiffSpecs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveEditor.PromoteBinaryDiffButton.IsEnabled = lastBinaryDiffSpecs.Count > 0;
        SaveEditor.SaveStatus.Text = result.Status switch
        {
            "length_mismatch" => PanelLanguage.Message("SaveUi.LengthMismatch", result.BytesA, result.BytesB),
            "compressed_header" => PanelLanguage.Message("SaveUi.CompressedHeader", result.HeaderA, result.HeaderB, result.ChangedBytes),
            "identical" => PanelLanguage.Current["SaveUi.Identical"],
            _ => PanelLanguage.Message("SaveUi.ChangedBytes", result.ChangedBytes, result.ChangedTailBytes,
                rows.Length, result.Truncated ? PanelLanguage.Current["SaveUi.Truncated"] : "")
        };
    }

    void ClearSaveDocument()
    {
        InvalidateSavePreview();
        SaveEditor.ShowRecovery(null);
        saveOpening.Rebind(null, null, null);
        saveDocument = null;
        playerPrefsDocument = null;
        activeBinarySchema = null;
        activeBinarySchemaEphemeral = false;
        activeBinarySchemaFilePath = null;
        lastSaveClusters = [];
        lastBinaryDiffSpecs = [];
        SaveEditor.PromoteBinaryDiffButton.Visibility = Visibility.Collapsed;
        SaveEditor.PromoteBinaryDiffButton.IsEnabled = false;
        SaveEditor.ShowStructure(null);
        foreach (var old in saveRows) old.PropertyChanged -= SaveEditChanged;
        saveRows = [];
        BindSaveFields();
        SaveEditor.SaveBackupHistory.ItemsSource = null;
        SaveEditor.BinaryReviewPanel.Visibility = Visibility.Collapsed;
        SaveEditor.BinaryGuidanceBanner.Visibility = Visibility.Collapsed;
        SaveEditor.SaveFields.Visibility = Visibility.Visible;
        SaveEditor.ShowRawBinaryClues.Visibility = Visibility.Collapsed;
        SaveEditor.ShowRawBinaryClues.IsChecked = false;
        SaveEditor.GuideComparePeer.ItemsSource = null;
        SaveEditor.GuidePeerDiffButton.IsEnabled = false;
        SaveEditor.SaveFormatBadge.Text = PanelLanguage.Current["SaveUi.Reopen"];
        SaveEditor.SetFormatHelp();
        SaveEditor.SavePathStatus.Text = PanelLanguage.Current["SaveUi.Choose"];
        SaveEditor.SavePathStatus.ToolTip = null;
    }

    async Task FindSaveValueClusters(SaveDocument document)
    {
        var values = SaveMemoryCrossReferencer.ParseQueryValues(SaveEditor.BinaryClusterValues.Text);
        if (values.Count < 2)
            throw new InvalidOperationException(PanelLanguage.Current["SaveUi.NeedNumbers"]);
        int windowBytes = SaveEditor.BinaryClusterWindow.SelectedIndex switch { 0 => 64, 2 => 256, _ => 128 };
        var matches = await Task.Run(() => SaveMemoryCrossReferencer.FindValueClusterInSave(
            document, values, windowBytes, include16Bit: true, include32Bit: true));
        if (closing || !ReferenceEquals(document, saveDocument)) return;
        InvalidateSavePreview();
        lastSaveClusters = matches;
        var rows = matches.Select(m => new SaveDiffRow(
            $"{m.SpanBytes} B · {(m.UniformWidth ? m.Values[0].Type : PanelLanguage.Current["SaveUi.Mixed"])}",
            m.Location,
            string.Join(" / ", m.Values.Select(v => $"+0x{v.RelativeOffset:X}:{v.Type}={v.Value}")),
            PanelLanguage.Message("SaveUi.Context", m.ContextHex[..Math.Min(32, m.ContextHex.Length)]),
            "SaveUi.Cluster")).ToArray();
        SaveEditor.ShowDiff(rows.Length == 0 ? null : rows, openView: rows.Length != 0);
        SaveEditor.SaveStatus.Text = matches.Count == 0
            ? PanelLanguage.Message("SaveUi.NoCluster", windowBytes, values.Count)
            : PanelLanguage.Message("SaveUi.Clusters", matches.Count, matches[0].Location, matches[0].SpanBytes);
    }

    async Task CrossMatchSaveClusterToLiveMemory(SaveDocument document)
    {
        var owner = scanner;
        if (owner == null || !owner.Memory.IsAlive)
            throw new InvalidOperationException(PanelLanguage.Current["SaveUi.ConnectFirst"]);

        SaveClusterMatch? target = SelectedSaveCluster();
        if (target == null)
            throw new InvalidOperationException(PanelLanguage.Current["SaveUi.ChooseCluster"]);

        int span = Math.Max(4, target.SpanBytes);
        var memoryMatches = await Task.Run(() => SaveMemoryCrossReferencer.CrossMatchSaveClusterToMemory(
            owner.Memory, document, target));
        if (closing || !ReferenceEquals(document, saveDocument) || !ReferenceEquals(owner, scanner) || !owner.Memory.IsAlive) return;

        var rows = memoryMatches.Select(m => new SaveDiffRow(
            m.Exact ? PanelLanguage.Current["SaveUi.ExactBytes"] : PanelLanguage.Current["SaveUi.SimilarBytes"],
            $"0x{m.Address:X}",
            $"{target.Location} ({target.SpanBytes} B)",
            PanelLanguage.Message("SaveUi.MatchedBytes", m.MatchedBytes, m.TotalBytes),
            m.Exact ? "SaveUi.Exact" : "SaveUi.Similar")).ToArray();
        SaveEditor.ShowDiff(rows.Length == 0 ? null : rows, openView: rows.Length != 0);

        int promoted = 0;
        if (memoryMatches.Count > 0 && target.Values.Count > 0)
        {
            var topMatch = memoryMatches[0];
            foreach (var v in target.Values)
            {
                var kind = v.Type switch
                {
                    "Int16" => NumberKind.Int16,
                    "UInt16" => NumberKind.UInt16,
                    "Float32" => NumberKind.Float32,
                    _ => NumberKind.Int32
                };
                try
                {
                    ulong fieldAddr = topMatch.Address + (ulong)v.RelativeOffset;
                    owner.PromoteAdaptiveField(fieldAddr, kind, PanelLanguage.Message("SaveUi.MatchLabel", v.Value, v.RelativeOffset),
                        PanelLanguage.Message("SaveUi.MatchHint", target.Location, topMatch.MatchedBytes, topMatch.TotalBytes));
                    promoted++;
                }
                catch (InvalidOperationException) { }
            }
            if (promoted > 0)
            {
                trainer?.ShowItems(false);
                RefreshView();
                RefreshTrainer(true);
            }
        }

        SaveEditor.SaveStatus.Text = memoryMatches.Count == 0
            ? PanelLanguage.Message("SaveUi.NoMatch", target.Location, span)
            : PanelLanguage.Message("SaveUi.Matches", memoryMatches.Count, memoryMatches.Count(m => m.Exact), promoted);
    }

    async Task SendSaveValuesToPage2AnchorAsync(SaveDocument document)
    {
        // 1. Respect explicit user-entered values if >= 2 valid numeric tokens are present;
        //    else use selected save cluster; else auto-extract high-salience gameplay values from unpacked Zstd/LZ4/binary save.
        string rawInput = SaveEditor.BinaryClusterValues.Text.Trim();
        var userTokens = NativeGroupedScanner.ParseQueryTokens(rawInput)
            .Where(t => double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && double.IsFinite(v))
            .Take(NativeGroupedScanner.MaxValues)
            .ToArray();

        string[] valueTokens;
        string summaryPreview;
        if (userTokens.Length >= 2)
        {
            valueTokens = userTokens;
            summaryPreview = string.Join(", ", valueTokens);
        }
        else if (SelectedSaveCluster() is { Values.Count: >= 2 } cluster)
        {
            valueTokens = cluster.Values
                .Select(v => v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Distinct(StringComparer.Ordinal)
                .Take(NativeGroupedScanner.MaxValues)
                .ToArray();
            summaryPreview = $"{cluster.Location} ({string.Join(", ", valueTokens)})";
        }
        else
        {
            var extracted = await Task.Run(() => SaveMemoryCrossReferencer.ExtractAnchorValuesFromSave(document, maxValues: 6));
            if (closing || !ReferenceEquals(document, saveDocument)) return;
            if (extracted.Count < 2)
                throw new InvalidOperationException(PanelLanguage.Current["SaveUi.TooFew"]);
            valueTokens = extracted.Select(a => a.ValueText).ToArray();
            summaryPreview = string.Join(", ", extracted.Select(a => $"{a.Key}={a.ValueText}"));
        }

        string joined = string.Join(", ", valueTokens);
        SaveEditor.BinaryClusterValues.Text = joined;
        if (GroupedValuesBox != null) GroupedValuesBox.Text = joined;
        if (GroupedWindowChoice != null)
        {
            GroupedWindowChoice.SelectedIndex = SaveEditor.BinaryClusterWindow.SelectedIndex switch
            {
                0 => 0, // 128B
                2 => 2, // 512B
                _ => 1  // 256B
            };
        }

        string envelopeTag = document.BinaryInspection?.Streams.FirstOrDefault()?.Tag
            ?? (document.Format == SaveFormat.Compressed ? "Compressed" : SaveFormatLabel(document.Format));
        ModeTabs.SelectedItem = ManualScanTab;

        if (scanner != null && scanner.Memory.IsAlive)
        {
            if (busy)
            {
                string busyMsg = PanelLanguage.Current["SaveUi.Busy"];
                SaveEditor.SaveStatus.Text = busyMsg;
                Tell(busyMsg);
                return;
            }
            string preface = PanelLanguage.Message("SaveUi.Comparing", envelopeTag, valueTokens.Length, summaryPreview);
            SaveEditor.SaveStatus.Text = preface;
            Tell(preface);
            await Guard(RunGroupedScanAsync);
            if (!closing && ReferenceEquals(document, saveDocument))
                SaveEditor.SaveStatus.Text = PanelLanguage.Message("SaveUi.ComparedValues", valueTokens.Length, summaryPreview);
        }
        else
        {
            string msg = PanelLanguage.Message("SaveUi.Sent", envelopeTag, valueTokens.Length, summaryPreview);
            SaveEditor.SaveStatus.Text = msg;
            Tell(msg);
            if (DetailText != null) DetailText.Text = msg;
        }
    }

    int saveOpenEpoch;

    async Task ReadSelectedSave(string path)
    {
        readingSelectedSave = true;
        try
        {
            while (!closing)
            {
                queuedSavePath = null;
                if (HasPendingSaveEditorDraft) break;
                try { await OpenSaveDocument(path); }
                catch (Exception ex) when (queuedSavePath != null && IsTableLoadError(ex)) { }
                if (queuedSavePath == null) break;
                path = queuedSavePath;
            }
        }
        finally
        {
            readingSelectedSave = false;
            queuedSavePath = null;
            if (!closing) SyncSaveCandidateSelectionToCurrentDocument();
        }
    }

    void ReplaySaveEdit(bool redo)
    {
        var grid = SaveEditor.SaveFields;
        if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true)) return;
        resettingSaveDrafts = true;
        try
        {
            if (!saveHistory.Replay(redo, (row, state) =>
                {
                    row.Target = state.Value;
                    row.Included = state.Included;
                })) return;
        }
        finally { resettingSaveDrafts = false; }
        FinishSaveHistoryChange();
    }

    void ApplyFilteredDrafts(string command, string value)
    {
        var grid = SaveEditor.SaveFields;
        if (saveDocument is not { } doc || grid.SelectedItem is not SaveEditRow anchor ||
            !grid.CommitEdit(DataGridEditingUnit.Cell,true) || !grid.CommitEdit(DataGridEditingUnit.Row,true)) return;
        var mode = command switch
        {
            "batch-add" => SaveBatchOperation.Add,
            "batch-multiply" => SaveBatchOperation.Multiply,
            _ => SaveBatchOperation.Set
        };
        ReadSaveFilter();
        var rows = saveRows.Where(MatchesSaveFilter).ToArray();
        IReadOnlyDictionary<string,string> plan;
        try { plan = FilteredSaveBatch.Plan(doc, anchor.Node, rows.Select(row => (row.Node,row.Target)), mode, value); }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or ArgumentException or OverflowException)
        {
            PanelLanguage.Bind(SaveEditor.SaveStatus,TextBlock.TextProperty,"Data.BadNumber");
            return;
        }
        var batch = rows.Where(x => plan.ContainsKey(x.Path) && x.Target != plan[x.Path])
            .Select(x => new DraftHistory<SaveEditRow>.Change(x,new(x.Target,x.Included),
                new(plan[x.Path],plan[x.Path] != x.RawValue))).ToArray();
        if (batch.Length == 0) return;
        saveHistory.RecordBatch(batch);
        resettingSaveDrafts = true;
        try
        {
            foreach (var entry in batch) entry.Row.Target = entry.After.Value;
        }
        finally { resettingSaveDrafts = false; }
        FinishSaveHistoryChange();
    }

    void ResetSaveDrafts(bool all)
    {
        var grid = SaveEditor.SaveFields;
        if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true)) return;
        var selected = grid.SelectedItem as SaveEditRow;
        if (!all && (selected == null || !saveRows.Contains(selected))) return;
        SaveEditRow[] affected = all ? saveDrafts.DraftRows() : selected is { HasDraft:true } ? [selected] : [];
        saveHistory.RecordBatch(affected.Select(row => new DraftHistory<SaveEditRow>.Change(
            row, new(row.Target, row.Included), new(row.RawValue, false))));
        resettingSaveDrafts = true;
        try
        {
            foreach (var row in affected) row.Target = row.RawValue;
        }
        finally { resettingSaveDrafts = false; }
        FinishSaveHistoryChange();
    }

    void FinishSaveHistoryChange()
    {
        saveDraftRevision++;
        InvalidateSavePreview();
        RefreshSaveFilter();
        RefreshSaveActions();
        RefreshDataTableActions();
        PanelLanguage.Bind(SaveEditor.SaveStatus, TextBlock.TextProperty, HasPendingSaveEditorDraft ? "SaveUi.Draft" : "Data.NoChanges");
    }

    void SyncSaveCandidateSelectionToCurrentDocument()
    {
        if (saveDocument is not { } current) return;
        suppressingSaveCandidateSelection = true;
        try
        {
            if (SaveEditor.SaveCandidates.ItemsSource is IEnumerable<SaveCandidateChoice> choices)
            {
                var match = choices.FirstOrDefault(c => string.Equals(c.Path, current.FilePath, StringComparison.OrdinalIgnoreCase));
                SaveEditor.SaveCandidates.SelectedItem = match;
            }
            string? dir = Path.GetDirectoryName(current.FilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                SaveEditor.SaveDirectoryPath.Text = dir;
        }
        finally { suppressingSaveCandidateSelection = false; }
    }

    static bool LooksLikeAesHexKey(string value)
    {
        string s = value.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length is not (32 or 48 or 64)) return false;
        foreach (char c in s)
        {
            if (!((c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F')))
                return false;
        }
        return true;
    }

    async Task OpenSaveDocument(string file, string? receipt = null, SaveBackupInfo? restoredBackup = null,
        BinarySaveSchema? requestedSchema = null, bool backgroundAutoOpen = false, bool schemaIsEphemeral = false,
        SaveDecryptionOptions? decryptionOptions = null, bool afterWrite = false, SaveWriteReceipt? commit = null)
    {
        int startEpoch = ++saveOpenEpoch;
        bool readPriors = !trainerOffline && trainerRankingPriors is null;
        var manager = SaveBackups;
        var currentSchema = activeBinarySchema;
        bool currentSchemaEphemeral = activeBinarySchemaEphemeral;
        string? currentSchemaPath = activeBinarySchemaFilePath;
        var effectiveDecryption = decryptionOptions
            ?? (string.Equals(activeSaveDecryptionFilePath, file, StringComparison.OrdinalIgnoreCase)
                ? activeSaveDecryptionOptions : null);
        string schemaDir = LocalSaveSchemaPath();
        var existingPriors = trainerRankingPriors;
        var cachedLoc = ActiveGameLocalization();
        string? connectedExePath = scanner?.Memory.ExecutablePath;
        var cachedAiTranslator = trainerTranslator;
        Func<string, string?>? nativeResolver = null;
        try { nativeResolver = NativeStructMatcher().ResolveFieldZhLabel; } catch { }
        var (document, backups, priors, schemaApplied, matchedSchema, appliedEphemeral, preBuiltRows) = await Task.Run(() =>
        {
            var opened = SaveFormatDetector.Open(file, effectiveDecryption);
            OnSaveFileRead(file);
            bool appliedSchema = false;
            bool isEphemeral = false;
            BinarySaveSchema? resolvedSchema = null;
            if (requestedSchema != null)
            {
                if (!BinarySaveSchema.SupportsBinarySchema(opened)) throw new InvalidDataException(PanelLanguage.Current["SaveUi.HasParser"]);
                opened = requestedSchema.ApplyTo(opened);
                appliedSchema = true;
                resolvedSchema = requestedSchema;
                isEphemeral = schemaIsEphemeral;
            }
            else if (BinarySaveSchema.SupportsBinarySchema(opened))
            {
                int targetLen = BinarySaveSchema.TargetByteLength(opened);
                // Prefer an installed/file-specific schema for this file over inheriting a previous file's schema.
                var installed = BinarySaveSchema.TryFindMatchingSchema(schemaDir, opened.FilePath, targetLen);
                if (installed != null && installed.AcceptsFile(opened.FilePath, targetLen))
                {
                    try { opened = installed.ApplyTo(opened); appliedSchema = true; resolvedSchema = installed; isEphemeral = false; }
                    catch (InvalidDataException) { }
                }
                // Temporary diff/value schemas only bind to the same file path; never auto-inherit onto another equal-length file.
                bool canCarryPrevious = currentSchema != null
                    && (!currentSchemaEphemeral || string.Equals(currentSchemaPath, opened.FilePath, StringComparison.OrdinalIgnoreCase))
                    && currentSchema.AcceptsFile(opened.FilePath, targetLen);
                if (!appliedSchema && canCarryPrevious)
                {
                    try { opened = currentSchema!.ApplyTo(opened); appliedSchema = true; resolvedSchema = currentSchema; isEphemeral = currentSchemaEphemeral; }
                    catch (InvalidDataException) { }
                }
            }
            var history = manager.ListBackups(opened.FilePath);
            L0RankingSnapshot? localPriors = null;
            if (readPriors)
            {
                try { localPriors = trainerPriorStore.RefreshRankingSnapshot(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
            }
            string docEngine = opened.Format switch
            {
                SaveFormat.UnrealGvas or SaveFormat.UnrealGvasModern => "unreal",
                SaveFormat.GodotText => "godot",
                _ => "generic"
            };
            var builtRows = BuildSaveRowList(
                SaveLeafFields(opened.Fields), opened.Fields, opened.FilePath,
                docEngine, existingPriors ?? localPriors, !appliedSchema,
                cachedLoc, connectedExePath, cachedAiTranslator, nativeResolver);
            return (opened, history, localPriors, appliedSchema, resolvedSchema, isEphemeral, builtRows);
        });
        if (closing) return;
        if (readingSelectedSave && (queuedSavePath != null || HasPendingSaveEditorDraft)) return;
        if (backgroundAutoOpen && (saveOpenEpoch != startEpoch || saveEditorBusy || HasPendingSaveEditorDraft || playerPrefsDocument != null))
            return;
        InvalidateSavePreview();
        saveOpening.Rebind(saveDocument?.Sha256, commit, document.Sha256);
        saveDocument = document;
        playerPrefsDocument = null;
        SyncSaveCandidateSelectionToCurrentDocument();
        lastSaveClusters = [];
        lastBinaryDiffSpecs = [];
        SaveEditor.PromoteBinaryDiffButton.Visibility = Visibility.Collapsed;
        SaveEditor.PromoteBinaryDiffButton.IsEnabled = false;
        activeBinarySchema = schemaApplied ? matchedSchema : null;
        activeBinarySchemaEphemeral = schemaApplied && appliedEphemeral;
        activeBinarySchemaFilePath = schemaApplied ? document.FilePath : null;
        if (effectiveDecryption is { HasSecret: true } && document.Fields.Count > 0)
        {
            activeSaveDecryptionOptions = effectiveDecryption;
            activeSaveDecryptionFilePath = document.FilePath;
        }
        else if (!string.Equals(activeSaveDecryptionFilePath, document.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            activeSaveDecryptionOptions = null;
            activeSaveDecryptionFilePath = null;
            SaveEditor.SaveDecryptPassword.Clear();
            SaveEditor.SaveDecryptIv.Clear();
            SaveEditor.SaveDecryptExpander.IsExpanded = false;
        }
        PanelLanguage.Bind(SaveEditor.SaveWriteButton, ContentControl.ContentProperty, "Save.Write");
        SaveEditor.SaveFormatBadge.Text = schemaApplied ? PanelLanguage.Current["SaveUi.Template"]
            : SaveDocumentLabel(document);
        SaveEditor.ShowStructure(document);
        SaveEditor.SaveDiskChangedBanner.Visibility = Visibility.Collapsed;
        lastSaveDiskCheckTick = Environment.TickCount64;
        try
        {
            var openedInfo = new FileInfo(document.FilePath);
            openedSaveLength = openedInfo.Exists ? openedInfo.Length : -1;
            openedSaveLastWriteUtc = openedInfo.Exists ? openedInfo.LastWriteTimeUtc : DateTime.MinValue;
        }
        catch { openedSaveLength = -1; openedSaveLastWriteUtc = DateTime.MinValue; }
        string name = Path.GetFileName(document.FilePath);
        string? dir = Path.GetDirectoryName(document.FilePath);
        if (!string.IsNullOrWhiteSpace(dir))
            SaveEditor.SaveDirectoryPath.Text = dir;
        SaveEditor.SavePathStatus.Text = string.IsNullOrWhiteSpace(document.ClassName) ? document.FilePath : $"{document.FilePath} · {document.ClassName}";
        SaveEditor.SavePathStatus.ToolTip = document.FilePath;
        SaveEditor.ShowRawBinaryClues.IsChecked = false;
        ApplyPreBuiltSaveRows(preBuiltRows);
        if ((document.BinaryInspection != null || schemaApplied) && saveRows.Any(r => r.CanEdit))
            SaveEditor.SaveFormatBadge.Text = schemaApplied ? PanelLanguage.Current["SaveUi.EditableTemplate"] : PanelLanguage.Current["SaveUi.EditableBinary"];
        SaveEditor.SetFormatHelp(document.Format, saveEditableCount == 0, document.IsEncryptedReadOnly);
        bool unknownReadOnly = IsUnknownReadOnlySave();
        bool hasRawClues = saveRows.Any(IsRawBinaryClueRow);
        SaveEditor.BinaryReviewPanel.Visibility = BinarySaveSchema.SupportsBinarySchema(document) || !saveRows.Any(r => r.CanEdit)
            ? Visibility.Visible : Visibility.Collapsed;
        SaveEditor.ShowRawBinaryClues.Visibility = unknownReadOnly && hasRawClues ? Visibility.Visible : Visibility.Collapsed;
        // Keep advanced expander collapsed by default so the main review area stays spacious and never gets pushed off-screen.
        SaveEditor.SaveToolsExpander.IsExpanded = false;
        PopulateGuideComparePeers(document);
        RefreshSaveFilter();
        SaveEditor.SaveBackupHistory.ItemsSource = backups.Select(backup =>
        {
            var choice = new SaveBackupChoice(backup);
            if (backup == restoredBackup) choice.SetVerification(PanelLanguage.Current["SaveUi.Verified"]);
            return choice;
        }).ToArray();
        SaveEditor.SaveBackupHistory.SelectedIndex = -1;
        string openChecksumNote = "";
        if (document.Format is SaveFormat.Compressed or SaveFormat.Unknown or SaveFormat.UnrealGvas or SaveFormat.UnrealGvasModern or SaveFormat.Ini or SaveFormat.Json or SaveFormat.Xml
            && SaveChecksumPatcher.TryDetectUnambiguous(document, out var verifiedOpenCs, out bool isInnerCs)
            && verifiedOpenCs != null)
        {
            string fmtKey = isInnerCs ? "Save.OpenChecksumInner" : "Save.OpenChecksumOuter";
            openChecksumNote = string.Format(
                System.Globalization.CultureInfo.GetCultureInfo(PanelLanguage.Current.Code),
                PanelLanguage.Current[fmtKey],
                verifiedOpenCs.Summary);
        }
        SaveEditor.ShowRecovery(document.IsEncryptedReadOnly || IsUnknownReadOnlySave()
            || document.Format == SaveFormat.Compressed && saveEditableCount == 0
            ? "Save.LockedHelp" : afterWrite ? "Save.WrittenHelp" : null);
        var cloudWarn = MultiPlatformSaveRoots.DetectCloudSyncRisk(document.FilePath);
        string cloudNote = cloudWarn.IsCloudManaged ? $" · ⚠️ {cloudWarn.Message}" : "";
        SaveEditor.SaveStatus.Text = receipt ?? (string.IsNullOrWhiteSpace(document.ReadOnlyReason)
            ? PanelLanguage.Message("SaveUi.Opened", saveRows.Count, saveRows.Count(row => row.CanEdit), openChecksumNote) + cloudNote
            : document.Format == SaveFormat.Compressed && document.ClassName is "7z" or "XZ" or "RAR"
                ? PanelLanguage.Message("SaveUi.ArchiveReadOnly", document.ClassName) + cloudNote
                : document.ReadOnlyReason + openChecksumNote + cloudNote);
        RefreshDataTableActions();
    }

    async Task OpenPlayerPrefs(UnityPlayerPrefsTarget target, string? receipt = null)
    {
        saveOpenEpoch++;
        var store = PlayerPrefsStore;
        var (document, backups) = await Task.Run(() =>
        {
            var opened = store.Inspect(target);
            return (opened, store.ListAllTargetBackups(opened));
        });
        if (closing) return;
        InvalidateSavePreview();
        playerPrefsDocument = document;
        saveOpening.Rebind(null, null, null);
        saveDocument = null;
        activeBinarySchema = null;
        activeBinarySchemaEphemeral = false;
        activeBinarySchemaFilePath = null;
        lastSaveClusters = [];
        lastBinaryDiffSpecs = [];
        SaveEditor.PromoteBinaryDiffButton.Visibility = Visibility.Collapsed;
        SaveEditor.PromoteBinaryDiffButton.IsEnabled = false;
        SaveEditor.GuideComparePeer.ItemsSource = null;
        SaveEditor.GuidePeerDiffButton.IsEnabled = false;
        SaveEditor.BinaryReviewPanel.Visibility = Visibility.Collapsed;
        SaveEditor.BinaryGuidanceBanner.Visibility = Visibility.Collapsed;
        SaveEditor.SaveFields.Visibility = Visibility.Visible;
        SaveEditor.ShowRawBinaryClues.Visibility = Visibility.Collapsed;
        SaveEditor.ShowRawBinaryClues.IsChecked = false;
        SaveEditor.SaveFormatBadge.Text = "Unity PlayerPrefs";
        SaveEditor.ShowStructureNodes(document.Structure);
        SaveEditor.SavePathStatus.Text = document.Target.DisplayPath;
        SaveEditor.SavePathStatus.ToolTip = document.Target.DisplayPath;
        PanelLanguage.Bind(SaveEditor.SaveWriteButton, ContentControl.ContentProperty, "SaveUi.WritePrefs");
        SetSaveRows(document.Fields, "unity", trainerRankingPriors);
        SaveEditor.SetFormatHelp(SaveFormat.Xml, saveEditableCount == 0);
        SaveEditor.SaveBackupHistory.ItemsSource = backups.Select(b => new PlayerPrefsBackupChoice(b.Backup, b.ExactHashMatch)).ToArray();
        SaveEditor.SaveBackupHistory.SelectedIndex = -1;
        SaveEditor.ShowRecovery(receipt == null ? null : "Save.WrittenHelp");
        SaveEditor.SaveStatus.Text = receipt ?? PanelLanguage.Message("SaveUi.Inspected", saveRows.Count, saveRows.Count(row => row.CanEdit));
    }

    void SetSaveRows(IEnumerable<SaveFieldNode> fields, string engine, L0RankingSnapshot? priors)
    {
        Func<string, string?>? nativeResolver = null;
        try { nativeResolver = NativeStructMatcher().ResolveFieldZhLabel; } catch { }
        var built = BuildSaveRowList(
            fields, saveDocument?.Fields, saveDocument?.FilePath, engine, priors,
            sortByPriority: activeBinarySchema == null,
            ActiveGameLocalization(), scanner?.Memory.ExecutablePath, trainerTranslator, nativeResolver);
        ApplyPreBuiltSaveRows(built);
    }

    void ApplyPreBuiltSaveRows(List<SaveEditRow> built)
    {
        foreach (var old in saveRows) old.PropertyChanged -= SaveEditChanged;
        saveRows = built;
        foreach (var row in saveRows) row.PropertyChanged += SaveEditChanged;
        BindSaveFields();
    }

    static List<SaveEditRow> BuildSaveRowList(
        IEnumerable<SaveFieldNode> fields,
        IReadOnlyList<SaveFieldNode>? rootFields,
        string? saveFilePath,
        string engine,
        L0RankingSnapshot? priors,
        bool sortByPriority,
        GameLocalizationResolver gameLoc,
        string? connectedExePath,
        LocalTrainerTranslator? cachedTranslator,
        Func<string, string?>? nativeResolver)
    {
        var fieldList = fields as IList<SaveFieldNode> ?? fields.ToList();
        var entityNames = SaveFieldTranslator.BuildEntityNameMap(rootFields ?? (IReadOnlyList<SaveFieldNode>)fieldList);
        try
        {
            if (gameLoc.Count > 0 && entityNames.Count > 0)
            {
                foreach (var kv in entityNames.ToArray())
                {
                    if (gameLoc.Resolve(kv.Value) is { Length: > 0 } localizedEntity)
                        entityNames[kv.Key] = localizedEntity;
                }
            }
        }
        catch { }
        IReadOnlyDictionary<int, string>? itemNames = null;
        if (fieldList.Any(f => f.Path.StartsWith("/inventory/slot_", StringComparison.Ordinal)))
        {
            try
            {
                string? exeHint = connectedExePath;
                if (string.IsNullOrWhiteSpace(exeHint) && !string.IsNullOrWhiteSpace(saveFilePath))
                {
                    string? parent = Path.GetDirectoryName(Path.GetDirectoryName(saveFilePath));
                    if (!string.IsNullOrWhiteSpace(parent)) exeHint = Path.Combine(parent, "game.exe");
                }
                itemNames = NativeBlueprintInstanceFinder.LoadItemIdNameLookup(exeHint);
            }
            catch { }
        }
        IReadOnlyDictionary<string, string>? projectVarLabels = null;
        try
        {
            string? pathHint = connectedExePath;
            if (string.IsNullOrWhiteSpace(pathHint)) pathHint = saveFilePath;
            if (!string.IsNullOrWhiteSpace(pathHint))
            {
                var loaded = ChromiumV8Inspector.LoadProjectVariableLabels(pathHint);
                if (loaded.Count > 0) projectVarLabels = loaded;
            }
        }
        catch { }
        var translator = new SaveFieldTranslator.Batch(entityNames,
            key => projectVarLabels?.GetValueOrDefault(key)
                ?? priors?.MatchComponent(engine, "*", key)?.ZhLabel
                ?? nativeResolver?.Invoke(key));
        var built = new List<SaveEditRow>(fieldList.Count);
        foreach (var field in fieldList)
        {
            string label = SaveLabel(field, translator, entityNames);
            if (SaveFieldTranslator.IsUnresolvedLabel(label) && cachedTranslator != null
                && BuildSaveTranslationField(field, engine) is { } aiMeta
                && cachedTranslator.CachedTranslation(aiMeta) is { Length: > 0 } cachedZh)
            {
                label = MergeAiSaveLabel(label, cachedZh);
            }
            if (itemNames is { Count: > 0 } && field.Path.StartsWith("/inventory/slot_", StringComparison.Ordinal)
                && int.TryParse(field.Path["/inventory/slot_".Length..], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int slotId)
                && itemNames.TryGetValue(slotId, out string? itemName) && !string.IsNullOrWhiteSpace(itemName))
            {
                label = PanelLanguage.Message("SaveUi.Inventory", slotId, itemName);
            }
            built.Add(new SaveEditRow(field, label, entityNames));
        }

        return sortByPriority
            ? built.OrderByDescending(row => SaveFieldTranslator.ComputePriorityScore(row.Node, row.Label)).ToList()
            : built;
    }

    static string SaveDocumentLabel(SaveDocument document)
    {
        if (document.IsEncryptedReadOnly)
            return PanelLanguage.Current["SaveUi.EncryptedReadOnly"];
        if (document.Format == SaveFormat.Compressed && document.ClassName?.Split(" · ", 2) is [var envelope, var name])
        {
            if (envelope=="FastLz") return PanelLanguage.Current["SaveUi.Compressed"];
            if (Enum.TryParse<SaveFormat>(name, out var inner) && inner.ToString() == name && Enum.IsDefined(inner)
                && inner != SaveFormat.Unknown)
                return $"{envelope} · {SaveFormatLabel(inner)}";
            if (!string.IsNullOrWhiteSpace(envelope) && !string.IsNullOrWhiteSpace(name))
                return $"{envelope} · {name}";
        }
        return SaveFormatLabel(document.Format);
    }

    static string SaveFormatLabel(SaveFormat format) => format switch
    {
        SaveFormat.Json => "JSON",
        SaveFormat.EasySave3 => "Easy Save 3",
        SaveFormat.Sol => "SOL (AMF)",
        SaveFormat.JsonLines => "NDJSON",
        SaveFormat.UnityYaml => "Unity YAML",
        SaveFormat.Sjson => "SJSON",
            SaveFormat.GodotResource => "Godot RSRC",
            SaveFormat.OdinBinary => "Odin Binary",
        SaveFormat.Protobuf => "Protobuf",
        SaveFormat.Base64Json => "Base64 JSON",
        SaveFormat.Ini => "INI / CFG",
        SaveFormat.GodotText => PanelLanguage.Current["SaveUi.GodotText"],
        SaveFormat.UnrealGvas => "UE GVAS",
        SaveFormat.UnrealGvasModern => "UE 5.4+ GVAS",
        SaveFormat.Sqlite => "SQLite",
        SaveFormat.Xml => "XML",
        SaveFormat.Plist => "Apple Plist",
        SaveFormat.RpgMakerMv => "RPG Maker MV",
        SaveFormat.RpgMakerMz => "RPG Maker MZ",
        SaveFormat.Compressed => PanelLanguage.Current["SaveUi.Compressed"],
        SaveFormat.MessagePack => "MessagePack",
        SaveFormat.Bson => "BSON",
        SaveFormat.Cbor => "CBOR",
        SaveFormat.Nrbf => ".NET NRBF",
        SaveFormat.GodotVariant => "Godot Variant",
        SaveFormat.RubyMarshal => "Ruby Marshal 4.8",
        SaveFormat.KeyValues => "Valve KeyValues (KV1)",
        SaveFormat.Clausewitz => "Clausewitz",
        SaveFormat.LuaTable => "Lua Table",
        SaveFormat.BinaryPlist => "Binary Plist",
        SaveFormat.Toml => "TOML",
        SaveFormat.Csv => "CSV",
        SaveFormat.Tsv => "TSV",
        SaveFormat.Pickle => "Pickle",
        SaveFormat.Properties => "Java Properties",
        SaveFormat.PhpSerialized => "PHP Serialize",
        SaveFormat.Yaml => "YAML",
        SaveFormat.Nbt => "NBT",
        SaveFormat.StructuredBinary => PanelLanguage.Current["SaveUi.EditableBinary"],
        _ => PanelLanguage.Current["SaveUi.Binary"]
    };

    static IEnumerable<SaveFieldNode> SaveLeafFields(IEnumerable<SaveFieldNode> fields)
    {
        foreach (var field in fields)
        {
            if (field.Children is { Count: > 0 })
            {
                foreach (var child in SaveLeafFields(field.Children)) yield return child;
            }
            else yield return field;
        }
    }

    static string SaveLabel(SaveFieldNode field, SaveFieldTranslator.Batch translator,
        IReadOnlyDictionary<string, string>? entityNames)
    {
        string baseLabel = translator.Translate(field, fallbackLookup: key => TrainerCatalog.ChineseTitle(new EngineAttribute(key, field.RawValue, field.ValueType)));
        baseLabel = SaveFieldTranslator.LocalizeKnownField(field, baseLabel, PanelLanguage.Current.Code, entityNames);
        string? qualifier = ExtractObjectQualifierLabel(field.Path);
        if (!string.IsNullOrWhiteSpace(qualifier)
            && !baseLabel.Contains(qualifier, StringComparison.OrdinalIgnoreCase))
            return $"{qualifier} · {baseLabel}";
        return baseLabel;
    }

    static string? ExtractObjectQualifierLabel(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return null;
        string parent = segments[^2];
        int sep = parent.IndexOf(" · ", StringComparison.Ordinal);
        if (sep < 0) return null;
        string raw = parent[(sep + 3)..].Trim();
        int copyIdx = raw.LastIndexOf(" #", StringComparison.Ordinal);
        if (copyIdx > 0 && int.TryParse(raw[(copyIdx + 2)..], out _))
            raw = raw[..copyIdx].Trim();
        if (raw.Length < 2 || raw.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("None", StringComparison.OrdinalIgnoreCase))
            return null;
        string lang = PanelLanguage.Current.Code;
        string localized = TrainerFieldLocalization.LocalizedTitle(new EngineAttribute(raw, "", "Int32"), lang);
        if (!string.IsNullOrWhiteSpace(localized)
            && !localized.EndsWith("待译", StringComparison.Ordinal)
            && !localized.EndsWith("待譯", StringComparison.Ordinal)
            && !localized.Equals(raw, StringComparison.OrdinalIgnoreCase))
            return localized;
        return raw;
    }

    static TrainerTranslationField? BuildSaveTranslationField(SaveFieldNode node, string engine)
    {
        string rawKey = EngineFieldNames.StripMemberPrefixes(EngineFieldNames.SemanticKey(node.DisplayKey));
        string symbol = SnakeRankingToken(rawKey);
        if (!LocalTrainerTranslator.IsSymbol(symbol)) return null;
        string owner = "save";
        var segments = node.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = segments.Length - 2; i >= 0; i--)
        {
            string candidate = SnakeRankingToken(segments[i]);
            if (candidate.Length >= 2 && !candidate.All(char.IsDigit) && LocalTrainerTranslator.IsSymbol(candidate))
            {
                owner = candidate;
                break;
            }
        }
        string normalizedType = NormalizeSaveFieldTypeForTranslator(node.ValueType);
        if (string.IsNullOrEmpty(normalizedType)) return null;
        return new TrainerTranslationField(engine == "generic" ? "unknown" : engine, owner, symbol, normalizedType);
    }

    internal static string NormalizeSaveFieldTypeForTranslator(string? rawValueType)
    {
        if (string.IsNullOrWhiteSpace(rawValueType)) return "";
        string head = rawValueType.Split('·', StringSplitOptions.TrimEntries)[0].Trim();
        return head.ToLowerInvariant() switch
        {
            "bool" or "boolean" => "Bool",
            "byte" or "uint8" => "Byte",
            "sbyte" or "int8" => "SByte",
            "short" or "int16" => "Int16",
            "ushort" or "uint16" => "UInt16",
            "int" or "int32" or "integer" => "Int32",
            "uint" or "uint32" => "UInt32",
            "long" or "int64" => "Int64",
            "ulong" or "uint64" => "UInt64",
            "float" or "single" or "float32" => "Float32",
            "double" or "number" or "decimal" or "float64" => "Float64",
            _ => ""
        };
    }

    static string MergeAiSaveLabel(string currentLabel, string aiZh)
    {
        if (currentLabel.EndsWith("· 待判断", StringComparison.Ordinal))
        {
            string prefix = currentLabel[..^"· 待判断".Length].TrimEnd();
            if (prefix.Length > 0) return $"{prefix} · AI:{aiZh}";
        }
        return $"AI:{aiZh}";
    }

    async Task TranslateUnknownSaveFieldsAsync()
    {
        string engine = saveDocument?.Format switch
        {
            SaveFormat.UnrealGvas or SaveFormat.UnrealGvasModern => "unreal",
            SaveFormat.GodotText => "godot",
            _ => playerPrefsDocument != null ? "unity" : "generic"
        };
        var candidates = new List<(SaveEditRow Row, TrainerTranslationField Meta)>();
        foreach (var row in saveRows)
        {
            if (!row.CanEdit || !SaveFieldTranslator.IsUnresolvedLabel(row.Label)) continue;
            if (BuildSaveTranslationField(row.Node, engine) is { } meta)
                candidates.Add((row, meta));
            if (candidates.Count >= 36) break;
        }
        if (candidates.Count == 0)
        {
            SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.NoTerms"];
            return;
        }

        trainerTranslator ??= new();
        var translator = trainerTranslator;
        if (localModelStatus != LocalModelStatus.ResidentReady)
        {
            var probed = await localModelEndpoint.ProbeStatusAsync();
            if (!closing) UpdateLocalAiIndicators(probed);
        }
        if (localModelStatus != LocalModelStatus.ResidentReady)
        {
            SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.AiOff"];
            return;
        }

        SaveEditor.SaveStatus.Text = PanelLanguage.Message("SaveUi.Translating", ActiveAiShortName(), candidates.Count);
        var metaList = candidates.Select(c => c.Meta).ToArray();
        for (int pass = 0; pass < 3; pass++)
        {
            if (closing) return;
            bool progressed = await translator.TranslatePendingAsync(metaList);
            if (!progressed) break;
        }
        if (closing) return;

        int updated = 0;
        foreach (var (row, meta) in candidates)
        {
            if (translator.CachedTranslation(meta) is { Length: > 0 } zh)
            {
                row.UpdateLabel(MergeAiSaveLabel(row.Label, zh));
                updated++;
            }
        }
        saveUnresolvedCount = saveRows.Count(row => row.CanEdit && SaveFieldTranslator.IsUnresolvedLabel(row.Label));
        RefreshSaveFilter();
        SaveEditor.SaveStatus.Text = updated > 0
            ? PanelLanguage.Message("SaveUi.Translated", ActiveAiShortName(), updated, candidates.Count)
            : PanelLanguage.Message("SaveUi.Unresolved", ActiveAiShortName());
    }

    async Task PreferActiveMatchedSaveAsync(string matchedPath)
    {
        if (closing || string.IsNullOrWhiteSpace(matchedPath) || !File.Exists(matchedPath)) return;
        activeMatchedSavePath = matchedPath;
        if (saveEditorBusy || dataTableBusy || HasPendingSaveEditorDraft || playerPrefsDocument != null) return;

        bool alreadyOpen = saveDocument != null && string.Equals(saveDocument.FilePath, matchedPath, StringComparison.OrdinalIgnoreCase);
        if (alreadyOpen)
        {
            // Reaffirming A supersedes an unfinished open of B even though A needs no new read.
            saveOpenEpoch++;
        }
        else
        {
            try
            {
                await OpenSaveDocument(matchedPath,
                    PanelLanguage.Message("SaveUi.Switched", Path.GetFileName(matchedPath)),
                    backgroundAutoOpen: true);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                SyncSaveCandidateSelectionToCurrentDocument();
                return;
            }
        }
        if (closing || saveDocument == null || !string.Equals(saveDocument.FilePath, matchedPath, StringComparison.OrdinalIgnoreCase))
            return;

        var existing = (SaveEditor.SaveCandidates.ItemsSource as IEnumerable<SaveCandidateChoice>)?.Select(c => c.Path).ToList() ?? [];
        existing.RemoveAll(p => string.Equals(p, matchedPath, StringComparison.OrdinalIgnoreCase));
        existing.Insert(0, matchedPath);

        suppressingSaveCandidateSelection = true;
        try
        {
            SaveEditor.SaveCandidates.ItemsSource = existing.Select((path, idx) =>
                idx == 0 ? new SaveCandidateChoice(path, PanelLanguage.Message("SaveUi.Live", Path.GetFileName(path))) : new SaveCandidateChoice(path)).ToArray();
            SaveEditor.SaveCandidates.SelectedIndex = 0;
            SaveEditor.SaveCandidatePanel.Visibility = Visibility.Visible;
            SaveEditor.SaveDirectoryPath.Text = Path.GetDirectoryName(matchedPath) ?? "";
        }
        finally { suppressingSaveCandidateSelection = false; }
    }

    void ResetConnectedSaveLookup()
    {
        automaticSaveLookup?.Cancel();
        saveOpenEpoch++;
        automaticSavePath = null;
        activeMatchedSavePath = null;
        if (!automaticSaveList) return;
        automaticSaveList = false;
        SaveEditor.SaveCandidates.ItemsSource = null;
        SaveEditor.SaveCandidatePanel.Visibility = Visibility.Collapsed;
    }

    Task DiscoverConnectedSaves(string executablePath) =>
        DiscoverConnectedSaves(executablePath, static (path, token) =>
            Task.Run(() => SaveFileLocator.FindForExecutable(path, cancellationToken: token), token));

    async Task DiscoverConnectedSaves(string executablePath,
        Func<string, CancellationToken, Task<IReadOnlyList<string>>> discover)
    {
        if (closing || !Path.IsPathFullyQualified(executablePath) ||
            string.Equals(automaticSavePath, executablePath, StringComparison.OrdinalIgnoreCase)) return;
        ResetConnectedSaveLookup();
        automaticSavePath = executablePath;
        using var request = new CancellationTokenSource();
        automaticSaveLookup = request;
        try
        {
            var results = await discover(executablePath, request.Token);
            if (request.IsCancellationRequested || closing || !ReferenceEquals(automaticSaveLookup, request)) return;
            // Prioritize real save files (.sav/.save/.json/etc.) ahead of small launcher .cfg/.ini files,
            // while preserving SaveFileLocator's preference for saves inside the game's own install folder.
            string? installDir = Path.GetDirectoryName(executablePath);
            var installPrefix = string.IsNullOrWhiteSpace(installDir) ? "" : Path.TrimEndingDirectorySeparator(installDir) + Path.DirectorySeparatorChar;
            var localResults = installPrefix.Length > 0
                ? results.Where(p => p.StartsWith(installPrefix, StringComparison.OrdinalIgnoreCase)).ToArray()
                : [];
            string? primary = (!string.IsNullOrWhiteSpace(activeMatchedSavePath) && File.Exists(activeMatchedSavePath)
                    && results.Any(p => string.Equals(p, activeMatchedSavePath, StringComparison.OrdinalIgnoreCase))
                    ? activeMatchedSavePath : null)
                ?? TryPickSchemaMatchedSave(localResults.Length > 0 ? localResults : results)
                ?? (localResults.Length > 0 ? NativeBlueprintInstanceFinder.SelectPrimarySaveCandidate(localResults) : null)
                ?? NativeBlueprintInstanceFinder.SelectPrimarySaveCandidate(results);
            var orderedResults = primary != null
                ? new[] { primary }.Concat(results.Where(p => !string.Equals(p, primary, StringComparison.OrdinalIgnoreCase))).ToArray()
                : results.ToArray();
            automaticSaveList = true;
            suppressingSaveCandidateSelection = true;
            try
            {
                SaveEditor.SaveCandidates.ItemsSource = orderedResults.Select(path =>
                {
                    bool isLive = !string.IsNullOrWhiteSpace(activeMatchedSavePath)
                        && string.Equals(path, activeMatchedSavePath, StringComparison.OrdinalIgnoreCase);
                    return isLive ? new SaveCandidateChoice(path, PanelLanguage.Message("SaveUi.Live", Path.GetFileName(path))) : new SaveCandidateChoice(path);
                }).ToArray();
                SaveEditor.SaveCandidates.SelectedIndex = orderedResults.Length == 0 ? -1 : 0;
                SaveEditor.SaveCandidatePanel.Visibility = orderedResults.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                if (orderedResults.Length > 0)
                    SaveEditor.SaveDirectoryPath.Text = Path.GetDirectoryName(orderedResults[0]) ?? "";
            }
            finally { suppressingSaveCandidateSelection = false; }
            if (HasPendingSaveEditorDraft) SyncSaveCandidateSelectionToCurrentDocument();
            if (saveDocument == null && playerPrefsDocument == null && !saveEditorBusy)
            {
                if (orderedResults.Length == 0)
                {
                    SaveEditor.ShowRecovery("Save.FindHelp");
                    SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.Empty"];
                }
                else
                {
                    // Automatically open the primary save file read-only so its path and fields display immediately (zero writes/backups).
                    try
                    {
                        await OpenSaveDocument(orderedResults[0],
                            PanelLanguage.Message("SaveUi.Auto", orderedResults.Length),
                            backgroundAutoOpen: true);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                    {
                        if (!request.IsCancellationRequested && ReferenceEquals(automaticSaveLookup, request) && !closing)
                            SaveEditor.SaveStatus.Text = PanelLanguage.Message("SaveUi.Found", orderedResults.Length);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            // A cancelled read can surface an I/O error instead of OperationCanceledException.
            if (request.IsCancellationRequested || !ReferenceEquals(automaticSaveLookup, request)) return;
            if (string.Equals(automaticSavePath, executablePath, StringComparison.OrdinalIgnoreCase))
                automaticSavePath = null;
            if (!closing && saveDocument == null && playerPrefsDocument == null)
                SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.Folder"];
        }
        finally { if (ReferenceEquals(automaticSaveLookup, request)) automaticSaveLookup = null; }
    }

    async Task DiscoverSaveCandidates(string? directory)
    {
        automaticSaveList = false;
        string filter = SaveEditor.SaveDiscoveryFilter.Text.Trim();
        if (directory == null && filter.Length == 0)
            throw new InvalidOperationException(PanelLanguage.Current["SaveUi.Filter"]);
        var candidates = await Task.Run(() => SaveFileLocator.Find(filter, directory));
        if (closing) return;
        suppressingSaveCandidateSelection = true;
        try
        {
            SaveEditor.SaveCandidates.ItemsSource = candidates.Select(path => new SaveCandidateChoice(path)).ToArray();
            SaveEditor.SaveCandidates.SelectedIndex = saveDocument == null ? (candidates.Count == 0 ? -1 : 0) : -1;
            SaveEditor.SaveCandidatePanel.Visibility = candidates.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (saveDocument == null && candidates.Count > 0)
                SaveEditor.SaveDirectoryPath.Text = Path.GetDirectoryName(candidates[0]) ?? "";
            else if (saveDocument == null && !string.IsNullOrWhiteSpace(directory))
                SaveEditor.SaveDirectoryPath.Text = directory;
        }
        finally { suppressingSaveCandidateSelection = false; }
        if (saveDocument != null) SyncSaveCandidateSelectionToCurrentDocument();
        SaveEditor.ShowRecovery(candidates.Count == 0 ? "Save.FindHelp" : null);
        SaveEditor.SaveStatus.Text = candidates.Count == 0 ? PanelLanguage.Current["SaveUi.None"]
            : PanelLanguage.Message("SaveUi.Results", candidates.Count);
    }

    void ResumeOtherDrafts(SaveEditRow[] parked)
    {
        var pending = parked.ToDictionary(x => x.Path, StringComparer.Ordinal);
        resettingSaveDrafts = true;
        try
        {
            foreach (var row in saveRows)
            {
                if (!pending.TryGetValue(row.Path, out var old) || !row.CanEdit || old.ValueType != row.ValueType
                    || old.RawValue != row.RawValue) continue;
                row.Target = old.Target;
                row.Included = old.Included;
                pending.Remove(row.Path);
                if (pending.Count == 0) break;
            }
        }
        finally { resettingSaveDrafts = false; }
        saveDraftRevision++;
        if (pending.Count != 0)
            SaveEditor.SaveStatus.Text += " " + PanelLanguage.Message("Save.DraftChanged", pending.Count);
    }

    static string NormalizeEditTargetForSave(SaveDocument? doc, SaveEditRow row, string rawTarget)
    {
        if (doc == null || row.ValueType != "String") return rawTarget;
        bool jsonStyleString = row.RawValue.Length >= 2 && row.RawValue[0] == '"' && row.RawValue[^1] == '"';
        if (!jsonStyleString) return rawTarget;
        string trimmed = rawTarget.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            try
            {
                var reader = new System.Text.Json.Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(trimmed));
                if (reader.Read() && reader.TokenType == System.Text.Json.JsonTokenType.String && !reader.Read())
                    return trimmed;
            }
            catch (System.Text.Json.JsonException) { }
        }
        return System.Text.Json.JsonSerializer.Serialize(rawTarget);
    }

    async Task RescueSaveBackupInteractive()
    {
        if (saveDocument is not { } current)
        {
            SaveEditor.SaveStatus.Text = "请先打开（哪怕已损坏或只读）目标存档文件，再执行损档救援。";
            return;
        }
        var choice = SaveEditor.SaveBackupHistory.SelectedItem as SaveBackupChoice
            ?? SaveEditor.SaveBackupHistory.Items.OfType<SaveBackupChoice>().FirstOrDefault();
        if (choice == null)
        {
            SaveEditor.SaveStatus.Text = "未找到此存档路径的历史备份记录。";
            return;
        }
        await Task.Run(() => SaveBackups.VerifyBackupForRescueSha256(current.FilePath, choice.Backup));
        if (closing) return;
        choice.SetVerification(PanelLanguage.Current["SaveUi.BackupOk"]);
        var action = MessageBox.Show(this,
            $"已通过 SHA-256 完整性核验：\n备份时间：{choice.Created}\n目标文件：{current.FilePath}\n\n"
            + "· 点「是」：受控救援覆盖原档（会先自动备份当前坏档留底，再原子替换并复验 SHA-256）\n"
            + "· 点「否」：仅将已核验备份另存为独立安全副本（不动原文件）\n"
            + "· 点「取消」：退出",
            "损档救援 / 找回已核验备份",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);
        if (action == MessageBoxResult.Cancel) return;
        if (action == MessageBoxResult.No)
        {
            var dlg = new SaveFileDialog
            {
                Title = "另存已核验的存档备份副本",
                FileName = Path.GetFileNameWithoutExtension(current.FilePath) + ".rescued" + Path.GetExtension(current.FilePath),
                InitialDirectory = Path.GetDirectoryName(current.FilePath)
            };
            if (dlg.ShowDialog(this) != true) return;
            string savedPath = await Task.Run(() => SaveBackups.ExportVerifiedBackupCopy(current.FilePath, choice.Backup, dlg.FileName));
            SaveEditor.SaveStatus.Text = $"已通过 SHA-256 核验并另存安全副本：{savedPath}";
            return;
        }
        InvalidateSavePreview();
        var receipt = await Task.Run(() => SaveBackups.RescueBackup(current.FilePath, choice.Backup));
        string msg = $"损档救援完成并复验 SHA-256 一致；替换前的坏档已留底至：{receipt.Backup.BackupPath}" + RetainedSaveFile(receipt);
        await OpenSaveDocument(receipt.FilePath, msg, choice.Backup, afterWrite: true, commit: receipt);
    }

    async Task PreviewSaveEdits(SaveEditRow? singleRow = null, IReadOnlyList<SaveEditRow>? scopedRows = null)
    {
        int revision = saveDraftRevision;
        Dictionary<string, string> edits;
        if (singleRow != null)
            edits = new Dictionary<string, string>(StringComparer.Ordinal) { [singleRow.Path] = NormalizeEditTargetForSave(saveDocument, singleRow, singleRow.Target) };
        else if (scopedRows != null)
            edits = scopedRows.ToDictionary(r => r.Path, r => NormalizeEditTargetForSave(saveDocument, r, r.Target), StringComparer.Ordinal);
        else
            edits = saveDrafts.Snapshot().ToDictionary(kv => kv.Key, kv => NormalizeEditTargetForSave(saveDocument, saveDrafts[kv.Key], kv.Value), StringComparer.Ordinal);
        bool showDiff = SaveEditor.ShowingDiff;
        InvalidateSavePreview();
        if (edits.Count == 0) { SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.NoSelection"]; return; }
        IReadOnlyList<SaveFieldChange> changes;
        if (saveDocument is { } document)
        {
            var preview = await Task.Run(() => SaveBackups.Preview(document, edits));
            if (closing || !ReferenceEquals(document, saveDocument) || revision != saveDraftRevision) return;
            savePreview = preview;
            changes = preview.Changes;
        }
        else if (playerPrefsDocument is { } registry)
        {
            var preview = await Task.Run(() => PlayerPrefsStore.Preview(registry, edits));
            if (closing || !ReferenceEquals(registry, playerPrefsDocument) || revision != saveDraftRevision) return;
            playerPrefsPreview = preview;
            changes = preview.Changes;
        }
        else return;
        SaveEditor.ShowDiff(changes.Count == 0 ? null : changes.Select(change =>
            new SaveDiffRow(saveDrafts[change.Path].DisplayKey, change.Path, change.Before, change.After)).ToArray(), openView: showDiff);
        string checksumNote = string.IsNullOrEmpty(savePreview?.RecalculatedChecksumSummary)
            ? ""
            : $" · {savePreview.RecalculatedChecksumSummary}";
        SaveEditor.SaveStatus.Text = changes.Count == 0 ? PanelLanguage.Current["Data.NoChanges"]
            : PanelLanguage.Message("SaveUi.PendingCount", changes.Count, checksumNote, SaveEditor.SaveWriteButton.Content);
    }

    async Task PreviewSaveRestore(SaveDocument document, SaveBackupChoice choice)
    {
        InvalidateSavePreview();
        var manager = SaveBackups;
        var changes = await Task.Run(() => GameConfigReview.CompareBackup(document, manager, choice.Backup));
        if (closing) return;

        comparedSaveBackup = choice.Backup;
        choice.SetVerification(PanelLanguage.Current["SaveUi.BackupOk"]);
        var ranked = changes.OrderByDescending(c => c.Before is not null && c.After is not null
            ? SaveFieldTranslator.ComputePriorityScore(c.Before, SaveFieldTranslator.TranslateField(c.Before)) : 0);
        SaveEditor.ShowDiff(changes.Count == 0 ? null : ranked.Select(change => new SaveDiffRow(
            (change.After ?? change.Before)!.DisplayKey, change.Path,
            FormatBackupValue(change.Before), FormatBackupValue(change.After),
            change.Before == null ? "SaveUi.Added" : change.After == null ? "SaveUi.Removed" : "SaveUi.Modified")).ToArray(), openView: true);
        SaveEditor.SaveStatus.Text = changes.Count == 0
            ? PanelLanguage.Message("SaveUi.Same", choice.Created)
            : PanelLanguage.Message("SaveUi.Diff", choice.Created, changes.Count);
    }

    static string FormatBackupValue(SaveFieldNode? field) => field == null ? "—"
        : field.RawValue.Length == 0 ? field.ValueType : $"{field.RawValue}  ·  {field.ValueType}";

    static string FormatSaveChanges(IReadOnlyList<SaveFieldChange> changes)
    {
        static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
        return PanelLanguage.Current["SaveUi.DiffHeader"] + Environment.NewLine
            + string.Join(Environment.NewLine, changes.Select(change =>
                $"{Escape(change.Path)}\t{Escape(change.Before)}\t{Escape(change.After)}"));
    }

    int saveDraftRevision;
    void SaveEditChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not SaveEditRow row || e.PropertyName is not (nameof(SaveEditRow.Target) or nameof(SaveEditRow.Included))) return;
        var previous = saveDrafts.Previous(row.Node);
        saveDrafts.Update(row, row.Node, row.Target, row.Included);
        if (resettingSaveDrafts) return;
        var next = saveDrafts.Previous(row.Node);
        if (previous == next) return;
        saveHistory.Record(row, previous, next);
        QueueLargeSaveRefresh();
        saveDraftRevision++;
        if (savePreview != null || playerPrefsPreview != null)
        {
            SaveEditor.SaveStatus.Text = PanelLanguage.Current["SaveUi.Draft"];
            InvalidateSavePreview();
        }
        RefreshSaveActions();
    }

    void InvalidateSavePreview()
    {
        savePreview = null;
        playerPrefsPreview = null;
        comparedSaveBackup = null;
        SaveEditor.ShowDiff(null);
    }

    void RefreshSaveActions()
    {
        int editable = saveEditableCount;
        int pending = saveDrafts.SelectedCount;
        int hiddenPending = 0;
        if (pending > 0)
        {
            ReadSaveFilter();
            hiddenPending = saveDrafts.DraftRows().Count(r => r.Included && !MatchesSaveFilter(r));
        }
        string? activeTargetLabel = saveDocument != null
            ? Path.GetFileName(saveDocument.FilePath)
            : playerPrefsDocument?.Target.DisplayPath;
        SaveEditor.SetFieldEditState(editable, pending, saveRows.Count - editable, saveEditorBusy, hiddenPending, activeTargetLabel);
        SaveEditor.SetHistory(false, saveDrafts.Count, saveHistory.CanUndo, saveHistory.CanRedo,
            !HasPendingSaveEditorDraft && saveDocument is { ReadOnlyReason.Length: 0 } doc &&
            saveOpening.Original is { } backup && (doc.Sha256 != backup.Sha256 || backup.JournalHashes != null));
        bool structuredOpen = saveDocument is { Fields.Count: > 0 } source && GameConfigReview.SupportsStructure(source.Format);
        SaveEditor.CompareStructured.Visibility = structuredOpen ? Visibility.Visible : Visibility.Collapsed;
        SaveEditor.SaveSnapshotDiffButton.Visibility = structuredOpen ? Visibility.Visible : Visibility.Collapsed;
        SaveEditor.SaveWriteButton.IsEnabled = SaveEditor.SaveCopyDiffButton.IsEnabled = !saveEditorBusy && HasSaveWritePreview;
        RefreshSaveLocator();
        SaveEditor.SaveRestoreButton.IsEnabled = !saveEditorBusy && !HasPendingSaveEditorDraft
            && (saveDocument is { ReadOnlyReason.Length: 0 }
                && (saveDocument.Format != SaveFormat.Unknown || activeBinarySchema != null)
                && SaveEditor.SaveBackupHistory.SelectedItem is SaveBackupChoice
                || playerPrefsDocument != null && SaveEditor.SaveBackupHistory.SelectedItem is PlayerPrefsBackupChoice);
        SaveEditor.SaveRescueBackupButton.IsEnabled = !saveEditorBusy && saveDocument != null
            && SaveEditor.SaveBackupHistory.Items.OfType<SaveBackupChoice>().Any();
        SaveEditor.BinarySaveSchemaButton.IsEnabled = !saveEditorBusy && activeBinarySchema != null;
        SaveEditor.CompareBackupButton.IsEnabled = !saveEditorBusy
            && saveDocument is { } document && GameConfigReview.SupportsStructure(document.Format)
            && document.Fields.Count > 0
            && SaveEditor.SaveBackupHistory.SelectedItem is SaveBackupChoice;
        bool hasUnresolved = saveUnresolvedCount != 0;
        SaveEditor.SaveAiTranslateButton.Visibility = hasUnresolved ? Visibility.Visible : Visibility.Collapsed;
        SaveEditor.SaveAiTranslateButton.IsEnabled = !saveEditorBusy && hasUnresolved;
        RefreshSaveClusterActions();
        RefreshDataTableActions();
    }

    SaveClusterMatch? SelectedSaveCluster() => SaveEditor.SaveDiff.SelectedItem is SaveDiffRow selected
        ? lastSaveClusters.FirstOrDefault(c => selected.ChangeKey == "SaveUi.Cluster" && c.Location == selected.Path)
        : lastSaveClusters.FirstOrDefault();

    long lastSaveDiskCheckTick;
    long openedSaveLength = -1;
    DateTime openedSaveLastWriteUtc = DateTime.MinValue;

    void CheckSaveDiskChanged()
    {
        if (closing || saveEditorBusy || saveDocument is not { } doc || !SaveEditor.IsVisible || openedSaveLength < 0) return;
        long now = Environment.TickCount64;
        if (now - lastSaveDiskCheckTick < 2000) return;
        lastSaveDiskCheckTick = now;
        try
        {
            var info = new FileInfo(doc.FilePath);
            bool changed = !info.Exists
                || info.Length != openedSaveLength
                || info.LastWriteTimeUtc != openedSaveLastWriteUtc;
            SaveEditor.SaveDiskChangedBanner.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { }
    }

    void RefreshSaveClusterActions()
    {
        SaveEditor.BinaryCrossMemoryButton.IsEnabled =
            !saveEditorBusy && saveDocument != null && SelectedSaveCluster() != null;
        bool supportsAnchor = saveDocument != null
            && (saveDocument.BinaryInspection is { Streams.Count: > 0 }
                || saveDocument.Format is SaveFormat.Compressed or SaveFormat.Unknown);
        SaveEditor.BinarySendToPage2AnchorButton.IsEnabled = !saveEditorBusy && supportsAnchor;
        bool showAnchorButton = supportsAnchor && saveDocument?.IsEncryptedReadOnly != true;
        SaveEditor.SaveSendToPage2AnchorButton.Visibility = showAnchorButton ? Visibility.Visible : Visibility.Collapsed;
        SaveEditor.SaveSendToPage2AnchorButton.IsEnabled = !saveEditorBusy && showAnchorButton;
    }

    bool HasSaveWritePreview => savePreview is { Changes.Count: > 0 } || playerPrefsPreview is { Changes.Count: > 0 };

    void RefreshSaveLocator() => SaveEditor.SaveLocateField.IsEnabled =
        !saveEditorBusy && SaveEditor.StructureAvailable && SaveEditor.SaveFields.SelectedItem is SaveEditRow;

    async Task LoadBinarySaveSchemaAsync(string? schemaPath)
    {
        if (saveDocument is not { } current) return;
        string? file = schemaPath;
        if (string.IsNullOrWhiteSpace(file))
        {
            var dialog = new OpenFileDialog
            {
                Title = PanelLanguage.Current["SaveUi.OpenTemplate"],
                Filter = $"{PanelLanguage.Current["SaveUi.TemplateType"]}|*.ttc-save.json;*.json|{PanelLanguage.Current["SaveUi.AllFiles"]}|*.*"
            };
            if (dialog.ShowDialog(this) != true) return;
            file = dialog.FileName;
        }
        var schema = await Task.Run(() => BinarySaveSchema.LoadFromFile(file));
        if (closing) return;

        string targetSavePath = current.FilePath;
        int currentTargetLen = BinarySaveSchema.TargetByteLength(current);
        if (!schema.AcceptsFile(current.FilePath, currentTargetLen))
        {
            // Automatically locate a size-matching save file among discovered candidates (e.g. multi-file save slots)
            var candidates = (SaveEditor.SaveCandidates.ItemsSource as IEnumerable<SaveCandidateChoice>)?.ToArray() ?? [];
            var matched = candidates.FirstOrDefault(c =>
            {
                try { return File.Exists(c.Path) && schema.AcceptsFile(c.Path, (int)Math.Min(int.MaxValue, new FileInfo(c.Path).Length)); }
                catch { return false; }
            });
            if (matched == null) throw new InvalidDataException(PanelLanguage.Current["SaveUi.NoFile"]);
            targetSavePath = matched.Path;
            suppressingSaveCandidateSelection = true;
            try { SaveEditor.SaveCandidates.SelectedItem = matched; }
            finally { suppressingSaveCandidateSelection = false; }
        }

        await OpenSaveDocument(targetSavePath,
            PanelLanguage.Message("SaveUi.AppliedTemplate", schema.Title, Path.GetFileName(targetSavePath)), requestedSchema: schema);
        if (closing || !ReferenceEquals(activeBinarySchema, schema)) return;
        // Persist user-loaded schema into %LocalAppData%\CheatL\save-schemas so future opens of the same format auto-decode
        try
        {
            string schemaDir = LocalSaveSchemaPath();
            if (!string.IsNullOrWhiteSpace(schemaDir) && (schema.ExpectedFileSize.HasValue || !string.IsNullOrWhiteSpace(schema.FilePattern)))
            {
                Directory.CreateDirectory(schemaDir);
                string destName = Path.GetFileName(file);
                if (!destName.EndsWith(".ttc-save.json", StringComparison.OrdinalIgnoreCase))
                    destName = Path.GetFileNameWithoutExtension(destName) + ".ttc-save.json";
                File.WriteAllText(Path.Combine(schemaDir, destName), schema.ToJson(), System.Text.Encoding.UTF8);
            }
        }
        catch { }
    }

    async Task PromoteBinaryDiffOffsetsToEditableAsync()
    {
        if (saveDocument is not { } current || lastBinaryDiffSpecs.Count == 0) return;
        var selected = SaveEditor.SaveDiff.SelectedItem is SaveDiffRow selRow
            ? lastBinaryDiffSpecs.Where(s => selRow.FileOffset == s.Offset).ToList()
            : [];
        var toAdd = selected.Count > 0 ? selected : lastBinaryDiffSpecs;
        int targetLen = BinarySaveSchema.TargetByteLength(current);
        var schema = activeBinarySchema != null && activeBinarySchema.MatchesFileSize(targetLen)
            ? activeBinarySchema.WithAddedScalars(toAdd)
            : BinarySaveSchema.FromScalarSpecs(
                PanelLanguage.Message("SaveUi.OffsetTitle", Path.GetFileName(current.FilePath)),
                toAdd,
                expectedFileSize: targetLen);
        await OpenSaveDocument(current.FilePath,
            PanelLanguage.Message("SaveUi.Reviewed", toAdd.Count, schema.Scalars.Count),
            requestedSchema: schema, schemaIsEphemeral: !activeBinarySchemaEphemeral && activeBinarySchema != null ? false : true);
    }

    static string? TryPickSchemaMatchedSave(IReadOnlyList<string> candidates)
    {
        string schemaDir = LocalSaveSchemaPath();
        if (candidates.Count == 0 || string.IsNullOrWhiteSpace(schemaDir) || !Directory.Exists(schemaDir))
            return null;
        foreach (string p in NativeBlueprintInstanceFinder.RankSaveCandidates(candidates).Take(16))
        {
            try
            {
                var info = new FileInfo(p);
                if (!info.Exists || info.Length > SaveFormatDetector.MaximumBytes) continue;
                if (BinarySaveSchema.TryFindMatchingSchema(schemaDir, p, (int)info.Length) != null)
                    return p;
            }
            catch { }
        }
        return null;
    }

    void PopulateGuideComparePeers(SaveDocument document)
    {
        var candidates = (SaveEditor.SaveCandidates.ItemsSource as IEnumerable<SaveCandidateChoice>)?.ToArray() ?? [];
        int targetLen = document.ByteLength;
        bool compressedBinary = document.Format == SaveFormat.Compressed && BinarySaveSchema.SupportsBinarySchema(document);
        string targetExt = Path.GetExtension(document.FilePath);
        var peers = candidates
            .Where(c => !string.Equals(c.Path, document.FilePath, StringComparison.OrdinalIgnoreCase))
            .Where(c =>
            {
                try
                {
                    if (!File.Exists(c.Path)) return false;
                    if (compressedBinary)
                        return string.Equals(Path.GetExtension(c.Path), targetExt, StringComparison.OrdinalIgnoreCase);
                    return new FileInfo(c.Path).Length == targetLen;
                }
                catch { return false; }
            })
            .Take(20)
            .ToArray();
        SaveEditor.GuideComparePeer.ItemsSource = peers;
        SaveEditor.GuideComparePeer.SelectedIndex = peers.Length > 0 ? 0 : -1;
        SaveEditor.GuidePeerDiffButton.IsEnabled = peers.Length > 0;
    }

    async Task LocateGuideBinaryValuesToEditableAsync()
    {
        if (saveDocument is not { } current) return;
        string rawInput = SaveEditor.GuideClusterValues.Text.Trim();
        if (rawInput.Length == 0)
            throw new InvalidOperationException(PanelLanguage.Current["SaveUi.NeedValues"]);

        SaveEditor.BinaryClusterValues.Text = rawInput;
        var order = (SaveByteOrder)SaveEditor.BinaryOrder.SelectedIndex;
        string matchedPath = current.FilePath;
        int matchedLen = BinarySaveSchema.TargetByteLength(current);
        var specs = await Task.Run(() => BinarySaveSchema.FindTokenSpecs(current, rawInput, windowBytes: 96, endian: order, maxResults: 32));
        if (closing || !ReferenceEquals(current, saveDocument)) return;

        // If 0 hits in the currently opened file, generically probe up to 12 sibling candidate saves in the same folder
        // (handles multi-file save slots where the active stat data lives in a sibling file like *d.sav / *data.bin).
        if (specs.Count == 0)
        {
            var siblings = ((SaveEditor.SaveCandidates.ItemsSource as IEnumerable<SaveCandidateChoice>)?.ToArray() ?? [])
                .Where(c => !string.Equals(c.Path, current.FilePath, StringComparison.OrdinalIgnoreCase))
                .Take(12)
                .ToArray();
            var siblingHit = await Task.Run(() =>
            {
                foreach (var sib in siblings)
                {
                    try
                    {
                        var doc = SaveFormatDetector.Open(sib.Path);
                        if (!BinarySaveSchema.SupportsBinarySchema(doc)) continue;
                        var hit = BinarySaveSchema.FindTokenSpecs(doc, rawInput, windowBytes: 96, endian: order, maxResults: 32);
                        if (hit.Count > 0) return (Choice: sib, Length: BinarySaveSchema.TargetByteLength(doc), Specs: hit);
                    }
                    catch { }
                }
                return (Choice: (SaveCandidateChoice?)null, Length: 0, Specs: (IReadOnlyList<BinaryScalarFieldSpec>)[]);
            });
            if (closing || !ReferenceEquals(current, saveDocument)) return;
            if (siblingHit.Choice != null && siblingHit.Specs.Count > 0)
            {
                matchedPath = siblingHit.Choice.Path;
                matchedLen = siblingHit.Length;
                specs = siblingHit.Specs;
                suppressingSaveCandidateSelection = true;
                try { SaveEditor.SaveCandidates.SelectedItem = siblingHit.Choice; }
                finally { suppressingSaveCandidateSelection = false; }
            }
        }

        if (specs.Count == 0)
        {
            SaveEditor.SaveStatus.Text = PanelLanguage.Message("SaveUi.NoValues", Path.GetFileName(current.FilePath));
            return;
        }

        var schema = activeBinarySchema != null && activeBinarySchema.MatchesFileSize(matchedLen)
            && string.Equals(matchedPath, current.FilePath, StringComparison.OrdinalIgnoreCase)
            ? activeBinarySchema.WithAddedScalars(specs)
            : BinarySaveSchema.FromScalarSpecs(PanelLanguage.Message("SaveUi.ValueTitle", Path.GetFileName(matchedPath)), specs, expectedFileSize: matchedLen);
        await OpenSaveDocument(matchedPath,
            PanelLanguage.Message("SaveUi.MatchedOffsets", Path.GetFileName(matchedPath), specs.Count, schema.Scalars.Count),
            requestedSchema: schema, schemaIsEphemeral: true);
    }

    async Task<bool> RunBinaryComparePickerAsync(SaveDocument first, string? selectedPath = null)
    {
        var other = selectedPath;
        if (other == null)
        {
            var picker = new OpenFileDialog { Title = PanelLanguage.Current["SaveUi.ChooseAfter"], Filter = $"{PanelLanguage.Current["SaveUi.AllFiles"]}|*.*" };
            if (picker.ShowDialog(this) != true) return false;
            other = picker.FileName;
        }
        await CompareSaveFiles(first, other);
        return true;
    }

    async Task CompareWithGuidePeerAndPromoteAsync()
    {
        if (saveDocument is not { } current) return;
        if (SaveEditor.GuideComparePeer.SelectedItem is not SaveCandidateChoice peer)
        {
            if (!await RunBinaryComparePickerAsync(current)) return;
            if (closing || !ReferenceEquals(current, saveDocument)) return;
            if (lastBinaryDiffSpecs.Count is > 0 and <= 32)
                await PromoteBinaryDiffOffsetsToEditableAsync();
            return;
        }
        await CompareSaveFiles(current, peer.Path);
        if (closing || !ReferenceEquals(current, saveDocument)) return;
        if (lastBinaryDiffSpecs.Count is > 0 and <= 32)
        {
            await PromoteBinaryDiffOffsetsToEditableAsync();
        }
    }

    void ExportBinarySaveSchema(string? outputPath)
    {
        if (activeBinarySchema is not { } schema) return;
        string? file = outputPath;
        if (string.IsNullOrWhiteSpace(file))
        {
            var dialog = new SaveFileDialog
            {
                Title = PanelLanguage.Current["SaveUi.ExportTemplate"],
                Filter = $"{PanelLanguage.Current["SaveUi.TemplateType"]}|*.ttc-save.json|{PanelLanguage.Current["SaveUi.JsonType"]}|*.json",
                FileName = "binary-save.ttc-save.json"
            };
            if (dialog.ShowDialog(this) != true) return;
            file = dialog.FileName;
        }
        File.WriteAllText(file, schema.ToJson(), System.Text.Encoding.UTF8);
        SaveEditor.SaveStatus.Text = PanelLanguage.Message("SaveUi.Exported", file);
    }
}
