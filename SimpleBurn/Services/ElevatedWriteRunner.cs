using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Infrastructure;
using SimpleBurn.Models;
using SimpleBurn.Native;

namespace SimpleBurn.Services;

/// <summary>
/// GUI 侧的提权写入编排：macOS 用 osascript 系统授权框、Linux 用 pkexec 弹一次授权，
/// 以 root 运行 ElevatedWriteWorker，轮询状态文件把进度转给 UI。
/// 取消通过「取消标记文件」通知 worker（worker 轮询该文件后自行终止）。
/// </summary>
public sealed class ElevatedWriteRunner : IWriteExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private const int PollIntervalMs = 200;
    private const int CancelGraceMs = 5000;

    public async Task WriteAsync(WriteRequest request, IProgress<WriteProgress> progress,
        CancellationToken ct)
    {
        string dir = Path.Combine(Path.GetTempPath(), "simpleburn-elevated");
        Directory.CreateDirectory(dir);
        string id = Guid.NewGuid().ToString("N")[..12];
        string requestPath = Path.Combine(dir, $"request-{id}.json");
        string statusPath = Path.Combine(dir, $"status-{id}.log");
        string cancelPath = Path.Combine(dir, $"cancel-{id}");

        File.WriteAllText(requestPath, JsonSerializer.Serialize(request, JsonOptions));

        try
        {
            var psi = BuildProcessStartInfo(requestPath, statusPath, cancelPath);
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("无法启动提权写入进程。");

            var stderrBuffer = new StringBuilder();
            var stdoutTask = ReadToBufferAsync(process.StandardOutput, new StringBuilder(), ct);
            _ = ReadToBufferAsync(process.StandardError, stderrBuffer, ct);

            var last = await PumpAsync(process, statusPath, cancelPath, progress, ct)
                .ConfigureAwait(false);
            await stdoutTask.ConfigureAwait(false);

            string stderr = stderrBuffer.ToString();
            var outcome = ClassifyOutcome(process.ExitCode, stderr, last, PlatformHelper.IsMacOS);
            switch (outcome)
            {
                case ElevatedOutcome.Success:
                    return;
                case ElevatedOutcome.Cancelled:
                    throw new OperationCanceledException("已取消授权或写入。");
                default:
                    string detail = !string.IsNullOrWhiteSpace(last?.Error)
                        ? last!.Error!
                        : CompressWhitespace(stderr);
                    if (string.IsNullOrWhiteSpace(detail))
                        detail = $"写入进程异常退出（exit={process.ExitCode}）。";
                    throw new InvalidOperationException(detail);
            }
        }
        finally
        {
            TryDelete(requestPath);
            TryDelete(statusPath);
            TryDelete(cancelPath);
        }
    }

    /// <summary>轮询状态文件转发进度、监听取消并等待进程退出。返回最后一条状态行。</summary>
    private static async Task<WriteStatusLine?> PumpAsync(Process process, string statusPath,
        string cancelPath, IProgress<WriteProgress> progress, CancellationToken ct)
    {
        WriteStatusLine? last = null;
        WriteStatusLine? reported = null;
        bool cancelNotified = false;
        long cancelDeadline = -1;

        while (true)
        {
            bool exited = process.WaitForExit(PollIntervalMs);
            ct.ThrowIfCancellationRequested();

            var current = ReadLastStatus(statusPath);
            if (current is not null) last = current;

            if (last is not null && last is { Done: false, Failed: false, Cancelled: false })
            {
                if (reported is null || !SameProgress(reported, last))
                {
                    reported = last;
                    progress.Report(new WriteProgress
                    {
                        Percent = last.Percent,
                        Stage = last.Stage,
                        Detail = last.Detail,
                        BytesWritten = last.BytesWritten,
                        TotalBytes = last.TotalBytes,
                        Elapsed = last.Elapsed,
                        Remaining = last.Remaining
                    });
                }
            }

            if (ct.IsCancellationRequested && !cancelNotified)
            {
                cancelNotified = true;
                TryWriteCancelFile(cancelPath);
                cancelDeadline = Environment.TickCount64 + CancelGraceMs;
            }

            if (cancelNotified && !exited && cancelDeadline >= 0
                && Environment.TickCount64 > cancelDeadline)
            {
                TryKill(process);
            }

            if (exited) return last;
        }
    }

    internal enum ElevatedOutcome { Success, Cancelled, Failed }

    internal static ElevatedOutcome ClassifyOutcome(int exitCode, string stderr,
        WriteStatusLine? last, bool isMacOs)
    {
        if (last is { Done: true }) return ElevatedOutcome.Success;
        if (last is { Cancelled: true }) return ElevatedOutcome.Cancelled;
        if (exitCode == ElevatedWriteWorker.ExitCancelled) return ElevatedOutcome.Cancelled;
        if (isMacOs && MacOsElevation.IsUserCancelledError(stderr)) return ElevatedOutcome.Cancelled;
        if (exitCode == 126) return ElevatedOutcome.Cancelled; // pkexec：授权被拒绝或取消
        return ElevatedOutcome.Failed;
    }

    /// <summary>macOS：osascript 授权框 + root worker 的 shell 命令。</summary>
    internal static ProcessStartInfo BuildMacOsStartInfo(string exe, string? dll, string requestPath,
        string statusPath, string cancelPath, string home)
    {
        string shell = MacOsElevation.BuildWorkerCommand(exe, requestPath, statusPath, cancelPath, home,
            dll is null ? Array.Empty<string>() : new[] { dll });
        string script = MacOsElevation.BuildAppleScript(shell);
        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/osascript",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);
        return psi;
    }

    /// <summary>Linux：pkexec 弹一次授权框，root 运行 worker。</summary>
    internal static ProcessStartInfo BuildLinuxStartInfo(string exe, string? dll, string requestPath,
        string statusPath, string cancelPath, string home)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "pkexec",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("env");
        if (!string.IsNullOrWhiteSpace(home))
            psi.ArgumentList.Add("HOME=" + home);
        psi.ArgumentList.Add(exe);
        if (dll is not null) psi.ArgumentList.Add(dll);
        psi.ArgumentList.Add(ElevatedWriteWorker.Flag);
        psi.ArgumentList.Add("--request");
        psi.ArgumentList.Add(requestPath);
        psi.ArgumentList.Add("--status");
        psi.ArgumentList.Add(statusPath);
        psi.ArgumentList.Add("--cancel");
        psi.ArgumentList.Add(cancelPath);
        return psi;
    }

    private static ProcessStartInfo BuildProcessStartInfo(string requestPath, string statusPath,
        string cancelPath)
    {
        string exe = Environment.ProcessPath
            ?? throw new InvalidOperationException("拿不到当前可执行文件路径，无法提权写入。");
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // dotnet run 开发态：ProcessPath 是 dotnet，需要先带上入口 dll。
        string? dll = null;
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string candidate = Path.Combine(AppContext.BaseDirectory, "SimpleBurn.dll");
            if (File.Exists(candidate)) dll = candidate;
        }

        return PlatformHelper.IsMacOS
            ? BuildMacOsStartInfo(exe, dll, requestPath, statusPath, cancelPath, home)
            : BuildLinuxStartInfo(exe, dll, requestPath, statusPath, cancelPath, home);
    }

    private static WriteStatusLine? ReadLastStatus(string statusPath)
    {
        try
        {
            if (!File.Exists(statusPath)) return null;
            string text = File.ReadAllText(statusPath);
            WriteStatusLine? last = null;
            foreach (string line in text.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                try
                {
                    last = JsonSerializer.Deserialize<WriteStatusLine>(trimmed, JsonOptions);
                }
                catch { }
            }
            return last;
        }
        catch { return null; }
    }

    private static bool SameProgress(WriteStatusLine a, WriteStatusLine b) =>
        a.Percent == b.Percent && a.Stage == b.Stage && a.Detail == b.Detail;

    private static async Task ReadToBufferAsync(StreamReader reader, StringBuilder buffer,
        CancellationToken ct)
    {
        try
        {
            var task = reader.ReadToEndAsync(ct);
            string text = await task.ConfigureAwait(false);
            lock (buffer) buffer.Append(text);
        }
        catch { }
    }

    private static string CompressWhitespace(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void TryWriteCancelFile(string path)
    {
        try { File.WriteAllText(path, "cancel"); } catch { }
    }

    private static void TryKill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
