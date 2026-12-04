using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SimpleBurn.Infrastructure;
using SimpleBurn.Models;
using SimpleBurn.Native;
using SimpleBurn.Services;
using SimpleBurn.ViewModels;

namespace SimpleBurn.Views;

#pragma warning disable CA1001 // _uiCts 在 OnClosed 中已释放，窗口生命周期结束时统一清理
public partial class MainWindow : Window
{
    private MainWindowViewModel Vm => (MainWindowViewModel)DataContext!;
    private CancellationTokenSource? _uiCts;
    private readonly DispatcherTimer _refreshTimer;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainWindowViewModel();

        // Linux 走 CPU 软件光栅：默认灰度抗锯齿；子像素在部分驱动/缩放组合下会出彩色边、
        // 反而更糊。用 SIMPLEBURN_TEXT 可现场切换：gray（默认）| subpixel | alias | none。
        // （Avalonia 12 里该属性只能通过 TextOptions.SetTextRenderingMode 设置，没有可绑定的 DP 字段。）
        if (OperatingSystem.IsLinux())
        {
            var mode = ResolveTextRenderingMode();
            TextOptions.SetTextRenderingMode(this, mode);
            AppLogger.Info($"文本渲染：{mode}（SIMPLEBURN_TEXT=gray|subpixel|alias|none 可覆盖）");

            // 字体族决定是否糊：内置 Inter 不含中文，逐字回退会让字形/基线不一致。
            // 用系统里真实存在的中文字体族（fontconfig 的 zh-cn 默认族），SIMPLEBURN_FONT 可覆盖。
            string? font = LinuxFontResolver.ResolvePreferredFamily();
            if (!string.IsNullOrWhiteSpace(font))
            {
                FontFamily = new FontFamily(font);
                AppLogger.Info($"字体：窗口字体 = {font}");
            }
            else
            {
                AppLogger.Info("字体：未找到中文字体族，沿用默认字体（可能显示为方块或发糊）");
            }
        }

        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Loaded += MainWindow_Loaded;

