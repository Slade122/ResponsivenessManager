using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ResponsivenessManager.Services;

public static partial class ThemePalette
{
    public static Color Accent { get; private set; } = Color.FromArgb(255, 145, 171, 196);
    public static bool IsLight { get; private set; }
    public static Color PrimaryText { get; private set; } = Color.FromArgb(255, 228, 228, 228);
    public static Color SecondaryText { get; private set; } = Color.FromArgb(255, 165, 165, 165);
    public static Color TitleBarHover { get; private set; } = Color.FromArgb(255, 52, 52, 52);
    public static Color TitleBarPressed { get; private set; } = Color.FromArgb(255, 61, 61, 61);
    public static Color GraphAccent { get; private set; } = Color.FromArgb(255, 104, 190, 255);
    public static Color BadgeForeground => IsLight ? Colors.White : Color.FromArgb(255, 24, 24, 24);
    public static event Action? ThemeChanged;

    public static Color ParseAccent(string value)
    {
        if (value == "Windows") return new Windows.UI.ViewManagement.UISettings().GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
        return Color.FromArgb(255, Convert.ToByte(value.Substring(1, 2), 16), Convert.ToByte(value.Substring(3, 2), 16), Convert.ToByte(value.Substring(5, 2), 16));
    }

    public static void Apply(MainWindow window, AppSettings settings)
    {
        window.ApplyElementTheme(settings.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        });
        var light = window.ThemeIsLight;
        IsLight = light;
        RefreshBrushes();
        PrimaryText = light ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 228, 228, 228);
        SecondaryText = light ? Color.FromArgb(255, 95, 95, 95) : Color.FromArgb(255, 165, 165, 165);
        TitleBarHover = light ? Color.FromArgb(255, 225, 225, 225) : Color.FromArgb(255, 52, 52, 52);
        TitleBarPressed = light ? Color.FromArgb(255, 205, 205, 205) : Color.FromArgb(255, 61, 61, 61);
        GraphAccent = light ? Color.FromArgb(255, 0, 105, 166) : Color.FromArgb(255, 104, 190, 255);
        Accent = ReadableColor(settings.AccentColor is "Windows" || System.Text.RegularExpressions.Regex.IsMatch(settings.AccentColor ?? "", "^#[0-9A-Fa-f]{6}$")
            ? ParseAccent(settings.AccentColor!) : Color.FromArgb(255, 145, 171, 196));
        var resources = Application.Current.Resources;
        var accentValues = new Dictionary<string, object>
        {
            ["SystemAccentColor"] = Accent,
            ["SystemAccentColorLight1"] = Blend(Accent, Colors.White, 0.2),
            ["SystemAccentColorLight2"] = Blend(Accent, Colors.White, 0.4),
            ["SystemAccentColorLight3"] = Blend(Accent, Colors.White, 0.65),
            ["SystemAccentColorDark1"] = Blend(Accent, Colors.Black, 0.15),
            ["SystemAccentColorDark2"] = Blend(Accent, Colors.Black, 0.3),
            ["SystemAccentColorDark3"] = Blend(Accent, Colors.Black, 0.45),
        };
        foreach (var theme in new[] { "Dark", "Light" })
        {
            if (resources.ThemeDictionaries[theme] is ResourceDictionary dictionary)
                foreach (var (key, value) in accentValues) dictionary[key] = value;
        }
        var semantic = new Dictionary<string, Color>
        {
            ["PanelBrush"] = light ? Color.FromArgb(255, 245, 245, 245) : Color.FromArgb(255, 34, 34, 34),
            ["CardBrush"] = light ? Colors.White : Color.FromArgb(255, 34, 34, 34),
            ["CardBorderBrush"] = light ? Color.FromArgb(255, 216, 216, 216) : Color.FromArgb(255, 48, 48, 48),
            ["PanelAltBrush"] = light ? Color.FromArgb(255, 234, 234, 234) : Color.FromArgb(255, 24, 24, 24),
            ["GridLineBrush"] = light ? Color.FromArgb(255, 218, 218, 218) : Color.FromArgb(255, 45, 45, 45),
            ["LabelBrush"] = light ? Color.FromArgb(255, 102, 102, 102) : Color.FromArgb(255, 165, 165, 165),
            ["NeutralBrush"] = light ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 228, 228, 228),
            ["StaleBrush"] = light ? Color.FromArgb(255, 119, 119, 119) : Color.FromArgb(255, 115, 115, 115),
            ["TargetRowBrush"] = Color.FromArgb(0x20, Accent.R, Accent.G, Accent.B),
            ["FrozenSelectionBrush"] = light ? Color.FromArgb(255, 221, 231, 240) : Color.FromArgb(255, 48, 57, 67),
            ["FrozenHoverBrush"] = light ? Color.FromArgb(255, 232, 232, 232) : Color.FromArgb(255, 41, 41, 41),
        };
        foreach (var (key, color) in semantic)
        {
            var brush = new SolidColorBrush(color);
            UpdateResource(resources, key, brush);
            if (resources.ThemeDictionaries[light ? "Light" : "Dark"] is ResourceDictionary dictionary) UpdateResource(dictionary, key, brush);
        }
        var accentBrush = new SolidColorBrush(Accent);
        var warningBrush = new SolidColorBrush(light ? Color.FromArgb(255, 138, 87, 0) : Color.FromArgb(255, 226, 181, 109));
        var problemBrush = new SolidColorBrush(light ? Color.FromArgb(255, 180, 35, 24) : Color.FromArgb(255, 222, 123, 123));
        var secondaryBrush = new SolidColorBrush(light ? Color.FromArgb(255, 85, 85, 85) : Color.FromArgb(255, 189, 189, 189));
        foreach (var (key, value) in new Dictionary<string, object>
        {
            ["AccentBrush"] = accentBrush, ["WarningBrush"] = warningBrush, ["ProblemBrush"] = problemBrush, ["SecondaryTextBrush"] = secondaryBrush,
            ["NeutralColor"] = light ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 228, 228, 228),
            ["PanelAltColor"] = light ? Color.FromArgb(255, 232, 232, 232) : Color.FromArgb(255, 41, 41, 41),
            ["PanelHoverColor"] = light ? Color.FromArgb(255, 218, 218, 218) : Color.FromArgb(255, 52, 52, 52),
            ["PanelPressedColor"] = light ? Color.FromArgb(255, 205, 205, 205) : Color.FromArgb(255, 61, 61, 61),
            ["BorderColor"] = light ? Color.FromArgb(255, 144, 144, 144) : Color.FromArgb(255, 80, 80, 80),
            ["ControlSurfaceBrush"] = new SolidColorBrush(light ? Colors.White : Color.FromArgb(255, 48, 48, 48)),
            ["ControlBorderBrush"] = new SolidColorBrush(light ? Color.FromArgb(255, 176, 176, 176) : Color.FromArgb(255, 59, 59, 59)),
        })
        {
            UpdateResource(resources, key, value);
            if (resources.ThemeDictionaries[light ? "Light" : "Dark"] is ResourceDictionary dictionary) UpdateResource(dictionary, key, value);
        }
        ViewModels.HeatBrushes.Configure(settings.HeatPalette, Accent, light);
        window.ApplyThemeChrome(light);
        window.ApplyBackdrop(settings.Backdrop);
        Ui.SetScale(settings.TextSize, settings.RowDensity, window.RootElement);
        ThemeChanged?.Invoke();
    }


    private static void UpdateResource(ResourceDictionary dictionary, string key, object value)
    {
        if (value is SolidColorBrush next && dictionary.TryGetValue(key, out var current) && current is SolidColorBrush existing)
            existing.Color = next.Color;
        else dictionary[key] = value;
    }

    private static string heatPalette = "Default";
    private static readonly Dictionary<(int Level, byte Alpha), SolidColorBrush> HeatBrushCache = [];

    public static void ConfigureHeat(string palette)
    {
        heatPalette = palette;
        foreach (var (key, brush) in HeatBrushCache)
            brush.Color = HeatColor(Core.HeatPalette.Color(key.Level / 24d, heatPalette), key.Alpha);
    }

    public static SolidColorBrush HeatBrush(double level, byte alpha = 255)
    {
        var key = ((int)Math.Round((double.IsFinite(level) ? Math.Clamp(level, 0, 1) : 0) * 24), alpha);
        if (!HeatBrushCache.TryGetValue(key, out var brush))
        {
            brush = new SolidColorBrush(HeatColor(Core.HeatPalette.Color(key.Item1 / 24d, heatPalette), alpha));
            HeatBrushCache.Add(key, brush);
        }
        return brush;
    }

    private enum PaletteRole
    {
        GridLine,
        SeriesTeal1,
        SeriesSky,
        SeriesRose1,
        SeriesOrange1,
        SeriesIndigo1,
        SeriesTeal2,
        SeriesRed1,
        SeriesPurple1,
        SeriesGold1,
        SeriesRed2,
        SeriesCyan1,
        SeriesMagenta1,
        SeriesBlue1,
        SeriesLime1,
        SeriesRose2,
        SeriesCyan2,
        SeriesOrange2,
        SeriesBlue2,
        SeriesNeutral1,
        SeriesGreen1,
        TextEmphasis,
        SeriesCyan3,
        SeriesOrange3,
        SeriesPurple2,
        SeriesRose3,
        SeriesNeutral2,
        SeriesCyan4,
        SeriesCyan5,
        SeriesCyan6,
        SeriesIndigo2,
        SeriesGold2,
        SeriesGreen2,
        SeriesCyan7,
        SeriesRed3,
        SeriesTeal3,
        SeriesRed4,
        SeriesOrange4,
        SeriesGold3,
        SeriesBlue3,
        SeriesOrange5,
        TextPrimary,
        TextSecondary,
        HoverSurface,
        PressedSurface,
        WindowSurface,
        DefaultAccent,
        SeriesBlue4,
        SeriesCyan8,
        SeriesGreen3,
        SeriesBlue5,
        SeriesIndigo3,
        SeriesOrange6,
        PlotSurface,
        SeriesCyan9,
        SeriesOrange7,
        SeriesIndigo4,
        SeriesRose4,
        SeriesBlue6,
        SeriesNeutral3,
        TextDisabled,
        TextLabel,
        Unobserved,
        SeriesTeal4,
    }

    private static readonly Dictionary<PaletteRole, (Color Dark, Color Light)> RoleColors = new()
    {
        [PaletteRole.GridLine] = (Color.FromArgb(255, 45, 45, 45), Color.FromArgb(255, 218, 218, 218)),
        [PaletteRole.SeriesTeal1] = (Color.FromArgb(255, 128, 203, 196), Color.FromArgb(255, 72, 114, 110)),
        [PaletteRole.SeriesSky] = (Color.FromArgb(255, 104, 190, 255), Color.FromArgb(255, 61, 112, 150)),
        [PaletteRole.SeriesRose1] = (Color.FromArgb(255, 245, 158, 183), Color.FromArgb(255, 145, 93, 108)),
        [PaletteRole.SeriesOrange1] = (Color.FromArgb(255, 255, 194, 100), Color.FromArgb(255, 133, 101, 52)),
        [PaletteRole.SeriesIndigo1] = (Color.FromArgb(255, 168, 147, 255), Color.FromArgb(255, 111, 97, 168)),
        [PaletteRole.SeriesTeal2] = (Color.FromArgb(255, 90, 222, 186), Color.FromArgb(255, 48, 118, 99)),
        [PaletteRole.SeriesRed1] = (Color.FromArgb(255, 244, 133, 106), Color.FromArgb(255, 161, 88, 70)),
        [PaletteRole.SeriesPurple1] = (Color.FromArgb(255, 214, 159, 245), Color.FromArgb(255, 128, 95, 147)),
        [PaletteRole.SeriesGold1] = (Color.FromArgb(255, 210, 218, 112), Color.FromArgb(255, 107, 111, 57)),
        [PaletteRole.SeriesRed2] = (Color.FromArgb(255, 225, 175, 140), Color.FromArgb(255, 130, 101, 81)),
        [PaletteRole.SeriesCyan1] = (Color.FromArgb(255, 110, 178, 200), Color.FromArgb(255, 70, 114, 128)),
        [PaletteRole.SeriesMagenta1] = (Color.FromArgb(255, 239, 124, 210), Color.FromArgb(255, 155, 81, 136)),
        [PaletteRole.SeriesBlue1] = (Color.FromArgb(255, 173, 202, 242), Color.FromArgb(255, 93, 109, 131)),
        [PaletteRole.SeriesLime1] = (Color.FromArgb(255, 150, 210, 145), Color.FromArgb(255, 82, 115, 80)),
        [PaletteRole.SeriesRose2] = (Color.FromArgb(255, 255, 148, 153), Color.FromArgb(255, 153, 89, 92)),
        [PaletteRole.SeriesCyan2] = (Color.FromArgb(255, 137, 216, 225), Color.FromArgb(255, 73, 114, 119)),
        [PaletteRole.SeriesOrange2] = (Color.FromArgb(255, 222, 196, 155), Color.FromArgb(255, 120, 106, 84)),
        [PaletteRole.SeriesBlue2] = (Color.FromArgb(255, 180, 191, 225), Color.FromArgb(255, 101, 107, 126)),
        [PaletteRole.SeriesNeutral1] = (Color.FromArgb(255, 220, 220, 220), Color.FromArgb(255, 108, 108, 108)),
        [PaletteRole.SeriesGreen1] = (Color.FromArgb(255, 170, 223, 190), Color.FromArgb(255, 87, 114, 97)),
        [PaletteRole.TextEmphasis] = (Color.FromArgb(255, 255, 255, 255), Color.FromArgb(255, 32, 32, 32)),
        [PaletteRole.SeriesCyan3] = (Color.FromArgb(255, 79, 195, 247), Color.FromArgb(255, 47, 115, 146)),
        [PaletteRole.SeriesOrange3] = (Color.FromArgb(255, 255, 183, 77), Color.FromArgb(255, 138, 99, 42)),
        [PaletteRole.SeriesPurple2] = (Color.FromArgb(255, 206, 147, 216), Color.FromArgb(255, 132, 94, 138)),
        [PaletteRole.SeriesRose3] = (Color.FromArgb(255, 244, 143, 177), Color.FromArgb(255, 151, 89, 110)),
        [PaletteRole.SeriesNeutral2] = (Color.FromArgb(255, 176, 190, 197), Color.FromArgb(255, 100, 108, 112)),
        [PaletteRole.SeriesCyan4] = (Color.FromArgb(255, 144, 202, 249), Color.FromArgb(255, 79, 111, 137)),
        [PaletteRole.SeriesCyan5] = (Color.FromArgb(255, 144, 180, 212), Color.FromArgb(255, 88, 110, 129)),
        [PaletteRole.SeriesCyan6] = (Color.FromArgb(255, 144, 164, 174), Color.FromArgb(255, 96, 110, 117)),
        [PaletteRole.SeriesIndigo2] = (Color.FromArgb(255, 176, 167, 192), Color.FromArgb(255, 111, 105, 121)),
        [PaletteRole.SeriesGold2] = (Color.FromArgb(255, 185, 201, 166), Color.FromArgb(255, 102, 111, 91)),
        [PaletteRole.SeriesGreen2] = (Color.FromArgb(255, 165, 214, 167), Color.FromArgb(255, 87, 113, 89)),
        [PaletteRole.SeriesCyan7] = (Color.FromArgb(255, 92, 158, 200), Color.FromArgb(255, 65, 112, 142)),
        [PaletteRole.SeriesRed3] = (Color.FromArgb(255, 239, 154, 154), Color.FromArgb(255, 146, 94, 94)),
        [PaletteRole.SeriesTeal3] = (Color.FromArgb(255, 77, 182, 172), Color.FromArgb(255, 50, 118, 112)),
        [PaletteRole.SeriesRed4] = (Color.FromArgb(255, 188, 170, 164), Color.FromArgb(255, 117, 105, 102)),
        [PaletteRole.SeriesOrange4] = (Color.FromArgb(255, 255, 204, 128), Color.FromArgb(255, 127, 102, 64)),
        [PaletteRole.SeriesGold3] = (Color.FromArgb(255, 220, 231, 117), Color.FromArgb(255, 106, 111, 56)),
        [PaletteRole.SeriesBlue3] = (Color.FromArgb(255, 107, 177, 248), Color.FromArgb(255, 66, 110, 154)),
        [PaletteRole.SeriesOrange5] = (Color.FromArgb(255, 255, 202, 120), Color.FromArgb(255, 130, 103, 61)),
        [PaletteRole.TextPrimary] = (Color.FromArgb(255, 228, 228, 228), Color.FromArgb(255, 32, 32, 32)),
        [PaletteRole.TextSecondary] = (Color.FromArgb(255, 165, 165, 165), Color.FromArgb(255, 95, 95, 95)),
        [PaletteRole.HoverSurface] = (Color.FromArgb(255, 52, 52, 52), Color.FromArgb(255, 225, 225, 225)),
        [PaletteRole.PressedSurface] = (Color.FromArgb(255, 61, 61, 61), Color.FromArgb(255, 205, 205, 205)),
        [PaletteRole.WindowSurface] = (Color.FromArgb(255, 24, 24, 24), Color.FromArgb(255, 234, 234, 234)),
        [PaletteRole.DefaultAccent] = (Color.FromArgb(255, 145, 171, 196), Color.FromArgb(255, 93, 109, 125)),
        [PaletteRole.SeriesBlue4] = (Color.FromArgb(255, 116, 128, 143), Color.FromArgb(255, 99, 109, 122)),
        [PaletteRole.SeriesCyan8] = (Color.FromArgb(255, 69, 164, 222), Color.FromArgb(255, 48, 113, 153)),
        [PaletteRole.SeriesGreen3] = (Color.FromArgb(255, 116, 193, 149), Color.FromArgb(255, 70, 116, 89)),
        [PaletteRole.SeriesBlue5] = (Color.FromArgb(255, 66, 131, 224), Color.FromArgb(255, 54, 107, 184)),
        [PaletteRole.SeriesIndigo3] = (Color.FromArgb(255, 154, 122, 220), Color.FromArgb(255, 119, 94, 169)),
        [PaletteRole.SeriesOrange6] = (Color.FromArgb(255, 219, 170, 88), Color.FromArgb(255, 131, 102, 53)),
        [PaletteRole.PlotSurface] = (Color.FromArgb(255, 31, 31, 31), Color.FromArgb(255, 245, 245, 245)),
        [PaletteRole.SeriesCyan9] = (Color.FromArgb(255, 96, 176, 236), Color.FromArgb(255, 60, 111, 149)),
        [PaletteRole.SeriesOrange7] = (Color.FromArgb(255, 222, 171, 94), Color.FromArgb(255, 133, 103, 56)),
        [PaletteRole.SeriesIndigo4] = (Color.FromArgb(255, 164, 143, 225), Color.FromArgb(255, 113, 99, 155)),
        [PaletteRole.SeriesRose4] = (Color.FromArgb(255, 225, 133, 139), Color.FromArgb(255, 153, 90, 95)),
        [PaletteRole.SeriesBlue6] = (Color.FromArgb(255, 128, 141, 155), Color.FromArgb(255, 99, 109, 119)),
        [PaletteRole.SeriesNeutral3] = (Color.FromArgb(255, 190, 199, 209), Color.FromArgb(255, 103, 107, 113)),
        [PaletteRole.TextDisabled] = (Color.FromArgb(255, 115, 115, 115), Color.FromArgb(255, 100, 100, 100)),
        [PaletteRole.TextLabel] = (Color.FromArgb(255, 153, 153, 153), Color.FromArgb(255, 90, 90, 90)),
        [PaletteRole.Unobserved] = (Color.FromArgb(255, 128, 128, 128), Color.FromArgb(255, 108, 108, 108)),
        [PaletteRole.SeriesTeal4] = (Color.FromArgb(255, 83, 214, 197), Color.FromArgb(255, 46, 118, 108)),
    };

    public static Color GridLine => GetColor(PaletteRole.GridLine);
    public static Color SeriesTeal1 => GetColor(PaletteRole.SeriesTeal1);
    public static Color SeriesSky => GetColor(PaletteRole.SeriesSky);
    public static Color SeriesRose1 => GetColor(PaletteRole.SeriesRose1);
    public static Color SeriesOrange1 => GetColor(PaletteRole.SeriesOrange1);
    public static Color SeriesIndigo1 => GetColor(PaletteRole.SeriesIndigo1);
    public static Color SeriesTeal2 => GetColor(PaletteRole.SeriesTeal2);
    public static Color SeriesRed1 => GetColor(PaletteRole.SeriesRed1);
    public static Color SeriesPurple1 => GetColor(PaletteRole.SeriesPurple1);
    public static Color SeriesGold1 => GetColor(PaletteRole.SeriesGold1);
    public static Color SeriesRed2 => GetColor(PaletteRole.SeriesRed2);
    public static Color SeriesCyan1 => GetColor(PaletteRole.SeriesCyan1);
    public static Color SeriesMagenta1 => GetColor(PaletteRole.SeriesMagenta1);
    public static Color SeriesBlue1 => GetColor(PaletteRole.SeriesBlue1);
    public static Color SeriesLime1 => GetColor(PaletteRole.SeriesLime1);
    public static Color SeriesRose2 => GetColor(PaletteRole.SeriesRose2);
    public static Color SeriesCyan2 => GetColor(PaletteRole.SeriesCyan2);
    public static Color SeriesOrange2 => GetColor(PaletteRole.SeriesOrange2);
    public static Color SeriesBlue2 => GetColor(PaletteRole.SeriesBlue2);
    public static Color SeriesNeutral1 => GetColor(PaletteRole.SeriesNeutral1);
    public static Color SeriesGreen1 => GetColor(PaletteRole.SeriesGreen1);
    public static Color TextEmphasis => GetColor(PaletteRole.TextEmphasis);
    public static Color SeriesCyan3 => GetColor(PaletteRole.SeriesCyan3);
    public static Color SeriesOrange3 => GetColor(PaletteRole.SeriesOrange3);
    public static Color SeriesPurple2 => GetColor(PaletteRole.SeriesPurple2);
    public static Color SeriesRose3 => GetColor(PaletteRole.SeriesRose3);
    public static Color SeriesNeutral2 => GetColor(PaletteRole.SeriesNeutral2);
    public static Color SeriesCyan4 => GetColor(PaletteRole.SeriesCyan4);
    public static Color SeriesCyan5 => GetColor(PaletteRole.SeriesCyan5);
    public static Color SeriesCyan6 => GetColor(PaletteRole.SeriesCyan6);
    public static Color SeriesIndigo2 => GetColor(PaletteRole.SeriesIndigo2);
    public static Color SeriesGold2 => GetColor(PaletteRole.SeriesGold2);
    public static Color SeriesGreen2 => GetColor(PaletteRole.SeriesGreen2);
    public static Color SeriesCyan7 => GetColor(PaletteRole.SeriesCyan7);
    public static Color SeriesRed3 => GetColor(PaletteRole.SeriesRed3);
    public static Color SeriesTeal3 => GetColor(PaletteRole.SeriesTeal3);
    public static Color SeriesRed4 => GetColor(PaletteRole.SeriesRed4);
    public static Color SeriesOrange4 => GetColor(PaletteRole.SeriesOrange4);
    public static Color SeriesGold3 => GetColor(PaletteRole.SeriesGold3);
    public static Color SeriesBlue3 => GetColor(PaletteRole.SeriesBlue3);
    public static Color SeriesOrange5 => GetColor(PaletteRole.SeriesOrange5);
    public static Color TextPrimary => GetColor(PaletteRole.TextPrimary);
    public static Color TextSecondary => GetColor(PaletteRole.TextSecondary);
    public static Color HoverSurface => GetColor(PaletteRole.HoverSurface);
    public static Color PressedSurface => GetColor(PaletteRole.PressedSurface);
    public static Color WindowSurface => GetColor(PaletteRole.WindowSurface);
    public static Color DefaultAccent => GetColor(PaletteRole.DefaultAccent);
    public static Color SeriesBlue4 => GetColor(PaletteRole.SeriesBlue4);
    public static Color SeriesCyan8 => GetColor(PaletteRole.SeriesCyan8);
    public static Color SeriesGreen3 => GetColor(PaletteRole.SeriesGreen3);
    public static Color SeriesBlue5 => GetColor(PaletteRole.SeriesBlue5);
    public static Color SeriesIndigo3 => GetColor(PaletteRole.SeriesIndigo3);
    public static Color SeriesOrange6 => GetColor(PaletteRole.SeriesOrange6);
    public static Color PlotSurface => GetColor(PaletteRole.PlotSurface);
    public static Color SeriesCyan9 => GetColor(PaletteRole.SeriesCyan9);
    public static Color SeriesOrange7 => GetColor(PaletteRole.SeriesOrange7);
    public static Color SeriesIndigo4 => GetColor(PaletteRole.SeriesIndigo4);
    public static Color SeriesRose4 => GetColor(PaletteRole.SeriesRose4);
    public static Color SeriesBlue6 => GetColor(PaletteRole.SeriesBlue6);
    public static Color SeriesNeutral3 => GetColor(PaletteRole.SeriesNeutral3);
    public static Color TextDisabled => GetColor(PaletteRole.TextDisabled);
    public static Color TextLabel => GetColor(PaletteRole.TextLabel);
    public static Color Unobserved => GetColor(PaletteRole.Unobserved);
    public static Color SeriesTeal4 => GetColor(PaletteRole.SeriesTeal4);

    private static readonly Dictionary<Color, Color> CanonicalColors = CreateCanonicalColors();
    private static readonly Dictionary<Color, SolidColorBrush> BrushCache = [];
    private static readonly Dictionary<Color, SolidColorBrush> FixedBrushCache = [];

    public static SolidColorBrush FixedBrush(Color color)
    {
        if (!FixedBrushCache.TryGetValue(color, out var brush))
        {
            brush = new SolidColorBrush(color);
            FixedBrushCache.Add(color, brush);
        }
        return brush;
    }
    private static readonly List<(WeakReference<Microsoft.UI.Composition.CompositionColorBrush> Brush, Color Color)> CompositionBrushes = [];
    private static readonly List<(WeakReference<GradientStop> Stop, Color Color)> GradientStops = [];

    private static Color GetColor(PaletteRole role)
    {
        var pair = RoleColors[role];
        return IsLight ? pair.Light : pair.Dark;
    }

    private static Dictionary<Color, Color> CreateCanonicalColors()
    {
        var result = new Dictionary<Color, Color>();
        foreach (var (_, pair) in RoleColors) result[pair.Light] = pair.Dark;
        foreach (var (_, pair) in RoleColors) result[pair.Dark] = pair.Dark;
        return result;
    }

    private static Color Canonical(Color color)
    {
        var opaque = WithAlpha(color, 255);
        return CanonicalColors.TryGetValue(opaque, out var original) ? WithAlpha(original, color.A) : color;
    }

    public static Color ResolveColor(Color color)
    {
        var original = Canonical(color);
        var opaque = WithAlpha(original, 255);
        foreach (var (_, pair) in RoleColors)
            if (pair.Dark == opaque) return WithAlpha(IsLight ? pair.Light : pair.Dark, original.A);
        return color;
    }

    public static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    public static Color HeatColor(Core.HeatColor color, byte alpha = 255)
    {
        var result = Color.FromArgb(alpha, color.Red, color.Green, color.Blue);
        return IsLight ? Blend(result, Colors.Black, 0.45) with { A = alpha } : result;
    }

    private static Color ReadableColor(Color color)
    {
        static double Luminance(Color value)
        {
            static double Linear(byte channel)
            {
                var value = channel / 255d;
                return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(value.R) + 0.7152 * Linear(value.G) + 0.0722 * Linear(value.B);
        }
        var background = Luminance(IsLight ? Color.FromArgb(255, 245, 245, 245) : Color.FromArgb(255, 34, 34, 34));
        var alpha = color.A;
        for (var index = 0; index < 24; index++)
        {
            var foreground = Luminance(color);
            if ((Math.Max(foreground, background) + 0.05) / (Math.Min(foreground, background) + 0.05) >= 4.5) break;
            color = Blend(color, IsLight ? Colors.Black : Colors.White, 0.1);
        }
        return WithAlpha(color, alpha);
    }

    public static SolidColorBrush Brush(Color color)
    {
        var key = Canonical(color);
        if (!BrushCache.TryGetValue(key, out var brush))
        {
            brush = new SolidColorBrush(ResolveColor(key));
            BrushCache.Add(key, brush);
        }
        return brush;
    }

    public static Microsoft.UI.Composition.CompositionColorBrush CompositionBrush(Microsoft.UI.Composition.Compositor compositor, Color color)
    {
        var key = Canonical(color);
        var brush = compositor.CreateColorBrush(ResolveColor(key));
        CompositionBrushes.Add((new(brush), key));
        return brush;
    }

    public static GradientStop Gradient(double offset, Color color)
    {
        var key = Canonical(color);
        var stop = new GradientStop { Offset = offset, Color = ResolveColor(key) };
        GradientStops.Add((new(stop), key));
        return stop;
    }

    public static void SetColor(Microsoft.UI.Composition.CompositionColorBrush brush, Color color, bool themeAware = true)
    {
        var key = Canonical(color);
        for (var index = CompositionBrushes.Count - 1; index >= 0; index--)
            if (!CompositionBrushes[index].Brush.TryGetTarget(out var existing) || ReferenceEquals(existing, brush))
                CompositionBrushes.RemoveAt(index);
        if (themeAware) CompositionBrushes.Add((new(brush), key));
        brush.Color = themeAware ? ResolveColor(key) : color;
    }

    public static void SetColor(GradientStop stop, Color color, bool themeAware = true)
    {
        var key = Canonical(color);
        for (var index = GradientStops.Count - 1; index >= 0; index--)
            if (!GradientStops[index].Stop.TryGetTarget(out var existing) || ReferenceEquals(existing, stop))
                GradientStops.RemoveAt(index);
        if (themeAware) GradientStops.Add((new(stop), key));
        stop.Color = themeAware ? ResolveColor(key) : color;
    }

    private static void RefreshBrushes()
    {
        foreach (var (color, brush) in BrushCache) brush.Color = ResolveColor(color);
        for (var index = CompositionBrushes.Count - 1; index >= 0; index--)
        {
            var entry = CompositionBrushes[index];
            if (entry.Brush.TryGetTarget(out var brush)) brush.Color = ResolveColor(entry.Color);
            else CompositionBrushes.RemoveAt(index);
        }
        for (var index = GradientStops.Count - 1; index >= 0; index--)
        {
            var entry = GradientStops[index];
            if (entry.Stop.TryGetTarget(out var stop)) stop.Color = ResolveColor(entry.Color);
            else GradientStops.RemoveAt(index);
        }
    }

    private static Color Blend(Color from, Color to, double amount) => Color.FromArgb(255,
        (byte)(from.R + (to.R - from.R) * amount), (byte)(from.G + (to.G - from.G) * amount), (byte)(from.B + (to.B - from.B) * amount));
}

