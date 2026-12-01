using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Infrastructure;
using SimpleBurn.Models;
using SimpleBurn.Native;

namespace SimpleBurn.Services;

/// <summary>
/// Linux 实现（含银河麒麟 V10 SP1 / 飞腾 arm64）。
/// 设备 /dev/srN；格式化用 udftools 的 mkudffs（随安装包自带，避免内网机器缺包），
/// 挂载用内核 udf 驱动（麒麟内核最高可写 UDF 2.01，正好匹配）。
/// </summary>
public sealed class LinuxDiscService : UdfWriterBase, IDiscService
{
    private const string UdfRevision = "0x0201";
    private const string BlockSize = "2048";
    private const string PacketLength = "16";

    /// <summary>安装包自带工具的目录（相对应用目录），优先于系统 PATH。</summary>
    private static string BundledToolsDir =>
        Path.Combine(AppContext.BaseDirectory, "tools");

    protected override string ToolNotFoundMessage => "找不到工具：{0}";
    protected override string CommandFailedMessage => "命令执行失败：{0}";

    private static readonly Regex SrDeviceRx = new(@"^/dev/sr\d+$", RegexOptions.Compiled);

    public IReadOnlyList<DiscDevice> ListDevices()
    {
        var result = new List<DiscDevice>();

        // 只枚举 /dev/srN 光驱节点，避免误把系统盘传给 mkudffs。
        var candidates = new List<string>();
        try
        {
            candidates.AddRange(Directory.GetFiles("/dev", "sr*")
                .Where(p => SrDeviceRx.IsMatch(p)));
        }
        catch { }

        foreach (string dev in candidates.OrderBy(p => p, StringComparer.Ordinal))
        {
            string media = ReadMediaType(dev);
            long capacity = ReadCapacity(dev);
            bool hasMedia = !string.IsNullOrWhiteSpace(media) && capacity > 0;

            var device = new DiscDevice
            {
                DevicePath = dev,
                DisplayName = $"{media}（{Path.GetFileName(dev)}）",
                MediaType = media,
                CapacityBytes = capacity,
                State = hasMedia ? DiscState.Blank : DiscState.NoDisc
            };
            if (!hasMedia) { result.Add(device); continue; }

            var probe = ProbeRaw(dev);
            switch (probe.Kind)
            {
                case ProbeKind.Udf201:
                    device.State = DiscState.ReadyUdf201;
                    device.VolumeLabel = probe.VolumeLabel;
                    break;
                case ProbeKind.UdfOther:
                case ProbeKind.NonUdfData:
                    device.State = DiscState.NeedsFormat;
                    break;
                case ProbeKind.Blank:
                    device.State = DiscState.Blank;
                    break;
                default:
                    device.State = DiscState.NoDisc;
                    break;
            }

            if (!MediaSemantics.IsRewritable(media) && device.State != DiscState.NoDisc)
                device.State = DiscState.NotRewritable;

            result.Add(device);
        }
        return result;
    }

    private static ProbeResult ProbeRaw(string device)
    {
        try { return UdfProbe.Probe((lba, count) => ReadSectors(device, lba, count)); }
        catch { return ProbeResult.Of(ProbeKind.Unreadable); }
    }

