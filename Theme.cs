using System.Windows;
using System.Windows.Media;

namespace GameSqueeze;

/// <summary>
/// The two looks. Every colour in the XAML is a DynamicResource with one of these keys, so Apply() restyles
/// the open windows immediately. Key names are roles, not hues: "Violet" is the accent, "Amber" the action colour.
/// </summary>
public static class Theme
{
    public const string Plum = "Plum", Neon = "Toxic neon";
    public static readonly string[] Names = [Plum, Neon];

    private static readonly Dictionary<string, string> PlumColors = new()
    {
        ["Bg"] = "#15131B", ["TopBg"] = "#1B1823", ["Surface"] = "#1F1C28", ["Surface2"] = "#272333", ["Line"] = "#332E42",
        ["Fg"] = "#ECE9F5", ["Muted"] = "#9A94AD",
        ["Violet"] = "#9B8CFF", ["VioletSoft"] = "#2C2648", ["OnAccent"] = "#17122E", ["Selection"] = "#3B3270",
        ["Saved"] = "#00FFC6", ["Potential"] = "#7DFFE3",
        ["Amber"] = "#FFB547", ["AmberSoft"] = "#3A2E1C", ["OnAmber"] = "#2A1C05",
        ["Coral"] = "#FF7A6B", ["ErrorSoft"] = "#3A1E22",
        ["BarBase"] = "#4A4560", ["DiskCompressed"] = "#9B8CFF", ["FreeSpace"] = "#3E5266",
    };

    // Toxic neon: near-black with a green cast, one neon accent, magenta for errors, deep-teal bar track.
    private static readonly Dictionary<string, string> NeonColors = new()
    {
        ["Bg"] = "#070B0A", ["TopBg"] = "#0A1110", ["Surface"] = "#0D1513", ["Surface2"] = "#13201D", ["Line"] = "#16302A",
        ["Fg"] = "#E6FFF8", ["Muted"] = "#6E8F86",
        ["Violet"] = "#00FFC6", ["VioletSoft"] = "#0F2A24", ["OnAccent"] = "#03231C", ["Selection"] = "#0F2A24",
        ["Saved"] = "#00FFC6", ["Potential"] = "#7DFFE3",
        ["Amber"] = "#00FFC6", ["AmberSoft"] = "#0F2A24", ["OnAmber"] = "#03231C",
        ["Coral"] = "#FF3DA5", ["ErrorSoft"] = "#3A1230",
        ["BarBase"] = "#13463D", ["DiskCompressed"] = "#1F6B5C", ["FreeSpace"] = "#1D2A33",
    };

    // Accent shades for Fluent controls (check boxes, combo boxes, progress): base, light 1-3, dark 1-3.
    private static readonly string[] PlumAccent = ["#9B8CFF", "#AEA2FF", "#C3B8FF", "#D8D1FF", "#7A63F2", "#5B45E0", "#3F2FB0"];
    private static readonly string[] NeonAccent = ["#00FFC6", "#4DFFD7", "#80FFE3", "#B3FFF0", "#00D9A8", "#00B38B", "#008C6D"];

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static SolidColorBrush Solid(string hex) { var b = new SolidColorBrush(C(hex)); b.Freeze(); return b; }

    public static void Apply(string name)
    {
        var r = Application.Current.Resources;
        bool neon = name == Neon;
        foreach (var (key, hex) in neon ? NeonColors : PlumColors) r[key] = Solid(hex);
        r["NeonColor"] = C("#00FFC6");

        // Potential space: translucent in Plum, diagonal neon stripes in Toxic neon.
        if (neon)
        {
            var stripes = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0), EndPoint = new Point(8, 8), MappingMode = BrushMappingMode.Absolute,
                SpreadMethod = GradientSpreadMethod.Repeat,
                GradientStops = { new(C("#00FFC6"), 0), new(C("#00FFC6"), 0.5), new(C("#0A6B57"), 0.5), new(C("#0A6B57"), 1) },
            };
            stripes.Freeze();
            r["PotentialBar"] = stripes;
        }
        else
        {
            var b = new SolidColorBrush(C("#00FFC6")) { Opacity = 0.55 };
            b.Freeze();
            r["PotentialBar"] = b;
        }

        r["ButtonRadius"] = new CornerRadius(neon ? 6 : 16);
        r["PanelRadius"] = new CornerRadius(neon ? 8 : 14);
        r[SystemColors.HighlightBrushKey] = r["Selection"];
        r[SystemColors.InactiveSelectionHighlightBrushKey] = r["Selection"];
        // Last, so a re-evaluation triggered by the resource changes above can't bring the Windows accent back.
        App.SetAccent((neon ? NeonAccent : PlumAccent).Select(C).ToArray());
    }
}
