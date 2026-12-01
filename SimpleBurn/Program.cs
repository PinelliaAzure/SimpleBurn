using System;
using Avalonia;
using SimpleBurn.Infrastructure;
using SimpleBurn.Services;

namespace SimpleBurn;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // 提权 worker 模式：由 macOS osascript / Linux pkexec 以 root 拉起，
        // 只执行一次写盘链路（格式化→挂载→拷贝→卸载/弹出），不初始化任何 GUI，结束即退出。
        if (ElevatedWriteWorker.IsWorkerArgs(args))
        {
            Environment.ExitCode = ElevatedWriteWorker.RunAsync(args).GetAwaiter().GetResult();
            return;
        }

        AppLogger.Info("简单刻录启动");

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"未处理异常：{ex}");
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();
}
