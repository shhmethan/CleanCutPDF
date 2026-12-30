using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CleanCutPDF.Core.Models;
using CleanCutPDF.Core.Services;

namespace CleanCutPDF.App.Services;

/// <summary>
/// Applies light/dark, the accent palette, and the font by swapping one
/// resource dictionary in place. Unlike the Python version, nothing is
/// destroyed or rebuilt, so every change is instant.
/// </summary>
public sealed class ThemeService
{
    /// <summary>The default font. It comes with Windows and may not be shipped with the app, so it can be missing (macOS).</summary>
    private const string PreferredFont = "Corbel";

    /// <summary>The bundled font used when <see cref="PreferredFont"/> is not on this computer.</summary>
    private const string FallbackFont = "Inter";

    /// <summary>Fonts that ship inside the app, so they are there on every computer.</summary>
    public static readonly IReadOnlyList<string> BundledFonts = ["Caladea", "Comic Neue", "Inter"];

    private const string BundledFolder = "avares://CleanCutPDF/Assets/Fonts#";

    /// <summary>The 1.x font choices, offered when Windows has them.</summary>
    public static readonly IReadOnlyList<string> FontChoices =
        ["Segoe UI", "Arial", "Tahoma", "Verdana", "Consolas", "Courier New"];

    /// <summary>The font used when none was chosen.</summary>
    public static string DefaultFontName => IsInstalled(PreferredFont) ? PreferredFont : FallbackFont;

    private static ResourceDictionary? _applied;
    private static (AppThemeMode, AppAccent, string, int)? _appliedKey;

    public ThemeService(ISettingsService settings)
    {
        settings.Changed += (_, current) => Apply(current);
    }

    /// <summary>Font choices that are installed on this computer.</summary>
    public static IReadOnlyList<string> InstalledFontChoices()
    {
        try
        {
            var installed = FontManager.Current.SystemFonts.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return FontChoices.Where(installed.Contains).ToList();
        }
        catch
        {
            return FontChoices;
        }
    }

