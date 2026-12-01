namespace SimpleBurn.Models;

/// <summary>待写入列表里的一项（文件或文件夹）。</summary>
public sealed class PendingFile
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public bool IsDirectory { get; init; }
    public long SizeBytes { get; init; }
}
