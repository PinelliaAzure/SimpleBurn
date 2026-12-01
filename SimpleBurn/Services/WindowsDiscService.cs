using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Infrastructure;
using SimpleBurn.Models;
using SimpleBurn.Native;

namespace SimpleBurn.Services;

/// <summary>
/// Windows 11 实现。绕开资源管理器的 UDF 2.50 默认格式：
/// 用 format /FS:UDF /R:2.01 完整格式化（不加 /Q），产出带 VAT 的整盘 UDF 2.01。
/// 盘符即挂载点，复制文件用普通 File.Copy；弹出用 mciSendString。
/// </summary>
public sealed class WindowsDiscService : UdfWriterBase, IDiscService
{
    private const string FormatExe = "format.com";

    protected override string ToolNotFoundMessage => "找不到工具：{0}";
    protected override string CommandFailedMessage => "命令执行失败：{0}";

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint mciSendString(string command,
        IntPtr returnValue, int returnLength, IntPtr hwndCallback);

    public IReadOnlyList<DiscDevice> ListDevices()
    {
        var result = new List<DiscDevice>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.CDRom))
            {
                string letter = drive.Name; // e.g. "D:\"
                bool ready;
                try { ready = drive.IsReady; }
                catch { ready = false; }

                if (!ready)
                {
                    result.Add(new DiscDevice
                    {
                        DevicePath = letter,
                        DisplayName = $"DVD 光驱（{letter[..2]}）",
                        MediaType = string.Empty,
                        State = DiscState.NoDisc
                    });
                    continue;
                }

                string fs = SafeGet(() => drive.DriveFormat);
                string label = SafeGet(() => drive.VolumeLabel);
                string mediaType = ReadMediaTypeWmi(letter);
                long capacity = SafeGet(() => drive.TotalSize);
                long free = SafeGet(() => drive.TotalFreeSpace);

                var device = new DiscDevice
                {
                    DevicePath = letter,
                    DisplayName = $"{mediaType}（{letter[..2]}）",
                    MediaType = mediaType,
                    VolumeLabel = label,
                    CapacityBytes = capacity,
                    UsedBytes = capacity - free,
                    State = DiscState.Blank
                };

                // Windows 的 UDF 卷：从文件系统名判断是不是 UDF；版本需要读原始扇区。
                bool isUdf = fs.Equals("UDF", StringComparison.OrdinalIgnoreCase)
                          || fs.Equals("CDFS", StringComparison.OrdinalIgnoreCase);
                if (isUdf)
                {
                    var probe = ProbeVolume(letter);
                    device.State = probe.Kind == ProbeKind.Udf201
                        ? DiscState.ReadyUdf201
                        : DiscState.NeedsFormat; // UDF 2.50 或其他版本 → 重格
                    if (!string.IsNullOrWhiteSpace(probe.VolumeLabel))
                        device.VolumeLabel = probe.VolumeLabel;
                }
                else if (string.IsNullOrWhiteSpace(fs))
                {
                    device.State = DiscState.Blank;
                }
                else
                {
                    device.State = DiscState.NeedsFormat; // ISO9660 / CDFS 等
                }

                if (!MediaSemantics.IsRewritable(mediaType) && device.State != DiscState.NoDisc)
                    device.State = DiscState.NotRewritable;

                result.Add(device);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] 枚举光驱失败：{ex.Message}");
        }
        return result;
    }

    private static string ReadMediaTypeWmi(string letter)
    {
#pragma warning disable CA1416 // 本类只在 Windows 上实例化，WriteAsync/ListDevices 均有平台守卫
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT MediaType FROM Win32_CDROMDrive");
            foreach (var obj in searcher.Get())
            {
                string? drive = obj["Drive"]?.ToString();
                if (drive?.StartsWith(letter[..2], StringComparison.OrdinalIgnoreCase) == true)
                    return obj["MediaType"]?.ToString() ?? "DVD-RW";
            }
        }
        catch { }
