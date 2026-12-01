using System;

namespace SimpleBurn.Models;

/// <summary>
/// 提权 worker 与 GUI 之间的状态行协议：worker 每次进度上报追加一行 JSON 到状态文件，
/// 最后一行额外携带 Done / Failed / Cancelled 标记，GUI 轮询读取并转成 UI 进度。
/// </summary>
public sealed class WriteStatusLine
{
    public int Percent { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public long BytesWritten { get; set; }
    public long TotalBytes { get; set; }
    public TimeSpan Elapsed { get; set; }
    public TimeSpan Remaining { get; set; }

    public bool Done { get; set; }
    public bool Failed { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }

    public static WriteStatusLine FromProgress(WriteProgress p) => new()
    {
        Percent = p.Percent,
        Stage = p.Stage,
        Detail = p.Detail,
        BytesWritten = p.BytesWritten,
        TotalBytes = p.TotalBytes,
        Elapsed = p.Elapsed,
        Remaining = p.Remaining
    };
}
