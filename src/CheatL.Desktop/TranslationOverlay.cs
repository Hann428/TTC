using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using CheatL.Assistant;

namespace CheatL.Desktop;

internal sealed class RegionSelector:Window
{
    readonly Canvas canvas=new();readonly Rectangle selection=new(){Stroke=Brushes.White,StrokeThickness=2,Fill=new SolidColorBrush(Color.FromArgb(25,255,255,255))};
    Point anchor;bool dragging;
    internal ScreenRegion? Region {get;private set;}
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int width,int height,uint flags);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hwnd);
    public RegionSelector(Rect physical)
    {
        Title="Cheat L · 框选文字区域";WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;AllowsTransparency=true;Background=new SolidColorBrush(Color.FromArgb(55,0,0,0));Topmost=true;ShowInTaskbar=false;
        Left=physical.Left;Top=physical.Top;Width=physical.Width;Height=physical.Height;Content=canvas;Cursor=Cursors.Cross;
        canvas.Children.Add(selection);canvas.Children.Add(new Border{Background=new SolidColorBrush(Color.FromArgb(235,20,24,26)),Padding=new Thickness(12),Child=new TextBlock{Text="拖动框选文字，松开完成 · Esc取消",Foreground=Brushes.White,FontSize=16,IsHitTestVisible=false},IsHitTestVisible=false});
        SourceInitialized+=(_,_)=>SetWindowPos(new WindowInteropHelper(this).Handle,new nint(-1),(int)physical.X,(int)physical.Y,(int)physical.Width,(int)physical.Height,0x40);
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){e.Handled=true;Close();}};
        MouseLeftButtonDown+=(_,e)=>{anchor=e.GetPosition(canvas);dragging=true;CaptureMouse();e.Handled=true;};
        MouseMove+=(_,e)=>{if(!dragging)return;var p=e.GetPosition(canvas);Canvas.SetLeft(selection,Math.Min(p.X,anchor.X));Canvas.SetTop(selection,Math.Min(p.Y,anchor.Y));selection.Width=Math.Abs(p.X-anchor.X);selection.Height=Math.Abs(p.Y-anchor.Y);};
        MouseLeftButtonUp+=(_,e)=>{
            if(!dragging)return;dragging=false;ReleaseMouseCapture();var p=e.GetPosition(canvas);
            double x=Math.Clamp(Math.Min(p.X,anchor.X),0,ActualWidth),y=Math.Clamp(Math.Min(p.Y,anchor.Y),0,ActualHeight);
            double w=Math.Min(Math.Abs(p.X-anchor.X),ActualWidth-x),h=Math.Min(Math.Abs(p.Y-anchor.Y),ActualHeight-y);
            if(w>=12 && h>=12)Region=new(x/ActualWidth,y/ActualHeight,w/ActualWidth,h/ActualHeight);Close();
        };
    }
}

internal sealed class TranslationOverlay:Window
{
    readonly TextBlock translation=new(){Foreground=Brushes.White,FontSize=22,TextWrapping=TextWrapping.Wrap,LineHeight=32};
    readonly TextBlock original=new(){Foreground=new SolidColorBrush(Color.FromRgb(188,200,205)),FontSize=14,TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,0)};
    readonly TextBlock state=new(){Foreground=new SolidColorBrush(Color.FromRgb(200,207,211)),FontSize=12,Margin=new(0,0,0,8),TextWrapping=TextWrapping.Wrap};
    readonly Border shell;
    [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")] static extern nint GetStyle(nint handle,int index);
    [DllImport("user32.dll",EntryPoint="SetWindowLongPtrW")] static extern nint SetStyle(nint handle,int index,nint value);
    bool locked=true;
    internal event Action? UserPositionChanged;
    public TranslationOverlay()
    {
        Title="Cheat L · AI机翻浮层";WindowStyle=WindowStyle.None;AllowsTransparency=true;Background=Brushes.Transparent;ResizeMode=ResizeMode.CanResizeWithGrip;ShowInTaskbar=false;ShowActivated=false;Topmost=true;Width=700;MinWidth=280;MaxHeight=420;SizeToContent=SizeToContent.Height;FontFamily=new("Microsoft YaHei UI");
        var stack=new StackPanel();stack.Children.Add(state);stack.Children.Add(translation);stack.Children.Add(original);
        shell=new Border{CornerRadius=new(6),BorderBrush=new SolidColorBrush(Color.FromRgb(133,143,149)),BorderThickness=new(1),Padding=new(18,13,18,15),Background=new LinearGradientBrush(new GradientStopCollection{new(Color.FromRgb(65,72,77),0),new(Color.FromRgb(21,25,28),.22),new(Color.FromRgb(12,15,17),1)},new Point(0,0),new Point(.12,1)),Child=new ScrollViewer{Content=stack,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,MaxHeight=370}};
        Content=shell;
        SourceInitialized+=(_,_)=>{SetLocked(locked);ScreenCapture.SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle,0x11);};
        MouseLeftButtonDown+=(_,e)=>{if(!locked && e.ChangedButton==MouseButton.Left){try{DragMove();UserPositionChanged?.Invoke();}catch(InvalidOperationException){}}};
    }
    public void SetLocked(bool value)
    {
        locked=value;var handle=new WindowInteropHelper(this).Handle;if(handle==0)return;
        long style=(long)GetStyle(handle,-20)|0x08000000|0x80;
        style=value?style|0x20:style&~0x20;SetStyle(handle,-20,new nint(style));
        ResizeMode=value?ResizeMode.NoResize:ResizeMode.CanResizeWithGrip;
    }
    public void SetAppearance(double size,double opacity,bool showOriginal)
    {translation.FontSize=size;translation.LineHeight=size*1.45;shell.Background.Opacity=opacity;original.Visibility=showOriginal?Visibility.Visible:Visibility.Collapsed;}
    public void SetText(string source,string translated,string note)
    {translation.Text=translated;original.Text=source;state.Text="AI机翻 · "+note;}
    public void Place(ScreenTarget target,ScreenRegion region,int mode,bool useSavedPosition=false)
    {
        if(useSavedPosition && double.IsFinite(Left) && double.IsFinite(Top)){WindowViewport.Apply(this,WindowViewport.WorkArea(this));return;}
        Rect client=ScreenCapture.ClientBounds(target),r=ScreenCapture.RegionBounds(target,region);
        var transform=PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice??Matrix.Identity;
        Point p=mode==0?new(client.X+(client.Width-ActualWidth/transform.M11)/2,client.Bottom-ActualHeight/transform.M22-25):new(r.X,r.Bottom+8);
        Point local=transform.Transform(p);Left=local.X;Top=local.Y;WindowViewport.Apply(this,WindowViewport.WorkArea(this));
    }
    internal bool ClickThrough=>new WindowInteropHelper(this).Handle is var handle && handle!=0 && ((long)GetStyle(handle,-20)&0x08000020)==0x08000020;
}
