using System.IO;

namespace CheatL.Desktop;

internal sealed class WorkbenchAppearanceStore(string preferenceFile)
{
    private readonly string path = Path.GetFullPath(preferenceFile);

    internal static WorkbenchAppearanceStore ForCurrentUser() =>
        new(Path.Combine(CheatL.Assistant.UserDataPaths.Root, "appearance.txt"));

    internal WorkbenchAppearance Load()
    {
        try
        {
            if (PreferenceText.Read(path, "Theme") == "Night") return WorkbenchAppearance.Night;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return WorkbenchAppearance.Day;
    }

    internal void Save(WorkbenchAppearance appearance)
    {
        try { PreferenceText.Save(path, appearance == WorkbenchAppearance.Night ? "Night" : "Day"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
