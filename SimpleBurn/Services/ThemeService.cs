using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace SimpleBurn.Services;

/// <summary>四套外观：素白 / 曜石 / 极光 / 星云。极光与星云在浅/深色底上叠加渐变背景。</summary>
public static class ThemeService
{
    private static readonly string[] AccentsLight = { "#007AFF", "#0A84FF", "#3D8BFF", "#4AB0FF" };
    private static readonly string[] AccentsDark = { "#0A84FF", "#4AB0FF", "#4AB0FF", "#7DB4FF" };

    private static readonly (string Start, string End)[] Gradients =
    {
        ("#F2F2F7", "#F2F2F7"),
        ("#1E1E20", "#1E1E20"),
        ("#E9F1FF", "#FFF0E4"),
        ("#141527", "#24161E"),
    };

    /// <summary>0=素白 1=曜石 2=极光 3=星云。窗口背景直接换成对应渐变，Accent 跟随主题。</summary>
    public static void Apply(Window window, int index)
    {
        index = Math.Clamp(index, 0, 3);
        bool dark = index is 1 or 3;
        window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;

        if (index is 2 or 3)
        {
            var (start, end) = Gradients[index];
            window.Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse(start), 0),
                    new GradientStop(Color.Parse(end), 1),
                }
            };
        }
        else
        {
            window.Background = new SolidColorBrush(Color.Parse(Gradients[index].Start));
        }

        if (Application.Current is { } app)
        {
            app.Resources["Accent"] = new SolidColorBrush(Color.Parse(dark ? AccentsDark[index] : AccentsLight[index]));
        }
    }
}
