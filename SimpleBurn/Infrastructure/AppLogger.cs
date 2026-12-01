using System;
using System.IO;

namespace SimpleBurn.Infrastructure;

/// <summary>轻量日志：写到用户目录下的单一文件，UI 日志区也复用这些行。</summary>
public static class AppLogger
{
    private static readonly object Gate = new();
    private static string? _path;

    private static string Path
    {
        get
        {
            if (_path is not null) return _path;
            var dir = System.Environment.GetFolderPath(
                System.Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(dir)) dir = System.IO.Path.GetTempPath();
            var folder = System.IO.Path.Combine(dir, "SimpleBurn");
            Directory.CreateDirectory(folder);
            _path = System.IO.Path.Combine(folder, "simpleburn.log");
            return _path;
        }
    }

    /// <summary>当前日志文件路径（诊断报告里展示，便于用户反馈）。</summary>
    public static string CurrentLogPath => Path;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {level} {message}";
        lock (Gate)
        {
            try { File.AppendAllText(Path, line + Environment.NewLine); }
            catch { /* 日志失败不能影响主流程 */ }
        }
    }
}
