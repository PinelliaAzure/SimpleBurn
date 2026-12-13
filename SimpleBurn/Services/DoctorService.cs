using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using SimpleBurn.Infrastructure;
using SimpleBurn.Native;

namespace SimpleBurn.Services;

/// <summary>
/// 一键诊断：检查刻录组件、光驱设备、冲突进程与权限，生成可复制/导出的文本报告。
/// 只读取工具输出，不写盘、不改系统设置。
/// </summary>
public static class DoctorService
{
    private static readonly string[] MacTools = { "growisofs", "mkisofs", "xorriso", "dvd+rw-mediainfo" };

    public static string Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("简单刻录 · 诊断报告");
        sb.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"系统：{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"应用日志：{AppLogger.CurrentLogPath}");
        sb.AppendLine();

        if (PlatformHelper.IsMacOS) CollectMac(sb);
        else if (PlatformHelper.IsLinux) CollectLinux(sb);
        else CollectWindows(sb);

        sb.AppendLine();
        sb.AppendLine("说明：以上只包含工具路径、设备名与版本信息，不含文件内容。");
        return sb.ToString();
    }

    private static void CollectMac(StringBuilder sb)
    {
        sb.AppendLine("== 刻录组件 ==");
        foreach (string tool in MacTools)
        {
            string path = MacGrowisofsDriver.ResolveTool(tool);
            bool exists = File.Exists(path);
            sb.AppendLine($"{tool}: {(exists ? path : "未找到")}");
            if (!exists) continue;
            if (tool == "dvd+rw-mediainfo")
            {
                sb.AppendLine("  说明：需指定设备才会输出版本号，跳过版本检查");
                continue;
            }
            string version = FirstLine(Run(path, new[] { "-version" }));
            if (version.Length > 0) sb.AppendLine($"  版本：{version}");
        }
        sb.AppendLine($"growisofs 就绪：{(MacGrowisofsDriver.IsAvailable() ? "是" : "否——请 brew install dvd+rw-tools cdrtools")}");
        sb.AppendLine($"UTF-8 文件名（Joliet）：{(MacGrowisofsDriver.IsXorrisoAvailable() ? "xorriso 可用（中文名正常）" : "xorriso 未找到——中文文件名在 Windows 上会乱码，请 brew install xorriso")}");
        sb.AppendLine();

        sb.AppendLine("== drutil 驱动器列表 ==");
        sb.AppendLine(Trim(Run("/usr/bin/drutil", new[] { "list" }), 1500));
        sb.AppendLine();

        sb.AppendLine("== 驱动器状态 ==");
        string list = Run("/usr/bin/drutil", new[] { "list" });
        var indexes = Regex.Matches(list, @"(?m)^[ \t]*(\d+)\b")
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .ToList();
        if (indexes.Count == 0) sb.AppendLine("（未发现可刻录驱动器）");
        foreach (string idx in indexes)
        {
            sb.AppendLine($"-- drive {idx} --");
            sb.AppendLine(Trim(Run("/usr/bin/drutil", new[] { "-drive", idx, "status" }), 1200));
        }
        sb.AppendLine();

        sb.AppendLine("== 可能占用光驱的进程 ==");
        string procs = Run("/usr/bin/pgrep", new[] { "-fl", "growisofs|mkisofs|diskutil|hdiutil|drutil" });
        sb.AppendLine(procs.Trim().Length == 0 ? "（无）" : procs.Trim());
        sb.AppendLine();

        sb.AppendLine("== 已挂载的光盘 ==");
        string mounts = string.Join(Environment.NewLine,
            Run("/sbin/mount", Array.Empty<string>())
                .Split('\n')
                .Where(l => l.Contains("iso9660", StringComparison.OrdinalIgnoreCase)
                         || l.Contains("udf", StringComparison.OrdinalIgnoreCase)));
        sb.AppendLine(mounts.Trim().Length == 0 ? "（无）" : mounts.Trim());
        sb.AppendLine();

        sb.AppendLine("== 设备节点权限 ==");
        string devices = string.Join(Environment.NewLine,
            Run("/bin/ls", new[] { "-l", "/dev" })
                .Split('\n')
                .Where(l => Regex.IsMatch(l, @"\b[rd]isk\d+")))
            ;
        sb.AppendLine(devices.Trim().Length == 0 ? "（未发现 disk 设备节点）" : Trim(devices, 1500));
        sb.AppendLine();

        sb.AppendLine("== 权限检查清单 ==");
        sb.AppendLine("• 可移除宗卷：系统设置 → 隐私与安全性 → 文件与文件夹/完全磁盘访问权限，勾选「简单刻录」。");
        sb.AppendLine("• 文件与文件夹：项目若放在「文稿」等受保护目录，首次选择文件后需允许一次。");
        sb.AppendLine("• 若授权后仍异常：终端执行 tccutil reset All com.pinelliaazure.simpleburn 再重启应用。");
    }

    private static void CollectLinux(StringBuilder sb)
    {
        sb.AppendLine("== 刻录组件 ==");
        foreach (string tool in new[] { "growisofs", "genisoimage", "xorriso" })
        {
            string? path = new[] { "/usr/bin", "/usr/local/bin", "/bin" }
                .Select(d => Path.Combine(d, tool))
                .FirstOrDefault(File.Exists);
            sb.AppendLine($"{tool}: {(path ?? "未找到")}");
            if (path is not null)
            {
                string version = FirstLine(Run(path, new[] { "--version" }));
                if (version.Length > 0) sb.AppendLine($"  版本：{version}");
            }
        }
        sb.AppendLine();
        sb.AppendLine("== 光驱 ==");
        sb.AppendLine(Trim(Run("/bin/ls", new[] { "-l", "/dev/sr0", "/dev/sr1" }), 800));
    }

    private static void CollectWindows(StringBuilder sb)
    {
        sb.AppendLine("== 刻录组件 ==");
        bool imapi = SimpleBurn.Services.WindowsImapi.IsAvailable();
        sb.AppendLine($"IMAPI2 / IMAPI2FS（Windows 内置）：{(imapi ? "可用" : "不可用——一次性介质（DVD-R 等）将无法写入，请检查系统是否被精简")}");
        sb.AppendLine($"format.com：{(File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "format.com")) ? "可用（可擦写盘格式化）" : "未找到")}");
        sb.AppendLine($"管理员权限：{(SimpleBurn.Native.PlatformHelper.IsElevated ? "是" : "否——写入与读盘都需要，请以管理员身份运行")}");
        sb.AppendLine();
        if (!imapi) return;

        sb.AppendLine("== IMAPI 光驱 ==");
        try
        {
            var recorders = SimpleBurn.Services.WindowsImapi.EnumerateRecorders();
            if (recorders.Count == 0) sb.AppendLine("（IMAPI 未发现刻录机）");
            foreach (var r in recorders)
            {
                sb.AppendLine($"-- {r.Name} --");
                sb.AppendLine($"  盘符：{(r.VolumePaths.Length > 0 ? string.Join(" ", r.VolumePaths) : "（无）")}");
                sb.AppendLine($"  设备ID：{r.UniqueId}");
            }
        }
        catch (Exception ex) { sb.AppendLine($"枚举失败：{ex.Message}"); }
        sb.AppendLine();

        sb.AppendLine("== 应用视角的设备状态 ==");
        try
        {
            var devices = new SimpleBurn.Services.WindowsDiscService().ListDevices();
            if (devices.Count == 0) sb.AppendLine("（未发现光驱）");
            foreach (var d in devices)
            {
                sb.AppendLine($"-- {d.DisplayName} --");
                sb.AppendLine($"  状态：{d.State}；容量：{FormatBytesSafe(d.CapacityBytes)}；已用：{FormatBytesSafe(d.UsedBytes)}；会话数：{d.Sessions}");
                if (!string.IsNullOrEmpty(d.VolumeLabel)) sb.AppendLine($"  卷标：{d.VolumeLabel}");
            }
        }
        catch (Exception ex) { sb.AppendLine($"设备探测失败：{ex.Message}"); }
        sb.AppendLine();

        sb.AppendLine("== TOC 数据轨道（会话起点） ==");
        try
        {
            var devices = new SimpleBurn.Services.WindowsDiscService().ListDevices();
            bool any = false;
            foreach (var d in devices)
            {
                if (SimpleBurn.Native.WindowsCdRom.TryReadToc(d.DevicePath, out var toc) && toc is not null)
                {
                    any = true;
                    sb.AppendLine($"{d.DevicePath[..2]}: 会话起点 [{string.Join(", ", toc.DataTrackStarts)}]，lead-out LBA {toc.LeadOutLba}");
                }
            }
            if (!any) sb.AppendLine("（读不到 TOC：无盘或非 CD 类介质）");
        }
        catch (Exception ex) { sb.AppendLine($"TOC 读取失败：{ex.Message}"); }
        sb.AppendLine();

        sb.AppendLine("== 常见占用原因 ==");
        sb.AppendLine("• 资源管理器打开了这张光盘的窗口——关闭后重试。");
        sb.AppendLine("• 杀毒软件 / 虚拟光驱工具正在扫描或挂载介质。");
        sb.AppendLine("• 若 format.com 格式化卡住：拔插光盘或重启后重试（完整格式化 DVD-RW 需 20-40 分钟，属正常）。");
    }

    private static string FormatBytesSafe(long bytes) =>
        bytes switch { <= 0 => "0 B", < 1024 * 1024 => $"{bytes / 1024.0:0} KB", < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.0} MB", _ => $"{bytes / 1024.0 / 1024 / 1024:0.00} GB" };

    private static string Run(string exe, IReadOnlyList<string> args, int timeoutMs = 4000)
    {
        if (!File.Exists(exe)) return string.Empty;
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return string.Empty;
            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { /* ignore */ }
            }
            return output.Replace("\r\n", "\n").Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string FirstLine(string text)
    {
        string first = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? string.Empty;
        return first.Trim();
    }

    private static string Trim(string text, int max)
    {
        text = text.Trim();
        return text.Length <= max ? text : text[..max] + "\n…（已截断）";
    }
}
