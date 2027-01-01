// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
using CheatL.Core.GamePacks;

namespace CheatL.Desktop;

public partial class MainWindow
{
    readonly GamePackIndexer gamePackIndexer = new();
    GamePackIndex? currentGamePackIndex;
    string currentGamePackContext = "";
    string currentGamePackToken = "";
    CancellationTokenSource? gamePackCancellation;

    void ResetGamePackIndex()
    {
        gamePackCancellation?.Cancel();
        gamePackCancellation?.Dispose();
        gamePackCancellation = null;
        currentGamePackIndex = null;
        currentGamePackContext = "";
        currentGamePackToken = "";
    }

    void ObserveGamePackIndex(string token, IMemorySource source, int revision)
    {
        if (trainerOffline || closing) return;
        if (string.IsNullOrWhiteSpace(source.ExecutablePath)) return;
        string? gameRoot = GamePackIndexer.ResolveGameRootFromExecutable(source.ExecutablePath);
        if (string.IsNullOrWhiteSpace(gameRoot)) return;

        gamePackCancellation?.Cancel();
        gamePackCancellation?.Dispose();
        var cts = new CancellationTokenSource();
        gamePackCancellation = cts;
        _ = LoadGamePackIndexAsync(token, source, gameRoot, revision, cts);
    }

    async Task LoadGamePackIndexAsync(string token, IMemorySource source, string gameRoot, int revision, CancellationTokenSource cts)
    {
        try
        {
            var index = await Task.Run(() => gamePackIndexer.IndexGameDirectory(gameRoot, GamePackIndexBudget.Default, cts.Token), cts.Token);
            if (closing || cts.IsCancellationRequested || token != profileToken || revision != profileRevision
                || !ReferenceEquals(scanner?.Memory, source))
                return;
            currentGamePackIndex = index;
            currentGamePackToken = token;
            currentGamePackContext = GamePackPriorHelper.BuildTranslationContext(index);
            if (index.FieldPriors.Count > 0)
            {
                trainerLastRanks = null;
                RefreshTrainer();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException or ArgumentException)
        {
            // Read-only pack indexing is strictly best-effort and never blocks gameplay attachment.
        }
    }

    GamePackIndex? ActiveGamePackIndexFor(EngineSnapshot snapshot) =>
        currentGamePackIndex != null && currentGamePackToken == $"{snapshot.ProcessId}:{snapshot.StartTicks}"
            ? currentGamePackIndex
            : null;
}
