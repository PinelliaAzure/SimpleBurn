using System;
using System.Collections.Generic;
using System.Linq;

namespace SimpleBurn.Models;

/// <summary>
/// 光盘上已有的一次会话（多区段 DVD-R 的每个会话）。
/// macOS 挂载器只显示第一会话，这里直接读盘上的 ISO 9660 目录补全全部会话内容。
/// </summary>
public sealed class DiscSession
{
    /// <summary>会话序号（1 起）。</summary>
    public int Index { get; init; }

    /// <summary>会话起始扇区（LBA）。</summary>
    public int StartLba { get; init; }

    /// <summary>会话数据量（字节，估算：下一会话起点 − 本会话起点）。</summary>
    public long SizeBytes { get; init; }

    /// <summary>卷标（ISO 9660 主卷描述符 / Joliet 补充描述符）。</summary>
    public string VolumeLabel { get; init; } = string.Empty;

    /// <summary>写入时间（卷描述符里的创建时间，读不到为空）。</summary>
    public string RecordedAt { get; init; } = string.Empty;

    /// <summary>该会话内的文件相对路径（目录遍历有深度与条数上限）。</summary>
    public IReadOnlyList<string> Files { get; init; } = Array.Empty<string>();

    /// <summary>与 Files 一一对应的文件字节数。</summary>
    public IReadOnlyList<long> FileSizes { get; init; } = Array.Empty<long>();

    /// <summary>目录是否被完整读取（false = 只拿到了会话位置，没有文件清单）。</summary>
    public bool FileListComplete { get; init; }

    /// <summary>右侧摘要：大小 · 文件数（目录没读到时注明）。</summary>
    public string Summary
    {
        get
        {
            string text = $"{FormatSize(SizeBytes)} · {Files.Count} 个文件";
            return FileListComplete ? text : text + " · 目录未读取";
        }
    }

    /// <summary>文件清单预览（最多列 4 个，其余折叠为数量）。</summary>
    public string FilesPreview
    {
        get
        {
            if (Files.Count == 0)
                return FileListComplete ? "（这个会话没有文件）" : "无法读取目录（可能缺少磁盘授权）";
            string head = string.Join("、", Files.Take(4));
            return Files.Count > 4 ? $"{head} 等 {Files.Count} 个文件" : head;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:0.#} {units[i]}";
    }
}
