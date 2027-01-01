using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CheatL.Desktop;

public partial class CustomTablePanel : UserControl
{
    public CustomTablePanel() => InitializeComponent();

    internal event Action<string, object?>? Command;
    internal event Action? SearchChanged;

    void Search_Changed(object sender, TextChangedEventArgs e) => SearchChanged?.Invoke();

    void Group_Changed(object sender, SelectionChangedEventArgs e) => SearchChanged?.Invoke();

    void Command_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name } control) return;
        Command?.Invoke(name, control.DataContext);
        if (control is CheckBox checkBox)
            checkBox.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
    }
}
