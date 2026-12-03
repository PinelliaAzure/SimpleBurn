using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using SimpleBurn.Infrastructure;

namespace SimpleBurn.Native;

/// <summary>
/// Windows CD-ROM 设备层：经 IOCTL_CDROM_READ_TOC_EX（优先）/ IOCTL_CDROM_READ_TOC（兜底）读取 TOC，
/// 拿到数据轨道（≈会话）起点与 lead-out，供会话列表 / 写后校验 / 容量计算复用。
/// 地址格式的权威口径（MMC READ TOC 响应直通 + OSR 论坛确认）：
/// READ_TOC_EX 请求的 Msf 位显式决定地址含义——Msf=0 → 32 位大端 LBA（CD/DVD/BD 通用），Msf=1 → MSF；
/// 旧式 IOCTL 无 Msf 位，CD 固有 MSF、DVD 驱动多半回 LBA，兜底路径按启发式双解 + 备选。
/// 只在 Windows 上调用；卷句柄（\\.\D:）在管理员令牌下可打开（app.manifest requireAdministrator）。
/// </summary>
public static class WindowsCdRom
{
    /// <summary>CTL_CODE(FILE_DEVICE_CD_ROM=2, 0x0400, METHOD_BUFFERED, FILE_READ_ACCESS) = 0x00024000。</summary>
    private const int IOCTL_CDROM_READ_TOC = 0x00024000;

    /// <summary>CTL_CODE(FILE_DEVICE_CD_ROM=2, 0x0401, METHOD_BUFFERED, FILE_READ_ACCESS) = 0x00024004。</summary>
    private const int IOCTL_CDROM_READ_TOC_EX = 0x00024004;

    /// <summary>CDROM_READ_TOC_EX.Format：TOC = 0x00（全部轨道/会话；0x01 是 SESSIONINFO 只回首末两条）。</summary>
    private const byte TocExFormatToc = 0x00;

    /// <summary>CDROM_READ_TOC_EX.Format：SESSIONINFO = 0x01（首完整会话 + 末完整会话，仅 2 条，用于交叉核对）。</summary>
    private const byte TocExFormatSessionInfo = 0x01;

    /// <summary>CTL_CODE(IOCTL_STORAGE_BASE=0x2d, 0x0810, METHOD_BUFFERED, FILE_ANY_ACCESS)。</summary>
    private const int IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D2040;

    /// <summary>同一 IOCTL 的旧值变体（部分头文件/驱动按此值响应）。</summary>
    private const int IOCTL_STORAGE_GET_DEVICE_NUMBER_ALT = 0x002D1080;

    /// <summary>CDROM_TOC：Length(2) + FirstTrack(1) + LastTrack(1) + 100 × TRACK_DATA(8) = 804 字节。</summary>
    private const int TocBufferBytes = 804;

    /// <summary>lead-out 轨道号（TOC 末尾的 0xAA 项，给出最后会话结束地址）。</summary>
    public const int LeadOutTrackNumber = 0xAA;

    /// <summary>部分驱动对 DVD/BD 的 lead-out 报 0xFF。</summary>
    public const int LeadOutTrackNumberAlt = 0xFF;

    public sealed record TocTrack(int Number, bool IsData, int StartLba);

    public sealed record TocInfo(IReadOnlyList<TocTrack> Tracks, long LeadOutLba,
        IReadOnlyList<int>? AlternativeStarts = null, long AlternativeLeadOutLba = 0)
    {
        /// <summary>数据轨道起点列表（即本软件写入的会话起点，按 LBA 升序）。</summary>
        public IReadOnlyList<int> DataTrackStarts => Tracks
            .Where(t => t.IsData && t.Number != LeadOutTrackNumber && t.Number != LeadOutTrackNumberAlt)
            .Select(t => t.StartLba)
            .OrderBy(v => v)
            .ToArray();

        /// <summary>存在另一种地址解释（TOC 地址 LBA/MSF 二义性时的备选解）。</summary>
        public bool HasAlternative => AlternativeStarts is { Count: > 0 };
    }

    /// <summary>"D:\" / "D:" / "D" → \\.\D:（DeviceIoControl 用的卷设备路径）。</summary>
    public static string ToVolumeDevice(string driveLetter)
    {
        string stem = driveLetter.TrimEnd('\\', '/');
        if (stem.EndsWith(":", StringComparison.Ordinal)) stem = stem[..^1];
        return @"\\.\" + stem + ":";
    }

