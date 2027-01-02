using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CheatL.Desktop;
public partial class App : Application
{
    public const string RunningMutexName = "TTC.CheatL.Running";
    private WorkbenchAppearanceStore? appearanceStore;
    private Mutex? runningMutex;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterApplicationRestart(string? pwzCommandline, int dwFlags);

    partial void ConfigureAppearanceStore(ref WorkbenchAppearanceStore? store);

    protected override void OnStartup(StartupEventArgs e)
    {
        // A static native window needs no GPU rendering; leave shared graphics memory to the game.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        bool isOfflineSmoke = e.Args.Any(a => a.Contains("offline-smoke", StringComparison.OrdinalIgnoreCase));
        if (!isOfflineSmoke)
        {
            try
            {
                runningMutex = new Mutex(false, RunningMutexName);
                _ = RegisterApplicationRestart("", 0);
            }
            catch { }
        }
        appearanceStore = WorkbenchAppearanceStore.ForCurrentUser();
        ConfigureAppearanceStore(ref appearanceStore);
        WorkbenchTheme.Apply(appearanceStore?.Load() ?? WorkbenchAppearance.Day);
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { runningMutex?.Dispose(); } catch { }
        runningMutex = null;
        base.OnExit(e);
    }

    internal void SaveAppearancePreference(WorkbenchAppearance appearance) => appearanceStore?.Save(appearance);
}
