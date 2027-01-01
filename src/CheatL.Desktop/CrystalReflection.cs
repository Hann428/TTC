using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CheatL.Desktop;

public sealed class CrystalReflection : FrameworkElement
{
    private const double HoverOpacity = .81;
    private static readonly Duration EnterFadeDuration = new(TimeSpan.FromMilliseconds(140));
    private static readonly Duration ExitFadeDuration = new(TimeSpan.FromMilliseconds(105));

    public static readonly DependencyProperty FaceBrushProperty = DependencyProperty.Register(
        nameof(FaceBrush), typeof(Brush), typeof(CrystalReflection),
        new PropertyMetadata(null, (element, _) => ((CrystalReflection)element).ClearReflection()));

    public static readonly DependencyProperty IsPointerOverProperty = DependencyProperty.Register(
        nameof(IsPointerOver), typeof(bool), typeof(CrystalReflection),
        new PropertyMetadata(false, (element, _) =>
        {
            var surface = (CrystalReflection)element;
            surface.UpdateReflection(Mouse.GetPosition(surface));
        }));

    private RadialGradientBrush? reflection;
    private UIElement? pointerSource;

    public CrystalReflection()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            pointerSource = TemplatedParent as UIElement;
            pointerSource?.AddHandler(Mouse.MouseMoveEvent, (MouseEventHandler)OnPointerMove, true);
        };
        Unloaded += (_, _) =>
        {
            pointerSource?.RemoveHandler(Mouse.MouseMoveEvent, (MouseEventHandler)OnPointerMove);
            pointerSource = null;
            ClearReflection();
        };
        IsEnabledChanged += (_, _) =>
        {
            if (!IsEnabled)
                ClearReflection();
        };
    }

    public Brush? FaceBrush
    {
        get => (Brush?)GetValue(FaceBrushProperty);
        set => SetValue(FaceBrushProperty, value);
    }

    public bool IsPointerOver
    {
        get => (bool)GetValue(IsPointerOverProperty);
        set => SetValue(IsPointerOverProperty, value);
    }

    public double CornerRadius { get; set; }

    private void UpdateReflection(Point pointer)
    {
        bool isAccent = FaceBrush is LinearGradientBrush face && ReferenceEquals(face, TryFindResource("ThemeAccentFill"));
        bool isAiCrystal = FaceBrush is LinearGradientBrush aiFace
            && (ReferenceEquals(aiFace, TryFindResource("ThemeAiCrystalIdle"))
                || ReferenceEquals(aiFace, TryFindResource("ThemeAiCrystalActive"))
                || ReferenceEquals(aiFace, TryFindResource("ThemeAiCrystalStarting")));
        if (!IsEnabled || !IsVisible || ActualWidth <= 0 || ActualHeight <= 0
            || SystemParameters.HighContrast || (!isAccent && !isAiCrystal))
        {
            ClearReflection();
            return;
        }

        if (!IsPointerOver)
        {
            if (reflection != null)
                FadeReflection(reflection, 0);
            return;
        }

        if (reflection == null)
        {
            reflection = new RadialGradientBrush
            {
                Opacity = 0,
                RadiusX = .52,
                RadiusY = 1.05,
                GradientStops = isAiCrystal
                    ?
                    [
                        new GradientStop(Color.FromArgb(150, 205, 245, 255), 0),
                        new GradientStop(Color.FromArgb(74, 118, 218, 238), .44),
                        new GradientStop(Color.FromArgb(0, 118, 218, 238), .92),
                    ]
                    :
                    [
                        new GradientStop(Color.FromArgb(135, 210, 180, 255), 0),
                        new GradientStop(Color.FromArgb(68, 164, 105, 235), .44),
                        new GradientStop(Color.FromArgb(0, 164, 105, 235), .92),
                    ],
            };
            InvalidateVisual();
        }
        UpdatePointer(pointer);
        FadeReflection(reflection, HoverOpacity);
    }

    private void OnPointerMove(object sender, MouseEventArgs args)
    {
        if (reflection != null)
            UpdatePointer(args.GetPosition(this));
    }

    internal void UpdatePointer(Point pointer)
    {
        if (!IsPointerOver || reflection is not { } brush || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var center = SystemParameters.ClientAreaAnimation
            ? new Point(Math.Clamp(pointer.X / ActualWidth, 0, 1), Math.Clamp(pointer.Y / ActualHeight, 0, 1))
            : new Point(.5, .5);
        brush.Center = center;
        brush.GradientOrigin = center;
    }

    private void FadeReflection(RadialGradientBrush brush, double target)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            brush.BeginAnimation(Brush.OpacityProperty, null);
            brush.Opacity = target;
            if (target == 0)
                ClearReflection();
            return;
        }

        var fade = new DoubleAnimation(brush.Opacity, target, target > 0 ? EnterFadeDuration : ExitFadeDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        fade.Completed += (_, _) =>
        {
            if (!ReferenceEquals(reflection, brush) || IsPointerOver != (target > 0))
                return;
            if (target == 0)
            {
                ClearReflection();
                return;
            }

            brush.Opacity = target;
            brush.BeginAnimation(Brush.OpacityProperty, null);
        };
        brush.BeginAnimation(Brush.OpacityProperty, fade);
    }

    private void ClearReflection()
    {
        if (reflection is not { } brush)
            return;
        reflection = null;
        brush.BeginAnimation(Brush.OpacityProperty, null);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (reflection != null)
            drawingContext.DrawRoundedRectangle(reflection, null, new Rect(RenderSize), CornerRadius, CornerRadius);
    }
}
