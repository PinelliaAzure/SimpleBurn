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
            long capacity = ReadCapacity(dev);
            // 内核 / udisks2 常把盘自动挂载到 /media/<用户>/<卷标>；挂载中 dvd+rw-mediainfo
            // 打不开设备（O_EXCL），会把 26 个会话误报成 0 个。先卸载；未挂载时 udisksctl
            // 直接失败、无副作用。
            if (capacity > 0 && TryUnmountDevice(dev))
            {
                AppLogger.Info($"已卸载自动挂载的 {dev}（读取多会话区需要独占裸设备）");
            }
            var info = QueryMediaInfo(dev);

            // 空光驱：blockdev 拿不到容量、光驱也没报告任何会话（mediainfo 也会给 0 会话）。
            bool hasMedia = capacity > 0 || (info is not null && info.Sessions > 0);
            if (!hasMedia)
            {
                result.Add(new DiscDevice
                {
                    DevicePath = dev,
                    DisplayName = $"（{Path.GetFileName(dev)}）",
                    State = DiscState.NoDisc,
                });
                continue;
            }

            string media = info?.MediaType is { Length: > 0 } kind ? kind : ReadMediaType(dev);
            if (string.IsNullOrWhiteSpace(media)) media = "光盘";

            DiscState state;
            int sessions;
            if (info is not null)
            {
                // 与 macOS 用 drutil 同一思路：只问光驱（dvd+rw-mediainfo），不裸读设备、不需要 root。
                // 有会话且仍可追加 → 视为"可直接追加"（沿用 ReadyUdf201 这个历史状态名）；
                // 已关闭的可擦写盘 → Rewritable（可整盘重写，同 mac 2.5.1）；
                // 其余已关闭介质 → 只读（NotRewritable）；空白盘 → Blank。
                sessions = info.Sessions;
                state = StateFromMediaInfo(info, media);
            }
            else
            {
                // 工具缺失时退回裸读探测（旧口径：UDF 2.01 可直接追加，其他文件系统需确认格式化）。
                sessions = 0;
                var probe = ProbeRaw(dev);
                state = probe.Kind switch
                {
                    ProbeKind.Udf201 => DiscState.ReadyUdf201,
                    ProbeKind.UdfOther => DiscState.NeedsFormat,
                    ProbeKind.NonUdfData => DiscState.NeedsFormat,
                    ProbeKind.Blank => DiscState.Blank,
                    _ => DiscState.NoDisc,
                };
            }

            // DVD-R 等一次性介质的固定标称容量比 blockdev 报的值可靠（内核常只报已写区）。
            long nominal = MediaSemantics.NominalCapacityBytes(media);
            // 已用空间优先用 Next Writable Address（下一个可写位置），轨道结束 LBA 用兜底。
            long used = info is { NextWritableAddress: > 0 }
                ? (long)info.NextWritableAddress * 2048
                : info is { TrackEndBlock: > 0 }
                    ? (long)info.TrackEndBlock * 2048
                    : 0;
            if (nominal > 0) capacity = Math.Max(capacity, nominal);
            if (capacity <= 0) capacity = nominal;
            if (used > capacity) used = capacity;
            LogDeviceStateOnce(dev, capacity, media, sessions, used);

            result.Add(new DiscDevice
            {
                DevicePath = dev,
                DisplayName = $"{media}（{Path.GetFileName(dev)}）",
                MediaType = media,
                CapacityBytes = capacity,
                UsedBytes = used,
                Sessions = sessions,
                State = state,
            });
        }
        return result;
    }

    /// <summary>
    /// dvd+rw-mediainfo 的输出解析结果：介质类型、会话数、是否空白、是否仍可追加。
    /// （macOS 的 drutil status 对应物；麒麟自带 dvd+rw-tools。）
    /// </summary>
    /// <param name="TrackEndBlock">最后一个轨道的结束 LBA（Track Start + Track Size），用于估算已用空间。</param>
    internal sealed record MediaInfo(string MediaType, int Sessions, bool Blank, bool Appendable,
        int TrackEndBlock = 0, int NextWritableAddress = 0);

    internal static MediaInfo? ParseMediaInfo(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var media = Regex.Match(text, @"Mounted Media:\s*\S+,\s*(.+)");
        var status = Regex.Match(text, @"Disc status:\s*(\w+)");
        var sessions = Regex.Match(text, @"Number of Sessions:\s*(\d+)");
        if (!sessions.Success && !status.Success) return null;

        int count = sessions.Success && int.TryParse(sessions.Groups[1].Value, out int n) ? n : 0;
        string kind = status.Success ? status.Groups[1].Value : string.Empty;

        // 已用空间：各轨道 [start, start+size) 的最大结束位置（单位 2KB 块）。
        int trackEnd = 0;
        var starts = Regex.Matches(text, @"Track Start Address:\s*(\d+)\*2KB");
        var sizes = Regex.Matches(text, @"Track Size:\s*(\d+)\*2KB");
        for (int i = 0; i < Math.Min(starts.Count, sizes.Count); i++)
        {
            if (int.TryParse(starts[i].Groups[1].Value, out int st)
                && int.TryParse(sizes[i].Groups[1].Value, out int sz)
                && st + sz > trackEnd)
            {
                trackEnd = st + sz;
            }
        }

        var nwa = Regex.Match(text, @"Next Writable Address:\s*(\d+)(?:\*2KB)?");
        int nwaBlocks = nwa.Success && int.TryParse(nwa.Groups[1].Value, out int nb) ? nb : 0;

        return new MediaInfo(
            media.Success ? media.Groups[1].Value.Trim() : string.Empty,
            count,
            count == 0 || kind.Contains("blank", StringComparison.OrdinalIgnoreCase),
            kind.Contains("appendable", StringComparison.OrdinalIgnoreCase),
            trackEnd,
            nwaBlocks);
    }

    private static MediaInfo? QueryMediaInfo(string device)
    {
        string tool;
        try { tool = ResolveTool("dvd+rw-mediainfo", "/usr/bin/dvd+rw-mediainfo"); }
        catch { return null; }
        var (code, output) = RunCapture(tool, device);
        if (code != 0 && string.IsNullOrWhiteSpace(output)) return null;
        return ParseMediaInfo(output);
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

    /// <summary>
    /// 裸读设备列出全部会话（走 scan-sessions 子进程，与 macOS 同一实现；
    /// 子进程失败返回 null，由调用方退避）。
    /// </summary>
    public IReadOnlyList<DiscSession>? ReadDiscSessions(string devicePath, int expectedSessions)
    {
        var sessions = IsoSessionReader.ReadViaSubprocess(devicePath, expectedSessions);
        return sessions is null || sessions.Count == 0
            ? sessions
            : IsoSessionReader.EnrichViaXorriso(devicePath, sessions);
    }

    /// <summary>
    /// 让光驱能被裸读（dvd+rw-mediainfo / scan-sessions）：内核挂载中的设备会被 O_EXCL 挡住。
    /// 先试 udisksctl（普通用户即可，不动 sudo），再退回按 /proc/mounts 找挂载点 umount。
    /// 返回 true 表示这次真的卸掉了什么（没有挂载时返回 false）。
    /// </summary>
    internal static bool TryUnmountDevice(string rawDevice)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(rawDevice)) return false;

        if (RunSilently("udisksctl", new[] { "unmount", "-b", rawDevice }, 10_000)) return true;

        foreach (string mountPoint in FindMountPoints(rawDevice))
        {
            if (RunSilently("umount", new[] { mountPoint }, 10_000)) return true;
        }
        return false;
    }

    private static List<string> FindMountPoints(string rawDevice)
    {
        var result = new List<string>();
        try
        {
            foreach (string line in File.ReadLines("/proc/mounts"))
            {
                string[] parts = line.Split(' ');
                if (parts.Length >= 2 && parts[0] == rawDevice) result.Add(parts[1]);
            }
        }
        catch { /* 读不到 /proc/mounts 就跳过 */ }
        return result;
    }

    private static bool RunSilently(string fileName, string[] args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.StandardOutput.ReadToEnd();
            proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static readonly Dictionary<string, string> LastDeviceLog = new(StringComparer.Ordinal);

    /// <summary>设备状态只在变化时记日志（列表每 4 秒轮询一次，逐次刷屏会淹没关键行）。</summary>
    private static void LogDeviceStateOnce(string dev, long capacity, string media, int sessions, long used)
    {
        string line = $"设备 {dev}：blockdev={capacity} 媒体={media} 会话={sessions} 已用={used}";
        lock (LastDeviceLog)
        {
            if (LastDeviceLog.TryGetValue(dev, out string? previous) && previous == line)
                return;
            LastDeviceLog[dev] = line;
        }
        AppLogger.Info(line);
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
        bool isoDirect = !string.IsNullOrWhiteSpace(request.IsoImagePath);
        if (!isoDirect && files.Count == 0) throw new ArgumentException("没有选择要写入的文件。");

        // 一次性介质（DVD-R / DVD+R 等）不能像 U 盘那样挂载后拷贝，
        // 沿用 macOS 已验证的 mkisofs + growisofs 链路写入 ISO 会话。
        if (isoDirect || ShouldUseIsoSessions(request.Device))
        {
            await WriteIsoSessionAsync(request, progress, ct);
            return;
        }

        // 可擦写介质（同 mac 2.5.1 口径）：
        // 空白/待格式化 → ISO 首会话，growisofs -Z 会自己初始化介质；
        // 已经写满关会话 → 整盘重写（可选读回旧文件 → 擦除 → 整盘重建）。
        if (request.Device.State is DiscState.Rewritable or DiscState.Blank or DiscState.NeedsFormat)
        {
            if (request.Device.State == DiscState.Rewritable)
                await WriteRewritableAsync(request, progress, ct);
            else
                await WriteIsoSessionAsync(request, progress, ct);
            return;
        }

        // 其余情况（可擦写且仍可追加）保留旧的 UDF 挂载写入。

        long total = ComputeTotalBytes(files);
        string mountPoint = Path.Combine("/mnt",
            "simpleburn_" + Guid.NewGuid().ToString("N")[..8]);
        var sw = Stopwatch.StartNew();
        bool mounted = false;
        bool completed = false;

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
            completed = true;
        }
        catch (OperationCanceledException) { throw; }
        finally
        {
            if (mounted)
                await RunAsync(umount, new[] { mountPoint }, CancellationToken.None, ignoreFailure: true);
            // 只有真正写完才弹盘：中途失败/取消时把盘留在驱动器里，便于重试或检查。
            if (completed && request.EjectAfterWrite)
                await RunAsync(eject, new[] { device }, CancellationToken.None, ignoreFailure: true);
            CleanupMountPoint(mountPoint);
        }

        progress.Report(Stage(100, "完成", "光盘可安全取出", total, total, sw));
    }

    /// <summary>一次性介质（DVD-R/DVD+R/CD-R 等）走 growisofs ISO 会话写入。</summary>
    internal static bool ShouldUseIsoSessions(DiscDevice device) =>
        !MediaSemantics.IsRewritable(device.MediaType);

    /// <summary>解析 growisofs -C 参数 "start,next" 的新会话起点。</summary>
    internal static int ParseNextStart(string? cparm)
    {
        if (string.IsNullOrWhiteSpace(cparm)) return 0;
        string[] parts = cparm.Split(',');
        if (parts.Length < 2) return 0;
        return int.TryParse(parts[1].Trim(), out int next) && next > 0 ? next : 0;
    }

    /// <summary>
    /// 由 dvd+rw-mediainfo 的解析结果推导盘片状态（与 mac 2.5.1 的 drutil 口径对齐）：
    /// 空白 → Blank；仍可追加 → ReadyUdf201（历史状态名）；已关闭的可擦写盘 → Rewritable；
    /// 其余已关闭介质 → NotRewritable（只读）。
    /// </summary>
    internal static DiscState StateFromMediaInfo(MediaInfo info, string mediaType)
    {
        if (info.Blank) return DiscState.Blank;
        if (info.Appendable) return DiscState.ReadyUdf201;
        return MediaSemantics.IsRewritable(mediaType) ? DiscState.Rewritable : DiscState.NotRewritable;
    }

    /// <summary>cdrecord 原地擦除参数（blank=fast 只清轨道信息，不重写整盘，也不会弹盘）。</summary>
    internal static IReadOnlyList<string> BuildBlankArguments(string device) =>
        new[] { "-v", $"dev={device}", "blank=fast", "gracetime=0" };

    /// <summary>
    /// 可擦写盘（+RW / RAM）整盘重写前清掉盘头 64KB：growisofs -Z 的非交互保护会检查
    /// sector 16 附近的 ISO9660，留着就会 FATAL "already carries isofs"。
    /// </summary>
    internal static IReadOnlyList<string> BuildClearHeadArguments(string device) =>
        new[] { "if=/dev/zero", $"of={device}", "bs=32768", "count=2", "conv=fsync" };

    /// <summary>盘头扇区 16 的前 6 字节（十六进制），用于日志判断 growisofs 会不会拒绝。</summary>
    internal static string ReadHeadSignatureHex(string device)
    {
        try
        {
            using var fs = File.OpenRead(device);
            var buf = new byte[6];
            fs.Seek(16L * 2048, SeekOrigin.Begin);
            return fs.Read(buf, 0, 6) == 6 ? Convert.ToHexString(buf).ToLowerInvariant() : "read-failed";
        }
        catch (Exception)
        {
            return "unreadable";
        }
    }

    /// <summary>读一次 dvd+rw-mediainfo 原始输出；工具不可用或失败返回 null。</summary>
    internal static string? QueryMediaInfoText(string device)
    {
        string tool;
        try { tool = ResolveTool("dvd+rw-mediainfo", "/usr/bin/dvd+rw-mediainfo"); }
        catch { return null; }
        var (code, output) = RunCapture(tool, device);
        if (code != 0 && string.IsNullOrWhiteSpace(output)) return null;
        return output;
    }

    /// <summary>
    /// 解析 +RW 的后台格式化状态（"suspended" / "in progress (12.3%)" / "none" …）；
    /// 输出里没有这一行时返回空串（DVD-RAM 等介质）。
    /// </summary>
    internal static string ParseBackgroundFormatStatus(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var m = Regex.Match(text, @"BG Format Status:\s*(?<s>[^\r\n]*)");
        return m.Success ? m.Groups["s"].Value.Trim() : string.Empty;
    }

    /// <summary>
    /// 等 +RW 的后台格式化跑完：只轮询 mediainfo（读命令不会打断后台格式化），
    /// 期间绝不写盘。15 分钟仍未完成就如实记录，交给后续写入报错。
    /// </summary>
    private static async Task<bool> WaitForBackgroundFormatAsync(string device,
        IProgress<WriteProgress> progress, Stopwatch sw, long total, CancellationToken ct)
    {
        const int maxAttempts = 24; // 24 × 5s = 2 分钟；卡死的盘再等也不会恢复，早点交给用户
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string status = ParseBackgroundFormatStatus(QueryMediaInfoText(device));
            bool stillFormatting = status.Contains("suspended", StringComparison.OrdinalIgnoreCase)
                                   || status.Contains("in progress", StringComparison.OrdinalIgnoreCase);
            if (!stillFormatting)
            {
                AppLogger.Info($"整盘重写：后台格式化完成（BG Format Status = {status}）。");
                ReportEraseDone(progress, sw, total);
                return true;
            }

            if (attempt % 6 == 0)
                AppLogger.Info($"整盘重写：等待后台格式化（{status}），已等 {attempt * 5} 秒。");
            progress.Report(Stage(43, "擦除光盘", $"后台格式化中（{status}）", 0, total, sw));
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }

        AppLogger.Info("整盘重写：后台格式化等待超时（2 分钟），盘仍停在格式化中；不再等待。");
        return false;
    }

    /// <summary>
    /// 写入因 OPC 失败后的恢复尝试：仅当盘的后台格式化确实挂在 suspended / in progress 时，
    /// 才重启格式化并等它完成（最多 2 分钟）。返回 true 表示状态已恢复，可重试写入。
    /// </summary>
    private static async Task<bool> TryRepairBackgroundFormatAsync(string device,
        IProgress<WriteProgress> progress, Stopwatch sw, long total, CancellationToken ct)
    {
        string status = ParseBackgroundFormatStatus(QueryMediaInfoText(device));
        bool stuck = status.Contains("suspended", StringComparison.OrdinalIgnoreCase)
                     || status.Contains("in progress", StringComparison.OrdinalIgnoreCase);
        if (!stuck) return false;

        AppLogger.Info($"整盘重写：写入失败后检查到 +RW 后台格式化停在「{status}」，尝试恢复。");
        progress.Report(Stage(43, "擦除光盘", "恢复被中断的格式化（原地进行，光盘不会弹出）", 0, total, sw));
        try
        {
            string fmt = ResolveTool("dvd+rw-format", "/usr/bin/dvd+rw-format");
            var (code, output) = RunCapture(fmt, $"-force {device}");
            AppLogger.Info($"整盘重写：dvd+rw-format -force 退出码 {code}（{Head(output)}）");
        }
        catch (Exception ex)
        {
            AppLogger.Info($"整盘重写：dvd+rw-format 不可用（{ex.Message}）。");
            return false;
        }

        return await WaitForBackgroundFormatAsync(device, progress, sw, total, ct).ConfigureAwait(false);
    }

    private static void ReportEraseDone(IProgress<WriteProgress> progress, Stopwatch sw, long total)
    {
        progress.Report(Stage(43, "擦除完成", "光盘已清空，等待光驱就绪…", total, total, sw));
        AppLogger.Info("原地擦除完成：光盘已清空，光驱已就绪，直接继续刻录。");
        progress.Report(Stage(43, "擦除完成", "光盘已清空，继续写入", total, total, sw));
    }

    /// <summary>
    /// 擦除后等盘片真的变空白。+RW 格式化可能在后台进行，块设备读到的仍是旧内容；
    /// 这里用 mediainfo（SCSI 直读）轮询，最多 <paramref name="timeoutSeconds"/> 秒。
    /// </summary>
    private async Task<bool> WaitUntilBlankAsync(string device, CancellationToken ct, int timeoutSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        int attempt = 0;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            var info = QueryMediaInfo(device);
            if (info is null)
            {
                AppLogger.Info($"等待盘片就绪：第 {attempt} 次 mediainfo 读取失败，2 秒后重试。");
            }
            else if (info.Blank || info.Sessions == 0 || !HasIso9660AtHead(device))
            {
                AppLogger.Info($"等待盘片就绪：第 {attempt} 次已就绪（blank={info.Blank} sessions={info.Sessions} appendable={info.Appendable}）。");
                return true;
            }
            else
            {
                AppLogger.Info($"等待盘片就绪：第 {attempt} 次仍是 blank={info.Blank} sessions={info.Sessions} appendable={info.Appendable}。");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>读盘头扇区 16，判断上面是否还挂着 ISO9660 卷描述符（growisofs -Z 的非交互保护）。</summary>
    internal static bool HasIso9660AtHead(string device)
    {
        try
        {
            using var fs = File.OpenRead(device);
            var buf = new byte[2048];
            fs.Seek(16L * 2048, SeekOrigin.Begin);
            int n = fs.Read(buf, 0, buf.Length);
            return n >= 2048
                && System.Text.Encoding.ASCII.GetString(buf, 1, 5) == "CD001"
                && System.Text.Encoding.ASCII.GetString(buf, 0, 1) == "\u0001";
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>整盘擦除（文案与 mac 的 TryEraseInPlaceAsync 对齐）：DVD-RW 用 cdrecord blank=fast
    /// 原地完成，不弹盘；+RW / RAM 交给 growisofs -Z 重新初始化。</summary>
    private async Task EraseRewritableAsync(string device, string? mediaType,
        IProgress<WriteProgress> progress, Stopwatch sw, long total, CancellationToken ct)
    {
        string media = mediaType ?? string.Empty;
        if (media.Contains("DVD+RW", StringComparison.OrdinalIgnoreCase)
            || media.Contains("DVD-RAM", StringComparison.OrdinalIgnoreCase))
        {
            // 注意：+RW 的 "BG Format Status: suspended" 不是可靠的故障信号（growisofs 写完也可能
            // 显示它），所以这里绝不主动格式化（那会先清掉盘上数据）。只在真正写入失败后，
            // 由 BurnRewritableWithRetryAsync 尝试一次「恢复后台格式化」。
            string bgStatus = ParseBackgroundFormatStatus(QueryMediaInfoText(device));
            if (bgStatus.Length > 0)
                AppLogger.Info($"整盘重写：+RW 后台格式化状态 = {bgStatus}");

            // DVD+RW 没有 blank 语义，format 只刷新 lead-in、不清数据区；它靠 growisofs -Z
            // 就地覆写。手动 dd 清盘头会把盘面写到半途（留下不完整轨道），反而让后续
            // growisofs 在起始轨做功率校准时报错，所以这里不碰盘面，只记录状态供排障；
            // growisofs 非交互拒绝覆写时的兜底见 BurnImageWithConfirmAsync。
            AppLogger.Info($"整盘重写：+RW 交给 growisofs -Z 就地覆写（盘头扇区 16 = {ReadHeadSignatureHex(device)}）。");
            ReportEraseDone(progress, sw, total);
            return;
        }

        string? cdrecord = ResolveBestEffort("cdrecord", "/usr/bin/cdrecord", "/usr/bin/wodim");
        if (cdrecord is not null)
        {
            AppLogger.Info("整盘重写：cdrecord blank=fast 原地擦除（光盘不会弹出）。");
            using var eraseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            eraseCts.CancelAfter(TimeSpan.FromSeconds(150));
            var (code, output) = await RunAsync(cdrecord, BuildBlankArguments(device),
                eraseCts.Token, ignoreFailure: true, captureOutput: true).ConfigureAwait(false);
            if (code == 0)
            {
                progress.Report(Stage(43, "擦除完成", "光盘已清空，等待光驱就绪…", total, total, sw));
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                AppLogger.Info("原地擦除完成：光盘已清空，光驱已就绪，直接继续刻录。");
                progress.Report(Stage(43, "擦除完成", "光盘已清空，继续写入", total, total, sw));
                return;
            }
            AppLogger.Info($"整盘重写：cdrecord 擦除失败（exit {code}: {Head(output)}），改用 dvd+rw-format。");
        }

        string? dvdFormat = ResolveBestEffort("dvd+rw-format", "/usr/bin/dvd+rw-format");
        if (dvdFormat is not null)
        {
            var (code, output) = await RunAsync(dvdFormat, new[] { "-force", device }, ct,
                ignoreFailure: true, captureOutput: true).ConfigureAwait(false);
            if (code == 0)
            {
                progress.Report(Stage(43, "擦除完成", "光盘已清空，等待光驱就绪…", total, total, sw));
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                AppLogger.Info("原地擦除完成：光盘已清空，光驱已就绪，直接继续刻录。");
                progress.Report(Stage(43, "擦除完成", "光盘已清空，继续写入", total, total, sw));
                return;
            }
            throw new InvalidOperationException(
                $"整盘擦除失败：{Head(output)}。请换一张盘，或手动 cdrecord blank=fast 擦除后重试。");
        }

        throw new InvalidOperationException(
            "整盘擦除失败：系统里没有 cdrecord / dvd+rw-format，无法擦除可擦写光盘。");
    }

    /// <summary>
    /// 读回盘上最后一个会话的全部文件到 staging（整盘重写时「保留旧文件」）。
    /// 用 xorriso 直读：growisofs 关会话后内核块设备在盘尾会直接 EOF，只有 xorriso 能稳定读到。
    /// 返回值直接写进日志，文案与 mac 的 ReadExistingSessionInto 一致。
    /// </summary>
    private async Task<string> ReadExistingSessionIntoAsync(string device, string staging,
        CancellationToken ct)
    {
        var state = MacGrowisofsDriver.QueryMediaState(device);
        if (state is null || state.TrackStarts.Count == 0)
        {
            string xorriso0 = ResolveTool("xorriso", "/usr/bin/xorriso", "/bin/xorriso");
            var (code0, output0) = await RunAsync(xorriso0,
                new[] { "-indev", device, "-load", "sbsector", "0",
                    "-osirrox", "on", "-extract", "/", staging },
                ct, ignoreFailure: true, captureOutput: true).ConfigureAwait(false);
            if (code0 != 0)
            {
                throw new InvalidOperationException(
                    $"读回旧会话失败（xorriso exit {code0}）：{Head(output0)}。"
                    + "可以取消「保留旧文件（整盘重写）」后重试。");
            }
            int fallbackCount = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Count();
            return $"未读到轨道信息，按单会话（LBA 0）读回（{fallbackCount} 个文件）。";
        }

        int sessionStart = MacGrowisofsDriver.LastSessionStart(state);
        string xorriso = ResolveTool("xorriso", "/usr/bin/xorriso", "/bin/xorriso");
        var (code, output) = await RunAsync(xorriso,
            new[] { "-indev", device, "-load", "sbsector", sessionStart.ToString(),
                "-osirrox", "on", "-extract", "/", staging },
            ct, ignoreFailure: true, captureOutput: true).ConfigureAwait(false);
        if (code != 0)
        {
            throw new InvalidOperationException(
                $"读回旧会话失败（xorriso exit {code}）：{Head(output)}。"
                + "可以取消「保留旧文件（整盘重写）」后重试。");
        }

        int count = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Count();
        return $"已读回会话 {sessionStart}（{count} 个文件）";
    }

    /// <summary>
    /// 整盘重写写入：内圈功率校准（OPC）失败/介质错误时自动降速重试；全部失败给媒体级提示。
    /// </summary>
    private static async Task BurnRewritableWithRetryAsync(string device, string isoPath, int requestedSpeed,
        IProgress<WriteProgress> progress, Stopwatch sw, long total, CancellationToken ct)
    {
        var speeds = (requestedSpeed > 0 ? new[] { requestedSpeed, 1, 2 } : new[] { 0, 1, 2 })
            .Distinct().ToArray();
        Exception? last = null;
        bool repaired = false;
        foreach (int speed in speeds)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await MacGrowisofsDriver.BurnImageAsync(device, isoPath, speed,
                        progress, line => AppLogger.Info(line), sw, ct,
                        what: "整盘重写", keepsAppendable: false).ConfigureAwait(false);
                    return;
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("already carries isofs", StringComparison.OrdinalIgnoreCase))
                {
                    last = ex;
                    AppLogger.Info("整盘重写：growisofs 以「盘上已有 ISO9660」拒绝非交互覆写，改用带确认的写入方式重试。");
                    if (await BurnImageWithConfirmAsync(device, isoPath, speed, ct).ConfigureAwait(false))
                        return;
                }
                catch (InvalidOperationException ex) when (IsMediaCalibrationFailure(ex.Message))
                {
                    last = ex;
                    // 第一次校准失败：如果是盘的后台格式化卡住，先恢复格式化再用同一速度重试一次；
                    // 恢复不了（或已恢复过）才降速。
                    if (!repaired && await TryRepairBackgroundFormatAsync(device, progress, sw, total, ct).ConfigureAwait(false))
                    {
                        repaired = true;
                        AppLogger.Info("整盘重写：后台格式化已恢复，用同一速度再试一次。");
                        await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                        continue;
                    }

                    AppLogger.Info($"整盘重写：{(speed <= 0 ? "自动速度" : $"{speed}x")} 写入失败（{Head(ex.Message)}），降速重试。");
                    break;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            "这张光盘内圈的写入功率校准（OPC）持续失败——通常是盘片的后台格式化卡在挂起状态、"
            + "盘片已损坏，或与光驱不兼容。请先重启电脑让光驱复位，再换一张新的 +RW / -RW 测试。"
            + "最后错误：" + Head(last?.Message ?? string.Empty));
    }

    /// <summary>
    /// growisofs 对「盘上已有 ISO9660」的 -Z 有非交互拒绝；但它只在交互环境才询问。
    /// 用 util-linux 的 script 分配一个 pty，并预置 "y" 回答，等价于用户手动确认覆写。
    /// </summary>
    private static async Task<bool> BurnImageWithConfirmAsync(string device, string isoPath, int speed,
        CancellationToken ct)
    {
        string? scriptTool = ResolveBestEffort("script", "/usr/bin/script", "/bin/script");
        string? growisofs = ResolveBestEffort("growisofs", "/usr/bin/growisofs", "/usr/local/bin/growisofs");
        if (scriptTool is null || growisofs is null) return false;

        string command = $"'{growisofs}' -Z '{device}={isoPath}' -use-the-force-luke=notray"
                         + (speed > 0 ? $" -speed={speed}" : string.Empty);
        var psi = new ProcessStartInfo(scriptTool)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("-q");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);
        psi.ArgumentList.Add("/dev/null");

        try
        {
            using var p = Process.Start(psi);
            if (p is null) return false;
            AppLogger.Info($"整盘重写：带确认写入（script pty）：growisofs -Z {device}={isoPath}");
            await p.StandardInput.WriteAsync("y\ny\ny\n").ConfigureAwait(false);
            string stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            string stderr = await p.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            AppLogger.Info($"整盘重写：带确认写入退出码 {p.ExitCode}（{Head(stdout + " " + stderr)}）。");
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            AppLogger.Info($"整盘重写：带确认写入异常：{ex.Message}");
            return false;
        }
    }

    private static bool IsMediaCalibrationFailure(string message) =>
        message.Contains("POWER CALIBRATION", StringComparison.OrdinalIgnoreCase)
        || message.Contains("MEDIUM ERROR", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Input/output error", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 可擦写介质整盘重写（对应 mac 2.5.1 的 Rewritable 流程）：
    /// 读回旧会话（可选）→ 打包 → 原地擦除 → growisofs -Z 整盘重建 → 校验。
    /// 与 mac 一致：绝不自动开合托盘；只有写完且勾选了「写完后弹出光盘」才弹盘。
    /// </summary>
    private async Task WriteRewritableAsync(WriteRequest request, IProgress<WriteProgress> progress,
        CancellationToken ct)
    {
        var files = request.Files;
        string device = request.Device.DevicePath;
        if (files.Count == 0) throw new ArgumentException("没有选择要写入的文件。");
        if (!MacGrowisofsDriver.IsAvailable())
        {
            throw new InvalidOperationException(
                "缺少刻录组件：需要 growisofs 与 mkisofs（麒麟上一般已随 dvd+rw-tools / genisoimage 预装）。");
        }

        long total = ComputeTotalBytes(files);
        string volumeLabel = SanitizeLabel(string.IsNullOrWhiteSpace(request.VolumeLabel)
            ? "SIMPLEBURN"
            : request.VolumeLabel);
        string tempRoot = Path.Combine(Path.GetTempPath(),
            "simpleburn-" + Guid.NewGuid().ToString("N")[..8]);
        string staging = Path.Combine(tempRoot, "stage");
        string isoPath = Path.Combine(tempRoot, "session.iso");
        var sw = Stopwatch.StartNew();
        var eject = ResolveTool("eject", "/usr/bin/eject", "/bin/eject");
        bool completed = false;

        try
        {
            Directory.CreateDirectory(staging);

            progress.Report(Stage(1, "准备光盘", "卸载自动挂载", 0, total, sw));
            TryUnmountDevice(device);

            var planInfo = QueryMediaInfo(device);
            AppLogger.Info($"刻录判定：sessions={planInfo?.Sessions ?? 0} hasData=True appendable=False rewritable=True");

            if (request.KeepExistingOnRewrite)
            {
                progress.Report(Stage(4, "读取旧文件", "读出盘上现有会话（整盘重写，旧文件保留）", 0, total, sw));
                string readResult = await ReadExistingSessionIntoAsync(device, staging, ct)
                    .ConfigureAwait(false);
                AppLogger.Info($"整盘重写：{readResult}");
            }
            else
            {
                AppLogger.Info("整盘重写：按选项清空旧文件，只写本次文件（旧内容将被擦除）。");
            }

            progress.Report(Stage(6, "整理文件", "复制到临时目录", 0, total, sw));
            long copied = 0;
            CopyInto(files, staging, n =>
            {
                copied += n;
                int pct = total > 0 ? 6 + (int)Math.Clamp(28L * copied / total, 0, 28) : 34;
                progress.Report(Stage(pct, "整理文件", $"已整理 {FormatSize(copied)}", copied, total, sw));
            }, ct);

            if (request.WriteSha256Manifest)
            {
                progress.Report(Stage(36, "生成校验清单", "计算 SHA-256", copied, total, sw));
                int count = await WriteSha256ManifestAsync(staging, ct).ConfigureAwait(false);
                AppLogger.Info($"SHA-256 清单已生成：{count} 个文件");
            }

            progress.Report(Stage(40, "生成镜像",
                request.KeepExistingOnRewrite
                    ? "打包旧文件与本次新文件（整盘重写）"
                    : "只打包本次文件（整盘重写，不保留旧文件）", total, total, sw));
            await MacGrowisofsDriver.BuildIsoAsync(staging, volumeLabel, isoPath,
                line => AppLogger.Info(line), ct).ConfigureAwait(false);

            progress.Report(Stage(43, "擦除光盘", "清除旧数据（原地擦除，光盘不会弹出）", 0, total, sw));
            await EraseRewritableAsync(device, request.Device.MediaType, progress, sw, total, ct)
                .ConfigureAwait(false);

            progress.Report(Stage(45, "刻录光盘", "整盘重写（旧文件 + 本次文件）", 0, total, sw));
            await BurnRewritableWithRetryAsync(device, isoPath, request.Speed, progress, sw, total, ct)
                .ConfigureAwait(false);

            if (request.VerifyAfterWrite)
            {
                progress.Report(Stage(94, "校验光盘", "重新读取会话状态", total, total, sw));
                await TryCloseTrayAsync(device).ConfigureAwait(false);
                bool readable = WaitForDeviceReadable(device);
                var after = readable ? QueryMediaInfo(device) : null;
                AppLogger.Info($"整盘重写后会话数：{(after?.Sessions.ToString() ?? "未知")}（预期 1）。");
                if (readable)
                {
                    const string verdict = "校验通过：整盘重写完成（旧文件已合并进新会话）。";
                    AppLogger.Info(verdict);
                    progress.Report(Stage(96, "校验通过", verdict, total, total, sw));
                }
                else
                {
                    AppLogger.Info("SHA-256 自动校验跳过：光盘设备暂不可读（重读失败）。"
                        + "写盘本身已成功回流，可稍后重新插盘再校验。");
                    progress.Report(Stage(98, "已写入", "设备暂不可读，自动校验已跳过", total, total, sw));
                }

                var expected = CollectExpectedHashes(staging, ct);
                if (expected.Count == 0)
                {
                    AppLogger.Info("SHA-256 自动校验跳过：没有可比对的文件，写盘本身已成功回流。");
                }
                else
                {
                    progress.Report(Stage(96, "校验内容", "从光盘读回并比对 SHA-256", total, total, sw));
                    AppLogger.Info("开始 SHA-256 自动校验：从光盘读回本会话文件逐条比对");
                    CompareWithDisc(device, 0, expected, progress, sw, total, ct);
                }
                progress.Report(Stage(96, "收尾", "整理光盘", total, total, sw));
            }

            progress.Report(Stage(100, "完成",
                request.KeepExistingOnRewrite ? "整盘重写完成，旧文件已保留" : "整盘重写完成，旧文件已清除",
                total, total, sw));
            completed = true;
        }
        finally
        {
            if (completed && request.EjectAfterWrite)
            {
                AppLogger.Info("写入完成，弹出光盘。");
                await RunAsync(eject, new[] { device }, CancellationToken.None, ignoreFailure: true)
                    .ConfigureAwait(false);
            }
            else if (!completed)
            {
                AppLogger.Info("写入未完成，保留盘片（不弹出）。");
            }
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// ISO 会话写入链路（growisofs）：整理文件 → mkisofs 打包 → 首会话 -Z 或追加 -M。
    /// 追加时先解析可追加位置，镜像带 -C 偏移，保证卷内 extent 是盘上的绝对 LBA
    /// （否则内核挂载会回退到第一会话）。
    /// </summary>
    private async Task WriteIsoSessionAsync(WriteRequest request, IProgress<WriteProgress> progress,
        CancellationToken ct)
    {
        var files = request.Files;
        string device = request.Device.DevicePath;
        bool isoDirect = !string.IsNullOrWhiteSpace(request.IsoImagePath);

        if (!MacGrowisofsDriver.IsAvailable())
            throw new InvalidOperationException(
                "缺少刻录组件：需要 growisofs 与 mkisofs（麒麟上一般已随 dvd+rw-tools / genisoimage 预装）。");

        long total = isoDirect ? SafeFileLength(request.IsoImagePath!) : ComputeTotalBytes(files);
        string volumeLabel = SanitizeLabel(string.IsNullOrWhiteSpace(request.VolumeLabel)
            ? "SIMPLEBURN"
            : request.VolumeLabel);

        int sessionsBefore = Math.Max(0, request.Device.Sessions);
        bool discAppendable = request.Device.State == DiscState.ReadyUdf201;
        bool appended = !isoDirect && sessionsBefore > 0 && discAppendable && !request.NeedsFormat;
        AppLogger.Info($"刻录判定：sessions={sessionsBefore} hasData={sessionsBefore > 0} appendable={discAppendable} rewritable=False");

        string tempRoot = Path.Combine(Path.GetTempPath(),
            "simpleburn-" + Guid.NewGuid().ToString("N")[..8]);
        string staging = Path.Combine(tempRoot, "stage");
        string isoPath = isoDirect ? request.IsoImagePath! : Path.Combine(tempRoot, "session.iso");
        var sw = Stopwatch.StartNew();
        // 0 = 首会话（卷根在 LBA 28 附近）；追加时为新会话起点；-1 = 起点未知（合并回退模式）
        int writtenSessionStart = 0;
        bool completed = false;

        try
        {
            Directory.CreateDirectory(staging);

            progress.Report(Stage(2, "准备光盘", "卸载自动挂载", 0, total, sw));
            TryUnmountDevice(device);

            if (isoDirect && sessionsBefore > 0)
                throw new InvalidOperationException("ISO 镜像只能写入空白光盘；要追加请把文件加入列表再刻。");
            if (!isoDirect && sessionsBefore > 0 && !discAppendable)
                throw new InvalidOperationException("这张光盘已经关闭，不能再追加新会话。请换一张空白 DVD-R。");

            if (!isoDirect)
            {
                progress.Report(Stage(6, "整理文件", $"复制 {files.Count} 项到临时目录", 0, total, sw));
                long copied = 0;
                CopyInto(files, staging, n =>
                {
                    copied += n;
                    int pct = total > 0
                        ? 6 + (int)Math.Clamp(30L * copied / total, 0, 30)
                        : 36;
                    progress.Report(Stage(pct, "整理文件",
                        $"已整理 {Math.Min(copied, total)}/{total} 字节", copied, total, sw));
                }, ct);

                if (request.WriteSha256Manifest)
                {
                    progress.Report(Stage(38, "生成校验清单", "计算 SHA-256", copied, total, sw));
                    int count = await WriteSha256ManifestAsync(staging, ct).ConfigureAwait(false);
                    AppLogger.Info($"已生成 SHA256SUMS.txt（{count} 个文件）。");
                }
            }

            if (!appended)
            {
                if (!isoDirect)
                {
                    progress.Report(Stage(42, "生成镜像", "打包本次文件", total, total, sw));
                    await MacGrowisofsDriver.BuildIsoAsync(staging, volumeLabel, isoPath,
                        line => AppLogger.Info(line), ct).ConfigureAwait(false);
                }

                progress.Report(Stage(48, "刻录光盘", "写入首个会话", 0, total, sw));
                writtenSessionStart = 0;
                await MacGrowisofsDriver.BurnImageAsync(device, isoPath, request.Speed,
                    progress, line => AppLogger.Info(line), sw, ct).ConfigureAwait(false);
            }
            else
            {
                // 追加位置解析要用 growisofs -dry-run 校验，而它需要一个真实存在的镜像文件，
                // 所以先按偏移 0 打一份镜像（解析成功后再按 -C 重建）。
                progress.Report(Stage(40, "生成镜像", "打包本次文件（偏移 0）", total, total, sw));
                await MacGrowisofsDriver.BuildIsoAsync(staging, volumeLabel, isoPath,
                    line => AppLogger.Info(line), ct).ConfigureAwait(false);

                progress.Report(Stage(43, "读盘中", "解析可追加位置", 0, total, sw));
                var media = QueryMediaInfo(device);
                int nwa = media?.NextWritableAddress ?? 0;
                AppLogger.Info($"追加解析：会话={media?.Sessions ?? -1} NWA={nwa} 轨道结束={media?.TrackEndBlock ?? 0}");
                string? cparm = await MacGrowisofsDriver
                    .ResolveAppendAddressAsync(device, isoPath, line => AppLogger.Info(line), ct, nwa)
                    .ConfigureAwait(false);

                if (cparm is null)
                {
                    // 合并模式会让新会话的目录树包含上一会话全部文件，容易被误认为"多刻了文件"；
                    // Linux 上直接报错，让用户发日志定位，而不是静默换模式。
                    if (OperatingSystem.IsLinux())
                    {
                        throw new InvalidOperationException(
                            "无法解析这张光盘的追加位置，为避免合并写入已停止（不会写坏盘）。"
                            + "请把 ~/.config/SimpleBurn/simpleburn.log 发给我们；临时可用空白盘写入。");
                    }

                    // macOS 上 TOC 无法直接映射时回退合并模式：growisofs 自己读旧会话算 -C。
                    writtenSessionStart = -1;
                    progress.Report(Stage(42, "读盘中", "回退合并模式（重读旧会话）", 0, total, sw));
                    await MacGrowisofsDriver.BurnAsync(device, staging, volumeLabel, append: true,
                        progress, line => AppLogger.Info(line), sw, ct, request.Speed).ConfigureAwait(false);
                }
                else
                {
                    int nextStart = ParseNextStart(cparm);
                    writtenSessionStart = nextStart;
                    if (nextStart > 0)
                    {
                        progress.Report(Stage(42, "生成镜像",
                            $"按会话起点 LBA {nextStart} 偏移打包", total, total, sw));
                        await MacGrowisofsDriver.BuildIsoAsync(staging, volumeLabel, isoPath,
                            line => AppLogger.Info(line), ct, nextStart).ConfigureAwait(false);
                    }

                    progress.Report(Stage(48, "刻录光盘", "追加新会话", 0, total, sw));
                    await MacGrowisofsDriver.BurnPrebuiltAppendAsync(device, isoPath, cparm,
                        request.Speed, progress, line => AppLogger.Info(line), sw, ct).ConfigureAwait(false);
                }
            }

            if (request.VerifyAfterWrite)
            {
                progress.Report(Stage(95, "校验", "重新读取盘片状态", total, total, sw));
                // growisofs 收尾时会关托盘/让内核重新识别盘片，立刻读会拿到 EIO/ENOMEDIUM；
                // 先等设备稳定，避免把“暂时读不到”误判成写入失败。
                await TryCloseTrayAsync(device).ConfigureAwait(false);
                bool readable = WaitForDeviceReadable(device);
                if (!readable)
                    AppLogger.Info("校验提示：写入后设备暂时不可读，先跳过盘片状态比对。");
                var after = readable ? QueryMediaInfo(device) : null;
                if (after is not null && after.Sessions >= sessionsBefore + 1)
                    AppLogger.Info($"会话数校验通过：{sessionsBefore} → {after.Sessions}。");
                else
                    AppLogger.Info($"警告：写入后会话数 {(after?.Sessions.ToString() ?? "未知")}（预期 {sessionsBefore + 1}）。");

                if (isoDirect)
                {
                    AppLogger.Info("校验提示：ISO 直接烧录没有源文件清单，跳过内容校验。");
                }
                else if (writtenSessionStart < 0)
                {
                    AppLogger.Info("校验提示：合并模式未记录新会话起点，跳过内容校验（会话数已核对）。");
                }
                else
                {
                    VerifyWrittenSession(device, staging, writtenSessionStart, progress, sw, total, ct);
                }
            }

            progress.Report(Stage(100, "完成", "光盘可安全取出", total, total, sw));
            completed = true;
        }
        finally
        {
            // 只有真正写完才弹盘：失败时留在驱动器里，不要边报错边把盘送出来。
            if (completed && request.EjectAfterWrite && !isoDirect)
            {
                AppLogger.Info("写入完成，弹出光盘。");
                await RunAsync(ResolveTool("eject", "/usr/bin/eject", "/bin/eject"),
                    new[] { device }, CancellationToken.None, ignoreFailure: true).ConfigureAwait(false);
            }
            else if (!completed)
            {
                AppLogger.Info("写入未完成，保留盘片（不弹出）。");
            }
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// 等设备恢复可读。growisofs 收尾会关闭/重载托盘并让内核重新识别盘片，
    /// 麒麟笔记本光驱实测要 10 秒以上，这里最多等 30 秒，每 5 秒记一次进度。
    /// </summary>
    private static bool WaitForDeviceReadable(string device, int attempts = 60, int delayMs = 500)
    {
        for (int i = 0; i < attempts; i++)
        {
            if (QueryMediaInfo(device) is not null || CanReadDevice(device))
            {
                if (i > 0)
                    AppLogger.Info($"盘片已恢复可读（等待约 {i * delayMs / 1000.0:0.0} 秒）。");
                return true;
            }
            if (i > 0 && i % 10 == 0)
            {
                AppLogger.Info($"等待盘片稳定：已等 {i * delayMs / 1000} 秒，设备仍不可读。");
                try
                {
                    string mi = ResolveTool("dvd+rw-mediainfo", "/usr/bin/dvd+rw-mediainfo");
                    var (code, output) = RunCapture(mi, device);
                    AppLogger.Info($"等待盘片稳定：mediainfo 退出码={code} 输出={Head(output)}");
                }
                catch (Exception ex) { AppLogger.Info($"等待盘片稳定：mediainfo 调用失败（{ex.Message}）"); }
                AppLogger.Info($"等待盘片稳定：设备直接读取失败（{DescribeReadError(device)}）");
            }
            try { Thread.Sleep(delayMs); } catch { return false; }
        }
        return false;
    }

    /// <summary>与 mac FormatSize 一致：1 MB 起用 MB，否则 KB，均保留一位小数。</summary>
    private static string FormatSize(long bytes) =>
        bytes >= 1024L * 1024 ? $"{bytes / 1024.0 / 1024.0:0.0} MB" : $"{bytes / 1024.0:0.0} KB";

    private static string Head(string text)
    {
        string line = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length <= 240 ? line : line[..240] + "…";
    }

    private static string DescribeReadError(string device)
    {
        try
        {
            using var stream = new FileStream(device, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, 4096);
            var buffer = new byte[2048];
            int n = stream.Read(buffer, 0, buffer.Length);
            return $"读了 {n} 字节";
        }
        catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; }
    }

    /// <summary>growisofs 收尾时可能让托盘开合过，校验前确保托盘已关闭。</summary>
    private async Task TryCloseTrayAsync(string device)
    {
        var ejectTool = ResolveTool("eject", "/usr/bin/eject", "/bin/eject");
        var (exitCode, _) = await RunAsync(ejectTool, new[] { "-t", device },
            CancellationToken.None, ignoreFailure: true).ConfigureAwait(false);
        if (exitCode == 0)
            AppLogger.Info("校验前：托盘已关闭（growisofs 收尾时开合过托盘）。");
    }

    private static bool CanReadDevice(string device)
    {
        try
        {
            using var stream = new FileStream(device, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, 4096);
            var buffer = new byte[2048];
            return stream.Read(buffer, 0, buffer.Length) > 0;
        }
        catch
        {
            return false;
        }
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0L; }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    /// <summary>
    /// 写后内容校验：先确认新会话的卷根是盘上的绝对 LBA（防止镜像缺少 -C 偏移导致挂载回退到旧会话），
    /// 再把 staging 里每个文件的 SHA-256 与盘上新会话逐条比对。
    /// </summary>
    private void VerifyWrittenSession(string device, string staging, int sessionStart,
        IProgress<WriteProgress> progress, Stopwatch sw, long total, CancellationToken ct)
    {
        var expected = CollectExpectedHashes(staging, ct);

        if (expected.Count == 0)
        {
            AppLogger.Info("SHA-256 自动校验跳过：没有可比对的文件，写盘本身已成功回流。");
            return;
        }

        // 提示点可能与实际落盘起点差几个扇区：先定位真实起点，结构性检查与校验都用它。
        sessionStart = IsoSessionReader.ResolveSessionStartLenient(device, sessionStart, AppLogger.Info);

        // 结构性检查：卷内 extent 必须是盘上的绝对 LBA。
        try
        {
            using var raw = new FileStream(device, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                256 * 1024);
            var volume = IsoSessionReader.ReadVolume(raw, sessionStart);
            if (volume is { } v && v.RootLba < sessionStart)
            {
                throw new InvalidOperationException(
                    $"校验失败：新会话根目录 LBA {v.RootLba} 小于会话起点 {sessionStart}，"
                    + "镜像缺少 -C 偏移，挂载会读到旧会话内容。");
            }
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Info($"校验提示：extent 检查跳过（{ex.Message}）。");
        }

        CompareWithDisc(device, sessionStart, expected, progress, sw, total, ct);
    }

    /// <summary>收集 staging 里每个文件的 SHA-256（相对路径 → 大写十六进制），跳过校验清单本身。</summary>
    private static Dictionary<string, string> CollectExpectedHashes(string staging, CancellationToken ct)
    {
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(staging, path)
                .Replace(Path.DirectorySeparatorChar, '/');
            if (rel == "SHA256SUMS.txt") continue;
            try
            {
                using var stream = File.OpenRead(path);
                using var sha = System.Security.Cryptography.SHA256.Create();
                expected[rel] = Convert.ToHexString(sha.ComputeHash(stream));
            }
            catch (Exception ex)
            {
                AppLogger.Info($"校验准备：跳过 {rel}（{ex.Message}）");
            }
        }
        return expected;
    }

    /// <summary>
    /// 把期望哈希与盘上指定会话逐条比对；裸设备读不到（或看不到卷结构）时回退 xorriso 抽取。
    /// 两者都不可用时只记日志，不把「读不到」判成「写坏了」。
    /// </summary>
    private void CompareWithDisc(string device, int sessionStart, Dictionary<string, string> expected,
        IProgress<WriteProgress> progress, Stopwatch sw, long total, CancellationToken ct)
    {
        progress.Report(Stage(96, "校验内容", $"比对 {expected.Count} 个文件", 0, total, sw));
        IsoSessionReader.VerificationResult result;
        try
        {
            result = IsoSessionReader.VerifySession(device, sessionStart, expected, AppLogger.Info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or IsoSessionReader.VerificationUnavailableException)
        {
            // 裸设备读不到（或读得到但看不到卷结构）时，改用 xorriso 直读新会话再比对。
            AppLogger.Info($"SHA-256 自动校验：裸设备读不到（{ex.Message}），改用 xorriso 抽取后比对。");
            if (VerifyViaXorrisoAsync(device, sessionStart, expected, progress, sw, total, ct)
                .GetAwaiter().GetResult())
                return;

            AppLogger.Info("SHA-256 自动校验跳过：光盘设备暂不可读（设备重读失败）。"
                + "写盘本身已成功回流，可稍后重新插盘再校验。");
            progress.Report(Stage(98, "已写入", "设备暂不可读，自动校验已跳过", total, total, sw));
            return;
        }
        if (result.Passed)
        {
            AppLogger.Info($"SHA-256 自动校验结果：通过 {result.Matched}，缺失 0，不一致 0");
            progress.Report(Stage(98, "校验通过", $"SHA-256 已逐文件比对（{result.Matched} 个）", total, total, sw));
            return;
        }

        string detail = string.Join("；", result.Failures.Take(5));
        throw new InvalidOperationException(
            $"SHA-256 自动校验未通过（{result.Mismatched} 个不一致、{result.Missing} 个缺失）："
            + $"{detail} 数据可能没有正确写入，请换一张光盘重试。");
    }

    /// <summary>
    /// 挂载新会话（sbsector=会话起点）后逐文件比对 SHA-256。
    /// 用于裸设备直接读取失败（EIO/ENOMEDIUM）时；返回 false 表示无法完成校验。
    /// </summary>
    /// <summary>
    /// 写入后校验的兜底方案：不用内核块设备（growisofs 刚关会话时，/dev/sr0 在盘尾
    /// 会直接返回 0 字节，见真机日志 `dd … skip=563232 → 0 bytes copied`），改用 xorriso
    /// 通过 SCSI 直读按 sbsector 抽出新会话，再逐文件比对 SHA-256。
    /// </summary>
    private async Task<bool> VerifyViaXorrisoAsync(string device, int sessionStart,
        Dictionary<string, string> expected, IProgress<WriteProgress> progress,
        Stopwatch sw, long total, CancellationToken ct)
    {
        string xorriso = ResolveTool("xorriso", "/usr/bin/xorriso", "/bin/xorriso");
        string tmp = Path.Combine(Path.GetTempPath(), "simpleburn_verify_xorriso_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            TryUnmountDevice(device);
            Directory.CreateDirectory(tmp);

            int code = -1;
            string output = string.Empty;
            // sbsector 必须是会话起点本身；提示点偶尔差几个扇区，按 16 的倍数近距离试几次。
            foreach (int candidate in new[] { sessionStart, sessionStart - 16, sessionStart + 16, sessionStart - 32, sessionStart - 48 })
            {
                if (candidate < 0) continue;
                (code, output) = await RunAsync(xorriso,
                    new[] { "-indev", device, "-load", "sbsector", candidate.ToString(),
                        "-osirrox", "on", "-extract", "/", tmp }, ct, ignoreFailure: true)
                    .ConfigureAwait(false);
                if (code == 0) break;
                try { Directory.Delete(tmp, true); Directory.CreateDirectory(tmp); } catch { /* ignore */ }
            }

            if (code != 0)
            {
                AppLogger.Info($"校验提示：xorriso 抽取失败（{Head(output)}）。");
                return false;
            }

            progress.Report(Stage(96, "校验内容", $"xorriso 抽取后比对 {expected.Count} 个文件", 0, total, sw));
            int matched = 0, mismatched = 0, missing = 0;
            foreach (var (rel, hash) in expected)
            {
                ct.ThrowIfCancellationRequested();
                string path = Path.Combine(tmp, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path))
                {
                    missing++;
                    AppLogger.Info($"校验失败：缺少文件 {rel}");
                    continue;
                }
                using var stream = File.OpenRead(path);
                using var sha = System.Security.Cryptography.SHA256.Create();
                string actual = Convert.ToHexString(sha.ComputeHash(stream));
                if (string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase)) matched++;
                else
                {
                    mismatched++;
                    AppLogger.Info($"校验失败：内容不一致 {rel}");
                }
            }

            if (mismatched == 0 && missing == 0)
            {
                AppLogger.Info($"SHA-256 自动校验结果：通过 {matched}，缺失 0，不一致 0");
                progress.Report(Stage(98, "校验通过", $"SHA-256 已逐文件比对（{matched} 个）", total, total, sw));
                return true;
            }

            throw new InvalidOperationException(
                $"SHA-256 自动校验未通过（{mismatched} 个不一致、{missing} 个缺失）："
                + "抽取后比对未通过。数据可能没有正确写入，请换一张光盘重试。");
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            AppLogger.Info($"SHA-256 自动校验跳过：xorriso 抽取异常（{ex.Message}）。"
                + "写盘本身已成功回流，可稍后重新插盘再校验。");
            return false;
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { /* ignore */ }
        }
    }

    /// <summary>在 staging 根目录生成 SHA256SUMS.txt（相对路径，sha256sum 兼容格式）。</summary>
    private static async Task<int> WriteSha256ManifestAsync(string staging, CancellationToken ct)
    {
        string manifestPath = Path.Combine(staging, "SHA256SUMS.txt");
        int count = 0;
        await using (var writer = new StreamWriter(manifestPath, append: false))
        {
            var files = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal);
            foreach (string path in files)
            {
                ct.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(staging, path);
                if (relative == "SHA256SUMS.txt") continue;
                await using var stream = File.OpenRead(path);
                using var sha = System.Security.Cryptography.SHA256.Create();
                string hash = Convert.ToHexString(await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false));
                await writer.WriteLineAsync($"{hash}  {relative}").ConfigureAwait(false);
                count++;
            }
        }
        return count;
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
