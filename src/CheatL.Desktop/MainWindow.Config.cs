using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;
public partial class MainWindow
{
    GameConfigWindow? gameConfigWindow;
    string configDiscoveryTarget="";
    GameConfigDiscovery? configDiscovery;
    CancellationTokenSource? configDiscoveryCancellation;
    bool configObserverAttached;
    void StopGameConfigDiscovery()
    {
        configDiscoveryCancellation?.Cancel();configDiscoveryTarget="";configDiscovery=null;
    }
    // Called after a normal game read. This is bounded read-only discovery;
    // it never preloads a writable preview or applies remembered targets.
    void ObserveGameConfigTarget(string executable)
    {
        string target=System.IO.Path.GetFullPath(executable);
        if(configDiscoveryTarget.Equals(target,StringComparison.OrdinalIgnoreCase))return;
        configDiscoveryCancellation?.Cancel();configDiscoveryTarget=target;configDiscovery=null;
        if(!configObserverAttached){configObserverAttached=true;Closed+=(_,_)=>configDiscoveryCancellation?.Cancel();}
        var cancellation=new CancellationTokenSource();configDiscoveryCancellation=cancellation;
        _=DiscoverGameConfigTarget(target,cancellation);
    }
    async Task DiscoverGameConfigTarget(string executable,CancellationTokenSource cancellation)
    {
        try
        {
            var result=await Task.Run(()=>new GameConfigSession(executable).Discover(cancellation.Token),cancellation.Token);
            if(configDiscoveryCancellation==cancellation && !cancellation.IsCancellationRequested)configDiscovery=result;
        }
        catch(Exception error)when(error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or OperationCanceledException or ArgumentException){ }
        finally
        {
            if(configDiscoveryCancellation==cancellation)configDiscoveryCancellation=null;
            cancellation.Dispose();
        }
    }
    void GameConfig_Click(object sender,RoutedEventArgs e) => OpenGameConfig();

    void OpenGameConfig(bool showPresets = false)
    {
        try
        {
            if(gameConfigWindow!=null)
            {
                if (showPresets) gameConfigWindow.ShowPresets();
                if (gameConfigWindow.WindowState == WindowState.Minimized) gameConfigWindow.WindowState = WindowState.Normal;
                gameConfigWindow.Activate();
                return;
            }
            string? executable = null;
            Func<bool>? sameTarget = null;
            if (scanner?.Memory is { IsAlive: true } memory)
            {
                executable = System.IO.Path.GetFullPath(memory.ExecutablePath);
                int pid = memory.ProcessId;
                long ticks = memory.StartTicks;
                sameTarget = () => scanner?.Memory is { IsAlive: true } current
                    && current.ProcessId == pid && current.StartTicks == ticks
                    && current.ExecutablePath.Equals(executable, StringComparison.OrdinalIgnoreCase);
            }
            var discovered = configDiscoveryTarget.Equals(executable,StringComparison.OrdinalIgnoreCase) ? configDiscovery : null;
            gameConfigWindow=new(executable,discovered,sameTarget){Owner=(showPresets ? trainer : null) ?? (Window)this};
            if (showPresets) gameConfigWindow.ShowPresets();
            gameConfigWindow.Closed+=(_,_)=>gameConfigWindow=null;
            gameConfigWindow.Show();
        }
        catch(Exception error){MessageBox.Show(this,error.Message,"游戏配置文件",MessageBoxButton.OK,MessageBoxImage.Information);}
    }
}
