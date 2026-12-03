using System;
using System.Collections.Generic;
using System.Linq;

namespace SimpleBurn.Models;

/// <summary>一次写入请求：目标设备 + 源文件 + 写入选项。</summary>
public sealed class WriteRequest
{
    public required DiscDevice Device { get; init; }
    public required IReadOnlyList<PendingFile> Files { get; init; }
    /// <summary>是否需要先格式化（空白盘 / 用户确认重格非 UDF 盘）。</summary>
    public bool NeedsFormat { get; init; }
    public bool EjectAfterWrite { get; init; }

    /// <summary>ISO 9660 卷标（空则用引擎默认值）。</summary>
    public string VolumeLabel { get; init; } = string.Empty;

    /// <summary>刻录速度倍数（0 = 自动，由光驱决定）。</summary>
    public int Speed { get; init; }

    /// <summary>可重写盘整盘重写时，是否保留盘上旧文件（默认保留，合并进新会话）。</summary>
    public bool KeepExistingOnRewrite { get; init; } = true;

    /// <summary>写完后重新读盘校验会话状态。</summary>
    public bool VerifyAfterWrite { get; init; }

    /// <summary>写入时在盘根目录生成 SHA256SUMS.txt 清单。</summary>
    public bool WriteSha256Manifest { get; init; }

    /// <summary>
    /// 直接烧录的 ISO 镜像路径（绕过 staging，growisofs -Z dev=image）。
    /// 仅在空白盘可用；为 null 时走常规「整理文件 + mkisofs」流程。
    /// </summary>
    public string? IsoImagePath { get; init; }
}
