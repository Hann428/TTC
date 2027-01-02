using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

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

    void ContextMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name }) return;
        if (CustomTableGrid.SelectedItem is { } selected)
            Command?.Invoke(name, selected);
    }

    void CustomTableGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool inTextBox = e.OriginalSource is TextBoxBase;
        if (inTextBox)
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && CustomTableGrid.SelectedItem is { } editingRow)
            {
                // Enter inside the inline target box commits and applies immediately (CE style)
                if ((e.OriginalSource as FrameworkElement)?.DataContext == editingRow)
                {
                    e.Handled = true;
                    Command?.Invoke("apply", editingRow);
                }
            }
            return;
        }
        if (CustomTableGrid.SelectedItem is not { } selected) return;
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            var targets = CustomTableGrid.SelectedItems.Cast<object>().ToArray();
            foreach (var item in targets) Command?.Invoke("lock", item);
        }
        else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            var targets = CustomTableGrid.SelectedItems.Cast<object>().ToArray();
            foreach (var item in targets) Command?.Invoke("remove", item);
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            Command?.Invoke("apply", selected);
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Command?.Invoke("copy-row", selected);
        }
    }
}
