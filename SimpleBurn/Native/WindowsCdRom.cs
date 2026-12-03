using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SimpleBurn.Infrastructure;

namespace SimpleBurn.Native;

/// <summary>
/// Windows CD-ROM 设备层：经 IOCTL_CDROM_READ_TOC 读取 TOC，
/// 拿到数据轨道（≈会话）起点与 lead-out，供会话列表 / 写后校验 / 容量计算复用。
/// 只在 Windows 上调用；卷句柄（\\.\D:）在管理员令牌下可打开（app.manifest requireAdministrator）。
/// </summary>
public static class WindowsCdRom
{
    /// <summary>CTL_CODE(FILE_DEVICE_CD_ROM=2, 0x0400, METHOD_BUFFERED, FILE_READ_ACCESS) = 0x00024000。</summary>
    private const int IOCTL_CDROM_READ_TOC = 0x00024000;

    /// <summary>CDROM_TOC：Length(2) + FirstTrack(1) + LastTrack(1) + 100 × TRACK_DATA(8) = 804 字节。</summary>
    private const int TocBufferBytes = 804;

    /// <summary>lead-out 轨道号（TOC 末尾的 0xAA 项，给出最后会话结束地址）。</summary>
    public const int LeadOutTrackNumber = 0xAA;

    public sealed record TocTrack(int Number, bool IsData, int StartLba);

    public sealed record TocInfo(IReadOnlyList<TocTrack> Tracks, int LeadOutLba)
    {
        /// <summary>数据轨道起点列表（即本软件写入的会话起点，按 LBA 升序）。</summary>
        public IReadOnlyList<int> DataTrackStarts => Tracks
            .Where(t => t.IsData && t.Number != LeadOutTrackNumber)
            .Select(t => t.StartLba)
            .OrderBy(v => v)
            .ToArray();
    }

    /// <summary>"D:\" / "D:" / "D" → \\.\D:（DeviceIoControl 用的卷设备路径）。</summary>
    public static string ToVolumeDevice(string driveLetter)
    {
        string stem = driveLetter.TrimEnd('\\', '/');
        if (stem.EndsWith(":", StringComparison.Ordinal)) stem = stem[..^1];
        return @"\\.\" + stem + ":";
    }

    /// <summary>读 TOC。读不到（无盘 / 权限 / 不支持）返回 false。</summary>
    public static bool TryReadToc(string driveLetter, out TocInfo? toc)
    {
        toc = null;
        if (!PlatformHelper.IsWindows) return false;
        try
        {
            using var fs = new FileStream(ToVolumeDevice(driveLetter), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
            var buffer = new byte[TocBufferBytes];
            if (!DeviceIoControl(fs.SafeFileHandle, IOCTL_CDROM_READ_TOC,
                    IntPtr.Zero, 0, buffer, buffer.Length, out _, IntPtr.Zero))
                return false;
            toc = ParseToc(buffer);
            return toc is not null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] 读 TOC 失败（{driveLetter}）：{ex.Message}");
            return false;
        }
    }

    /// <summary>解析 CDROM_TOC 缓冲区（含 lead-out 0xAA；音频轨道 IsData=false 一并保留）。</summary>
    public static TocInfo? ParseToc(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (buffer.Length < 4) return null;
        int first = buffer[2];
        int last = buffer[3];
        if (first <= 0 || last < first || last - first + 1 > 100) return null;

        int count = Math.Min(last - first + 1, (buffer.Length - 4) / 8);
        var tracks = new List<TocTrack>(count + 1);
        int leadOut = 0;

        for (int i = 0; i < count; i++)
        {
            int off = 4 + i * 8;
            int number = buffer[off + 2];
            bool isData = (buffer[off + 1] & 0x04) != 0; // Q 通道 Control bit2 = 数据轨
            int lba = MsfToLba(buffer[off + 5], buffer[off + 6], buffer[off + 7]);
            if (number == LeadOutTrackNumber)
            {
                leadOut = Math.Max(leadOut, lba);
                continue;
            }
            tracks.Add(new TocTrack(number, isData, lba));
        }

        if (tracks.Count == 0) return null;
        return new TocInfo(tracks, leadOut);
    }

    /// <summary>MSF → LBA（CD-ROM 逻辑扇区 = ((M×60)+S)×75 + F − 150）。</summary>
    internal static int MsfToLba(byte minutes, byte seconds, byte frames) =>
        (minutes * 60 + seconds) * 75 + frames - 150;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, int ioControlCode,
        IntPtr inBuffer, int inBufferSize, byte[] outBuffer, int outBufferSize,
        out int bytesReturned, IntPtr overlapped);
}
