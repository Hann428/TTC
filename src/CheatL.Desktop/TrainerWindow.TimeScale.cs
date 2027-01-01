using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class TrainerWindow
{
    const double MinCustomTimeScale = 0.001;
    const double MaxCustomTimeScale = 10000.0;
    (string Identity, EngineAttribute Field)? timeScaleBinding;

    void RefreshTimeScale(EngineSnapshot? sample, EnginePlayer? player, IReadOnlySet<string>? historical)
    {
        if (IsFullAttributes || sample is not { Complete: true, WatchOnly: false } || player == null
            || string.IsNullOrWhiteSpace(player.Identity)
            || !sample.Players.Contains(player) || sample.Players.Count(owner => owner.Identity == player.Identity) != 1)
        {
            HideTimeScale();
            return;
        }

        var candidates = player.Fields.Where(field =>
            field.Meaning?.ConceptId == "M-TIME-SCALE" || field.Name is "engine.TimeScale" or "world.TimeDilation").Take(2).ToArray();
        if (candidates is not [var current] || current.Type is not ("Float32" or "Float64")
            || string.IsNullOrWhiteSpace(current.Name)
            || historical?.Contains(current.Name) == true || !TrainerCatalog.CanApply(sample, current)
            || string.IsNullOrWhiteSpace(current.StorageBinding)
            || !double.IsFinite(current.EditScale) || current.EditScale <= 0
            || !double.TryParse(current.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double reading)
            || !double.IsFinite(reading) || current.Type == "Float32" && !float.IsFinite((float)reading))
        {
            HideTimeScale();
            return;
        }

        bool ownerChanged = timeScaleBinding is not { } previous
            || previous.Identity != player.Identity || previous.Field.Name != current.Name;
        timeScaleBinding = (player.Identity, current);
        PanelLanguage.Bind(GlobalTimeScaleReading, TextBlock.TextProperty, "Trainer.TimeReading", reading.ToString("G7", CultureInfo.InvariantCulture));
        if (!TimeScaleCustomInput.IsKeyboardFocusWithin && (ownerChanged || string.IsNullOrWhiteSpace(TimeScaleCustomInput.Text)))
            TimeScaleCustomInput.Text = reading.ToString("G5", CultureInfo.InvariantCulture);
        GlobalTimeScalePanel.IsEnabled = !operationBusy && pendingField != current.Name
            && sample.WavePreset?.Armed != true
            && sample.LockStatus?.Entries?.Any(entry => entry.Active && entry.Identity == player.Identity
                && entry.Field == current.Name) != true;
        GlobalTimeScalePanel.Visibility = Visibility.Visible;
    }

    void HideTimeScale()
    {
        timeScaleBinding = null;
        GlobalTimeScalePanel.Visibility = Visibility.Collapsed;
        GlobalTimeScaleReading.Text = "";
        if (!TimeScaleCustomInput.IsKeyboardFocusWithin)
            TimeScaleCustomInput.Text = "";
    }

    void TimeScale_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string multiplier }) return;
        double factor = multiplier switch { "0.5" => 0.5, "1" => 1, "2" => 2, "3" => 3, _ => 0 };
        if (factor == 0) return;
        TimeScaleCustomInput.Text = multiplier;
        ApplyTimeScaleFactor(factor);
    }

    void TimeScaleCustomApply_Click(object sender, RoutedEventArgs e) => ApplyCustomTimeScale();

    void TimeScaleCustom_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplyCustomTimeScale();
    }

    void ApplyCustomTimeScale()
    {
        if (timeScaleBinding == null || operationBusy
            || GlobalTimeScalePanel.Visibility != Visibility.Visible || !GlobalTimeScalePanel.IsEnabled)
            return;

        string rawText = (TimeScaleCustomInput.Text ?? "").Trim().TrimEnd('x', 'X', '×');
        if (!double.TryParse(rawText, NumberStyles.Float, CultureInfo.InvariantCulture, out double factor)
            || !double.IsFinite(factor) || factor < MinCustomTimeScale || factor > MaxCustomTimeScale)
        {
            Say($"自定义倍速请输入 {MinCustomTimeScale.ToString("G", CultureInfo.InvariantCulture)} 至 {MaxCustomTimeScale.ToString("G", CultureInfo.InvariantCulture)} 之间的数字（如 0.25、5、100、1000）。");
            return;
        }
        ApplyTimeScaleFactor(factor);
    }

    void ApplyTimeScaleFactor(double factor)
    {
        if (timeScaleBinding is not { } binding || operationBusy
            || GlobalTimeScalePanel.Visibility != Visibility.Visible || !GlobalTimeScalePanel.IsEnabled)
            return;

        // The shared Apply dispatcher accepts an input in the field's edit unit.
        double input = factor * binding.Field.EditScale;
        string target = input.ToString("R", CultureInfo.InvariantCulture);
        if (!double.IsFinite(input) || input <= 0
            || !double.TryParse(EngineValueFormat.Raw(binding.Field, target), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double raw)
            || Math.Abs((binding.Field.Type == "Float32" ? (float)raw : raw) - (binding.Field.Type == "Float32" ? (float)factor : factor)) > 1e-6)
        {
            Say("当前字段的单位无法表示这个倍速档位。");
            return;
        }
        dispatch(new(binding.Field.Name, target, "apply",
            OwnerIdentity: binding.Identity, DisplayedValue: binding.Field.Value) { StorageBinding = binding.Field.StorageBinding });
    }
}
