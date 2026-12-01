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
    private static readonly string[] MacTools = { "growisofs", "mkisofs", "dvd+rw-mediainfo" };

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
        sb.AppendLine("Windows 使用系统 IMAPI，无需额外组件。");
        sb.AppendLine("若写入失败，请检查：光盘是否被资源管理器占用、光驱是否支持该介质。");
    }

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
