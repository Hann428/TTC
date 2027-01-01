using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CheatL.Core;

namespace CheatL.Desktop;
public partial class MainWindow
{
    int compatibilityRevision;
    void CompatibilityLayout_Changed(object sender, RoutedEventArgs e)
        => UpdateWorkbenchExtent();
    void UpdateWorkbenchExtent()
    {
        if(MainLayout==null || ProcessDetails==null || CompatibilityPanel==null)return;
        // Expanding evidence must increase scroll extent instead of clipping the engine editor below it.
        // Preserve the table's minimum height plus the editor/evidence rows;
        // smaller displays must scroll the content instead of clipping its tail.
        bool manualScanSelected = ManualScanTab?.IsSelected == true;
        MainLayout.MinWidth = manualScanSelected || SaveModeTab?.IsSelected == true ? 805 : 840;
        MainLayout.MinHeight=760+(ProcessDetails.IsExpanded?52:0)
            +(ProcessDetails.IsExpanded && CompatibilityPanel.IsExpanded?290:0)
            +(ProfileDetails?.IsExpanded==true?180:0)
            +(EngineEvidenceDetails?.IsExpanded==true?70:0)
            +(EngineDiscoveryPanel?.Visibility==Visibility.Visible?88:0)
            + (manualScanSelected ? 48 + (CustomTableLayoutRow?.MinHeight ?? 155) - 155
                + (ScanResultsLayoutRow?.MinHeight ?? 148) - 148 : 0)
            + (manualScanSelected && FieldNameHintsPanel?.IsExpanded == true ? 166 : 0)
            + (manualScanSelected && CandidateEditDetails?.IsExpanded == true ? 126 : 0);
    }
    async void Processes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        supportProtection = AntiCheatEvidenceLevel.Unavailable;
        if (!IsLoaded || trainerOffline || Processes.SelectedItem is not ProcessChoice item) return;
        int revision = ++compatibilityRevision;
        CompatibilitySummary.Text = "启动兼容 · 正在只读检查所选进程…";
        CompatibilityDetails.Text = "";
        try
        {
            var report = await Task.Run(() => {
                string path = ""; string? error = null; var modules = new List<ModuleInfo>();
                try
                {
                    path = ProcessExecutable.Read(item.Id);
                    using var process = Process.GetProcessById(item.Id);
                    foreach (ProcessModule module in process.Modules)
                        modules.Add(new(module.ModuleName, module.FileName, 0, 0));
                }
                catch (Exception ex) { error = ex.Message; }
                return AntiCheatPreflight.Inspect(path, error == null ? modules : null, error);
            });
            if (closing || revision != compatibilityRevision || (Processes.SelectedItem as ProcessChoice)?.Id != item.Id) return;
            ShowCompatibility(report);
        }
        catch (Exception ex)
        {
            if (!closing && revision == compatibilityRevision)
                CompatibilitySummary.Text = "启动兼容 · 检查失败：" + ex.Message;
        }
    }
    void ShowCompatibility(AntiCheatReport report)
    {
        supportProtection = report.Level;
        CompatibilitySummary.Text = "启动兼容 · " + report.Summary;
        var lines = new List<string>();
        foreach (var item in report.Evidence) lines.Add($"{item.Product} · {item.Kind}\n{item.Location}");
        foreach (var hint in report.Hints) lines.Add($"{hint.Game} · {hint.Authority}\n{hint.Instruction}\n来源：{hint.Source}");
        lines.AddRange(report.Limitations);
        CompatibilityDetails.Text = string.Join("\n\n", lines);
        CompatibilityDetails.ToolTip = CompatibilityDetails.Text;
    }
}
