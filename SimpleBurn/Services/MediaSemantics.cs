using System;

namespace SimpleBurn.Services;

/// <summary>介质语义判定：只有可擦写介质才能"像 U 盘一样"反复追加。</summary>
public static class MediaSemantics
{
    /// <summary>DVD-RW / DVD+RW / DVD-RAM / BD-RE 等可反复覆写的介质。</summary>
    public static bool IsRewritable(string? mediaType)
    {
        var s = mediaType ?? string.Empty;
        if (s.Contains("RAM", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Contains("RE", StringComparison.OrdinalIgnoreCase) && s.Contains("BD", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Contains("-RW", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Contains("+RW", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>是否为一次性介质（DVD-R / DVD+R / CD-R / BD-R）。</summary>
    public static bool IsWriteOnce(string? mediaType)
    {
        var s = mediaType ?? string.Empty;
        if (IsRewritable(s)) return false;
        return s.Contains("-R", StringComparison.OrdinalIgnoreCase)
            || s.Contains("+R", StringComparison.OrdinalIgnoreCase)
            || s.Contains("CD-R", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 介质标称容量（字节）。drutil status 对已关闭的光盘只报"已用空间"，
    /// 没有总容量字段，需按介质类型回填，否则界面会把 8.4 MB 当成整盘容量。
    /// </summary>
    public static long NominalCapacityBytes(string? mediaType)
    {
        var s = (mediaType ?? string.Empty).ToUpperInvariant();
        if (s.Contains("BD"))
        {
            if (s.Contains("DL") || s.Contains("XL")) return 50_050_629_632; // BD-50/BDXL 100/128 统一按 50GB 显示
            return 25_025_314_816; // BD-25
        }
        if (s.Contains("DVD"))
        {
            if (s.Contains("DL")) return 8_547_991_552; // DVD-9
            return 4_707_319_808; // DVD-5
        }
        if (s.Contains("CD")) return 737_280_000; // CD 703MB
        return 0;
    }

    /// <summary>
    /// 包写介质（CD-RW / DVD-RW 顺序媒体）：macOS newfs_udf 用 fix-packet 16、挂载传 -p 16；
    /// 覆写介质（DVD+RW / DVD-RAM / BD-RE）用 -m blk。供 mac 服务与单测共用。
    /// </summary>
    public static bool IsPacketMedia(string? mediaType)
    {
        var s = mediaType ?? string.Empty;
        return s.Contains("CD-RW", StringComparison.OrdinalIgnoreCase)
            || s.Contains("DVD-RW", StringComparison.OrdinalIgnoreCase);
    }
}
