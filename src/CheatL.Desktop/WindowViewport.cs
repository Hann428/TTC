using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace CheatL.Desktop;

// Window bounds use the containing monitor's work area, expressed in this HWND's WPF units.
internal static class WindowViewport
{
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint="GetMonitorInfoW")][return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    internal static Rect WorkArea(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (handle == 0 || !GetMonitorInfo(MonitorFromWindow(handle, 2), ref info)
            || HwndSource.FromHwnd(handle)?.CompositionTarget is not {} target) return SystemParameters.WorkArea;
        var first = target.TransformFromDevice.Transform(new Point(info.Work.Left, info.Work.Top));
        var last = target.TransformFromDevice.Transform(new Point(info.Work.Right, info.Work.Bottom));
        return new Rect(first, last);
    }
    internal static Rect Fit(Rect work, double width, double height, Point position, bool center = false)
    {
        double margin = Math.Min(12, Math.Min(work.Width, work.Height) / 10);
        double w = Math.Min(width, work.Width - 2 * margin), h = Math.Min(height, work.Height - 2 * margin);
        double left = center || !double.IsFinite(position.X) ? work.Left + (work.Width - w) / 2 : position.X;
        double top = center || !double.IsFinite(position.Y) ? work.Top + (work.Height - h) / 2 : position.Y;
        return new(Math.Clamp(left, work.Left + margin, work.Right - margin - w),
            Math.Clamp(top, work.Top + margin, work.Bottom - margin - h), w, h);
    }
    internal static void Apply(Window window, Rect work, bool center = false)
    {
        var fit = Fit(work, window.Width, window.Height, new(window.Left, window.Top), center);
        // Lower minimums first: the old debug minimum alone could exceed a scaled display.
        window.MinWidth = Math.Min(window.MinWidth, fit.Width);
        window.MinHeight = Math.Min(window.MinHeight, fit.Height);
        window.MaxWidth = work.Width; window.MaxHeight = work.Height;
        if (window.WindowState != WindowState.Normal) return;
        window.Width = fit.Width; window.Height = fit.Height;
        window.Left = fit.Left; window.Top = fit.Top;
    }
    internal static void Attach(Window window)
    {
        nint monitor = 0;
        void FitCurrent(bool center = false)
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == 0) return;
            monitor = MonitorFromWindow(handle, 2);
            Apply(window, WorkArea(window), center);
        }
        window.Loaded += (_, _) => FitCurrent(true);
        window.LocationChanged += (_, _) => {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle != 0 && monitor != 0 && MonitorFromWindow(handle, 2) != monitor) FitCurrent();
        };
        window.DpiChanged += (_, _) => window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FitCurrent()));
        PropertyChangedEventHandler workChanged = (_, e) => {
            if (e.PropertyName == nameof(SystemParameters.WorkArea)) window.Dispatcher.BeginInvoke(new Action(() => FitCurrent()));
        };
        SystemParameters.StaticPropertyChanged += workChanged;
        window.Closed += (_, _) => SystemParameters.StaticPropertyChanged -= workChanged;
    }
}