        // 插入光盘 / 换盘自动出现，无需手动刷新。
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _refreshTimer.Tick += async (_, _) =>
        {
            if (!Vm.IsBusy && !Vm.IsRefreshing && !Vm.IsSessionScanInFlight)
                await Vm.RefreshDevicesAsync();
        };
    }

    private static TextRenderingMode ResolveTextRenderingMode() =>
        (Environment.GetEnvironmentVariable("SIMPLEBURN_TEXT") ?? string.Empty)
        .Trim().ToLowerInvariant() switch
        {
            "subpixel" or "subpixelantialias" => TextRenderingMode.SubpixelAntialias,
            "alias" or "none" => TextRenderingMode.Alias,
            _ => TextRenderingMode.Antialias,
        };

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private async void MainWindow_Loaded(object? sender, RoutedEventArgs e)
    {
        _refreshTimer.Start();
        AppLogger.Info($"UI 初始页：IsSettingsPage={Vm.IsSettingsPage} IsBurnPage={Vm.IsBurnPage}");
        if (OperatingSystem.IsLinux())
        {
            double screenScaling = 0;
            try { screenScaling = Screens.Primary?.Scaling ?? 0; } catch { }
            AppLogger.Info($"窗口度量：RenderScaling={RenderScaling:F2}，屏幕缩放={screenScaling:F2}，"
                + $"字体={FontFamily?.Name ?? "-"}，字号={FontSize:F1}");
        }
        await Vm.RefreshDevicesAsync();
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.TryGetFiles() is { } files && files.Length > 0
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles()?.ToList();
        if (files is null) return;
        Vm.AddFiles(files.Select(f => f.Path.LocalPath));
    }

    private async Task PickFilesAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;
        try
        {
            // macOS 上 Avalonia 的托管文件对话框会渲染成空白窗口（看不到文件），
            // 直接调用系统 NSOpenPanel：原生面板、支持多选文件与文件夹。
            if (PlatformHelper.IsMacOS)
            {
                var paths = MacOpenPanel.Pick("选择要写入的文件或文件夹", "选择");
                if (paths.Count > 0)
                    Vm.AddFiles(paths);
                return;
            }

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择要写入的文件或文件夹",
                AllowMultiple = true
            });
            if (files.Count > 0)
                Vm.AddFiles(files.Select(f => f.Path.LocalPath));
        }
        catch (Exception ex)
        {
            AppLogger.Error($"打开文件选择器失败：{ex.Message}");
        }
    }


    private Point _dragStart;
    private DiskEntry? _dragRow;
    private bool _dragging;
    private PointerPressedEventArgs? _dragPressed;

    private void OnImportZonePressed(object? sender, PointerPressedEventArgs e) => _ = PickFilesAsync();

    private void OnClearPendingClick(object? sender, RoutedEventArgs e) => Vm.ClearFiles();

    private void OnFilesDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.TryGetFiles() is { Length: > 0 }
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnFilesDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles()?.ToList();
        if (files is null or { Count: 0 }) return;
        Vm.AddFiles(files.Select(f => f.Path.LocalPath));
    }

    private void OnRemovePendingClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DiskEntry entry }) return;
        var file = Vm.Files.FirstOrDefault(f => f.Path == entry.RelPath);
        if (file is not null) Vm.RemoveFile(file);
    }

    private void OnSelectSessionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SessionView view }) view.SelectAll(true);
    }

    /// <summary>
    /// 跨平台「选择文件夹」：macOS 走原生 NSOpenPanel；Linux/Windows 走 Avalonia StorageProvider
    /// （麒麟上直接调 objc 会抛 DllNotFound 被吞掉，表现成"点了没反应"）。
    /// </summary>
    private async Task<List<string>> PickFolderAsync(string title)
    {
        if (PlatformHelper.IsMacOS) return MacOpenPanel.PickFolder(title, "导出");

        var result = new List<string>();
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
            });
            foreach (var folder in folders)
            {
                string? path = folder.TryGetLocalPath();
                if (!string.IsNullOrEmpty(path)) result.Add(path);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"选择文件夹失败：{ex.Message}");
            Vm.LogText = $"选择文件夹失败：{ex.Message}";
        }
        return result;
    }

    private void OnClearSessionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SessionView view }) view.SelectAll(false);
    }

    private async void OnExportSelectedFilesClick(object? sender, RoutedEventArgs e)
    {
        var picked = await PickFolderAsync("导出所有会话中选中的文件到文件夹");
        if (picked.Count == 0) return;
        await Vm.ExportSelectedFilesAsync(picked[0]);
    }

    private void OnSessionHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border { Tag: SessionView view }) view.IsExpanded = !view.IsExpanded;
    }

    private async void OnExportEarlierSessionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SessionView view }) return;
        var picked = await PickFolderAsync($"导出会话 {view.Index}（{view.VolumeLabel}）到文件夹");
        if (picked.Count == 0) return;
        await Vm.ExportWholeSessionAsync(view, picked[0]);
    }

    private void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow { DataContext = Vm };
        _ = win.ShowDialog(this);
    }

    /// <summary>左下角「诊断详情」：直接跳到设置并弹出诊断报告。</summary>
    private async void OnChangelogClick(object? sender, RoutedEventArgs e)
        => await ShowTextDialog("更新日志", ChangelogText);

    private async void OnFeedbackClick(object? sender, RoutedEventArgs e)
        => await ShowTextDialog("问题反馈", FeedbackText);

    private async void OnLicenseClick(object? sender, RoutedEventArgs e)
        => await ShowTextDialog("MIT License", MitLicenseText);

    /// <summary>可滚动、可复制的长文本对话框（更新日志 / 反馈说明 / 许可证）。</summary>
    private async Task ShowTextDialog(string title, string body)
    {
        var text = new SelectableTextBlock
        {
            Text = body,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontSize = 12,
            LineHeight = 20
        };
        var copyBtn = new Button { Content = "复制", Classes = { "secondary" } };
        var closeBtn = new Button { Content = "关闭", Classes = { "ghost" } };
        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Children = { copyBtn, closeBtn }
        };
        var grid = new Grid { Margin = new Avalonia.Thickness(22), RowDefinitions = new RowDefinitions("*,Auto") };
        grid.Children.Add(new ScrollViewer { Content = text });
        Grid.SetRow(actions, 1);
        grid.Children.Add(actions);
        var dialog = new Window
        {
            Title = title,
            Width = 560,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = grid
        };
        copyBtn.Click += async (_, _) =>
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                var data = new DataTransfer();
                data.Add(DataTransferItem.CreateText(body));
                await clipboard.SetDataAsync(data);
            }
            copyBtn.Content = "已复制";
        };
        closeBtn.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private const string ChangelogText = """
        2.5.x（当前）
        · DVD-R 多会话追加；DVD±RW 读回旧文件后整盘重写（可选保留 / 清除旧文件）
        · 重写改用 cdrecord 原地擦除，不再弹盘等待
        · 日志在刻录结束后保留，下一次写入开始时才清空
        · 十套外观、设置页外观 / 诊断 / 关于分栏
        · 写后 SHA-256 自动回读校验

        1.9.x
        · 修复 USB 光驱长时间读盘后掉线导致的写入失败
        · 进度条只在已完成部分流光；日志显示当前阶段
        · 「诊断详情」与诊断报告

        1.3.x – 1.8.x
        · 多会话追加写入（growisofs）
        · 读盘会话扫描（DiscRecording），从 40 秒降到 1 秒
        · 修复文件选择器空白、读盘闪烁、容量显示等问题
        """;

    private const string FeedbackText = """
        遇到问题时，请先把诊断信息发给我：

        1. 打开「设置 → 诊断」
        2. 点「展开详细信息」，再点「复制日志」
        3. 把复制的内容和问题描述一起发过来

        如果写入失败，日志里会记录光驱状态、光盘信息与具体报错，这些都在诊断报告里。
        """;

    private const string MitLicenseText = """
        MIT License

        Copyright (c) 2026 SimpleBurn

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

    private void OnOpenLogClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            string path = AppLogger.CurrentLogPath;
            if (!File.Exists(path))
                AppLogger.Info("打开日志：文件尚不存在，已重新创建。");
            Vm.Log("打开日志文件");
            OpenWithSystemViewer(path);
        }
        catch (Exception ex)
        {
            Vm.Log($"打开日志失败：{ex.Message}");
        }
    }

    /// <summary>用系统默认程序打开文件：macOS 用 open，Linux 用 xdg-open，其余交给 shell 关联。</summary>
    private static void OpenWithSystemViewer(string path)
    {
        if (OperatingSystem.IsMacOS())
        {
            Process.Start(new ProcessStartInfo("/usr/bin/open", $"\"{path}\"") { UseShellExecute = false });
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            var psi = new ProcessStartInfo("xdg-open")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(path);
            Process.Start(psi);
            return;
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private async void OnExportRecentClick(object? sender, RoutedEventArgs e)
    {
        var picked = await PickFolderAsync("导出最近会话到文件夹");
        if (picked.Count == 0) return;
        string target = picked[0];
        await Vm.ExportRecentAsync(target);
    }

    private void OnThemeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tagText } || !int.TryParse(tagText, out int index)) return;
        Vm.SelectedTheme = index;
        ThemeService.Apply(this, index);
    }

    private bool _dragMoved;

    private void OnDiscFilePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is Control { DataContext: DiskEntry row } && row.IsOnDisc && !_dragMoved)
            row.IsSelected = !row.IsSelected;
        _dragMoved = false;
        _dragRow = null;
    }

    private void OnDiscFilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: DiskEntry row } && row.IsOnDisc
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragRow = row;
            _dragStart = e.GetPosition(this);
            _dragPressed = e;
            _dragMoved = false;
        }
    }

    private async void OnDiscFilePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragRow is null || _dragging) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) { _dragRow = null; return; }
        var pos = e.GetPosition(this);
        double dx = pos.X - _dragStart.X, dy = pos.Y - _dragStart.Y;
        if (Math.Sqrt(dx * dx + dy * dy) < 8) return;
        _dragMoved = true;

        _dragging = true;
        try
        {
            var rows = Vm.RecentEntries.Where(f => f.IsSelected).ToList();
            if (!rows.Contains(_dragRow)) rows = new List<DiskEntry> { _dragRow };
            if (rows.Count > 3) rows = new List<DiskEntry> { _dragRow };

            string temp = Path.Combine(Path.GetTempPath(), "simpleburn-drag-" + Guid.NewGuid().ToString("N")[..8]);
            var files = await Vm.PrepareDragEntriesAsync(rows, temp);
            if (files.Count == 0) return;

            var data = new DataTransfer();
            var provider = StorageProvider;
            foreach (string file in files)
            {
                var item = await provider.TryGetFileFromPathAsync(new Uri(file));
                if (item is not null) data.Add(DataTransferItem.CreateFile(item));
            }
            if (_dragPressed is not null)
                await DragDrop.DoDragDropAsync(_dragPressed, data, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"拖拽导出失败：{ex.Message}");
            Vm.LogText = $"拖拽导出失败：{ex.Message}";
        }
        finally
        {
            _dragging = false;
            _dragRow = null;
        }
    }

    private async void OnWriteClick(object? sender, RoutedEventArgs e)
    {
        string? error = Vm.ValidateWrite();
        if (error is not null)
        {
            await ShowInfoDialog("无法写入", error);
            return;
        }

        // 需要格式化已有数据的盘 → 先弹确认框（空白盘跳过）。
        if (Vm.SelectedDevice?.State == DiscState.NeedsFormat)
        {
            bool confirmed = await ShowChoiceDialog(
                "格式化这张光盘？",
                "写入前需要把光盘格式化为 UDF 2.01。\n这张光盘上现有的所有文件都会被清除，此操作不可撤销。",
                "取消", "格式化并继续");
            if (!confirmed) return;
        }

        _uiCts?.Dispose();
        _uiCts = new CancellationTokenSource();
        Vm.ProgressPercent = 0;
        await Vm.WriteAsync(_ => { }, _uiCts.Token);
    }

    private async Task ShowInfoDialog(string title, string message)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 380, Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(24),
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = message,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        FontSize = 14
                    },
                    new Button
                    {
                        Content = "好",
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Width = 90
                    }
                }
            }
        };
        var ok = (Button)((StackPanel)dialog.Content!).Children[1];
        ok.Classes.Add("primary");
        ok.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private async Task<bool> ShowChoiceDialog(string title, string message,
        string cancelText, string confirmText)
    {
        var tcs = new TaskCompletionSource<bool>();

        var cancelBtn = new Button
        {
            Content = cancelText, Width = 100,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        var confirmBtn = new Button
        {
            Content = confirmText, Width = 140,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        cancelBtn.Classes.Add("secondary");
        confirmBtn.Classes.Add("primary");

        var content = new Grid { Margin = new Avalonia.Thickness(24) };
        content.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        content.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        content.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            FontSize = 14
        });
        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 12,
            Margin = new Avalonia.Thickness(0, 16, 0, 0)
        };
        actions.Children.Add(cancelBtn);
        actions.Children.Add(confirmBtn);
        Grid.SetRow(actions, 1);
        content.Children.Add(actions);

        var dialog = new Window
        {
            Title = title,
            Width = 420, Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = content
        };

        cancelBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        confirmBtn.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };
        dialog.Closing += (_, _) => tcs.TrySetResult(false);

        await dialog.ShowDialog(this);
        return await tcs.Task;
    }

    private async void OnDoctorClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var report = await Task.Run(DoctorService.Run);
            await ShowDoctorDialog(report);
        }
        catch (Exception ex)
        {
            await ShowInfoDialog("诊断失败", ex.Message);
        }
    }

    private async Task ShowDoctorDialog(string report)
    {
        var status = new TextBlock
        {
            Text = string.Empty,
            FontSize = 12,
            Opacity = 0.7,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var textBox = new TextBox
        {
            Text = report,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontFamily = LinuxFontResolver.ResolveMonospaceFamily(),
            FontSize = 11.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch
        };
        var copyBtn = new Button { Content = "复制报告", Classes = { "secondary" } };
        var exportBtn = new Button { Content = "导出日志", Classes = { "secondary" } };
        var closeBtn = new Button { Content = "关闭", Classes = { "ghost" } };

        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 10,
            Children = { status, copyBtn, exportBtn, closeBtn }
        };
        var grid = new Grid { Margin = new Avalonia.Thickness(20), RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        grid.Children.Add(new TextBlock
        {
            Text = "诊断报告（可直接复制或导出后发给开发者）",
            FontSize = 13,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            Margin = new Avalonia.Thickness(0, 0, 0, 10)
        });
        Grid.SetRow(textBox, 1);
        grid.Children.Add(textBox);
        Grid.SetRow(actions, 2);
        actions.Margin = new Avalonia.Thickness(0, 10, 0, 0);
        grid.Children.Add(actions);

        var dialog = new Window
        {
            Title = "诊断",
            Width = 640, Height = 540,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = grid
        };

        copyBtn.Click += async (_, _) =>
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                var data = new DataTransfer();
                data.Add(DataTransferItem.CreateText(report));
                await clipboard.SetDataAsync(data);
                status.Text = "已复制";
            }
        };
        exportBtn.Click += (_, _) =>
        {
            try
            {
                string dir = Path.GetDirectoryName(AppLogger.CurrentLogPath) ?? Path.GetTempPath();
                string path = Path.Combine(dir, $"diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                File.WriteAllText(path, report);
                status.Text = $"已导出：{path}";
            }
            catch (Exception ex)
            {
                status.Text = "导出失败：" + ex.Message;
            }
        };
        closeBtn.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, _) => { };

        await dialog.ShowDialog(this);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        _uiCts?.Cancel();
        Vm.CancelWrite();
    }

    protected override void OnClosed(EventArgs e)
    {
        _refreshTimer.Stop();
        _uiCts?.Dispose();
        base.OnClosed(e);
    }
}
