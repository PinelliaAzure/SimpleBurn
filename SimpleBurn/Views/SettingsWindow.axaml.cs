using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleBurn.Infrastructure;
using SimpleBurn.Native;
using SimpleBurn.Services;
using SimpleBurn.ViewModels;

namespace SimpleBurn.Views;

public partial class SettingsWindow : Window
{
    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    public SettingsWindow()
    {
        InitializeComponent();
    }

    private void ShowSection(string name)
    {
        if (AppearancePanel is null || DiagnosticsPanel is null || AboutPanel is null) return;
        AppearancePanel.IsVisible = name == "appearance";
        DiagnosticsPanel.IsVisible = name == "diagnostics";
        AboutPanel.IsVisible = name == "about";
        NavAppearance?.Classes.Set("active", name == "appearance");
        NavDiagnostics?.Classes.Set("active", name == "diagnostics");
        NavAbout?.Classes.Set("active", name == "about");
        if (name == "diagnostics") _ = RunDiagnosticsAsync();
    }

    private async System.Threading.Tasks.Task RunDiagnosticsAsync()
    {
        if (DiagReport is null) return;
        DiagReport.Text = "正在收集诊断信息…";
        try
        {
            string report = await System.Threading.Tasks.Task.Run(DoctorService.Run);
            DiagReport.Text = report;
        }
        catch (Exception ex)
        {
            DiagReport.Text = $"诊断失败：{ex.Message}";
        }
    }

    private void OnNavAppearanceClick(object? sender, RoutedEventArgs e) => ShowSection("appearance");
    private void OnNavDiagnosticsClick(object? sender, RoutedEventArgs e) => ShowSection("diagnostics");
    private void OnNavAboutClick(object? sender, RoutedEventArgs e) => ShowSection("about");

    private void OnThemeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out int index)) return;
        if (Owner is Window owner) ThemeService.Apply(owner, index);
        ThemeService.Apply(this, index);
        if (Vm is not null) { Vm.SelectedTheme = index; Vm.Log($"外观已切换：{new[] { "素白", "曜石", "极光", "星云" }[index]}"); }
    }

    private async void OnDoctorClick(object? sender, RoutedEventArgs e) => await RunDiagnosticsAsync();

    private void OnOpenLogClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            string path = AppLogger.CurrentLogPath;
            Vm?.Log("打开日志文件");
            Process.Start(new ProcessStartInfo("/usr/bin/open", $"\"{path}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Vm?.Log($"打开日志失败：{ex.Message}");
        }
    }

    private async void OnLicenseClick(object? sender, RoutedEventArgs e) => await ShowText("MIT License", MitLicenseText);

    public const string MitLicenseText = """
        MIT License

        Copyright (c) 2026 简单刻录 / SimpleBurn

        Permission is hereby granted, free of charge, to any person obtaining a copy
        of this software and associated documentation files (the "Software"), to deal
        in the Software without restriction, including without limitation the rights
        to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
        copies of the Software, and to permit persons to whom the Software is
        furnished to do so, subject to the following conditions:

        The above copyright notice and this permission notice shall be included in all
        copies or substantial portions of the Software.

        THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
        IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
        FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
        AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
        LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
        OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
        SOFTWARE.
        """;

    private async System.Threading.Tasks.Task ShowText(string title, string body)
    {
        var text = new SelectableTextBlock
        {
            Text = body,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontFamily = new Avalonia.Media.FontFamily("Menlo, Consolas, monospace"),
            FontSize = 11.5
        };
        var scroll = new ScrollViewer { Content = text, Height = 300 };
        var close = new Button { Content = "关闭", Classes = { "ghost" }, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var panel = new StackPanel { Margin = new Avalonia.Thickness(18), Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = Avalonia.Media.FontWeight.SemiBold });
        panel.Children.Add(scroll);
        panel.Children.Add(close);
        var dialog = new Window
        {
            Title = title,
            Width = 560,
            Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel
        };
        close.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }
}