public static class Ui
{
    private static double textScale = 1;
    private static double rowScale = 1;
    public static event Action<double, double>? ScaleChanged;
    public static double FontSize(double value) => value * textScale;
    public static double RowHeight(double value) => value * rowScale;
    public static double RowPadding(double value) => value * rowScale;
    public static void SetScale(string textSize, string density, FrameworkElement root)
    {
        var nextTextScale = textSize switch { "Small" => 0.9, "Large" => 1.15, _ => 1 };
        var nextRowScale = density switch { "Compact" => 0.8, "Comfortable" => 1.2, _ => 1 };
        var fontRatio = nextTextScale / textScale;
        textScale = nextTextScale;
        rowScale = nextRowScale;
        ScaleChanged?.Invoke(rowScale, fontRatio);
        ScaleVisualTree(root, fontRatio);
    }

    private static void ScaleListRow(DependencyObject parent)
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is Grid grid && grid.Height is >= 24 and <= 32) grid.Height = RowHeight(28);
            ScaleListRow(child);
        }
    }

    private static void ScaleVisualTree(DependencyObject parent, double fontRatio)
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is TextBlock text) text.FontSize *= fontRatio;
            else if (child is Control control) control.FontSize *= fontRatio;
            if (child is ListViewItem item)
            {
                item.MinHeight = RowHeight(28);
                item.Padding = new Thickness(RowPadding(12), 0, RowPadding(16), 0);
                ScaleListRow(item);
            }
            ScaleVisualTree(child, fontRatio);
        }
    }
}
