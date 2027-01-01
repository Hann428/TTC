using System.Windows;
using System.Windows.Media;

namespace CheatL.Desktop;

internal enum WorkbenchAppearance
{
    Day,
    Night,
}

internal static class WorkbenchTheme
{
    private static readonly (string Key, int Day, int Night)[] Colors =
    [
        ("ThemeCanvas",       0xA2BFB9, 0x090A0C),
        ("ThemeSurface",      0xBCD3CD, 0x111216),
        ("ThemeRaised",       0xB1C9C3, 0x191A1E),
        ("ThemeGuideTabFill", 0xA2BEB6, 0x22212B),
        ("ThemePrimaryPickerFill", 0xFFFFFF, 0x191A1E),
        ("ThemeInput",        0xC6DCD6, 0x101115),
        ("ThemeText",         0x18251E, 0xF0EFF2),
        ("ThemeMuted",        0x293A30, 0xBEC4CC),
        ("ThemeSubtle",       0x40564C, 0xA5ADB9),
        ("ThemeLine",         0x819E97, 0x343842),
        ("ThemeControlLine",  0x425F58, 0x777E8E),
        ("ThemeButtonFace",   0xCBE0DA, 0x252831),
        ("ThemeButtonBorder", 0x5B7B73, 0x4C5263),
        ("ThemeButtonHover",  0xD7EBE5, 0x313542),
        ("ThemeDangerFill",   0xA8323B, 0xB83842),
        ("ThemeFocus",        0x56326F, 0xDEC1F4),
        ("ThemeLink",         0x15498C, 0x82BDFF),
        ("ThemeAccent",       0x452466, 0xD7B6F1),
        ("ThemeAccentOn",     0xFFFFFF, 0xFFFFFF),
        ("ThemeAccentBorder", 0x624479, 0xBA8AE7),
        ("ThemeSelected",     0x97B9AF, 0x332443),
        ("ThemeAppearanceSelected", 0x8FAFA7, 0x101217),
        ("ThemeLockedRow",    0x93B3AA, 0x191A1E),
        ("ThemeModifiedRow",  0x9BB6AE, 0x231C30),
        ("ThemeModifiedRowBar", 0x56326F, 0xBA8AE7),
        ("ThemeModifiedRowBorder", 0x68897F, 0x4D3B6B),
        ("ThemeModifiedGroupHeader", 0x94B4AA, 0x271F36),
        ("ThemeHover",        0xA9C5BE, 0x272930),
        ("ThemeGood",         0x194B33, 0x9DD7B9),
        ("ThemeGoodSurface",  0xC1D7CA, 0x172B23),
        ("ThemeWarn",         0x633613, 0xF1CE9B),
        ("ThemeWarnSurface",  0xDED4B8, 0x2D2419),
        ("ThemeError",        0x78282D, 0xFFB0BB),
        ("ThemeErrorSurface", 0xE1C9CC, 0x391F27),
        ("ThemeActiveRowBorder", 0x3E997B, 0x2E8C6C),
    ];

    private static ResourceDictionary? palette;

    public static WorkbenchAppearance Current { get; private set; }
    public static event Action? Changed;

    public static void Apply(WorkbenchAppearance appearance)
    {
        var application = Application.Current;
        application.Dispatcher.VerifyAccess();
        if (palette != null && Current == appearance)
            return;

        bool day = appearance == WorkbenchAppearance.Day;
        var next = new ResourceDictionary
        {
            ["ThemeAccentFill"] = CrystalBrush(day),
            ["ThemeAiCrystalIdle"] = AiCrystalBrush(day, active: false),
            ["ThemeAiCrystalActive"] = AiCrystalBrush(day, active: true),
            ["ThemeAiCrystalStarting"] = AiCrystalWarmBrush(day),
            ["ThemeActiveRowGlow"] = ActiveRowGlowBrush(day),
            ["ThemeActiveRowBar"] = ActiveRowBarBrush(day),
            ["ThemeActiveRowSheen"] = FrozenBrush(day ? Color.FromArgb(0x90, 0xE8, 0xFF, 0xF6) : Color.FromArgb(0x58, 0x6E, 0xF7, 0xC8)),
            ["ThemeActiveGlowShadowColor"] = day ? Color.FromRgb(0x18, 0xB8, 0x82) : Color.FromRgb(0x3E, 0xF0, 0xB4),
        };
        foreach (var (key, light, dark) in Colors)
        {
            var brush = new SolidColorBrush(Rgb(day ? light : dark));
            brush.Freeze();
            next.Add(key, brush);
        }

        var dictionaries = application.Resources.MergedDictionaries;
        int index = palette == null ? -1 : dictionaries.IndexOf(palette);
        Current = appearance;
        palette = next;
        if (index < 0)
            dictionaries.Add(next);
        else
            dictionaries[index] = next;
        Changed?.Invoke();
    }

    private static LinearGradientBrush CrystalBrush(bool day)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(.92, 1),
            GradientStops =
            [
                new GradientStop(Rgb(day ? 0x634888 : 0x5D4182), 0),
                new GradientStop(Rgb(day ? 0x4C316E : 0x462C66), .56),
                new GradientStop(Rgb(day ? 0x391F56 : 0x2F1749), 1),
            ],
        };
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush AiCrystalBrush(bool day, bool active)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(.95, 1),
            GradientStops = active
                ?
                [
                    new GradientStop(Rgb(day ? 0x228479 : 0x217D73), 0),
                    new GradientStop(Rgb(day ? 0x166460 : 0x155D5B), .52),
                    new GradientStop(Rgb(day ? 0x0E4649 : 0x0C3F44), 1),
                ]
                :
                [
                    new GradientStop(Rgb(day ? 0x3D6E91 : 0x346082), 0),
                    new GradientStop(Rgb(day ? 0x2A5275 : 0x244666), .54),
                    new GradientStop(Rgb(day ? 0x1C3A58 : 0x172F4A), 1),
                ],
        };
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush AiCrystalWarmBrush(bool day)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(.95, 1),
            GradientStops =
            [
                new GradientStop(Rgb(day ? 0x7A5732 : 0x72502E), 0),
                new GradientStop(Rgb(day ? 0x5E4023 : 0x56391F), .56),
                new GradientStop(Rgb(day ? 0x442B16 : 0x3C2513), 1),
            ],
        };
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush ActiveRowGlowBrush(bool day)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops = day
                ?
                [
                    new GradientStop(Color.FromArgb(0x78, 0x72, 0xF0, 0xC6), 0),
                    new GradientStop(Color.FromArgb(0x46, 0x9C, 0xF5, 0xD6), 0.38),
                    new GradientStop(Color.FromArgb(0x1E, 0xC6, 0xFA, 0xE6), 1),
                ]
                :
                [
                    new GradientStop(Color.FromArgb(0x52, 0x24, 0xD6, 0x9A), 0),
                    new GradientStop(Color.FromArgb(0x2A, 0x1B, 0xA8, 0x7E), 0.42),
                    new GradientStop(Color.FromArgb(0x10, 0x16, 0x74, 0x5C), 1),
                ],
        };
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush ActiveRowBarBrush(bool day)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
            GradientStops =
            [
                new GradientStop(Rgb(day ? 0x16C288 : 0x64F7C5), 0),
                new GradientStop(Rgb(day ? 0x0E9A6C : 0x22C792), 1),
            ],
        };
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color Rgb(int value) =>
        Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);
}
