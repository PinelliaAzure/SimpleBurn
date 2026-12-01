using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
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
    private Border _dropZone = null!;
    private StackPanel _progressPanel = null!;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainWindowViewModel();
        _dropZone = this.FindControl<Border>("DropZone")!;
        _progressPanel = this.FindControl<StackPanel>("ProgressPanel")!;

        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        _dropZone.PointerPressed += (_, _) => _ = PickFilesAsync();
        Loaded += MainWindow_Loaded;

        // 插入光盘 / 换盘自动出现，无需手动刷新。
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _refreshTimer.Tick += async (_, _) =>
        {
            if (!Vm.IsBusy && !Vm.IsRefreshing && !Vm.IsSessionScanInFlight)
                await Vm.RefreshDevicesAsync();
        };
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private async void MainWindow_Loaded(object? sender, RoutedEventArgs e)
    {
        _refreshTimer.Start();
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
        _dropZone.IsVisible = false;
        _progressPanel.IsVisible = true;
        Vm.ProgressPercent = 0;

        try
        {
            await Vm.WriteAsync(_ => { }, _uiCts.Token);
        }
        finally
        {
            _progressPanel.IsVisible = false;
            _dropZone.IsVisible = true;
        }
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
            FontFamily = new Avalonia.Media.FontFamily("Menlo, Consolas, monospace"),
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
