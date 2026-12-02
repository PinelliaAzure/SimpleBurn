using System;
using System.Diagnostics;
using Avalonia.Media;

namespace SimpleBurn.Infrastructure;

/// <summary>
/// Linux 中文字体选择。
/// Avalonia 内置 Inter 只覆盖拉丁字母，中文逐字回退到系统字体，字形/基线不一致会显得“糊”；
/// 直接指定一个系统里真实存在的中文字体族后，渲染质量恢复正常（麒麟 V10 实测）。
/// 优先级：SIMPLEBURN_FONT 环境变量 → fontconfig 的 zh-cn 默认族 → 常见中文字体探测。
/// </summary>
public static class LinuxFontResolver
{
    private static string? _cached;
    private static bool _resolved;

    /// <summary>返回可用的中文字体族；找不到时返回 null（沿用默认字体）。</summary>
    public static string? ResolvePreferredFamily()
    {
        string? env = Environment.GetEnvironmentVariable("SIMPLEBURN_FONT");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        if (_resolved) return _cached;
        _resolved = true;

        // fontconfig 知道本机哪个族能显示简体中文，这是最可靠的来源。
        foreach (string pattern in new[] { "sans-serif:lang=zh-cn", "Noto Sans CJK SC", "sans-serif" })
        {
            string family = QueryFcMatch(pattern);
            if (!string.IsNullOrWhiteSpace(family)) return _cached = family;
        }

        foreach (string candidate in new[]
        {
            "Noto Sans CJK SC", "Source Han Sans SC", "WenQuanYi Micro Hei",
            "WenQuanYi Zen Hei", "Droid Sans Fallback", "AR PL UMing CN",
        })
        {
            if (FcListContains(candidate)) return _cached = candidate;
        }

        return null;
    }

    /// <summary>等宽字体（日志/诊断文本）：SIMPLEBURN_MONO_FONT → fontconfig monospace → 通用回退列表。</summary>
    public static FontFamily ResolveMonospaceFamily()
    {
        string? env = Environment.GetEnvironmentVariable("SIMPLEBURN_MONO_FONT");
        if (!string.IsNullOrWhiteSpace(env)) return new FontFamily(env.Trim());

        string family = QueryFcMatch("monospace");
        return string.IsNullOrWhiteSpace(family)
            ? new FontFamily("Menlo, Consolas, monospace")
            : new FontFamily(family);
    }

    private static string QueryFcMatch(string pattern)
    {
        string output = RunQuick("fc-match", "--format=%{family}", pattern);
        if (string.IsNullOrWhiteSpace(output)) return string.Empty;
        // 某些 fontconfig 返回 “族名,族名” 或带语言后缀；取第一个非空项。
        string first = output.Split(',')[0].Trim();
        return first;
    }

    private static bool FcListContains(string family)
    {
        string output = RunQuick("fc-list", ":family", family);
        return output.Contains(family, StringComparison.OrdinalIgnoreCase);
    }

    private static string RunQuick(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return string.Empty;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(); } catch { /* ignore */ }
            }
            return output;
        }
        catch
        {
            return string.Empty;
        }
    }
}
