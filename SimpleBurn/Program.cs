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

        if (OperatingSystem.IsLinux())
            LogDisplayDiagnostics();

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

    /// <summary>记录显示相关环境（DPI/缩放/可用中文字体落地族），排查字糊时用。</summary>
    private static void LogDisplayDiagnostics()
    {
        try
        {
            string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "-";
            AppLogger.Info(
                $"显示环境：XDG_SESSION_TYPE={Env("XDG_SESSION_TYPE")}"
                + $"，GDK_SCALE={Env("GDK_SCALE")}，GDK_DPI_SCALE={Env("GDK_DPI_SCALE")}"
                + $"，QT_SCALE_FACTOR={Env("QT_SCALE_FACTOR")}，XCURSOR_SIZE={Env("XCURSOR_SIZE")}");

            // fc-match 给出 sans-serif 实际落地的字体族：字糊常常是回退到点阵/不完整的字体导致。
            string match = RunQuick("fc-match", "--format=%{family}");
            if (!string.IsNullOrWhiteSpace(match))
                AppLogger.Info($"字体：sans-serif 实际族 = {match.Trim()}");
        }
        catch (Exception ex)
        {
            AppLogger.Info($"显示环境探测跳过：{ex.Message}");
        }
    }

    private static string RunQuick(string exe, params string[] args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return string.Empty;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(2000)) { try { p.Kill(); } catch { } }
            return output;
        }
        catch { return string.Empty; }
    }
}
