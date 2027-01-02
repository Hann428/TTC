using System.IO;
using System.Windows;
using CheatL.Core.SaveFiles;

namespace CheatL.Desktop;

public partial class MainWindow
{
    bool changesOnly;
    HashSet<string> changedPaths=new(StringComparer.Ordinal);

    bool FilterSlotRow(object item)
    {
        if (item is not SaveDiffRow row) return false;
        if (SaveEditor.SlotNumeric.IsChecked.GetValueOrDefault() && !row.NumericChange) return false;
        string kw = SaveEditor.SlotSearch.Text.Trim();
        return kw.Length == 0
            || row.Path.Contains(kw, StringComparison.OrdinalIgnoreCase)
            || row.Field.Contains(kw, StringComparison.OrdinalIgnoreCase);
    }

    void ResetSlotDiff()
    {
        SaveEditor.ShowSlotNavigation(false);
        changedPaths.Clear();
        SaveEditor.SlotOnly.IsChecked=false;
        SaveEditor.SlotOnly.Visibility=SaveEditor.SlotLocate.Visibility=Visibility.Collapsed;
    }

    async Task CompareSameFileWithDisk(SaveDocument source)
    {
        ResetSlotDiff();
        InvalidateSavePreview();
        IReadOnlyList<SlotDifference> differences;
        try
        {
            differences = await Task.Run(() =>
            {
                var latest = SaveFormatDetector.Open(source.FilePath, activeSaveDecryptionOptions);
                return SaveSlotDiffer.Compare(source, latest);
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            SaveEditor.SaveStatus.Text = "无法读取磁盘上的最新存盘进行快照对比：" + ex.Message;
            return;
        }
        if (closing || !ReferenceEquals(source, saveDocument)) return;
        PublishSlotDiffRows(differences, Path.GetFileName(source.FilePath) + "（磁盘最新存盘）");
    }

    async Task CompareSlots(SaveDocument source,string peer)
    {
        if (string.Equals(Path.GetFullPath(peer),source.FilePath,StringComparison.OrdinalIgnoreCase))
        {
            await CompareSameFileWithDisk(source);
            return;
        }
        ResetSlotDiff();
        InvalidateSavePreview();
        IReadOnlyList<SlotDifference> differences;
        try { differences=await Task.Run(()=>SaveSlotDiffer.Compare(source,peer)); }
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException)
        { SaveEditor.SaveStatus.Text=PanelLanguage.Current["Wave18.Mismatch"];return; }
        if (closing || !ReferenceEquals(source,saveDocument)) return;
        PublishSlotDiffRows(differences, Path.GetFileName(peer));
    }

    void PublishSlotDiffRows(IReadOnlyList<SlotDifference> differences, string peerDisplayName)
    {
        changedPaths=differences.Where(x=>x.Before!=null).Select(x=>x.Path).ToHashSet(StringComparer.Ordinal);
        var labels=saveRows.Where(r=>changedPaths.Contains(r.Path)).ToDictionary(r=>r.Path,r=>r.Label,StringComparer.Ordinal);
        var rows=differences.Select(d=>new SaveDiffRow(labels.GetValueOrDefault(d.Path) ?? (d.Before ?? d.After!).DisplayKey,
            d.Path,d.Before?.RawValue ?? "—",d.After?.RawValue ?? "—",d.Change switch {
                SlotChange.Added=>"Wave18.Added",SlotChange.Removed=>"Wave18.Removed",_=>"SaveUi.Modified"})
            { NumericChange = d.Delta is not null and not 0, Delta=d.Delta is { } n ? n.ToString("+0.############################;-0.############################;0") : null }).ToArray();
        SaveEditor.ShowDiff(rows.Length==0?null:rows,true);
        SaveEditor.SaveStatus.Text=rows.Length==0 ? PanelLanguage.Current["Data.NoChanges"]
            : PanelLanguage.Message("SaveUi.SlotSummary",peerDisplayName,rows.Length);
        if (rows.Length==0) return;
        SaveEditor.SaveDiff.SelectedIndex=0;
        SaveEditor.ShowSlotNavigation(true, changedPaths.Count > 0);
        SaveEditor.SaveDiff.Items.Filter = FilterSlotRow;
        SaveEditor.SlotOnly.Visibility=changedPaths.Count>0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void LocateSlotChange()
    {
        if (SaveEditor.SaveDiff.SelectedItem is not SaveDiffRow change || !changedPaths.Contains(change.Path) ||
            saveRows.FirstOrDefault(x=>x.Path==change.Path) is not { } row)
        { SaveEditor.SaveStatus.Text=PanelLanguage.Current["Wave18.Missing"]; return; }
        SaveEditor.SaveFieldFilter.Clear();
        SaveEditor.SaveFieldStatus.SelectedIndex=0;
        saveNodeScope=null;
        SaveEditor.SlotOnly.IsChecked=true;
        RefreshSaveFilter();
        SaveEditor.SlotFields();
        SaveEditor.SaveFields.SelectedItem=row;
        SaveEditor.FocusDraft(row, row.CanEdit);
    }
}