#pragma warning restore CA1416
        return "DVD-RW";
    }

    private static ProbeResult ProbeVolume(string letter)
    {
        // Windows 上用 \\.\X: 打开卷需管理员权限；拿不到就按 UDF 版本未知处理（需重格）。
        try
        {
            string path = @"\\.\" + letter[..2];
            return UdfProbe.Probe((lba, count) => ReadSectors(path, lba, count));
        }
        catch { return ProbeResult.Of(ProbeKind.UdfOther); }
    }

    private static byte[] ReadSectors(string volume, int lba, int count)
    {
        using var fs = new FileStream(volume, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite, 1, FileOptions.None);
        var buffer = new byte[UdfProbe.SectorSize * count];
        fs.Seek((long)lba * UdfProbe.SectorSize, SeekOrigin.Begin);
        int read = 0;
        while (read < buffer.Length)
        {
            int n = fs.Read(buffer, read, buffer.Length - read);
            if (n <= 0) break;
            read += n;
        }
        Array.Resize(ref buffer, read);
        return buffer;
    }

    public async Task WriteAsync(WriteRequest request, IProgress<WriteProgress> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PlatformHelper.IsWindows)
            throw new InvalidOperationException("Windows UDF 写入只能在 Windows 上运行。");
        if (!PlatformHelper.IsElevated)
            throw new InvalidOperationException("需要管理员权限。请以管理员身份运行。");

        string letter = request.Device.DevicePath;
        var files = request.Files;
        if (files.Count == 0) throw new ArgumentException("没有选择要写入的文件。");

        long total = ComputeTotalBytes(files);
        var sw = Stopwatch.StartNew();

        try
        {
            if (request.NeedsFormat)
            {
                progress.Report(Stage(5, "初始化光盘", "格式化为 UDF 2.01（完整格式化）", 0, total, sw));
                // format /FS:UDF /R:2.01 /V:LABEL /Y —— /Y 跳过确认，绝不加 /Q。
                var args = BuildFormatArguments(letter);
                await RunAsync(FormatExe, args, ct);
                await Task.Delay(1500, ct); // 等 Windows 重新挂载卷
            }

            string mountPoint = letter;
            progress.Report(Stage(10, "写入文件", "复制文件到光盘", 0, total, sw));
            long copied = 0;
            CopyInto(files, mountPoint, n =>
            {
                copied += n;
                int pct = total > 0 ? 10 + (int)Math.Clamp(85L * copied / total, 0, 85) : 95;
                progress.Report(Stage(pct, "写入文件", $"已写入 {copied}/{total} 字节", copied, total, sw));
            }, ct);

            progress.Report(Stage(98, "收尾", "刷新目录缓存", copied, total, sw));
        }
        catch (OperationCanceledException) { throw; }
        finally
        {
            if (request.EjectAfterWrite) Eject(letter);
        }

        progress.Report(Stage(100, "完成", "光盘可安全取出", total, total, sw));
    }

    /// <summary>构造 format 参数。/R:2.01 显式锁版本，绝不加 /Q（快速格式化结构不完整）。</summary>
    internal static IReadOnlyList<string> BuildFormatArguments(string driveLetter) =>
        new[]
        {
            driveLetter.TrimEnd('\\', ':') + ":",
            "/FS:UDF",
            "/R:2.01",
            "/V:" + SanitizeLabel("SIMPLEBURN"),
            "/Y"
        };

    private static void Eject(string letter)
    {
        try
        {
            string drive = letter[..2];
            _ = mciSendString($"open {drive} type CDAudio alias sb_eject", IntPtr.Zero, 0, IntPtr.Zero);
            _ = mciSendString("set sb_eject door open", IntPtr.Zero, 0, IntPtr.Zero);
            _ = mciSendString("close sb_eject", IntPtr.Zero, 0, IntPtr.Zero);
        }
        catch (Exception ex) { AppLogger.Warn($"[Windows] 弹出失败：{ex.Message}"); }
    }

    private static string SafeGet(Func<string> getter)
    {
        try { return getter(); }
        catch { return string.Empty; }
    }

    private static long SafeGet(Func<long> getter)
    {
        try { return getter(); }
        catch { return 0L; }
    }
}
