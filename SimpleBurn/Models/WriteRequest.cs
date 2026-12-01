using System.Collections.Generic;

namespace SimpleBurn.Models;

/// <summary>一次写入请求：目标设备 + 源文件 + 是否格式化 + 是否弹出。</summary>
public sealed class WriteRequest
{
    public required DiscDevice Device { get; init; }
    public required IReadOnlyList<PendingFile> Files { get; init; }
    /// <summary>是否需要先格式化（空白盘 / 用户确认重格非 UDF 盘）。</summary>
    public bool NeedsFormat { get; init; }
    public bool EjectAfterWrite { get; init; }
}