    /// <summary>读 TOC（数据轨道起点 + lead-out）。读不到（无盘 / 权限 / 不支持）返回 false。</summary>
    public static bool TryReadToc(string driveLetter, out TocInfo? toc)
    {
        toc = null;
        if (!PlatformHelper.IsWindows) return false;

        // 首选 READ_TOC_EX：Msf=0 明确要 LBA，CD/DVD/BD 语义一致，无需启发式。
        var primary = TryReadTocEx(driveLetter, TocExFormatToc);
        if (primary is not null)
        {
            toc = primary;
            return true;
        }

        // 兜底：旧式 IOCTL_CDROM_READ_TOC（无 Msf 位，地址格式依介质而异）→ 启发式双解。
        try
        {
            using var fs = OpenVolume(driveLetter);
            var buffer = new byte[TocBufferBytes];
            if (!DeviceIoControl(fs.SafeFileHandle, IOCTL_CDROM_READ_TOC,
                    null, 0, buffer, buffer.Length, out _, IntPtr.Zero))
                return false;
            toc = ParseTocAuto(buffer);
            return toc is not null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] 读 TOC 失败（{driveLetter}）：{ex.Message}");
            return false;
        }
    }

    /// <summary>READ_TOC_EX（Msf=0 → 响应地址为 32 位大端 LBA）。驱动不支持 / 无盘返回 null。</summary>
    private static TocInfo? TryReadTocEx(string driveLetter, byte format)
    {
        try
        {
            using var fs = OpenVolume(driveLetter);
            var input = new byte[] { format, 0, 0, 0 }; // byte0 = Format | (Msf&lt;&lt;7)，Msf=0 → LBA
            var buffer = new byte[TocBufferBytes];
            if (!DeviceIoControl(fs.SafeFileHandle, IOCTL_CDROM_READ_TOC_EX,
                    input, input.Length, buffer, buffer.Length, out _, IntPtr.Zero))
                return null;
            return ParseTocLba(buffer);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] READ_TOC_EX 失败（{driveLetter}）：{ex.Message}");
            return null;
        }
    }

    private static FileStream OpenVolume(string driveLetter) => new(
        ToVolumeDevice(driveLetter), FileMode.Open,
        FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageDeviceNumber
    {
        public int DeviceType;
        public int DeviceNumber;
        public int PartitionNumber;
    }

    /// <summary>
    /// 盘符 → 整盘设备路径（\.\CdRomN，等价 mac 的 /dev/diskN）。
    /// Windows 挂载的卷设备（\.\D:）只覆盖挂载的那一个会话，读历史会话 / 未挂载区
    /// 必须用整盘 CD-ROM 设备对象。经 IOCTL_STORAGE_GET_DEVICE_NUMBER 拿设备序号，
    /// 拿不到时退回卷设备路径（仅能读挂载会话）。
    /// </summary>
    public static string ToDiscDevice(string driveLetter)
    {
        try
        {
            using var fs = OpenVolume(driveLetter);
            var size = Marshal.SizeOf<StorageDeviceNumber>();
            foreach (int code in new[] { IOCTL_STORAGE_GET_DEVICE_NUMBER, IOCTL_STORAGE_GET_DEVICE_NUMBER_ALT })
            {
                var bytes = new byte[size];
                if (!DeviceIoControl(fs.SafeFileHandle, code, null, 0, bytes, bytes.Length, out _, IntPtr.Zero))
                    continue;
                var sdn = MemoryMarshal.Read<StorageDeviceNumber>(bytes);
                if (sdn.DeviceType == 2) // FILE_DEVICE_CD_ROM
                    return @"\.\CdRom" + sdn.DeviceNumber;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] 取整盘设备号失败（{driveLetter}）：{ex.Message}");
        }
        return ToVolumeDevice(driveLetter);
    }

    /// <summary>按 32 位大端 LBA 解析 TOC 响应（READ_TOC_EX Msf=0 的确定语义）。</summary>
    public static TocInfo? ParseTocLba(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        int count = EntryCount(buffer);
        if (count <= 0) return null;

        var tracks = new List<TocTrack>(count + 1);
        long leadOut = 0;

        for (int i = 0; i < count; i++)
        {
            int off = 4 + i * 8;
            int number = buffer[off + 2];
            if (number == 0) break; // 未用描述符槽位全 0
            bool isData = (buffer[off + 1] & 0x04) != 0; // Q 通道 Control bit2 = 数据轨
            long lba = Be32(buffer[off + 4], buffer[off + 5], buffer[off + 6], buffer[off + 7]);
            if (number == LeadOutTrackNumber || number == LeadOutTrackNumberAlt)
            {
                leadOut = Math.Max(leadOut, lba);
                continue;
            }
            tracks.Add(new TocTrack(number, isData, (int)Math.Min(lba, int.MaxValue)));
        }

        if (tracks.Count == 0) return null;
        return new TocInfo(tracks, leadOut);
    }

    /// <summary>解析 CDROM_TOC 缓冲区（一律按 MSF；保留给 CD 专用场景与既有测试）。</summary>
    public static TocInfo? ParseToc(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        int count = EntryCount(buffer);
        if (count <= 0) return null;

        var tracks = new List<TocTrack>(count + 1);
        long leadOut = 0;

        for (int i = 0; i < count; i++)
        {
            int off = 4 + i * 8;
            int number = buffer[off + 2];
            if (number == 0) break;
            bool isData = (buffer[off + 1] & 0x04) != 0;
            long lba = MsfToLba(buffer[off + 5], buffer[off + 6], buffer[off + 7]);
            if (number == LeadOutTrackNumber || number == LeadOutTrackNumberAlt)
            {
                leadOut = Math.Max(leadOut, lba);
                continue;
            }
            tracks.Add(new TocTrack(number, isData, (int)Math.Min(lba, int.MaxValue)));
        }

        if (tracks.Count == 0) return null;
        return new TocInfo(tracks, leadOut);
    }

    /// <summary>
    /// 解析 TOC，自动判定地址格式（仅旧式 IOCTL 兜底路径使用）。
    /// MMC：CD 的 TOC 地址是 MSF；DVD/BD 驱动忽略 Msf 位回 LBA——
    /// 而 CDROM_TOC 结构里两者占同一字段（b4..b7）：
    /// MSF 时 b4=0、分 b5≤79、秒 b6&lt;60、帧 b7&lt;75（封盘 DVD 的 MSF 装填产物 b5=0xFF 即可排除）。
    /// 全部条目（含 lead-out）都像合法 MSF → 按 MSF 解；任一不像 → 按 LBA 解。
    /// 另一种解释存入备选（调用方解析不到会话时自动换解重试）。
    /// </summary>
    public static TocInfo? ParseTocAuto(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        int count = EntryCount(buffer);
        if (count <= 0) return null;

        var numbers = new int[count];
        var isDataFlags = new bool[count];
        var b = new byte[count, 4];
        bool allMsfValid = true;

        for (int i = 0; i < count; i++)
        {
            int off = 4 + i * 8;
            numbers[i] = buffer[off + 2];
            isDataFlags[i] = (buffer[off + 1] & 0x04) != 0;
            for (int k = 0; k < 4; k++) b[i, k] = buffer[off + 4 + k];
            // 含 lead-out 在内的全部条目都参与 MSF 合法性判定
            if (b[i, 0] != 0 || b[i, 1] > 79 || b[i, 2] >= 60 || b[i, 3] >= 75) allMsfValid = false;
        }

        bool useLba = !allMsfValid;

        var tracks = new List<TocTrack>(count + 1);
        var altStarts = new List<int>();
        long leadOut = 0, altLeadOut = 0;
        for (int i = 0; i < count; i++)
        {
            bool isData = isDataFlags[i];
            bool isLeadOut = numbers[i] == LeadOutTrackNumber || numbers[i] == LeadOutTrackNumberAlt;
            long lba = useLba ? Be32(b[i, 0], b[i, 1], b[i, 2], b[i, 3])
                             : MsfToLba(b[i, 1], b[i, 2], b[i, 3]);
            long alt = useLba ? MsfToLba(b[i, 1], b[i, 2], b[i, 3])
                              : Be32(b[i, 0], b[i, 1], b[i, 2], b[i, 3]);
            if (isLeadOut)
            {
                leadOut = Math.Max(leadOut, lba);
                altLeadOut = Math.Max(altLeadOut, alt);
                continue;
            }
            tracks.Add(new TocTrack(numbers[i], isData, (int)Math.Min(lba, int.MaxValue)));
            if (isData) altStarts.Add((int)Math.Min(alt, int.MaxValue));
        }

        if (tracks.Count == 0) return null;
        return new TocInfo(tracks, leadOut, altStarts.Count > 0 ? altStarts : null, altLeadOut);
    }

    /// <summary>
    /// TOC 描述符条数：优先信响应头 Length 字段（大端，字节数，含 lead-out 描述符）；
    /// 为 0 时退回 last-first+1。实际轨道数 = 轨道 + 1 个 lead-out 描述符。
    /// </summary>
    private static int EntryCount(byte[] buffer)
    {
        if (buffer.Length < 4) return 0;
        int tocLen = (buffer[0] << 8) | buffer[1];
        int byHeader = tocLen >= 8 ? tocLen / 8 : 0;
        int first = buffer[2];
        int last = buffer[3];
        int cap = (buffer.Length - 4) / 8;
        if (byHeader > 0) return Math.Min(byHeader, cap);
        if (first > 0 && last >= first && last - first + 1 <= 100)
        {
            // 有驱动把 lead-out 算进 LastTrack，有驱动不算——多扫一个描述符兜底
            return Math.Min(Math.Min(last - first + 2, 100), cap);
        }
        // 头信息全废但负载存在：扫描到 0 条目为止（由调用方在循环内 break）
        return Math.Min(100, cap);
    }

    /// <summary>CTL_CODE(IOCTL_SCSI_BASE=4, 0x0406, METHOD_BUFFERED, FILE_READ|WRITE)（附带旧值变体）。</summary>
    // ntddscsi.h：CTL_CODE(FILE_DEVICE_CONTROLLER, 0x401/0x402, METHOD_BUFFERED, FILE_READ|WRITE_ACCESS)
    internal const int IOCTL_SCSI_PASS_THROUGH = 0x0004D004;
    internal const int IOCTL_SCSI_PASS_THROUGH_DIRECT = 0x0004D008;

    public sealed record DiscTrack(int StartLba, int SizeLba, int NwaLba = 0, int TrackNumber = 0);

    /// <summary>
    /// 汇总轨道起点（SCSI READ TRACK INFORMATION ∪ TOC）。DVD-R 多会话时许多驱动器的
    /// TOC 只报最后一个会话的轨道，完整枚举必须逐轨道读 track information；
    /// 该命令同时给出每轨道大小（用于"已用"计算）。CD 专用场景保留 TOC 兜底。
    /// </summary>
    public static (IReadOnlyList<DiscTrack> Tracks, long LeadOutLba, TocInfo? Toc) GetDiscTracks(string driveLetter)
    {
        if (!PlatformHelper.IsWindows) return (Array.Empty<DiscTrack>(), 0, null);
        var merged = new Dictionary<long, DiscTrack>();
        TocInfo? toc = null;
        long leadOut = 0;

        var (scsi, scsiLeadOut) = EnumerateScsiTracks(driveLetter);
        if (scsiLeadOut > 0) leadOut = scsiLeadOut;
        if (scsi.Count > 0)
        {
            foreach (var t in scsi) merged[t.StartLba] = t;
            AppLogger.Info($"[Windows] SCSI 轨道枚举：{string.Join(',', scsi.Select(t => t.StartLba))}");
            AppLogger.Info($"[Windows] 轨道 {scsi.Count} 条，末轨 start={scsi[^1].StartLba} size={scsi[^1].SizeLba} nwa={scsi[^1].NwaLba}");
        }

        if (TryReadToc(driveLetter, out toc) && toc is not null)
        {
            if (leadOut == 0) leadOut = toc.LeadOutLba;
            // 直通成功时 TOC 只用于 lead-out 参考；TOC 轨道表在多会话 DVD-R 上不可信，不并入。
            if (scsi.Count == 0)
                foreach (var s in toc.DataTrackStarts)
                    if (!merged.ContainsKey(s)) merged[s] = new DiscTrack(s, 0);
        }

        var tracks = merged.Values.OrderBy(t => t.StartLba).ToList();
        if (tracks.Count == 0) return (tracks, leadOut, toc);
        if (leadOut < tracks[^1].StartLba) leadOut = tracks[^1].StartLba; // lead-out 不可靠时按最后轨道兜底
        return (tracks, leadOut, toc);
    }

    /// <summary>SCSI 直通 READ TRACK INFORMATION（CDB 0x52）逐轨道枚举。失败即止。</summary>
    private static (List<DiscTrack> Tracks, long LeadOut) EnumerateScsiTracks(string driveLetter)
    {
        var result = new List<DiscTrack>();
        long leadOutSeen = 0;
        try
        {
            // SCSI 直通要求句柄具备读写访问权（存储栈安全策略），只读句柄会被拒绝。
            using var fs = new FileStream(ToVolumeDevice(driveLetter), FileMode.Open,
                FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.None);
            const int passthroughBytes = 56, senseBytes = 32, dataBytes = 64;
            const int bufferedDataOffset = passthroughBytes + senseBytes; // 88
            var buffered = new byte[bufferedDataOffset + dataBytes];
            var directPacket = new byte[passthroughBytes + senseBytes];
            var directData = new byte[dataBytes];
            int prevStart = 0;

            for (int trackNumber = 1; trackNumber <= 100; trackNumber++)
            {
                // 变体 A：IOCTL_SCSI_PASS_THROUGH（METHOD_BUFFERED，数据内嵌同一缓冲）
                BuildPassthrough(buffered, trackNumber, dataBytes, bufferedDataOffset, isDirect: false, dataAddress: IntPtr.Zero);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool ok = DeviceIoControl(fs.SafeFileHandle, IOCTL_SCSI_PASS_THROUGH, buffered, buffered.Length,
                    buffered, buffered.Length, out int returnedA, IntPtr.Zero);
                int errA = ok ? 0 : Marshal.GetLastWin32Error();
                int errC = 0, returnedC = 0, scsiStatus = -1;

                int dataStart = bufferedDataOffset;
                byte[] data = buffered;
                if (ok) scsiStatus = buffered[2];
                if (!ok)
                {
                    // 变体 C：IOCTL_SCSI_PASS_THROUGH_DIRECT（数据在独立缓冲，DataBuffer 为指针；
                    // classpnp 校验指针必须落在用户输出缓冲范围内，因此用固定住的同族数组地址）。
                    var ghPacket = GCHandle.Alloc(directPacket, GCHandleType.Pinned);
                    var ghData = GCHandle.Alloc(directData, GCHandleType.Pinned);
                    try
                    {
                        IntPtr dataAddress = Marshal.UnsafeAddrOfPinnedArrayElement(directData, 0);
                        BuildPassthrough(directPacket, trackNumber, dataBytes, passthroughBytes, isDirect: true, dataAddress: dataAddress);
                        ok = DeviceIoControl(fs.SafeFileHandle, IOCTL_SCSI_PASS_THROUGH_DIRECT, directPacket, directPacket.Length,
                            directPacket, directPacket.Length, out returnedC, IntPtr.Zero);
                        errC = ok ? 0 : Marshal.GetLastWin32Error();
                        if (ok) { dataStart = 0; data = directData; scsiStatus = directPacket[2]; }
                    }
                    finally { ghPacket.Free(); ghData.Free(); }
                }
                sw.Stop();

                if (!ok)
                {
                    // 轨道越界（枚举自然结束）不告警；轨 1 就失败才告警（设备/驱动层问题）。
                    if (trackNumber == 1)
                        AppLogger.Warn($"[Windows] SCSI 直通失败（轨 1）：buffered 错误 {errA}，direct 错误 {errC}，退回 TOC 轨道");
                    break;
                }

                long start = Be32s(data[dataStart + 8], data[dataStart + 9],
                                   data[dataStart + 10], data[dataStart + 11]);
                // Track Size 在 bytes 20-23（bytes 24-27 是 Last Recorded Address，不是轨长）
                long size = Be32(data[dataStart + 20], data[dataStart + 21],
                                 data[dataStart + 22], data[dataStart + 23]);
                int trackNo = (int)Be32(data[dataStart + 28], data[dataStart + 29],
                                        data[dataStart + 30], data[dataStart + 31]);
                int nwa = 0;
                if (data[dataStart + 32] != 0)   // NWA Valid
                    nwa = (int)Be32(data[dataStart + 33], data[dataStart + 34],
                                    data[dataStart + 35], data[dataStart + 36]);
                int returned = ok && dataStart == 0 ? returnedC : returnedA;
                // 轨 1 / 异常轨打印诊断（start=0 是合法的：DVD-R 首轨从 LBA 0 开始）
                if (trackNumber == 1 || start < 0 || size <= 0)
                    AppLogger.Info($"[Windows] SPT 轨 {trackNumber}：start={start} size={size} dtl={returned} scsi={scsiStatus:X2} {sw.ElapsedMilliseconds}ms");

                if (start < 0) break;   // lead-in（负 LBA）→ 枚举结束
                if (size <= 0) break;   // 空轨/开放轨 → 后面不会有已录轨道
                if (prevStart > 0 && start <= prevStart) break; // 超出末轨后驱动器重复返回末轨信息 → 结束
                // lead-out（轨号 0xAA/0xFF）：记录其位置即末轨结束，不当作数据轨道
                if (trackNo == 0xAA || trackNo == 0xFF) { leadOutSeen = start; break; }
                result.Add(new DiscTrack((int)start, (int)size, nwa, trackNo));
                prevStart = (int)start;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] SCSI 轨道枚举失败（{driveLetter}）：{ex.Message}");
        }
        return (result, leadOutSeen);
    }

    /// <summary>SCSI 直通 READ(10)（CDB 0x28）读扇区。IMAPI 挂载态下卷句柄 FileStream 直读不可靠，
    /// 会话列表/导出改走这条路径（一次最多 64KB，超出分块循环）。</summary>
    public static byte[] ReadSectors(string driveLetter, int lba, int count)
    {
        if (!PlatformHelper.IsWindows || count <= 0) return Array.Empty<byte>();
        const int sectorSize = 2048;
        const int chunkBytes = 64 * 1024;
        var output = new byte[count * sectorSize];
        int done = 0;
        try
        {
            using var fs = new FileStream(ToVolumeDevice(driveLetter), FileMode.Open,
                FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.None);
            var buffered = new byte[passthroughStructBytes + senseBytesForPacket + chunkBytes];
            var directPacket = new byte[passthroughStructBytes + senseBytesForPacket];
            var directData = new byte[chunkBytes];

            while (done < count)
            {
                int sectors = Math.Min(count - done, chunkBytes / sectorSize);
                int bytes = sectors * sectorSize;
                int dataStart = passthroughStructBytes + senseBytesForPacket;

                BuildRead10(buffered, lba + done, sectors, bytes, dataStart, isDirect: false, IntPtr.Zero);
                bool ok = DeviceIoControl(fs.SafeFileHandle, IOCTL_SCSI_PASS_THROUGH,
                    buffered, buffered.Length, buffered, buffered.Length, out _, IntPtr.Zero);
                byte[] data = buffered;
                int dataOffset = dataStart;
                if (!ok)
                {
                    var ghPacket = GCHandle.Alloc(directPacket, GCHandleType.Pinned);
                    var ghData = GCHandle.Alloc(directData, GCHandleType.Pinned);
                    try
                    {
                        IntPtr addr = Marshal.UnsafeAddrOfPinnedArrayElement(directData, 0);
                        BuildRead10(directPacket, lba + done, sectors, bytes, passthroughStructBytes,
                            isDirect: true, dataAddress: addr);
                        ok = DeviceIoControl(fs.SafeFileHandle, IOCTL_SCSI_PASS_THROUGH_DIRECT,
                            directPacket, directPacket.Length, directPacket, directPacket.Length, out _, IntPtr.Zero);
                        if (ok) { data = directData; dataOffset = 0; }
                    }
                    finally { ghPacket.Free(); ghData.Free(); }
                }
                // SCSI 状态非 0（读越界/介质错误）或 ioctl 失败：返回已读部分。
                if (!ok || data[2] != 0) break;
                Array.Copy(data, dataOffset, output, done * sectorSize, bytes);
                done += sectors;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] SCSI 读扇区失败（{driveLetter} lba={lba} count={count}）：{ex.Message}");
        }
        if (done == 0) return Array.Empty<byte>();
        if (done < count) Array.Resize(ref output, done * sectorSize);
        return output;
    }

    /// <summary>
    /// 原生写盘：RESERVE TRACK → WRITE(10) → CLOSE SESSION，新会话只含本次内容
    /// （IMAPI 做不到，它只能导入旧会话合并）。与 growisofs 同一套 SCSI 命令。
    /// </summary>
    public static bool WriteImage(string driveLetter, string isoPath, Action<long, long>? progress,
        CancellationToken ct = default, Action<string>? log = null, bool sequential = true)
    {
        if (!PlatformHelper.IsWindows) return false;
        const int sectorSize = 2048;
        var info = new FileInfo(isoPath);
        if (!info.Exists || info.Length == 0)
        {
            log?.Invoke("[原生写入] ISO 文件为空，放弃");
            return false;
        }
        int totalSectors = (int)((info.Length + sectorSize - 1) / sectorSize);
        try
        {
            using var fs = new FileStream(ToVolumeDevice(driveLetter), FileMode.Open,
                FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.None);

            int lastSession = 0;
            for (int n = 1; n <= 200; n++)
            {
                if (!ReadTrackInfo(fs, n, out _, out _)) break;
                lastSession = n;
            }

            if (!sequential)
            {
                // 可重写介质（DVD+RW 等）：先整盘擦除，再从 LBA 0 覆写，单会话、不 RESERVE。
                int nwa0 = 0;
                log?.Invoke($"[原生写入] 可重写介质覆写模式：从 LBA 0 写入 {totalSectors} 扇区");
                return WriteSectors(fs, isoPath, nwa0, totalSectors, progress, ct, log);
            }

            int session = lastSession + 1;
            log?.Invoke($"[原生写入] 现有会话 {lastSession} 个，准备写入第 {session} 会话（{totalSectors} 扇区）");

            if (!ReserveTrack(fs, session, totalSectors, out string reserveError))
            {
                log?.Invoke($"[原生写入] RESERVE TRACK 失败：{reserveError}");
                return false;
            }
            if (!ReadTrackInfo(fs, session, out int nwa, out string infoError))
            {
                log?.Invoke($"[原生写入] 读新会话 NWA 失败：{infoError}");
                return false;
            }
            if (nwa <= 0 && lastSession > 0) nwa = -1;
            if (nwa < 0)
            {
                log?.Invoke("[原生写入] 新会话起始地址无效");
                return false;
            }
            log?.Invoke($"[原生写入] 第 {session} 会话从 LBA {nwa} 开始");

            if (!WriteSectors(fs, isoPath, nwa, totalSectors, progress, ct, log)) return false;

            if (!CloseSession(fs, out string closeError))
            {
                log?.Invoke($"[原生写入] CLOSE SESSION 失败：{closeError}");
                return false;
            }
            log?.Invoke($"[原生写入] 第 {session} 会话已写入并关闭（{totalSectors} 扇区）");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[原生写入] 异常：{ex.Message}");
            return false;
        }
    }

    private static bool WriteSectors(FileStream fs, string isoPath, int startLba, int totalSectors,
        Action<long, long>? progress, CancellationToken ct, Action<string>? log)
    {
        const int sectorSize = 2048;
        const int chunkSectors = 32;
        var packet = new byte[passthroughStructBytes + senseBytesForPacket + 64 * 1024];
        var buffer = new byte[64 * 1024];
        int done = 0;
        using var source = File.OpenRead(isoPath);
        while (done < totalSectors)
        {
            ct.ThrowIfCancellationRequested();
            int sectors = Math.Min(chunkSectors, totalSectors - done);
            int bytes = sectors * sectorSize;
            Array.Clear(buffer, 0, buffer.Length);
            int read = 0;
            while (read < bytes)
            {
                int n = source.Read(buffer, read, bytes - read);
                if (n <= 0) break;
                read += n;
            }

            BuildWrite10(packet, startLba + done, sectors, bytes);
            if (!ExecPacket(fs, packet, buffer, bytes, out string error))
            {
                log?.Invoke($"[原生写入] WRITE(10) 失败（LBA {startLba + done}）：{error}");
                return false;
            }
            done += sectors;
            progress?.Invoke(done, totalSectors);
        }
        return true;
    }

    private static bool ReadTrackInfo(FileStream fs, int sessionNumber, out int nextWritable, out string error)
    {
        nextWritable = 0;
        var packet = new byte[passthroughStructBytes + senseBytesForPacket + 128];
        var data = new byte[128];
        int dataStart = passthroughStructBytes + senseBytesForPacket;
        BuildTrackInfo(packet, sessionNumber, data.Length);
        if (!ExecPacket(fs, packet, data, data.Length, out error)) return false;
        int blocks = (data[0] << 8) | data[1];
        if (blocks <= 0)
        {
            error = "轨道信息为空";
            return false;
        }
        int nwa = (int)Be32(data[33], data[34], data[35], data[36]);
        if (nwa == 0) nwa = (int)Be32(data[8], data[9], data[10], data[11]);
        nextWritable = nwa;
        return true;
    }

    private static bool ReserveTrack(FileStream fs, int sessionNumber, int blocks, out string error)
    {
        var packet = new byte[passthroughStructBytes + senseBytesForPacket];
        BuildReserveTrack(packet, sessionNumber, blocks);
        return ExecPacket(fs, packet, null, 0, out error);
    }

    private static bool CloseSession(FileStream fs, out string error)
    {
        var packet = new byte[passthroughStructBytes + senseBytesForPacket];
        BuildCloseSession(packet);
        return ExecPacket(fs, packet, null, 0, out error, timeoutSec: 120);
    }

    /// <summary>发送直通包；buffered 失败自动退 direct。失败时 error 带 SCSI 状态与 sense。</summary>
    private static bool ExecPacket(FileStream fs, byte[] packet, byte[]? data, int dataBytes,
        out string error, int timeoutSec = 30)
    {
        error = string.Empty;
        WriteInt32(packet, 12, dataBytes);
        WriteInt32(packet, 16, timeoutSec);
        bool ok = DeviceIoControl(fs.SafeFileHandle, IOCTL_SCSI_PASS_THROUGH,
            packet, packet.Length, packet, packet.Length, out _, IntPtr.Zero);
        if (!ok && data is not null)
        {
            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                IntPtr addr = Marshal.UnsafeAddrOfPinnedArrayElement(data, 0);
                WriteInt64(packet, 24, addr.ToInt64());
                ok = DeviceIoControl(fs.SafeFileHandle, IOCTL_SCSI_PASS_THROUGH_DIRECT,
                    packet, packet.Length, packet, packet.Length, out _, IntPtr.Zero);
            }
            finally
            {
                pin.Free();
            }
        }
        if (!ok)
        {
            error = $"ioctl 失败（{Marshal.GetLastWin32Error()}）";
            return false;
        }
        byte status = packet[2];
        int senseAt = passthroughStructBytes;
        byte key = (byte)(packet[senseAt + 2] & 0x0F);
        byte asc = packet[senseAt + 12];
        byte ascq = packet[senseAt + 13];
        if (status != 0 || key != 0)
        {
            error = $"SCSI 状态 0x{status:X2} sense {key:X2}/{asc:X2}/{ascq:X2}";
            return false;
        }
        return true;
    }

    internal static void BuildTrackInfo(byte[] b, int sessionNumber, int dataBytes)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;
        b[7] = senseBytesForPacket;
        b[8] = 1;
        WriteInt32(b, 32, passthroughStructBytes);
        WriteInt64(b, 24, passthroughStructBytes + senseBytesForPacket);
        b[36] = 0x52;
        b[37] = 0x02;
        b[41] = (byte)sessionNumber;
        b[43] = (byte)(dataBytes >> 8);
        b[44] = (byte)dataBytes;
    }

    internal static void BuildReserveTrack(byte[] b, int sessionNumber, int blocks)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;
        b[7] = senseBytesForPacket;
        WriteInt32(b, 32, passthroughStructBytes);
        b[36] = 0x53;
        b[38] = (byte)sessionNumber;
        b[41] = (byte)(blocks >> 24);
        b[42] = (byte)(blocks >> 16);
        b[43] = (byte)(blocks >> 8);
        b[44] = (byte)blocks;
    }

    internal static void BuildCloseSession(byte[] b)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;
        b[7] = senseBytesForPacket;
        WriteInt32(b, 32, passthroughStructBytes);
        b[36] = 0x5B;
        b[38] = 0x01;
        b[41] = 0xFF;
    }

    internal static void BuildWrite10(byte[] b, int lba, int sectors, int dataBytes)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;
        b[7] = senseBytesForPacket;
        WriteInt32(b, 32, passthroughStructBytes);
        WriteInt64(b, 24, passthroughStructBytes + senseBytesForPacket);
        b[36] = 0x2A;
        b[38] = (byte)(lba >> 24); b[39] = (byte)(lba >> 16);
        b[40] = (byte)(lba >> 8); b[41] = (byte)lba;
        b[43] = (byte)(sectors >> 8); b[44] = (byte)sectors;
    }

    /// <summary>手工构造 READ(10) 直通包（结构与 READ TRACK INFORMATION 包一致，只换 CDB）。</summary>
    internal static void BuildRead10(byte[] buffer, int lba, int sectors, int dataBytes,
        int dataBufferPosition, bool isDirect, IntPtr dataAddress)
    {
        Array.Clear(buffer, 0, passthroughStructBytes);
        buffer[0] = passthroughStructBytes;                 // Length = 56
        buffer[6] = 10;                                     // CdbLength
        buffer[7] = senseBytesForPacket;                    // SenseInfoLength
        buffer[8] = 1;                                      // DataIn = SCSI_IOCTL_DATA_IN
        WriteInt32(buffer, 12, dataBytes);                  // DataTransferLength
        WriteInt32(buffer, 16, 30);                         // TimeOutValue（秒）
        if (isDirect) WriteInt64(buffer, 24, dataAddress.ToInt64());
        else WriteInt64(buffer, 24, dataBufferPosition);
        WriteInt32(buffer, 32, passthroughStructBytes);     // SenseInfoOffset
        // CDB（offset 36）：READ(10)，LBA BE32（bytes2-5），传输扇区数 BE16（bytes7-8）
        buffer[36] = 0x28;
        buffer[38] = (byte)(lba >> 24); buffer[39] = (byte)(lba >> 16);
        buffer[40] = (byte)(lba >> 8);  buffer[41] = (byte)lba;
        buffer[43] = (byte)(sectors >> 8); buffer[44] = (byte)sectors;
    }

    /// <summary>手工构造 SCSI_PASS_THROUGH(_DIRECT) 包（x64 布局：Length2+7×u8+pad3+DTL4+Timeout4+pad4+Ptr8+Sense4+Cdb16=56）。</summary>
    internal static void BuildPassthrough(byte[] buffer, int trackNumber, int dataBytes,
        int dataBufferPosition, bool isDirect, IntPtr dataAddress)
    {
        Array.Clear(buffer, 0, passthroughStructBytes);
        buffer[0] = passthroughStructBytes;                 // Length = 56
        buffer[6] = 10;                                     // CdbLength
        buffer[7] = senseBytesForPacket;                    // SenseInfoLength
        buffer[8] = 1;                                      // DataIn = SCSI_IOCTL_DATA_IN
        WriteInt32(buffer, 12, dataBytes);                  // DataTransferLength
        WriteInt32(buffer, 16, 10);                         // TimeOutValue（秒）
        if (isDirect) WriteInt64(buffer, 24, dataAddress.ToInt64()); // DataBuffer 指针
        else WriteInt64(buffer, 24, dataBufferPosition);              // DataBufferOffset
        WriteInt32(buffer, 32, passthroughStructBytes);     // SenseInfoOffset
        // CDB（offset 36）：READ TRACK INFORMATION(10)，地址类型 10b（轨号），bytes2-5=轨号 BE32
        buffer[36] = 0x52;
        buffer[37] = 0x02;
        buffer[41] = (byte)trackNumber;                     // 轨号 BE32 的最低字节（CDB byte 5）
        buffer[43] = (byte)(dataBytes >> 8);                // Allocation Length（CDB bytes 7-8）
        buffer[44] = (byte)dataBytes;
    }

    internal const int passthroughStructBytes = 56;
    internal const int senseBytesForPacket = 32;
    // 供测试断言的 IOCTL 常量别名
    internal const int IoctlScsiPassThrough = IOCTL_SCSI_PASS_THROUGH;
    internal const int IoctlScsiPassThroughDirect = IOCTL_SCSI_PASS_THROUGH_DIRECT;

    private static void WriteInt32(byte[] b, int off, int v)
    {
        b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
    }

    private static void WriteInt64(byte[] b, int off, long v)
    {
        for (int i = 0; i < 8; i++) b[off + i] = (byte)(v >> (8 * i));
    }

    private static long Be32(byte b0, byte b1, byte b2, byte b3) =>
        ((long)b0 << 24) | (b1 << 16) | (b2 << 8) | b3;

    /// <summary>有符号 32 位大端（track start 可为负 = lead-in 区）。</summary>
    private static long Be32s(byte b0, byte b1, byte b2, byte b3) =>
        (long)(sbyte)b0 << 24 | b1 << 16 | b2 << 8 | b3;

    /// <summary>MSF → LBA（CD-ROM 逻辑扇区 = ((M×60)+S)×75 + F − 150）。</summary>
    internal static int MsfToLba(byte minutes, byte seconds, byte frames) =>
        (minutes * 60 + seconds) * 75 + frames - 150;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, int ioControlCode,
        byte[]? inBuffer, int inBufferSize, byte[] outBuffer, int outBufferSize,
        out int bytesReturned, IntPtr overlapped);
}
