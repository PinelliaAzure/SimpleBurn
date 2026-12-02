using System;
using Avalonia;
using Avalonia.X11;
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

        // 会话扫描 CLI 模式：独立进程裸读设备（可被父进程 kill），输出 SESSIONS:{json} 后退出。
        if (args.Length >= 3 && args[0] == "scan-sessions"
            && int.TryParse(args[2], out int expected))
        {
            Environment.ExitCode = IsoSessionReader.RunCliScan(args[1], expected);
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

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

        // 部分国产桌面（麒麟 + 景嘉微/麒麟 GPU）的 GL 驱动有缺陷：整个界面文字渲染成方块，
        // 连 Mesa 软件 GL（LIBGL_ALWAYS_SOFTWARE=1）都救不回来。这类机器必须让 Avalonia
        // 完全绕开 GL，走 CPU 光栅。Linux 默认软件渲染；需要 GPU 时设 SIMPLEBURN_RENDER=gpu。
        if (OperatingSystem.IsLinux()
            && !string.Equals(Environment.GetEnvironmentVariable("SIMPLEBURN_RENDER"), "gpu",
                StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                builder = builder.With(new X11PlatformOptions
                {
                    RenderingMode = new[] { X11RenderingMode.Software },
                });
            }
            catch (Exception ex)
            {
                AppLogger.Error($"软件渲染配置失败（继续按默认渲染启动）：{ex.Message}");
            }
        }

        return builder;
    }
}
