using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CheatL.Desktop;
public partial class App : Application
{
    private WorkbenchAppearanceStore? appearanceStore;

    partial void ConfigureAppearanceStore(ref WorkbenchAppearanceStore? store);

    protected override void OnStartup(StartupEventArgs e)
    {
        // A static native window needs no GPU rendering; leave shared graphics memory to the game.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        appearanceStore = WorkbenchAppearanceStore.ForCurrentUser();
        ConfigureAppearanceStore(ref appearanceStore);
        WorkbenchTheme.Apply(appearanceStore?.Load() ?? WorkbenchAppearance.Day);
        base.OnStartup(e);
    }

    internal void SaveAppearancePreference(WorkbenchAppearance appearance) => appearanceStore?.Save(appearance);
}