    private static byte[] ReadSectors(string device, int lba, int count)
    {
        using var fs = new FileStream(device, FileMode.Open, FileAccess.Read,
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

    /// <summary>从 udevadm / blkid 读取介质类型。</summary>
    private static string ReadMediaType(string device)
    {
        // 用 udevadm 读取介质类型（麒麟自带）。
        try
        {
            var (_, output) = RunCapture("udevadm", $"info --query=property --name={Path.GetFileName(device)}");
            var m = Regex.Match(output, @"ID_CDROM_MEDIA_(DVD_RW|DVD_PLUS_RW|DVD_RAM|BD_RE|DVD_PLUS_R|BD_R|DVD_R|CD_RW|CD_R)=\b1\b");
            if (m.Success)
            {
                return m.Groups[1].Value switch
                {
                    "DVD_RW" => "DVD-RW",
                    "DVD_PLUS_RW" => "DVD+RW",
                    "DVD_RAM" => "DVD-RAM",
                    "BD_RE" => "BD-RE",
                    "DVD_PLUS_R" => "DVD+R",
                    "BD_R" => "BD-R",
                    "DVD_R" => "DVD-R",
                    "CD_RW" => "CD-RW",
                    "CD_R" => "CD-R",
                    _ => "光盘"
                };
            }
        }
        catch { }

        // 最后用 blkid 探测：能识别到 udf/iso9660 说明有盘。
        try
        {
            var (_, output) = RunCapture("blkid", device);
            if (!string.IsNullOrWhiteSpace(output)) return "可擦写光盘";
        }
        catch { }

        return string.Empty; // 无盘
    }

    private static long ReadCapacity(string device)
    {
        try
        {
            var (_, output) = RunCapture("blockdev", $"--getsize64 {device}");
            if (long.TryParse(output.Trim(), out long size)) return size;
        }
        catch { }
        return 0;
    }

    public async Task WriteAsync(WriteRequest request, IProgress<WriteProgress> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PlatformHelper.IsLinux)
            throw new InvalidOperationException("Linux UDF 写入只能在 Linux 上运行。");
        if (!PlatformHelper.IsElevated)
            throw new InvalidOperationException("需要管理员（root）权限。请用 sudo 启动，或在系统授权框中允许。");

        string device = request.Device.DevicePath;
        if (!SrDeviceRx.IsMatch(device))
            throw new ArgumentException($"无效的光驱设备路径：{device}");

        var files = request.Files;
        if (files.Count == 0) throw new ArgumentException("没有选择要写入的文件。");

        long total = ComputeTotalBytes(files);
        string mountPoint = Path.Combine("/mnt",
            "simpleburn_" + Guid.NewGuid().ToString("N")[..8]);
        var sw = Stopwatch.StartNew();
        bool mounted = false;

        var mkudffs = ResolveBundled("mkudffs", "/usr/sbin/mkudffs", "/sbin/mkudffs");
        var mount = ResolveTool("mount", "/bin/mount", "/usr/bin/mount");
        var umount = ResolveTool("umount", "/bin/umount", "/usr/bin/umount");
        var eject = ResolveTool("eject", "/usr/bin/eject", "/bin/eject");

        Directory.CreateDirectory(mountPoint);
        try
        {
            progress.Report(Stage(2, "准备光盘", "卸载已有挂载", 0, total, sw));
            await RunAsync(umount, new[] { mountPoint }, ct, ignoreFailure: true);

            if (request.NeedsFormat)
            {
                // DVD-RW 必须先转成 Restricted Overwrite 才能像块设备一样直接写；
                // DVD+RW 顺带补完出厂后台格式化。工具缺失或介质不支持时静默跳过。
                var dvdFormat = ResolveBestEffort("dvd+rw-format", "/usr/bin/dvd+rw-format");
                if (dvdFormat is not null && NeedsPreFormat(request.Device.MediaType))
                {
                    progress.Report(Stage(4, "准备介质", "切换介质为可覆写模式", 0, total, sw));
                    await RunAsync(dvdFormat, new[] { "-force", device }, ct, ignoreFailure: true);
                }

                progress.Report(Stage(5, "初始化光盘", "写入 UDF 2.01 文件系统", 0, total, sw));
                var args = BuildMkudffsArguments(device, request.Device.MediaType);
                await RunAsync(mkudffs, args, ct);
                await RunAsync(umount, new[] { mountPoint }, CancellationToken.None, ignoreFailure: true);
            }

            progress.Report(Stage(10, "挂载光盘", "以读写方式挂载", 0, total, sw));
            await RunAsync(mount, new[] { "-t", "udf", "-o", "rw", device, mountPoint }, ct);
            mounted = true;

            long copied = 0;
            CopyInto(files, mountPoint, n =>
            {
                copied += n;
                int pct = total > 0 ? 10 + (int)Math.Clamp(85L * copied / total, 0, 85) : 95;
                progress.Report(Stage(pct, "写入文件", $"已写入 {copied}/{total} 字节", copied, total, sw));
            }, ct);

            progress.Report(Stage(98, "收尾", "写入元数据", copied, total, sw));
        }
        catch (OperationCanceledException) { throw; }
        finally
        {
            if (mounted)
                await RunAsync(umount, new[] { mountPoint }, CancellationToken.None, ignoreFailure: true);
            if (request.EjectAfterWrite)
                await RunAsync(eject, new[] { device }, CancellationToken.None, ignoreFailure: true);
            CleanupMountPoint(mountPoint);
        }

        progress.Report(Stage(100, "完成", "光盘可安全取出", total, total, sw));
    }

    internal static string ToMediaType(string? mediaType)
    {
        var s = mediaType ?? string.Empty;
        return s.Contains("RAM", StringComparison.OrdinalIgnoreCase) ? "dvdram" : "dvdrw";
    }

    /// <summary>DVD-RW / DVD+RW 格式化前需要 dvd+rw-format 预处理；其余介质直接 mkudffs。</summary>
    internal static bool NeedsPreFormat(string? mediaType)
    {
        var s = mediaType ?? string.Empty;
        return s.Contains("DVD-RW", StringComparison.OrdinalIgnoreCase)
            || s.Contains("DVD+RW", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>构造 mkudffs 参数。参数顺序有意义：--media-type 必须在 --udfrev 之前。</summary>
    internal static IReadOnlyList<string> BuildMkudffsArguments(string device, string? mediaType) =>
        new[]
        {
            "--media-type", ToMediaType(mediaType),
            "--udfrev", UdfRevision,
            "--blocksize", BlockSize,
            "--spartable",
            "--packetlen", PacketLength,
            "--bootarea", "erase",
            "--vid", SanitizeLabel("SIMPLEBURN"),
            device
        };

    private static string ResolveBundled(string name, params string[] systemCandidates)
    {
        string bundled = Path.Combine(BundledToolsDir, name);
        if (File.Exists(bundled)) return bundled;
        return ResolveTool(name, systemCandidates);
    }

    /// <summary>尽力解析工具；找不到返回 null（调用方跳过该步骤而不是报错）。</summary>
    private static string? ResolveBestEffort(string name, params string[] systemCandidates)
    {
        string bundled = Path.Combine(BundledToolsDir, name);
        if (File.Exists(bundled)) return bundled;
        foreach (string candidate in systemCandidates)
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static (int, string) RunCapture(string exe, string args)
    {
        try
        {
            var psi = ProcessRunner.CreateStartInfo(exe, args);
            using var p = Process.Start(psi);
            if (p is null) return (-1, string.Empty);
            string outText = p.StandardOutput.ReadToEnd();
            string errText = p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, outText + errText);
        }
        catch { return (-1, string.Empty); }
    }
}
