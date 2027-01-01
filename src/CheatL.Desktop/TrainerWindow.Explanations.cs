using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace CheatL.Desktop;

public partial class TrainerWindow
{
    // Production reads the WPF pointer. Offline fixtures inject coordinates,
    // while still raising the same owner event and rendering the actual popup.
    internal Func<IInputElement, Point> ExplanationPointer { get; set; } = Mouse.GetPosition;
    void Explanation_Opening(object sender, ToolTipEventArgs e)
    {
        // ToolTipOpening is Direct: each tooltip owner must register this handler.
        if (sender is FrameworkElement { ToolTip: ToolTip tip } owner)
            PositionExplanation(owner, tip);
    }
    void PositionExplanation(FrameworkElement owner, ToolTip tip)
    {
        if (PresentationSource.FromVisual(owner)?.CompositionTarget is not {} transform) return;
        var origin = owner.PointToScreen(new(0, 0));
        var pointer = owner.PointToScreen(ExplanationPointer(owner));
        var scale = transform.TransformToDevice;
        var logicalWork = WindowViewport.WorkArea(this);
        var work = new Rect(scale.Transform(logicalWork.TopLeft), scale.Transform(logicalWork.BottomRight));
        double below = Math.Max(0, work.Bottom - pointer.Y - 4), above = Math.Max(0, pointer.Y - work.Top - 4);
        tip.DataContext = owner.DataContext;
        tip.MaxWidth = Math.Max(64, Math.Min(380, (pointer.X - work.Left - 4) / scale.M11));
        tip.MaxHeight = Math.Max(64, Math.Min(560, Math.Max(above, below) / scale.M22));
        tip.PlacementTarget = owner;
        tip.Placement = PlacementMode.Custom;
        tip.CustomPopupPlacementCallback = (popup, target, offset) =>
        {
            // WPF's popup callback uses device pixels (unlike MaxWidth/Height).
            // Keep the pointer at the right-top corner, or right-bottom if the
            // popup cannot fit below it. Never flip the popup to the right.
            double left = pointer.X - popup.Width;
            double top = popup.Height <= below ? pointer.Y : pointer.Y - popup.Height;
            return [new(new(left - origin.X, top - origin.Y), PopupPrimaryAxis.None)];
        };
    }
}
