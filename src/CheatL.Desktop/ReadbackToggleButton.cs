using System.Windows.Controls.Primitives;

namespace CheatL.Desktop;

public sealed class ReadbackToggleButton : ToggleButton
{
    public event EventHandler? ToggleRequested;

    // The sampled game state owns IsChecked. Mouse, keyboard and UI Automation only request a change.
    protected override void OnToggle() => ToggleRequested?.Invoke(this, EventArgs.Empty);
}
