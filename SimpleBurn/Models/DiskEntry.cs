using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SimpleBurn.Models;

public enum EntryKind
{
    /// <summary>本次要写入的新文件。</summary>
    Pending,
    /// <summary>光盘上已有的文件。</summary>
    OnDisc,
}

/// <summary>统一文件区的条目：待写入的新文件，或盘上已有的文件。</summary>
public sealed class DiskEntry : INotifyPropertyChanged
{
    public required EntryKind Kind { get; init; }
    public required string Name { get; init; }
    public required string Badge { get; init; }

    /// <summary>盘上文件所在会话（Pending 时为 0）。</summary>
    public int SessionIndex { get; init; }

    /// <summary>盘上文件的会话内相对路径；Pending 时为本地绝对路径。</summary>
    public required string RelPath { get; init; }

    public bool IsOnDisc => Kind == EntryKind.OnDisc;

    /// <summary>文件大小（字节）；盘上文件未知时为 0。</summary>
    public long SizeBytes { get; init; }

    /// <summary>列表里显示的大小文案。</summary>
    public string SizeText => SizeBytes <= 0
        ? string.Empty
        : SizeBytes >= 1L << 30 ? $"{SizeBytes / (double)(1L << 30):0.#} GB"
        : SizeBytes >= 1L << 20 ? $"{SizeBytes / (double)(1L << 20):0.#} MB"
        : SizeBytes >= 1L << 10 ? $"{SizeBytes / (double)(1L << 10):0.#} KB"
        : $"{SizeBytes} B";

    /// <summary>盘上文件用更浅的色号显示。</summary>
    public double TileOpacity => IsOnDisc ? 0.62 : 1.0;

    public static string BadgeFor(string name) => BadgeFor(name, isDirectory: false);

    /// <summary>文件夹固定显示「目录」，避免无扩展名文件夹被当成普通文件。</summary>
    public static string BadgeFor(string name, bool isDirectory)
    {
        if (isDirectory) return "目录";
        string ext = System.IO.Path.GetExtension(name).TrimStart('.').ToUpperInvariant();
        return ext.Length is > 0 and <= 4 ? ext : "文件";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
}
