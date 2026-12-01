using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Infrastructure;
using SimpleBurn.Models;

namespace SimpleBurn.Services;

/// <summary>三端共用的写入底座：文件收集、复制、进度、命令执行。平台差异只在格式化/挂载命令。</summary>
public abstract class UdfWriterBase
{
    protected abstract string ToolNotFoundMessage { get; }
    protected abstract string CommandFailedMessage { get; }

    /// <summary>解析工具路径：绝对路径必须存在，否则交给 PATH。</summary>
    protected static string ResolveTool(string name, params string[] candidates)
    {
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        return name;
    }

    /// <summary>递归计算待写入总字节数（文件夹展开）。</summary>
    protected static long ComputeTotalBytes(IEnumerable<PendingFile> files)
    {
        long total = 0;
        foreach (var f in files)
        {
            try
            {
                if (f.IsDirectory)
                    total += Directory.EnumerateFiles(f.Path, "*", SearchOption.AllDirectories)
                        .Sum(p => SafeLength(p));
                else
                    total += SafeLength(f.Path);
            }
            catch { /* 只用于进度，读不到跳过 */ }
        }
        return total;
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0L; }
    }

    /// <summary>把待写入项复制进挂载点；同名自动加短后缀，绝不覆盖。</summary>
    protected static long CopyInto(IEnumerable<PendingFile> files, string mountPoint,
        Action<long> onCopied, CancellationToken ct)
    {
        long copied = 0;
        Directory.CreateDirectory(mountPoint);

        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            if (f.IsDirectory)
            {
                var target = UniquePath(Path.Combine(mountPoint, f.Name));
                copied += CopyTree(f.Path, target, onCopied, ct);
            }
            else
            {
                var target = UniquePath(Path.Combine(mountPoint, f.Name));
                File.Copy(f.Path, target, overwrite: false);
                long size = SafeLength(f.Path);
                copied += size;
                onCopied(size);
            }
        }
        return copied;
    }

    private static long CopyTree(string sourceDir, string destDir,
        Action<long> onCopied, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);
        long copied = 0;

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var target = UniquePath(Path.Combine(destDir, Path.GetFileName(file)));
            File.Copy(file, target, overwrite: false);
            long size = SafeLength(file);
            copied += size;
            onCopied(size);
        }

        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(sub.TrimEnd(Path.DirectorySeparatorChar));
            copied += CopyTree(sub, Path.Combine(destDir, name), onCopied, ct);
        }
        return copied;
    }

    /// <summary>同名冲突：加 _短随机 后缀，两份都保留。</summary>
    internal static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid().ToString("N")[..4]}{ext}");
    }

    /// <summary>卷标只保留 UDF/ISO 都安全的 ASCII 字符，最长 16 字符。</summary>
    internal static string SanitizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "SIMPLEBURN";
        var safe = new string(label
            .Where(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-')
            .Take(16).ToArray());
        return safe.Length > 0 ? safe : "SIMPLEBURN";
    }

    /// <summary>统一命令执行：所有参数经 ProcessRunner 走 ArgumentList，不经 shell。</summary>
    protected async Task<(int exitCode, string output)> RunAsync(
        string executable, IReadOnlyList<string> arguments,
        CancellationToken ct, bool ignoreFailure = false, bool captureOutput = false)
    {
        if (executable.Contains('/') && !File.Exists(executable))
            throw new InvalidOperationException(string.Format(ToolNotFoundMessage, executable));

        var psi = ProcessRunner.CreateStartInfo(executable,
            string.Join(' ', arguments.Select(ProcessRunner.Quote)));

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 {executable}");

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(ct);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (!ignoreFailure && process.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                throw new InvalidOperationException(string.Format(CommandFailedMessage,
                    $"{Path.GetFileName(executable)} (exit {process.ExitCode}): {detail.Trim()}"));
            }

            return (process.ExitCode, captureOutput ? (stdout + stderr) : string.Empty);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    protected static WriteProgress Stage(int percent, string stage, string detail,
        long written, long total, Stopwatch sw) => new()
    {
        Percent = percent,
        Stage = stage,
        Detail = detail,
        BytesWritten = written,
        TotalBytes = total,
        Elapsed = sw.Elapsed,
        Remaining = percent is > 0 and < 100 && written > 0
            ? TimeSpan.FromSeconds((total - written) * sw.Elapsed.TotalSeconds / written)
            : TimeSpan.Zero
    };

    protected static void CleanupMountPoint(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: false); }
        catch { }
    }
}
