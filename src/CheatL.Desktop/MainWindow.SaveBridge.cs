using System.Windows;
using CheatL.Core;
using CheatL.Core.SaveFiles;

namespace CheatL.Desktop;

public partial class MainWindow
{
    // One session-local hint. No file is opened, staged or written by this command.
    EngineWriteRequest? saveBridgeReceipt;
    CancellationTokenSource? bridgeSearch;
    IReadOnlyList<SaveBridgeMatch> bridgeResults = [];
    int bridgeIndex;

    void RememberSaveBridge(EngineWriteRequest? write)
    {
        ClearBridgeResults();
        saveBridgeReceipt = write is { UserInitiated:true, PreparingLock:false } ? write : null;
        SaveEditor.SaveBridgeButton.Visibility = saveBridgeReceipt == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void JumpToSaveBridge(EngineWriteRequest write)
    {
        if (saveEditorBusy || dataTableBusy || closing || engineSnapshot is not { WatchOnly:false } current ||
            !IsDisplayedEngineWrite(write, current)) return;
        RememberSaveBridge(write);
        SaveCommandRequested("save-bridge");
    }

    async Task FindSaveBridge()
    {
        if (saveBridgeReceipt is not { } write || engineSnapshot is not { WatchOnly:false } current ||
            DisplayedWriteField(write, current) is not { } field || !write.MatchesField(field))
        {
            RememberSaveBridge(null);
            return;
        }
        var official = trainerLastRanks is { } r && current.ProcessId == r.ProcessId &&
            current.StartTicks == r.StartTicks && write.Identity == r.PlayerIdentity
            ? r.Result.Fields.GetValueOrDefault(field.Name)?.OfficialTitle : null;
        var links=PackLinks(field,current.Engine);
        if (field.Meaning?.Basis!="adapter_contract")
            official=links?.Official?.GetValueOrDefault(PanelLanguage.Current.Code) ?? official;
        var hint = new AppliedScalar(field.Name, FeatureVocabulary.Describe(field).CalculationRole,
            TrainerCatalog.ChineseTitle(field), TrainerFieldLocalization.LocalizedTitle(field, "en-US"),
            write.ExpectedValue, write.NewValue, official ?? "", EngineValueFormat.Input(field with { Value=write.ExpectedValue }), links?.SaveKey ?? "");
        ModeTabs.SelectedItem = SaveModeTab;
        SaveEditor.SaveEditorMode.SelectedIndex = 0;
        await LocateSaveBridge(hint);
    }

    void ClearBridgeResults()
    {
        bridgeSearch?.Cancel();
        if (bridgeResults.Count > 0 && SaveEditor.SaveFields.SelectedItem is SaveEditRow selected &&
            ReferenceEquals(selected.Node, bridgeResults[bridgeIndex].Node)) SaveEditor.SaveFields.SelectedItem = null;
        bridgeResults = [];
        bridgeIndex = 0;
        SaveEditor.ShowBridge(null);
    }

    async Task LocateSaveBridge(AppliedScalar hint)
    {
        ClearBridgeResults();
        var document = saveDocument;
        if (document == null && playerPrefsDocument == null) { SaveEditor.ShowBridge("Bridge.Open"); return; }
        if (document?.IsEncryptedReadOnly == true) { SaveEditor.ShowBridge("Bridge.Encrypted"); return; }
        if (document?.ReadOnlyReason.Length > 0) { SaveEditor.ShowBridge("Bridge.None"); return; }
        int epoch = saveOpenEpoch;
        var rows = saveRows;
        using var search = new CancellationTokenSource();
        bridgeSearch = search;
        try
        {
            // The rows are replaced as a batch. All controls stay on the dispatcher.
            var matches = await Task.Run(() => MemoryToSaveBridge.Match(hint,
                rows.Select(row => new SaveBridgeInput(row.Node, row.Label)),
                owners: rows.FirstOrDefault()?.Owners, cancellation: search.Token), search.Token);
            if (closing || search.IsCancellationRequested || epoch != saveOpenEpoch ||
                !ReferenceEquals(document, saveDocument) || !ReferenceEquals(rows, saveRows)) return;
            bridgeResults = matches;
            SelectBridgeMatch(0);
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        finally { if (bridgeSearch == search) bridgeSearch = null; }
    }

    void SelectBridgeMatch(int index)
    {
        if (bridgeResults.Count == 0) { SaveEditor.ShowBridge("Bridge.None"); return; }
        bridgeIndex = index % bridgeResults.Count;
        var match = bridgeResults[bridgeIndex];
        var row = saveRows.FirstOrDefault(r => ReferenceEquals(r.Node, match.Node));
        if (row == null) { ClearBridgeResults(); return; }
        SaveEditor.SlotOnly.IsChecked=false;
        SaveEditor.SaveFieldFilter.Clear();
        SaveEditor.SaveFieldStatus.SelectedIndex = 0;
        saveNodeScope = null;
        RefreshSaveFilter();
        SaveEditor.ShowBridge(match.ExplanationKey, bridgeIndex+1, bridgeResults.Count);
        SaveEditor.SaveFields.SelectedItem = row;
        SaveEditor.SaveFields.ScrollIntoView(row);
    }
}
