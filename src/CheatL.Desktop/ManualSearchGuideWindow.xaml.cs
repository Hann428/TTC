using System.Windows;

namespace CheatL.Desktop;

public partial class ManualSearchGuideWindow : Window
{
    public ManualSearchGuideWindow()
    {
        InitializeComponent();
        WindowViewport.Attach(this);
    }
}
