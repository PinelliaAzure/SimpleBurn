using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Infrastructure;
using SimpleBurn.Models;
using SimpleBurn.Native;

namespace SimpleBurn.Services;

/// <summary>
/// Windows 11 实现（2.2.0 全量适配）。
/// - 可擦写介质（DVD±RW / DVD-RAM / BD-RE）：format /FS:UDF /R:2.01 完整格式化（绝不加 /Q）
///   + 盘符直写（File.Copy），与 Windows Live File System 产出的整盘 UDF 2.01 互通。
/// - 一次性介质（DVD-R / DVD+R / CD-R / BD-R）：Windows 内置 IMAPI2 / IMAPI2FS 走
///   ISO9660+Joliet 多会话，空白首会话、追加时导入既有会话，保持 appendable——
///   与 mac / 麒麟 growisofs 产出的盘互相追加（见 docs/DVD-R-三端统一刻录方案.md）。
/// - 会话列表 / 导出 / 写后校验：IOCTL_CDROM_READ_TOC 拿会话起点，IsoSessionReader 直读 \\.\D:。
/// </summary>
public sealed class WindowsDiscService : UdfWriterBase, IDiscService
{
    private const string FormatExe = "format.com";

    /// <summary>format.com 参数：UDF 2.01 完整格式化（绝不加 /Q）。盘符统一成 "D:" 形式。</summary>
    internal static string[] BuildFormatArguments(string letter)
    {
        string stem = letter.TrimEnd('\\', '/', ':'); // "D:\" / "D:" / "D:\\" → "D"
        return new[] { stem + ":", "/FS:UDF", "/R:2.01", "/V:" + SanitizeLabel(stem), "/Y" };
    }

    protected override string ToolNotFoundMessage => "找不到工具：{0}";
    protected override string CommandFailedMessage => "命令执行失败：{0}";

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint mciSendString(string command,
        IntPtr returnValue, int returnLength, IntPtr hwndCallback);

    // ------------------------------------------------------------------
    // 设备枚举
    // ------------------------------------------------------------------

    public IReadOnlyList<DiscDevice> ListDevices()
    {
        var result = new List<DiscDevice>();
        if (!PlatformHelper.IsWindows) return result;
        var sw = Stopwatch.StartNew();

        var seenLetters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unclaimed = new List<WindowsImapi.RecorderInfo>();
        foreach (var recorder in TryEnumerateRecorders())
        {
            // 卷已挂载 → 直接用卷盘符；未挂载（有盘但 Windows 没挂上）→ 稍后与空闲盘符配对。
            // IMAPI 不依赖挂载就能读介质状态，不能因为 VolumePaths 为空就跳过录制器。
            if (recorder.VolumePaths.Length == 0) { unclaimed.Add(recorder); continue; }
            string letter = recorder.VolumePaths[0];
            seenLetters.Add(NormLetter(letter));
            var device = BuildDevice(letter, recorder);
            if (device is not null) result.Add(device);
        }

        // IMAPI 枚举不到的光驱（精简系统 / 虚拟光驱）用 DriveInfo 兜底；
        // 未挂载的录制器与空闲盘符按顺序配对（多光驱场景按稳定顺序）。
        foreach (var drive in SafeGetCdDrives())
        {
            if (seenLetters.Contains(NormLetter(drive.Name))) continue;
            WindowsImapi.RecorderInfo? recorder = null;
            if (unclaimed.Count > 0)
            {
                recorder = unclaimed[0];
                unclaimed.RemoveAt(0);
            }
            var device = BuildDevice(drive.Name, recorder);
            if (device is not null) result.Add(device);
        }
        if (unclaimed.Count > 0)
            AppLogger.Warn($"[Windows] {unclaimed.Count} 个录制器没有对应盘符（未挂载且无 CD 盘符）");
        if (sw.ElapsedMilliseconds > 500)
            AppLogger.Warn($"[Windows] 设备枚举耗时 {sw.ElapsedMilliseconds} ms（{result.Count} 个光驱）");
        return result;
    }

