using System.IO;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    sealed record TableTargetSource(string Id, string Binding, CustomTableTargetReading Reading);

    void PreviewCandidateTableTargets(Func<CustomTableTargetPreview, bool> confirm)
    {
        CommitCustomTableEdits();
        if (!CanReplaceCustomTable)
            throw new InvalidOperationException("请先解除锁定并等待当前操作完成。");
        if (scanner is not { } connected || CandidateGrid.SelectedItems.Count == 0)
            throw new InvalidOperationException("请先选择已确认且有实读值的候选。");

        var readings = ReadTableTargetSources(connected);
        if (readings.Length == 0)
            throw new InvalidOperationException("所选候选没有可用实读值。请核对名称、类型和当前值后重试。");

        var rows = customTableRows.ToArray();
        var entries = CaptureTableItems(ignoreObservations: true);
        var scope = ReadTableTargetScope(connected);
        var preview = CustomTableTargetPreview.Create(entries, readings.Select(row => row.Reading).ToArray(), scope);
        preview = preview with { Skipped = preview.Skipped + CandidateGrid.SelectedItems.Count - readings.Length };
        if (preview.Changes.Count == 0)
        {
            TellTable($"未发现可更新的同名目标值。重名歧义 {preview.Ambiguous} 项，其他跳过 {preview.Skipped} 项。");
            return;
        }
        if (!confirm(preview)) return;

        if (!CanReplaceCustomTable || !customTableRows.SequenceEqual(rows)
            || !CaptureTableItems(ignoreObservations: true).SequenceEqual(entries)
            || !ReadTableTargetSources(connected).SequenceEqual(readings) || ReadTableTargetScope(connected) != scope)
            throw new InvalidOperationException("候选实读、表项或操作状态已变化，请重新打开目标预览。");

        RecordTableEdit();
        foreach (var change in preview.Changes)
        {
            var row = rows[change.Index];
            row.RestoreEntry(row.Entry with { TargetValue = change.After });
        }
        TellTable($"已更新 {preview.Changes.Count} 项 TTC 目标值草稿，可整批撤销。");
    }

    CustomTableGameHint ReadTableTargetScope(Scanner scanner) =>
        new(Path.GetFileName(scanner.Memory.ExecutablePath), ReadTableEngine()?.Game.EngineFamily ?? "generic");

    TableTargetSource[] ReadTableTargetSources(Scanner connected)
    {
        if (!ReferenceEquals(scanner, connected) || !ReferenceEquals(numericTrainer, connected)
            || !connected.Memory.IsAlive || connected.ExactState.Searching)
            return [];
        var (ready, numbers) = connected.ReadConfirmedNumbers();
        if (!ready) return [];
        var confirmed = numbers.Where(number => number.CanApply && number.StorageBinding is { Length: > 0 })
            .ToDictionary(number => number.Id, StringComparer.Ordinal);
        var sources = new List<TableTargetSource>();
        foreach (var item in CandidateGrid.SelectedItems.OfType<CandidateView>())
        {
            if (item.Types?.Count != 1 && (!ReferenceEquals(item, CandidateGrid.SelectedItem) || chosenTypeId != item.Id)) continue;
            if (!confirmed.TryGetValue(item.Id, out var number) || number.Name != item.Name || number.Value != item.Current) continue;
            sources.Add(new(number.Id, number.StorageBinding!, new(number.Name, number.Kind.ToString(), number.Value)));
        }
        return sources.OrderBy(source => source.Id, StringComparer.Ordinal).ToArray();
    }
}
