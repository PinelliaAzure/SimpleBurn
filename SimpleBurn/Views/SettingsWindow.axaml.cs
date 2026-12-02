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

        if (OperatingSystem.IsLinux())
        {
            string? family = LinuxFontResolver.ResolvePreferredFamily();
            if (!string.IsNullOrWhiteSpace(family))
            {
                FontFamily = new Avalonia.Media.FontFamily(family);
                AppLogger.Info($"设置页字体 = {family}");
            }
        }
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

    private void OnToggleDetailClick(object? sender, RoutedEventArgs e)
    {
        if (DiagReport is null || BtnDetailToggle is null) return;
        bool expand = !DiagReport.IsVisible;
        DiagReport.IsVisible = expand;
        if (DiagSummaryBox is not null) DiagSummaryBox.IsVisible = !expand;
        if (DiagHintRow is not null) DiagHintRow.IsVisible = !expand;
        BtnDetailToggle.Content = expand ? "收起详细信息" : "展开详细信息";
    }

    private string BuildSummary(string report)
    {
        string system = FirstValue(report, "系统：");
        string growisofs = FirstValue(report, "growisofs 就绪：");
        string drive = Vm?.DriveSummaryText ?? "未检测到驱动器";
        string disc = Vm is null ? "暂无" : $"{Vm.SessionsInfoText} · {Vm.StatusTitle}";
        string last = Vm?.LastWriteText ?? "—";
        return $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
               $"系统：{(string.IsNullOrWhiteSpace(system) ? "未知" : system)}\n" +
               $"驱动器：{drive}\n" +
               $"光盘：{disc}\n" +
               $"growisofs：{(string.IsNullOrWhiteSpace(growisofs) ? "未知" : growisofs == "是" ? "可用" : growisofs == "否" ? "不可用" : growisofs)}\n" +
               $"上次写入：{last}";
    }

    private static string FirstValue(string report, string prefix)
    {
        foreach (string line in report.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith(prefix, StringComparison.Ordinal))
                return t[prefix.Length..].Trim();
        }
        return string.Empty;
    }

    private async System.Threading.Tasks.Task RunDiagnosticsAsync()
    {
        if (DiagReport is null) return;
        DiagReportText.Text = "正在收集诊断信息…";
        try
        {
            string report = await System.Threading.Tasks.Task.Run(DoctorService.Run);
            DiagReportText.Text = report;
            DiagSummary.Text = BuildSummary(report);
        }
        catch (Exception ex)
        {
            DiagReportText.Text = $"诊断失败：{ex.Message}";
            DiagSummary.Text = $"诊断失败：{ex.Message}";
        }
    }

    private void OnNavAppearanceClick(object? sender, RoutedEventArgs e) => ShowSection("appearance");
    private void OnNavDiagnosticsClick(object? sender, RoutedEventArgs e) => ShowSection("diagnostics");
    private void OnNavAboutClick(object? sender, RoutedEventArgs e) => ShowSection("about");

    private void OnThemeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        int index = button.Tag switch
        {
            int i => i,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => -1
        };
        if (index < 0 || index >= ThemeService.Count) return;
        AppLogger.Info($"外观切换：index={index}");
        if (Owner is Window owner) ThemeService.Apply(owner, index);
        ThemeService.Apply(this, index);
        if (Vm is not null)
        {
            Vm.SelectedTheme = index;
            Vm.Log($"外观已切换：{ThemeService.NameOf(index)}");
        }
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
            FontFamily = LinuxFontResolver.ResolveMonospaceFamily(),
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
