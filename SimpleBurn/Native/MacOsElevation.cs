using System;
using System.Collections.Generic;
using System.Text;
using SimpleBurn.Services;

namespace SimpleBurn.Native;

/// <summary>
/// macOS 提权工具：写盘时用 osascript「do shell script … with administrator privileges」
/// 弹一次系统授权框，仅把写盘 worker 进程以 root 运行。GUI 本体始终以普通用户身份运行，
/// 文件选择器、拖拽等用户态能力不受影响。
/// </summary>
public static class MacOsElevation
{
    private const string OsascriptPath = "/usr/bin/osascript";

    /// <summary>把一段 shell 命令包成带管理员授权框的 AppleScript。</summary>
    public static string BuildAppleScript(string shellCommand)
    {
        string escaped = shellCommand.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return "do shell script \"" + escaped + "\" with administrator privileges";
    }

    /// <summary>构造写盘 worker 的 shell 命令（前台执行，osascript 会等它退出）。</summary>
    /// <param name="preArgs">紧随可执行文件之后的参数（如 dotnet 开发态的入口 dll）。</param>
    public static string BuildWorkerCommand(string exe, string requestPath, string statusPath,
        string cancelPath, string home, params string[] preArgs)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(home))
            sb.Append("HOME=").Append(ShellQuote(home)).Append(' ');
        sb.Append("exec ").Append(ShellQuote(exe));
        foreach (string pre in preArgs)
            sb.Append(' ').Append(ShellQuote(pre));
        sb.Append(' ').Append(ShellQuote(ElevatedWriteWorker.Flag))
          .Append(" --request ").Append(ShellQuote(requestPath))
          .Append(" --status ").Append(ShellQuote(statusPath))
          .Append(" --cancel ").Append(ShellQuote(cancelPath))
          .Append(" </dev/null");
        return sb.ToString();
    }

    /// <summary>构造 osascript 进程参数（-e 加 AppleScript 文本）。</summary>
    public static IReadOnlyList<string> BuildOsascriptArguments(string appleScript) =>
        new[] { "-e", appleScript };

    /// <summary>osascript 的授权框被用户取消时的特征错误文本。</summary>
    public static bool IsUserCancelledError(string stderr) =>
        stderr.Contains("-128", StringComparison.Ordinal)
        || stderr.Contains("User canceled", StringComparison.OrdinalIgnoreCase);

    internal static string ShellQuote(string value)
    {
        if (string.IsNullOrEmpty(value)) return "''";
        return "'" + value.Replace("'", "'\\''") + "'";
    }
}