    /// <summary>
    /// The font for a saved setting: a bundled font, one installed on this computer, or the
    /// default when the saved one is blank or missing here (settings from another computer).
    /// </summary>
    public static FontFamily ResolveFont(string? saved)
    {
        return Find(saved?.Trim() ?? "") ?? Find(DefaultFontName)!;

        static FontFamily? Find(string name)
        {
            var bundled = BundledFonts.FirstOrDefault(f => f.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (bundled is not null)
            {
                return new FontFamily(bundled == "Inter" ? "fonts:Inter#Inter" : BundledFolder + bundled);
            }

            return IsInstalled(name) ? new FontFamily(name) : null;
        }
    }

    private static bool IsInstalled(string name)
    {
        try
        {
            return name.Length > 0 && FontManager.Current.SystemFonts.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public static void Apply(AppSettings settings)
    {
        var key = (settings.Theme, settings.Accent, settings.FontFamily, AppSettings.ClampFontSize(settings.FontSize));

        void ApplyNow()
        {
            if (Application.Current is not { } app)
            {
                return;
            }

            var merged = app.Resources.MergedDictionaries;
            if (_appliedKey == key && _applied is not null && merged.Contains(_applied))
            {
                return;
            }

            var resources = Build(key.Accent, key.FontFamily, key.Item4);
            merged.Add(resources);
            if (_applied is not null)
            {
                merged.Remove(_applied);
            }

            app.RequestedThemeVariant = key.Theme switch
            {
                AppThemeMode.Dark => ThemeVariant.Dark,
                AppThemeMode.Light => ThemeVariant.Light,
                _ => ThemeVariant.Default
            };
            _applied = resources;
            _appliedKey = key;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyNow();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyNow);
        }
    }

    private static ResourceDictionary Build(AppAccent accent, string fontFamily, int fontSize)
    {
        var palette = Palette.For(accent);
        var resources = new ResourceDictionary();
        // Light goes under Default (which Light falls back to): Fluent's own
        // light brushes look their accent color up as Default, so a dictionary
        // keyed Light would leave check boxes and selection the stock blue.
        resources.ThemeDictionaries[ThemeVariant.Default] = palette.Light.ToResources();
        resources.ThemeDictionaries[ThemeVariant.Dark] = palette.Dark.ToResources();

        // Sizes derived from the base size so the whole UI scales together.
        double size = fontSize;
        resources["AppFontSize"] = size;
        resources["AppFontSizeSmall"] = Math.Max(9, size - 2);
        resources["AppFontSizeMedium"] = size + 1;
        resources["AppFontSizeLarge"] = size + 2;
        resources["AppFontSizeHeader"] = size + 4;
        resources["AppFontSizeBrand"] = size + 6;
        resources["AppFontSizeTitle"] = size + 8;
        resources["AppFontSizeIcon"] = size * 3;
        resources["ControlContentThemeFontSize"] = size; // Fluent text boxes, combo boxes, …

        var family = ResolveFont(fontFamily);
        resources["AppFontFamily"] = family;
        resources["ContentControlThemeFontFamily"] = family;

        return resources;
    }

    /// <summary>App brushes plus the Fluent accent ramp for one accent in one variant.</summary>
    private sealed record Variant(string Accent, string AccentText, string Sidebar, string Card, string Border, string Preview,
        string Background, string Button)
    {
        public ResourceDictionary ToResources()
        {
            var accent = Color.Parse(Accent);
            return new ResourceDictionary
            {
                ["SidebarBackground"] = Brush(Sidebar),
                ["CardBackground"] = Brush(Card),
                ["CardBorder"] = Brush(Border),
                ["AccentText"] = Brush(AccentText),
                ["PreviewBackground"] = Brush(Preview),
                ["AppBackground"] = Brush(Background),
                ["ButtonBackground"] = Brush(Button),
                ["ButtonBackgroundPointerOver"] = new SolidColorBrush(Mix(Color.Parse(Button), accent, 0.12)),
                ["ButtonBackgroundPressed"] = new SolidColorBrush(Mix(Color.Parse(Button), accent, 0.24)),
                ["SystemAccentColor"] = accent,
                ["SystemAccentColorDark1"] = Mix(accent, Colors.Black, 0.15),
                ["SystemAccentColorDark2"] = Mix(accent, Colors.Black, 0.30),
                ["SystemAccentColorDark3"] = Mix(accent, Colors.Black, 0.45),
                ["SystemAccentColorLight1"] = Mix(accent, Colors.White, 0.15),
                ["SystemAccentColorLight2"] = Mix(accent, Colors.White, 0.30),
                ["SystemAccentColorLight3"] = Mix(accent, Colors.White, 0.45)
            };
        }

        private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));

        private static Color Mix(Color from, Color to, double amount) => Color.FromRgb(
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private sealed record Palette(Variant Light, Variant Dark)
    {
        public static Palette For(AppAccent accent) => accent switch
        {
            // Warm paper tones rather than cool grays; each accent tints them slightly.
            AppAccent.Green => new(
                new("#2E8B57", "#1F6B42", "#EFF3E9", "#FEFFFB", "#D5DFCC", "#E5EADF", "#F9FBF5", "#DFE8D6"),
                new("#3FA36C", "#6FCF97", "#20241F", "#2A2F28", "#3F473B", "#161914", "#1B1E19", "#384034")),
            AppAccent.Pink => new(
                new("#E75480", "#B02E5F", "#FDF0F1", "#FFFDFD", "#F0CFD6", "#F3E5E7", "#FFF9F9", "#F8DFE5"),
                new("#E75480", "#FF8FB3", "#282023", "#32292C", "#4C3B41", "#1B1517", "#201A1C", "#44353A")),
            _ => new(
                new("#2F7BBF", "#24689F", "#F4EFE7", "#FFFDFA", "#E4DACB", "#EAE3D8", "#FBF8F3", "#ECE4D8"),
                new("#3B8ED0", "#6CB2EB", "#24221F", "#2E2B28", "#45403A", "#191715", "#1D1B19", "#3D3833"))
        };
    }
}
