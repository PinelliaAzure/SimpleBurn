using System;

namespace SimpleBurn.Models;

public sealed class WriteProgress
{
    public int Percent { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public long BytesWritten { get; set; }
    public long TotalBytes { get; set; }
    public TimeSpan Elapsed { get; set; }
    public TimeSpan Remaining { get; set; }
}
