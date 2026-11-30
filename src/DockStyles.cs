using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace TaskDock;

/// <summary>
/// Aussehen des Docks. Jeder Stil setzt den Hintergrund der Leiste und überschreibt bei Bedarf die
/// gemeinsamen Farben (Text, Karten, Menüs …) – alle Widgets, Ausklapp-Fenster und Menüs ziehen mit,
/// weil sie die Farben per DynamicResource holen.
/// </summary>
internal static class DockStyles
{
    public static readonly (string Id, string Name)[] All =
    {
        ("standard", "Standard"),
        ("glass", "Glas"),
        ("oled", "Schwarz (OLED)"),
        ("light", "Hell"),
        ("neon", "Neon"),
        ("cover", "Cover-Farben"),
        ("auto", "Automatisch (hell/dunkel wie Windows)"),
    };

    /// <summary>Windows steht auf "Hell" für Apps?</summary>
    public static bool WindowsIsLight()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    /// <summary>"auto" wird zu "light" oder "standard", je nach Windows-Modus.</summary>
    public static string Resolve(string? id) => id == "auto" ? (WindowsIsLight() ? "light" : "standard") : id ?? "standard";

    /// <summary>Alle Farben, die ein Stil überschreiben darf (Standardwerte stehen in Themes/Dark.xaml).</summary>
    private static readonly string[] Keys =
    {
        "TextPrimary", "TextSecondary", "TextDisabled", "CardBg", "CardHover", "CardBorder", "ButtonHover", "ButtonPressed",
        "MenuBg", "MenuBorder", "Accent", "BarTrack", "DockDivider", "SoftBg", "SoftHover", "SwitchTrack", "SwitchBorder",
        "SwitchThumb", "IndicatorActive", "IndicatorRunning", "OnAccent",
    };

    public sealed class Look
    {
        public Brush Background = Gradient("#F224252C", "#F217181D", vertical: true);
        public Brush Border = Gradient("#3AFFFFFF", "#0FFFFFFF", vertical: true);
        public double BorderWidth = 1;
        public Effect? Effect = Shadow(Colors.Black, 12, 2, 0.45);
        public readonly Dictionary<string, Brush> Resources = new();
    }

    public static Look Get(string? id)
    {
        var look = new Look();
        switch (Resolve(id))
        {
            case "glass":
                look.Background = Gradient("#8C1E1F26", "#73121318", vertical: true);
                look.Border = Gradient("#70FFFFFF", "#14FFFFFF", vertical: true);
                look.Effect = Shadow(Colors.Black, 18, 2, 0.35);
                look.Resources["CardBg"] = B("#1AFFFFFF");
                look.Resources["CardHover"] = B("#2EFFFFFF");
                break;

            case "oled":
                look.Background = B("#FF000000");
                look.Border = B("#1FFFFFFF");
                look.Effect = null;
                look.Resources["CardBg"] = B("#0FFFFFFF");
                look.Resources["CardHover"] = B("#1FFFFFFF");
                look.Resources["MenuBg"] = B("#FA0A0A0C");
                break;

            case "light":
                look.Background = Gradient("#F5F8F9FB", "#F0E9ECF1", vertical: true);
                look.Border = Gradient("#FFFFFFFF", "#24000000", vertical: true);
                look.Effect = Shadow(Colors.Black, 16, 2, 0.22);
                foreach (var (k, v) in new[]
                {
                    ("TextPrimary", "#FF1B1D24"), ("TextSecondary", "#FF5D6270"), ("TextDisabled", "#66000000"),
                    ("CardBg", "#0D000000"), ("CardHover", "#1A000000"), ("CardBorder", "#1F000000"),
                    ("ButtonHover", "#14000000"), ("ButtonPressed", "#0A000000"), ("MenuBg", "#FAF7F8FB"),
                    ("MenuBorder", "#26000000"), ("Accent", "#FF0067C0"), ("BarTrack", "#1A000000"),
                    ("DockDivider", "#1F000000"), ("SoftBg", "#0A000000"), ("SoftHover", "#17000000"),
                    ("SwitchTrack", "#1F000000"), ("SwitchBorder", "#40000000"), ("SwitchThumb", "#FF5D6270"),
                    ("IndicatorActive", "#FF0067C0"), ("IndicatorRunning", "#73000000"), ("OnAccent", "#FFFFFFFF"),
                })
                    look.Resources[k] = B(v);
                break;

            case "neon":
                look.Background = Gradient("#F20B0A12", "#F2120A1A", vertical: true);
                look.Border = Gradient("#FFFF2BD6", "#FF00F0FF", vertical: false);
                look.BorderWidth = 1.5;
                look.Effect = Shadow(C("#FF2BD6"), 16, 0, 0.55);
                look.Resources["Accent"] = B("#FF00F0FF");
                look.Resources["IndicatorActive"] = B("#FF00F0FF");
                look.Resources["IndicatorRunning"] = B("#B3FF2BD6");
                look.Resources["MenuBorder"] = B("#66FF2BD6");
                break;

            case "cover":
                look.Border = Gradient("#4DFFFFFF", "#0FFFFFFF", vertical: true);
                look.Effect = Shadow(Colors.Black, 14, 2, 0.4);
                break; // Hintergrund und Akzent setzt das Dock live aus den Cover-Farben
        }
        return look;
    }

    public static void ApplyResources(Look look)
    {
        var res = Application.Current.Resources;
        foreach (var key in Keys)
        {
            if (look.Resources.TryGetValue(key, out var brush)) res[key] = brush;
            else res.Remove(key); // zurück zum Standardwert aus Dark.xaml
        }
    }

    public static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static SolidColorBrush B(string hex)
    {
        var b = new SolidColorBrush(C(hex));
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush Gradient(string from, string to, bool vertical)
    {
        var g = new LinearGradientBrush(C(from), C(to), vertical ? new Point(0, 0) : new Point(0, 0.5), vertical ? new Point(0, 1) : new Point(1, 0.5));
        g.Freeze();
        return g;
    }

    private static DropShadowEffect Shadow(Color c, double blur, double depth, double opacity)
    {
        var e = new DropShadowEffect { Color = c, BlurRadius = blur, ShadowDepth = depth, Direction = 270, Opacity = opacity };
        e.Freeze();
        return e;
    }
}
