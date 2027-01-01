using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CheatL.Core;

namespace CheatL.Desktop;
public sealed class PracticeWindow : Window
{
    readonly nint pointer;
    readonly TextBlock values = new() { FontSize = 19, Margin = new Thickness(0, 18, 0, 18), LineHeight = 32 };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    public ulong Address => (ulong)pointer.ToInt64();
    public bool AllowClose { get; set; }
    public PracticeWindow()
    {
        Title = "Cheat L · 练习场（模拟数据）"; Width = 450; Height = 390; ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "ThemeCanvas"); WindowStartupLocation = WindowStartupLocation.CenterOwner;
        pointer = Marshal.AllocHGlobal(4096); Marshal.Copy(new byte[4096], 0, pointer, 4096); Reset();
        var panel = new StackPanel { Margin = new Thickness(24) }; Content = panel;
        panel.Children.Add(new TextBlock { Text = "先让数值改变，再到观察台找候选。", FontSize = 17 });
        panel.Children.Add(new TextBlock { Text = "四种存储类型的模拟属性；不是游戏实测。", Margin = new Thickness(0,8,0,0) });
        panel.Children.Add(values);
        var row = new WrapPanel(); panel.Children.Add(row);
        Add(row, "受伤 −7.25", Damage);
        Add(row, "购买 −25", () => Put(16, NumberKind.Int64, Math.Max(0, Read(16,NumberKind.Int64)-25)));
        Add(row, "用道具 −1", () => Put(32, NumberKind.Int32, Math.Max(0, Read(32,NumberKind.Int32)-1)));
        Add(row, "体力 −5.5", () => Put(48, NumberKind.Float32, Math.Max(0, Read(48,NumberKind.Float32)-5.5)));
        Add(row, "重置数值", Reset);
        var hint = new TextBlock { Text = "应用后，这里的数值也应该改变。\n切换连接或关闭主窗口会释放练习场。", Margin = new Thickness(0,12,0,0) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "ThemeMuted");
        panel.Children.Add(hint);
        timer.Tick += (_,_) => Update(); timer.Start(); Update();
        Closing += (_,e) => { if (!AllowClose) { e.Cancel = true; Hide(); } };
        Closed += (_,_) => { timer.Stop(); Marshal.FreeHGlobal(pointer); };
    }
    void Add(Panel panel,string text,Action action) { var button=new Button { Content=text, Margin=new Thickness(0,0,8,8), Padding=new Thickness(10,8,10,8) }; button.Click+=(_,_)=>{action();Update();};panel.Children.Add(button); }
    void Put(int offset, NumberKind kind, double value) { var bytes=Numbers.Encode(value.ToString(System.Globalization.CultureInfo.InvariantCulture),kind); Marshal.Copy(bytes,0,pointer+offset,bytes.Length); }
    double Read(int offset,NumberKind kind) { var bytes=new byte[Numbers.Size(kind)];Marshal.Copy(pointer+offset,bytes,0,bytes.Length);return Numbers.Decode(bytes,kind); }
    void Reset() { Put(0,NumberKind.Float64,100);Put(16,NumberKind.Int64,500);Put(32,NumberKind.Int32,12);Put(48,NumberKind.Float32,80); }
    internal double Health => Read(0, NumberKind.Float64);
    internal void Damage() => Put(0, NumberKind.Float64, Math.Max(0, Health-7.25));
    void Update() { values.Text=$"生命  {Read(0,NumberKind.Float64)}     金钱  {Read(16,NumberKind.Int64)}\n道具  {Read(32,NumberKind.Int32)}       体力  {Read(48,NumberKind.Float32)}"; }
}
