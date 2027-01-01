using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    static BitmapSource? ReadProcessIcon(int processId, Dictionary<string, BitmapSource?> icons)
    {
        string executable;
        try { executable = ProcessExecutable.Read(processId); }
        catch (Win32Exception) { return null; }

        if (!icons.TryGetValue(executable, out var icon))
            icons[executable] = icon = ExtractProcessIcon(executable);
        return icon;
    }

    static BitmapSource? ExtractProcessIcon(string executable)
    {
        uint extracted = ExtractIconEx(executable, 0, nint.Zero, out var icon, 1);
        if (icon == nint.Zero) return null;

        try
        {
            if (extracted != 1) return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or ExternalException)
        {
            return null;
        }
        finally { DestroyIcon(icon); }
    }

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint ExtractIconEx(string file, int index, nint largeIcons, out nint smallIcon, uint count);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DestroyIcon(nint icon);
}
