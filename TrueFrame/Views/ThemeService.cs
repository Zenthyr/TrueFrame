using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TrueFrame.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace TrueFrame.Views;

/// <summary>Swaps the app palette and spacing at runtime. Changes no Windows state.</summary>
internal static class ThemeService
{
    private static readonly string[] Keys = ["Bg", "Panel", "Card", "CardHover", "Line", "Accent", "Muted", "Safe", "Warn", "Fg"];
    private static readonly string[] Dark = ["#0E1116", "#151A22", "#1B222D", "#222B38", "#2A3444", "#38BDF8", "#94A3B8", "#22C55E", "#F59E0B", "#E6EDF3"];
    private static readonly string[] Light = ["#F3F4F6", "#FFFFFF", "#FFFFFF", "#E9ECF1", "#D0D7DE", "#0369A1", "#57606A", "#15803D", "#92400E", "#1F2328"];
    private static readonly string[] Oled = ["#000000", "#000000", "#0B0D10", "#161A20", "#262C36", "#38BDF8", "#94A3B8", "#22C55E", "#F59E0B", "#E6EDF3"];

    public static void Apply(AppSettings settings, Window window)
    {
        var app = Application.Current;
        if (app is null) return;

        ApplicationThemeManager.Apply(
            settings.Theme == "Light" ? ApplicationTheme.Light : ApplicationTheme.Dark,
            WindowBackdropType.None,
            false);

        var palette = settings.Theme switch { "Light" => Light, "OLED" => Oled, _ => Dark };
        for (var i = 0; i < Keys.Length; i++)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(palette[i]));
            brush.Freeze();
            app.Resources[Keys[i]] = brush;
        }

        app.Resources["CardPad"] = new Thickness(settings.CompactDensity ? 12 : 18);
        app.Resources["CardGap"] = new Thickness(0, 0, 0, settings.CompactDensity ? 10 : 16);
        app.Resources["PagePad"] = new Thickness(settings.CompactDensity ? 16 : 24);

        window.SetResourceReference(Control.BackgroundProperty, "Bg");
        window.SetResourceReference(Control.ForegroundProperty, "Fg");
    }
}
