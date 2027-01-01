using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;
public partial class MainWindow
{
    void BeginEngineDiscovery(string stage, string detail)
    {
        EngineDiscoveryPanel.Visibility=Visibility.Visible;
        EngineDiscoveryStage.Text=stage;EngineDiscoveryDetail.Text=detail;
        EngineDiscoveryPercent.Text="处理中";EngineDiscoveryBar.Value=0;EngineDiscoveryBar.IsIndeterminate=true;
        trainer?.SetDiscoveryProgress(true, stage, detail, percent: null, percentText: "解析中");
        UpdateWorkbenchExtent();
    }
    void StopEngineDiscovery(string detail)
    {
        trainer?.SetDiscoveryProgress(false);
        if(EngineDiscoveryPanel.Visibility!=Visibility.Visible)return;
        EngineDiscoveryStage.Text="读取已停止";EngineDiscoveryDetail.Text=detail;
        EngineDiscoveryPercent.Text="已停止";EngineDiscoveryBar.IsIndeterminate=false;EngineDiscoveryBar.Value=0;
    }
    void UpdateEngineDiscovery(EngineSnapshot snapshot)
    {
        if(!snapshot.Complete)
        {
            if(snapshot.ReadRetryAvailable)BeginEngineDiscovery("正在重新定位对象",snapshot.Status);
            else StopEngineDiscovery(snapshot.Status);
            return;
        }
        var progress=snapshot.Discovery;
        if(progress==null){EngineDiscoveryPanel.Visibility=Visibility.Collapsed;EngineDiscoveryBar.IsIndeterminate=false;trainer?.SetDiscoveryProgress(false);UpdateWorkbenchExtent();return;}
        if(progress is {Targeted:false} && (progress.TotalSlots<=0 || progress.VisitedSlots<0 || progress.CompletedSweeps<0))
        { BeginEngineDiscovery("正在发现脚本与属性","等待可计算的槽位总量；当前不估算百分比。");return; }
        EngineDiscoveryPanel.Visibility=Visibility.Visible;
        UpdateWorkbenchExtent();
        EngineDiscoveryBar.IsIndeterminate=false;
        if(progress is {Targeted:false})
        {
            long visited=progress.CompletedSweeps>0?progress.TotalSlots:Math.Clamp(progress.VisitedSlots,0,progress.TotalSlots);
            double percent=100.0*visited/progress.TotalSlots;
            EngineDiscoveryBar.Value=percent;EngineDiscoveryPercent.Text=$"{Math.Floor(percent):F0}%";
            EngineDiscoveryStage.Text=progress.CompletedSweeps>0?"首轮扫描完成 · 正在持续更新":"正在发现脚本与属性";
            EngineDiscoveryDetail.Text=$"首轮槽位 {visited:N0} / {progress.TotalSlots:N0} · 当前收集 {Math.Max(0,progress.CollectedObjects):N0} 个对象"
                +(progress.CompletedSweeps>0?$" · 已完成 {progress.CompletedSweeps} 轮":"")+"；扫描进度不代表属性已确认可修改。";
            trainer?.SetDiscoveryProgress(progress.CompletedSweeps == 0, EngineDiscoveryStage.Text, EngineDiscoveryDetail.Text, percent, EngineDiscoveryPercent.Text);
        }
        else
        {
            EngineDiscoveryBar.Value=100;EngineDiscoveryPercent.Text="已返回";
            EngineDiscoveryStage.Text=progress?.Targeted==true?"指定对象检查完成":"属性已读取 · 正在持续更新";
            EngineDiscoveryDetail.Text=progress?.Targeted==true?"本次只检查指定对象，没有遍历全部槽位。"
                :$"当前 {snapshot.Players.Count} 个对象 · {snapshot.Players.Sum(p=>p.Fields.Count)} 个字段；没有槽位总量，不估算扫描比例。";
            trainer?.SetDiscoveryProgress(false);
        }
    }
}