    private static IReadOnlyList<WindowsImapi.RecorderInfo> TryEnumerateRecorders()
    {
        try
        {
            return WindowsImapi.IsAvailable()
                ? WindowsImapi.EnumerateRecorders()
                : Array.Empty<WindowsImapi.RecorderInfo>();
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] IMAPI 枚举光驱失败：{ex.Message}");
            return Array.Empty<WindowsImapi.RecorderInfo>();
        }
    }

    private static IEnumerable<DriveInfo> SafeGetCdDrives()
    {
        try
        {
            return DriveInfo.GetDrives().Where(IsCdDrive);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] 枚举盘符失败：{ex.Message}");
            return Array.Empty<DriveInfo>();
        }
    }

    private static string NormLetter(string letter) =>
        letter.TrimEnd('\\', '/').ToUpperInvariant();

    private static bool IsCdDrive(DriveInfo drive)
    {
        try { return drive.DriveType == DriveType.CDRom; }
        catch { return false; }
    }

    private static readonly Dictionary<string, string> _lastDeviceSignature = new(StringComparer.OrdinalIgnoreCase);

    private static DriveInfo? FindDrive(string letter)
    {
        foreach (var drive in SafeGetCdDrives())
            if (string.Equals(drive.Name, letter, StringComparison.OrdinalIgnoreCase))
                return drive;
        return null;
    }

    // VM/USB 直通上 IMAPI 探测可达 10s+，15s 内复用上次构建设备，避免每次刷新 18–40s。
    private static readonly Dictionary<string, (DiscDevice Device, DateTime Built)> _deviceCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan DeviceCacheTtl = TimeSpan.FromSeconds(15);

    /// <summary>写入/弹出后使设备缓存失效（letter=null 全清）。</summary>
    public static void InvalidateDeviceCache(string? letter = null)
    {
        if (letter is null) _deviceCache.Clear();
        else _deviceCache.Remove(NormLetter(letter));
    }

    private static DiscDevice? BuildDevice(string letter, WindowsImapi.RecorderInfo? recorder)
    {
        try
        {
#pragma warning disable CA1416 // 本类只在 Windows 上实例化
            string key = NormLetter(letter);
            if (_deviceCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.Built < DeviceCacheTtl)
                return hit.Device;
            var drive = FindDrive(letter);
            bool ready = false;
            try { ready = drive?.IsReady == true; }
            catch { ready = false; }
            string fs = ready ? SafeGet(() => drive!.DriveFormat) : string.Empty;

            // IMAPI 介质状态（无盘 / 探测失败时 status=0，按挂载情况兜底）。
            int status = 0;
            int physicalType = 0;
            if (recorder is not null)
            {
                var media = WindowsImapi.ProbeMedia(recorder.UniqueId);
                if (media is not null)
                {
                    status = media.Status;
                    physicalType = media.PhysicalType;
                    if (media.VolumePaths.Length > 0) letter = media.VolumePaths[0];
                }
            }

            string mediaType = WindowsImapi.PhysicalTypeName(physicalType);
            // WMI 查询在虚拟机上动辄数秒且拖慢启动，只对 IMAPI 枚举不到的光驱兜底。
            if (string.IsNullOrEmpty(mediaType) && recorder is null) mediaType = ReadMediaTypeWmi(letter);
            if (string.IsNullOrEmpty(mediaType)) mediaType = "DVD 光驱";

            bool volumePresent = ready; // 内核已挂出卷（UDF / CDFS）
            bool isUdf201 = false;
            string? probedLabel = null;
            // 裸扇区探测慢（虚拟机直通尤甚）且只对可擦写介质有意义：
            // 一次性介质挂出卷即按可追加处理（ResolveState 对 writeOnce 不区分 UDF/ISO）。
            if (volumePresent && !MediaSemantics.IsWriteOnce(mediaType))
            {
                var probe = ProbeVolume(letter);
                isUdf201 = probe.Kind == ProbeKind.Udf201;
                probedLabel = string.IsNullOrWhiteSpace(probe.VolumeLabel) ? null : probe.VolumeLabel;
            }

            var device = new DiscDevice
            {
                DevicePath = letter,
                DisplayName = $"{mediaType}（{letter[..2]}）",
                MediaType = mediaType,
                State = ResolveState(status, volumePresent, isUdf201, MediaSemantics.IsWriteOnce(mediaType))
            };

            if (device.State != DiscState.NoDisc)
            {
                // 会话数 / 已用：SCSI 轨道信息（DVD 多会话 TOC 常只报最后会话）∪ TOC。
                var (tracks, leadOutLba, _) = WindowsCdRom.GetDiscTracks(letter);
                device.Sessions = tracks.Count;
                long leadOutBytes = Math.Max(0, leadOutLba) * IsoSessionReader.SectorSize;
                if (tracks.Count > 0)
                {
                    // 与 mac（drutil Space Used）/linux（dvd+rw-mediainfo NWA）对齐：
                    // 已用 = Next Writable Address（下一个可写位置）；拿不到再退回末轨结束。
                    var first = tracks[0];
                    var last = tracks[^1];
                    long nwaLba = tracks.Max(t => (long)t.NwaLba);
                    long spanSectors = nwaLba > first.StartLba
                        ? nwaLba - first.StartLba
                        : last.SizeLba > 0
                            ? last.StartLba + last.SizeLba - first.StartLba
                            : Math.Max(0, leadOutLba - first.StartLba);
                    if (spanSectors > 0) leadOutBytes = spanSectors * IsoSessionReader.SectorSize;
                }

                if (MediaSemantics.IsWriteOnce(mediaType))
                {
                    device.CapacityBytes = MediaSemantics.NominalCapacityBytes(mediaType);
                    // 未封盘 DVD-R 的 lead-out 常报 0xFFFFFFFF——拿不到可靠"已用"时显示 0，避免误报整盘已满
                    device.UsedBytes = device.State == DiscState.Blank
                        ? 0
                        : leadOutBytes > 0 && leadOutBytes <= device.CapacityBytes ? leadOutBytes
                        : 0;
                }
                else if (ready)
                {
                    device.CapacityBytes = SafeGet(() => drive!.TotalSize);
                    device.UsedBytes = device.CapacityBytes - SafeGet(() => drive!.TotalFreeSpace);
                }
                if (device.CapacityBytes <= 0)
                    device.CapacityBytes = MediaSemantics.NominalCapacityBytes(mediaType);
                if (probedLabel is not null) device.VolumeLabel = probedLabel;
            }
            _deviceCache[key] = (device, DateTime.UtcNow);
            return device;
#pragma warning restore CA1416
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] 探测光驱 {letter} 失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 介质状态 → 界面状态卡（纯逻辑，供单测）。语义与 mac 端对齐：
    /// 空白一次性介质是 Blank（可写第 1 会话），只有封盘才是 NotRewritable。
    /// </summary>
    internal static DiscState ResolveState(int statusFlags, bool volumePresent, bool isUdf201, bool writeOnce)
    {
        bool Has(int flag) => (statusFlags & flag) != 0;

        if (Has(WindowsImapi.MediaFinalized) && !Has(WindowsImapi.MediaAppendable))
            return DiscState.NotRewritable;

        if ((Has(WindowsImapi.MediaBlank) || Has(WindowsImapi.MediaEraseRequired)
             || Has(WindowsImapi.MediaBlankSession) || Has(WindowsImapi.MediaRandomWritable))
            && !Has(WindowsImapi.MediaNonEmptySession))
            return DiscState.Blank;

        // 可擦写介质只要已有卷/会话，就按“可重写”处理：写入仍是直接往 UDF 卷里加文件，
        // 但界面会提供「保留旧文件（整盘重写）」开关；关闭时先擦除+格式化，再只写本次文件。
        if (!writeOnce && (volumePresent || Has(WindowsImapi.MediaNonEmptySession)))
            return DiscState.Rewritable;

        if (Has(WindowsImapi.MediaAppendable) || Has(WindowsImapi.MediaNonEmptySession) || volumePresent)
        {
            if (isUdf201) return DiscState.ReadyUdf201;
            if (volumePresent) return writeOnce ? DiscState.ReadyUdf201 : DiscState.NeedsFormat;
            return DiscState.ReadyUdf201; // 有会话但卷未挂出（如刚写完未刷新），按可追加处理
        }

        return DiscState.NoDisc;
    }

    private static string ReadMediaTypeWmi(string letter)
    {
#pragma warning disable CA1416
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT MediaType FROM Win32_CDROMDrive");
            foreach (var obj in searcher.Get())
            {
                string? drive = obj["Drive"]?.ToString();
                if (drive?.StartsWith(letter[..2], StringComparison.OrdinalIgnoreCase) == true)
                    return obj["MediaType"]?.ToString() ?? string.Empty;
            }
        }
        catch { }
#pragma warning restore CA1416
        return string.Empty;
    }

    private static ProbeResult ProbeVolume(string letter)
    {
        // \\.\X: 原始扇区读取需要管理员令牌；app.manifest 已声明 requireAdministrator。
        try
        {
            string path = WindowsCdRom.ToVolumeDevice(letter);
            return UdfProbe.Probe((lba, count) => ReadSectors(path, lba, count));
        }
        catch { return ProbeResult.Of(ProbeKind.Unreadable); }
    }

    private static byte[] ReadSectors(string volume, int lba, int count)
    {
#pragma warning disable CA1416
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
#pragma warning restore CA1416
    }

    // ------------------------------------------------------------------
    // 写入
    // ------------------------------------------------------------------

    public async Task WriteAsync(WriteRequest request, IProgress<WriteProgress> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PlatformHelper.IsWindows)
            throw new InvalidOperationException("Windows 刻录只能在 Windows 上运行。");
        if (!PlatformHelper.IsElevated)
            throw new InvalidOperationException("需要管理员权限。请以管理员身份运行（安装版默认已提权）。");

        var device = request.Device;
        InvalidateDeviceCache(device.DevicePath);
        bool isIsoBurn = !string.IsNullOrEmpty(request.IsoImagePath);
        var files = request.Files;
        if (!isIsoBurn && files.Count == 0) throw new ArgumentException("没有选择要写入的文件。");

        // 与 mac 同语义：有数据但不可追加且用户没选重格 → 明确报错；ISO 只能写空白盘。
        int sessionsBefore = Math.Max(0, device.Sessions);
        bool rewriting = device.State == DiscState.Rewritable;
        bool discHasData = sessionsBefore > 0
            || device.State is DiscState.ReadyUdf201 or DiscState.NotRewritable or DiscState.Rewritable;
        bool discAppendable = device.State == DiscState.ReadyUdf201;
        // 可擦写盘：不勾「保留旧文件」时先擦除+格式化再写；否则直接往现有 UDF 卷里加文件。
        bool clearOldOnRewrite = rewriting && !request.KeepExistingOnRewrite && discHasData;
        bool needsFormat = request.NeedsFormat || clearOldOnRewrite;
        if (discHasData && !discAppendable && !rewriting && !needsFormat)
            throw new InvalidOperationException(
                "这张光盘已经关闭（不可追加）。请换一张新的 DVD-R，或改用可擦写的 DVD-RW。");
        if (isIsoBurn && discHasData)
            throw new InvalidOperationException(
                "ISO 镜像只能写入空白光盘。如需追加，请先把镜像内容解压出来再作为文件添加。");

        long total = isIsoBurn ? IsoTotalBytes(request.IsoImagePath!) : ComputeTotalBytes(files);
        var sw = Stopwatch.StartNew();
        bool succeeded = false;

        try
        {
            if (MediaSemantics.IsWriteOnce(device.MediaType))
                await WriteOnceAsync(request, isIsoBurn, total, sw, sessionsBefore, discAppendable,
                        files, progress, ct).ConfigureAwait(false);
            else
                await RewritableAsync(request, device.DevicePath, files, total, sw,
                        needsFormat, progress, ct).ConfigureAwait(false);
            succeeded = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        finally
        {
            InvalidateDeviceCache(device.DevicePath);
            if (request.EjectAfterWrite && succeeded) Eject(device.DevicePath);
        }

        progress.Report(Stage(100, "完成", "光盘可安全取出", total, total, sw));
    }

    /// <summary>可擦写介质：可选快速擦除 + format UDF 2.01 + 盘符直写 + 清单/校验。</summary>
    private async Task RewritableAsync(WriteRequest request, string letter, IReadOnlyList<PendingFile> files,
        long total, Stopwatch sw, bool needsFormat, IProgress<WriteProgress> progress, CancellationToken ct)
    {
        void Report(int pct, string stage, string detail, long written = 0) =>
            progress.Report(Stage(pct, stage, detail, written, total, sw));

        var before = request.VerifyAfterWrite ? SnapshotDisc(letter) : (0, 0L);
        long copied = 0;

        if (needsFormat)
        {
            Report(4, "格式化光盘", "快速擦除旧数据");
            await TryQuickEraseAsync(letter, ct).ConfigureAwait(false);

            // format /FS:UDF /R:2.01 /Y —— /Y 跳过确认，绝不加 /Q（快速格式化结构不完整）。
            Report(5, "格式化光盘", "完整格式化为 UDF 2.01");
            await RunAsync(FormatExe, BuildFormatArguments(letter), ct).ConfigureAwait(false);
            await Task.Delay(1500, ct).ConfigureAwait(false); // 等 Windows 重新挂载卷
        }

        Report(10, "写入文件", "复制文件到光盘");
        CopyInto(files, letter, n =>
        {
            copied += n;
            int pct = 10 + (int)Math.Clamp(85L * copied / Math.Max(total, 1), 0, 85);
            Report(pct, "写入文件", $"已写入 {copied}/{total} 字节", copied);
        }, ct);

        if (request.WriteSha256Manifest)
        {
            Report(96, "生成校验清单", "计算 SHA-256（覆盖盘上全部文件）");
            int hashed = WriteSha256ManifestOnDisc(letter, ct);
            AppLogger.Info($"[Windows] SHA-256 清单已写入盘根目录：{hashed} 个文件");
        }

        if (request.VerifyAfterWrite)
        {
            Report(97, "校验光盘", "重新读取已写入文件");
            string verdict = VerifyCopiedFiles(letter, files, before, copied);
            AppLogger.Info($"[Windows] {verdict}");
        }
        Report(98, "收尾", "刷新目录缓存", copied);
    }

    /// <summary>一次性介质：IMAPI2 ISO9660+Joliet 多会话（首写 / 追加 / ISO 直烧）+ 写后校验。</summary>
    private async Task WriteOnceAsync(WriteRequest request, bool isIsoBurn, long total, Stopwatch sw,
        int sessionsBefore, bool appendable, IReadOnlyList<PendingFile> files,
        IProgress<WriteProgress> progress, CancellationToken ct)
    {
        if (!WindowsImapi.IsAvailable())
            throw new InvalidOperationException("Windows 刻录组件 IMAPI2 不可用，无法对一次性介质写入。");

        string letter = request.Device.DevicePath;
        string uniqueId = ResolveRecorderId(letter)
            ?? throw new InvalidOperationException($"找不到 {letter} 对应的刻录设备，请重试一次。");
        string volumeLabel = SanitizeLabel(
            string.IsNullOrWhiteSpace(request.VolumeLabel) ? "SIMPLEBURN" : request.VolumeLabel);
        int speedKbps = SpeedToKbps(request.Speed, request.Device.MediaType);
        int physicalType = ProbePhysicalType(uniqueId);
        bool append = appendable && !request.NeedsFormat;
        string? stagingRoot = null;

        void Report(int pct, string stage, string detail, long written = 0) =>
            progress.Report(Stage(pct, stage, detail, written, total, sw));

        try
        {
            Action<string> log = line => AppLogger.Info($"[Windows/IMAPI] {line}");
            if (isIsoBurn)
            {
                Report(10, "刻录镜像", "直接写入 ISO 文件");
                await BurnWithProgressAsync(
                    token => WindowsImapi.BurnImage(uniqueId, request.IsoImagePath!, speedKbps, token, log),
                    total, sw, 10, Report, ct).ConfigureAwait(false);
            }
            else
            {
                stagingRoot = Path.Combine(Path.GetTempPath(), "simpleburn-" + Guid.NewGuid().ToString("N")[..8]);
                string staging = Path.Combine(stagingRoot, "stage");
                Directory.CreateDirectory(staging);

                Report(6, "整理文件", "复制到临时目录");
                long staged = 0;
                CopyInto(files, staging, n =>
                {
                    staged += n;
                    int pct = 6 + (int)Math.Clamp(28L * staged / Math.Max(total, 1), 0, 28);
                    Report(pct, "整理文件", $"已整理 {staged / 1024 / 1024} MB", staged);
                }, ct);

                if (request.WriteSha256Manifest)
                {
                    Report(36, "生成校验清单", "计算 SHA-256");
                    int hashed = WriteSha256ManifestAsync(staging, ct);
                    AppLogger.Info($"[Windows] SHA-256 清单已生成：{hashed} 个文件");
                }

                Report(40, "生成镜像", append ? "追加新会话（独立）" : "建立新会话");
                bool nativeDone = false;
                string? tempIso = null;
                bool plusRw = request.Device.MediaType?.Contains("+RW", StringComparison.OrdinalIgnoreCase) == true;
                if (plusRw)
                {
                    // DVD+RW 等可重写介质：不支持多会话追加语义，整盘擦除后按单会话覆写，
                    // 结果与 DVD-R 单会话一致（旧内容不保留）。
                    log("[原生写入] 检测到可重写介质，先擦除再整盘覆写");
                    Report(30, "擦除光盘", "擦除可重写介质");
                    await TryQuickEraseAsync(letter, ct).ConfigureAwait(false);
                }
                if (plusRw || append)
                {
                    try
                    {
                        tempIso = WindowsImapi.CreateIsoFile(uniqueId, staging, volumeLabel, physicalType, log);
                        nativeDone = WindowsCdRom.WriteImage(letter, tempIso,
                            (doneSectors, allSectors) =>
                            {
                                if (allSectors <= 0) return;
                                int pct = 40 + (int)Math.Clamp(50L * doneSectors / allSectors, 0, 50);
                                Report(pct, "刻录中", $"已写入 {doneSectors * 2048L / 1024 / 1024} MB");
                            }, ct, log, !plusRw);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        log($"原生写入不可用：{ex.Message}");
                    }
                    finally
                    {
                        if (tempIso is not null)
                        {
                            try { File.Delete(tempIso); } catch { /* 临时文件删不掉无妨 */ }
                        }
                    }
                }
                if (!nativeDone)
                {
                    if (append) log("回退 IMAPI 追加（会合并旧会话内容）");
                    await BurnWithProgressAsync(
                        token => WindowsImapi.BurnTree(uniqueId, staging, volumeLabel, append, speedKbps,
                            physicalType, token, log),
                        total, sw, 40, Report, ct).ConfigureAwait(false);
                }
            }

            // 写后会话校验：重读 TOC，确认新增了会话并定位本会话起点。
            int sessionsAfter = sessionsBefore;
            int writtenSessionStart = 0;
            var (tracksAfter, _, _) = WindowsCdRom.GetDiscTracks(letter);
            if (tracksAfter.Count > 0)
            {
                sessionsAfter = tracksAfter.Count;
                writtenSessionStart = tracksAfter[^1].StartLba;
            }

            if (request.VerifyAfterWrite)
            {
                Report(94, "校验光盘", "重新读取会话状态");
                string verdict = sessionsAfter > sessionsBefore
                    ? $"写入成功：现为第 {sessionsAfter} 会话，盘片仍可追加"
                    : sessionsAfter == 0
                        ? "写入完成（暂时读不到 TOC，未核对会话数）"
                        : throw new InvalidOperationException(
                            $"写入后未检测到新会话（{sessionsBefore} → {sessionsAfter}），写入可能未完成。");
                AppLogger.Info($"[Windows] {verdict}");
                Report(96, "校验通过", verdict);
            }

            if (request.WriteSha256Manifest && !isIsoBurn && stagingRoot is not null && writtenSessionStart > 0)
            {
                Report(96, "校验内容", "从光盘读回并比对 SHA-256");
                string staging = Path.Combine(stagingRoot, "stage");
                var expected = BuildExpectedHashes(staging, ct);
                try
                {
                    var verified = IsoSessionReader.VerifySession(
                        WindowsCdRom.ToDiscDevice(letter), writtenSessionStart, expected,
                        line => AppLogger.Info($"[Windows] SHA-256 {line}"));
                    if (!verified.Passed)
                    {
                        string first = string.Join("；", verified.Failures.Take(3));
                        throw new InvalidOperationException($"SHA-256 校验不通过：{first}");
                    }
                    Report(98, "校验通过", $"SHA-256 比对 {verified.Matched} 个文件全部一致");
                }
                catch (IsoSessionReader.VerificationUnavailableException ex)
                {
                    AppLogger.Info($"[Windows] SHA-256 自动校验跳过：{ex.Message}。写盘本身已成功，可稍后重新插盘再校验。");
                }
            }
        }
        finally
        {
            TryDeleteDir(stagingRoot);
        }
    }

    /// <summary>刻录期间按时间估算进度（40%→93%），刻录本体在 STA 线程阻塞执行。</summary>
    private static async Task BurnWithProgressAsync(Action<CancellationToken> burn, long total,
        Stopwatch sw, int startPct, Action<int, string, string, long> report, CancellationToken ct)
    {
        var task = Task.Run(() => burn(ct), CancellationToken.None);
        double expectedSeconds = EstimateBurnSeconds(total);
        while (true)
        {
            await Task.Delay(400, ct).ConfigureAwait(false);
            if (task.IsCompleted) break;
            double ratio = Math.Min(1.0, sw.Elapsed.TotalSeconds / expectedSeconds);
            int pct = startPct + (int)Math.Clamp((93 - startPct) * ratio, 0, 93 - startPct);
            double remain = Math.Max(0, expectedSeconds - sw.Elapsed.TotalSeconds);
            report(pct, "写入光盘", $"刻录中（预计还需约 {remain:0} 秒）",
                (long)Math.Min(total, total * ratio));
        }
        await task.ConfigureAwait(false);
    }

    private static double EstimateBurnSeconds(long totalBytes)
    {
        // 无速度信息时按 4× DVD（≈5.5 MB/s）打七折估算；有速度按 65% 有效速率。
        double bytesPerSecond = 5_540_000 * 0.65;
        return Math.Clamp(totalBytes / bytesPerSecond, 15, 90 * 60);
    }

    /// <summary>速度倍数 → IMAPI RequestedSpeed（KB/s）。0 = 自动。</summary>
    internal static int SpeedToKbps(int speed, string? mediaType)
    {
        if (speed <= 0) return 0;
        long perX = (mediaType ?? string.Empty) switch
        {
            var s when s.Contains("BD", StringComparison.OrdinalIgnoreCase) => 4500,
            var s when s.Contains("CD", StringComparison.OrdinalIgnoreCase) => 176,
            _ => 1385 // DVD 基准
        };
        return (int)Math.Min(int.MaxValue, speed * perX);
    }

    private static string? ResolveRecorderId(string letter)
    {
        foreach (var recorder in TryEnumerateRecorders())
            if (recorder.VolumePaths.Any(v => string.Equals(v, letter, StringComparison.OrdinalIgnoreCase)))
                return recorder.UniqueId;
        return null;
    }

    private static int ProbePhysicalType(string uniqueId)
    {
        try
        {
            return WindowsImapi.ProbeMedia(uniqueId)?.PhysicalType ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private async Task TryQuickEraseAsync(string letter, CancellationToken ct)
    {
        try
        {
            if (!WindowsImapi.IsAvailable()) return;
            string? uniqueId = ResolveRecorderId(letter);
            if (uniqueId is null) return;
            var media = WindowsImapi.ProbeMedia(uniqueId);
            if (media is null) return;
            bool needsErase = (media.Status & (WindowsImapi.MediaEraseRequired
                | WindowsImapi.MediaNonEmptySession | WindowsImapi.MediaAppendable)) != 0;
            if (!needsErase) return;
            AppLogger.Info($"[Windows] 介质带旧数据（status=0x{media.Status:X}），先快速擦除");
            await Task.Run(() => WindowsImapi.QuickErase(uniqueId, ct), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] 快速擦除未执行（继续尝试 format）：{ex.Message}");
        }
    }

    /// <summary>在 staging 根目录生成 SHA256SUMS.txt（相对路径用 '/'，sha256sum 兼容格式）。</summary>
    private static int WriteSha256ManifestAsync(string staging, CancellationToken ct)
    {
        string manifestPath = Path.Combine(staging, "SHA256SUMS.txt");
        int count = 0;
        using (var writer = new StreamWriter(manifestPath, append: false))
        {
            foreach (string path in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(staging, path).Replace('\\', '/');
                if (relative == "SHA256SUMS.txt") continue;
                using var stream = File.OpenRead(path);
                using var sha = System.Security.Cryptography.SHA256.Create();
                string hash = Convert.ToHexString(sha.ComputeHash(stream));
                writer.WriteLine($"{hash}  {relative}");
                count++;
            }
        }
        return count;
    }

    /// <summary>盘上全部文件的 SHA-256 清单（UDF 整盘模式：老文件一并纳入，便于整盘校验）。</summary>
    private static int WriteSha256ManifestOnDisc(string letter, CancellationToken ct) =>
        WriteSha256ManifestAsync(letter, ct);

    private static Dictionary<string, string> BuildExpectedHashes(string staging, CancellationToken ct)
    {
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(staging, path).Replace('\\', '/');
            if (rel == "SHA256SUMS.txt") continue;
            using var fs = File.OpenRead(path);
            using var sha = System.Security.Cryptography.SHA256.Create();
            expected[rel] = Convert.ToHexString(sha.ComputeHash(fs));
        }
        return expected;
    }

    /// <summary>UDF 盘符直写的轻量校验：比对盘上文件数与字节数的增量。</summary>
    private static string VerifyCopiedFiles(string letter, IReadOnlyList<PendingFile> files,
        (int Count, long Bytes) before, long copiedBytes)
    {
        var after = SnapshotDisc(letter);
        int sourceFiles = files.Sum(f => f.IsDirectory
            ? CountSourceFiles(f.Path)
            : 1);
        int delta = after.Count - before.Count;
        long deltaBytes = after.Bytes - before.Bytes;
        bool countOk = delta == sourceFiles;
        bool bytesOk = Math.Abs(deltaBytes - copiedBytes) <= sourceFiles * 64; // 目录项/清单等小额偏差
        return countOk && bytesOk
            ? $"校验通过：盘上新增 {delta} 个文件，字节数一致"
            : $"校验提示：盘上新增 {delta} 个文件（预期 {sourceFiles}），字节数差 {Math.Abs(deltaBytes - copiedBytes)} 字节";
    }

    private static int CountSourceFiles(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count();

    private static (int Count, long Bytes) SnapshotDisc(string letter)
    {
        int count = 0;
        long bytes = 0;
        foreach (string path in Directory.EnumerateFiles(letter, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(path).Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) continue;
            count++;
            try { bytes += new FileInfo(path).Length; }
            catch { }
        }
        return (count, bytes);
    }

    private static long IsoTotalBytes(string isoPath)
    {
        try { return new FileInfo(isoPath).Length; }
        catch { return 0; }
    }

    private static void TryDeleteDir(string? path)
    {
        try { if (path is not null && Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    // ------------------------------------------------------------------
    // 会话列表 / 导出（与 MacOsDiscService 同形签名，供视图模型统一调度）
    // ------------------------------------------------------------------

    /// <summary>
    /// 读盘上全部会话。TOC 给出各数据轨道（≈会话）起点后直接解析，
    /// 不扫描未写区域（避免读盘阻塞）；读不到 TOC 返回 null，由调用方退避。
    /// expectedSessions 与 mac 同形（TOC 已给出确切轨道数，这里不再截断）。
    /// </summary>
    public IReadOnlyList<DiscSession>? ReadDiscSessions(string devicePath, int expectedSessions)
    {
        if (!PlatformHelper.IsWindows) return null;
        // 会话起点用 SCSI 直通轨道枚举（多会话 DVD-R 的 TOC 只含末会话）；TOC 兜底。
        var (tracks, leadOut, toc) = WindowsCdRom.GetDiscTracks(devicePath);
        var starts = tracks.Select(t => t.StartLba).ToList();
        if (starts.Count == 0) return Array.Empty<DiscSession>();
        long knownEnd = tracks.Count > 0 && tracks[^1].SizeLba > 0
            ? tracks[^1].StartLba + tracks[^1].SizeLba
            : Math.Max(leadOut, tracks[^1].StartLba);
        // IMAPI 挂载态下卷句柄 FileStream 直读不可靠：会话内容也走 SCSI 直通 READ(10)。
        var sessions = IsoSessionReader.ReadSessions(
            (lba, count) => WindowsCdRom.ReadSectors(devicePath, lba, count),
            starts, (int)Math.Min(int.MaxValue, Math.Max(0, knownEnd - 1)), "[Windows]");
        if (sessions is { Count: > 0 })
            AppLogger.Info("[Windows] 会话解析：" + string.Join("; ", sessions.Select(x =>
                $"{x.Index}@{x.StartLba} files={x.Files.Count} label=\"{x.VolumeLabel}\" complete={x.FileListComplete}")));
        // TOC 地址 LBA/MSF 二义性的自愈：首选解释解析不到会话时换备选解重试。
        if (sessions is null || sessions.Count == 0)
            AppLogger.Warn($"[Windows] 会话读取为空：starts={string.Join(',', starts)}，设备={WindowsCdRom.ToDiscDevice(devicePath)}");
        if ((sessions is null || sessions.Count == 0) && toc is not null && toc.HasAlternative)
        {
            AppLogger.Warn($"[Windows] 首选 TOC 解析（{string.Join(',', starts)}）未找到会话，改用备选解重试");
            sessions = IsoSessionReader.ReadSessions(
                (lba, count) => WindowsCdRom.ReadSectors(devicePath, lba, count),
                toc.AlternativeStarts!, (int)Math.Min(int.MaxValue, Math.Max(0, toc.AlternativeLeadOutLba - 1)), "[Windows]");
        }
        return sessions;
    }

    /// <summary>把一个会话的文件导出到目录。Windows 用 SCSI 直通 READ(10) 读扇区，挂载态无需卸载。</summary>
    public int ExportSession(DiscSession session, string devicePath, string targetDir,
        IReadOnlyCollection<string>? only = null, Action<string>? log = null, Action<long>? onBytes = null)
        => IsoSessionReader.ExportVolume(
            (lba, count) => WindowsCdRom.ReadSectors(devicePath, lba, count),
            session.StartLba, targetDir, only, log, onBytes);

    // ------------------------------------------------------------------
    // 杂项
    // ------------------------------------------------------------------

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

