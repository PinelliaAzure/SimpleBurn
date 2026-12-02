using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace SimpleBurn.Services;

/// <summary>十套外观。每套定义窗口底色（纯色或渐变）、卡片/输入/文字/强调色，以及预览色。</summary>
public static class ThemeService
{
    public sealed record Palette(
        string Name, string Desc, bool Dark,
        string Bg1, string? Bg2,
        string Card, string CardBorder, string Field,
        string Text1, string Text2,
        string Accent, string AccentPressed, string OnAccent,
        string Ghost, string Hairline, string DropBg,
        string Preview1, string Preview2, string PreviewAccent);

    public static readonly IReadOnlyList<Palette> Palettes = new Palette[]
    {
        new("素白", "扁平亮色 · 系统蓝", false,
            "#F6F6F8", null, "#FFFFFF", "#E6E6EB", "#F5F5F8",
            "#1C1C1E", "#8E8E93", "#007AFF", "#0062CC", "#FFFFFF",
            "#EFEFF3", "#EAEAEF", "#F8FBFF", "#F6F6F8", "#FFFFFF", "#007AFF"),
        new("暖沙", "纸感暖色 · 陶土橙", false,
            "#F3EADF", null, "#FFFDF9", "#EDE2D2", "#F8F1E6",
            "#4A3826", "#9A8468", "#C2703D", "#A85C2F", "#FFFFFF",
            "#F0E4D3", "#E7D8C4", "#FCF7EF", "#F3EADF", "#FAF1E4", "#C2703D"),
        new("极光", "浅色渐变玻璃", false,
            "#DCE9FF", "#FFF0E4", "#B8FFFFFF", "#CCFFFFFF", "#99FFFFFF",
            "#22243A", "#6E7390", "#6C5CE7", "#5646C8", "#FFFFFF",
            "#E9E7FB", "#D8D6EE", "#F2F2FF", "#DCE9FF", "#F0E4FB", "#8A5CFF"),
        new("夜航", "深色霓虹 · 青色", true,
            "#0B0F1A", null, "#121A2B", "#1E2A42", "#162033",
            "#E8F2FF", "#7C8BA6", "#22D3EE", "#0FA9BE", "#04121A",
            "#182338", "#22304A", "#12202E", "#0B0F1A", "#101A2C", "#22D3EE"),
        new("墨玉", "深墨绿 · 玉色", true,
            "#0C1412", null, "#12201C", "#1E312B", "#15241F",
            "#DCEFE7", "#7FA093", "#3DDC97", "#25B67B", "#06231A",
            "#182A24", "#22392F", "#12241E", "#0C1412", "#101E19", "#3DDC97"),
        new("樱花", "浅粉柔光 · 珊瑚", false,
            "#FFF5F7", "#F7E6FA", "#E0FFFFFF", "#F2FFFFFF", "#B0FFFFFF",
            "#5A2E42", "#A6798C", "#E0567F", "#C23F6B", "#FFFFFF",
            "#FBE6EE", "#F3D3E0", "#FFF0F4", "#FFF5F7", "#FBE0EC", "#E0567F"),
        new("深海", "蓝绿玻璃 · 水光", true,
            "#062A3A", "#0B2233", "#9E0A3C4A", "#3878DCE6", "#A00C3240",
            "#D8F6F9", "#7FB6C2", "#3ED2C9", "#2AA9A2", "#04252E",
            "#0E4152", "#1A4E5C", "#0D3B4A", "#062A3A", "#0A3342", "#3ED2C9"),
        new("炫彩", "彩虹渐变 · 毛玻璃", true,
            "#D45C9C", "#3FA6C4", "#521C0C34", "#80FFFFFF", "#24FFFFFF",
            "#FFFFFF", "#C0FFFFFF", "#FFE45C", "#F2C534", "#2A0A46",
            "#2E1550", "#452066", "#3A1B5C", "#B0247F", "#7D5BD1", "#FF8AD8"),
        new("素笺", "纸感 · 细线 · 橄榄绿", false,
            "#F5F2EA", null, "#FFFDF8", "#DCD5C4", "#F0EBDD",
            "#33301F", "#8A826B", "#5B7042", "#465831", "#FFFFFF",
            "#EEE9DA", "#E4DECB", "#FAF7EE", "#F5F2EA", "#EFEADB", "#5B7042"),
        new("鎏金", "黑金 · 细金线", true,
            "#0A0A0B", null, "#111114", "#59D4AF37", "#191610",
            "#F4EAD0", "#9C8A5E", "#D4AF37", "#B8901F", "#1A1305",
            "#1C1810", "#2A2314", "#171309", "#0A0A0B", "#14110C", "#F3D77B"),
    };

    public static int Count => Palettes.Count;

    public static string NameOf(int index) => Palettes[Math.Clamp(index, 0, Palettes.Count - 1)].Name;

    public static void Apply(Window window, int index)
    {
        index = Math.Clamp(index, 0, Palettes.Count - 1);
        var p = Palettes[index];
        window.RequestedThemeVariant = p.Dark ? ThemeVariant.Dark : ThemeVariant.Light;

        Brush bg = p.Bg2 is null
            ? new SolidColorBrush(Color.Parse(p.Bg1))
            : new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse(p.Bg1), 0),
                    new GradientStop(Color.Parse(p.Bg2), 1),
                }
            };
        window.Background = bg;

        if (Application.Current is { } app)
        {
            app.Resources["GlassBg"] = bg;
            app.Resources["CardBg"] = new SolidColorBrush(Color.Parse(p.Card));
            app.Resources["CardBorder"] = new SolidColorBrush(Color.Parse(p.CardBorder));
            app.Resources["FieldBg"] = new SolidColorBrush(Color.Parse(p.Field));
            app.Resources["TextPrimary"] = new SolidColorBrush(Color.Parse(p.Text1));
            app.Resources["TextSecondary"] = new SolidColorBrush(Color.Parse(p.Text2));
            app.Resources["Accent"] = new SolidColorBrush(Color.Parse(p.Accent));
            app.Resources["AccentPressed"] = new SolidColorBrush(Color.Parse(p.AccentPressed));
            app.Resources["OnAccent"] = new SolidColorBrush(Color.Parse(p.OnAccent));
            app.Resources["GhostHover"] = new SolidColorBrush(Color.Parse(p.Ghost));
            app.Resources["Hairline"] = new SolidColorBrush(Color.Parse(p.Hairline));
            app.Resources["DropZoneBg"] = new SolidColorBrush(Color.Parse(p.DropBg));
            app.Resources["SecondaryTint"] = new SolidColorBrush(Color.Parse(p.DropBg));
        }
    }

    /// <summary>设置页的预览色块：底色渐变 + 一条强调色。</summary>
    public static Brush PreviewBrush(int index)
    {
        var p = Palettes[Math.Clamp(index, 0, Palettes.Count - 1)];
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse(p.Preview1), 0),
                new GradientStop(Color.Parse(p.Preview2), 0.6),
                new GradientStop(Color.Parse(p.PreviewAccent), 1),
            }
        };
    }
}
