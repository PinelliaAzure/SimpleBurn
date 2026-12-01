using System;

namespace SimpleBurn.Models;

/// <summary>一个光驱 + 其中的光盘状态快照。</summary>
public sealed class DiscDevice
{
    /// <summary>平台设备标识：macOS /dev/diskN，Linux /dev/srN，Windows 盘符 X:\。</summary>
    public required string DevicePath { get; init; }

    /// <summary>界面显示名，例如 "DVD-RW（D:）" 或 "HL-DT-ST DVDRAM（disk4）"。</summary>
    public required string DisplayName { get; init; }

    public DiscState State { get; set; } = DiscState.NoDisc;

    /// <summary>介质类型原文，例如 DVD-RW、DVD+RW、DVD-RAM、BD-RE。</summary>
    public string MediaType { get; set; } = string.Empty;

    /// <summary>卷标（仅 UDF 盘有）。</summary>
    public string VolumeLabel { get; set; } = string.Empty;

    public long CapacityBytes { get; set; }
    public long UsedBytes { get; set; }
    public int FileCount { get; set; }

    /// <summary>盘上已有会话数（macOS 来自 drutil Sessions，其他平台未知时为 0）。</summary>
    public int Sessions { get; set; }

    public long FreeBytes => CapacityBytes > 0
        ? Math.Max(0, CapacityBytes - Math.Clamp(UsedBytes, 0, CapacityBytes))
        : 0;

    public override string ToString() => $"{DisplayName} [{State}]";
}
