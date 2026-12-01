using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Infrastructure;
using SimpleBurn.Models;

namespace SimpleBurn.Services;

/// <summary>
/// 提权写盘 worker：由 macOS 的 osascript（root）或 Linux 的 pkexec（root）拉起，
/// 只负责执行一次完整的写盘链路（格式化 → 挂载 → 拷贝 → 卸载/弹出），
/// 进度以 JSON 行写入状态文件，GUI 轮询该文件展示进度。
/// 不初始化任何 GUI，进程结束即退出。
/// </summary>
public static class ElevatedWriteWorker
{
    public const string Flag = "--elevated-worker";
    private const string RequestSwitch = "--request";
    private const string StatusSwitch = "--status";
    private const string CancelSwitch = "--cancel";

    public const int ExitSuccess = 0;
    public const int ExitCancelled = 3;
    public const int ExitFailed = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static bool IsWorkerArgs(IReadOnlyList<string> args) =>
        args.Any(a => string.Equals(a, Flag, StringComparison.Ordinal));

    /// <summary>执行 worker 逻辑并返回进程退出码。args 缺开关时抛 ArgumentException。</summary>
    public static async Task<int> RunAsync(string[] args, CancellationToken? externalCancel = null)
    {
        string requestPath = RequireValue(args, RequestSwitch);
        string statusPath = RequireValue(args, StatusSwitch);
        string cancelPath = RequireValue(args, CancelSwitch);

        AppLogger.Info("提权 worker 启动");
        var request = JsonSerializer.Deserialize<WriteRequest>(
            File.ReadAllText(requestPath), JsonOptions)
            ?? throw new InvalidOperationException("写入请求反序列化失败。");

        using var cts = new CancellationTokenSource();
        using var cancelPoller = StartCancelPoller(cancelPath, cts, externalCancel);

        try
        {
            var service = ServiceFactory.Create();
            var progress = new Progress<WriteProgress>(p =>
                AppendStatus(statusPath, WriteStatusLine.FromProgress(p)));
            await service.WriteAsync(request, progress, cts.Token);
            AppendStatus(statusPath, new WriteStatusLine { Done = true });
            AppLogger.Info("提权 worker 完成");
            return ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            AppendStatus(statusPath, new WriteStatusLine { Cancelled = true });
            AppLogger.Info("提权 worker 已取消");
            return ExitCancelled;
        }
        catch (Exception ex)
        {
            AppendStatus(statusPath, new WriteStatusLine { Failed = true, Error = ex.Message });
            AppLogger.Error($"提权 worker 失败：{ex}");
            return ExitFailed;
        }
    }

    private static CancellationTokenRegistration StartCancelPoller(string cancelPath,
        CancellationTokenSource cts, CancellationToken? externalCancel)
    {
        var reg = default(CancellationTokenRegistration);
        if (externalCancel is { } token)
            reg = token.Register(() => TryCancel(cts));

        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    if (File.Exists(cancelPath))
                    {
                        TryCancel(cts);
                        break;
                    }
                }
                catch { }
                await Task.Delay(250).ConfigureAwait(false);
            }
        });

        return reg;
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch { }
    }

    private static void AppendStatus(string statusPath, WriteStatusLine line)
    {
        try
        {
            File.AppendAllText(statusPath,
                JsonSerializer.Serialize(line, JsonOptions) + Environment.NewLine);
        }
        catch { }
    }

    private static string RequireValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], name, StringComparison.Ordinal)) continue;
            string value = args[i + 1];
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        throw new ArgumentException($"缺少 {name} 参数。");
    }
}
