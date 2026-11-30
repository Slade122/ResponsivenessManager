using ResponsivenessManager.Services;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using Windows.UI;

namespace ResponsivenessManager.ViewModels;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>Cached brushes for the heat palette; must be used on the UI thread.</summary>
public static class HeatBrushes
{
    public static SolidColorBrush Stale { get; } = ThemePalette.Brush(ThemePalette.TextDisabled);
    public static SolidColorBrush Neutral { get; } = ThemePalette.Brush(ThemePalette.TextPrimary);
    public static SolidColorBrush Accent { get; } = new(ThemePalette.Accent);
    public static SolidColorBrush Label { get; } = ThemePalette.Brush(ThemePalette.TextLabel);
    public static SolidColorBrush Transparent { get; } = new(Colors.Transparent);
    public static SolidColorBrush TargetRow { get; } = new(ThemePalette.WithAlpha(ThemePalette.Accent, 0x20));

    public static void Configure(string heatPalette, Windows.UI.Color accent, bool light)
    {
        Accent.Color = accent;
        TargetRow.Color = ThemePalette.WithAlpha(accent, 0x20);
        ThemePalette.ConfigureHeat(heatPalette);
    }

    public static SolidColorBrush ForLevel(double level) => ThemePalette.HeatBrush(level);
    public static SolidColorBrush For(HeatScale scale, double? value) => value is { } actual ? ForLevel(scale.Level(actual)) : Stale;
    public static SolidColorBrush Tint(double level, byte alpha) => ThemePalette.HeatBrush(level, alpha);
}
