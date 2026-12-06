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
    /// 盘符 → 整盘设备路径（\\.\CdRomN，等价 mac 的 /dev/diskN）。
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
                    return @"\\.\CdRom" + sdn.DeviceNumber;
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

    /// <summary>READ TRACK INFORMATION 返回的轨道描述符（前 32 字节有效部分）。</summary>
    internal sealed record TrackInformation(
        int TrackNumber, int SessionNumber, bool Blank, bool NwaValid, bool LraValid,
        int StartLba, int NwaLba, int TrackSizeLba, int FixedPacketSize, int LastRecordedLba);

    /// <summary>
    /// 解析 READ TRACK INFORMATION 描述符。布局依据 Linux include/uapi/linux/cdrom.h 的
    /// struct track_information（0-1 长度 BE16；2/3 轨号/会话号；5 TrackMode；6 DataMode 低4位 +
    /// FP(bit4)/Packet(bit5)/Blank(bit6 0x40)/RT(bit7)；7 NWA_V(bit0 0x01)/LRA_V(bit1)；
    /// 8-11 TrackStart（可负=lead-in）；12-15 NWA；16-19 FreeBlocks；20-23 FixedPacketSize；
    /// 24-27 TrackSize；28-31 LastRecordedAddress），并与 dvd+rw-tools transport.hxx
    /// （track[6]&amp;0x10=FP、memcpy(track+20)=FixedPacketSize）及真机 DVD-R 数据交叉核对。
    /// 注意 20-23 是 FixedPacketSize、24-27 才是 TrackSize（2.6.14 曾读反，把包大小 16 当成轨长）。
    /// 长度字段（前 2 字节 BE16）&lt;=0 视为无效响应。
    /// </summary>
    internal static bool TryParseTrackInformation(byte[] data, int dataStart, out TrackInformation info)
    {
        info = new TrackInformation(0, 0, false, false, false, 0, 0, 0, 0, 0);
        if (dataStart < 0 || dataStart + 32 > data.Length) return false;
        int length = (data[dataStart] << 8) | data[dataStart + 1];
        if (length <= 0) return false;
        // 轨号/会话号按内核 struct track_information 字面布局取单字节（byte2=track_lsb、
        // byte3=session_lsb）；仅用于 lead-out（0xAA/0xFF）检测与展示，不参与写路径。
        int trackNumber = data[dataStart + 2];
        int sessionNumber = data[dataStart + 3];
        bool blank = (data[dataStart + 6] & 0x40) != 0;
        bool nwaValid = (data[dataStart + 7] & 0x01) != 0;
        bool lraValid = (data[dataStart + 7] & 0x02) != 0;
        int start = (int)Be32s(data[dataStart + 8], data[dataStart + 9],
                               data[dataStart + 10], data[dataStart + 11]);
        int nwa = (int)Be32(data[dataStart + 12], data[dataStart + 13],
                            data[dataStart + 14], data[dataStart + 15]);
        int fixedPacket = (int)Be32(data[dataStart + 20], data[dataStart + 21],
                                    data[dataStart + 22], data[dataStart + 23]);
        int trackSize = (int)Be32(data[dataStart + 24], data[dataStart + 25],
                                  data[dataStart + 26], data[dataStart + 27]);
        int lastRecorded = (int)Be32(data[dataStart + 28], data[dataStart + 29],
                                     data[dataStart + 30], data[dataStart + 31]);
        info = new TrackInformation(trackNumber, sessionNumber, blank, nwaValid, lraValid,
            start, nwa, trackSize, fixedPacket, lastRecorded);
        return true;
    }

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

        var (scsi, scsiLeadOut, unformattedPlaceholder) = EnumerateScsiTracks(driveLetter);
        if (scsiLeadOut > 0) leadOut = scsiLeadOut;
        if (scsi.Count > 0)
        {
            foreach (var t in scsi) merged[t.StartLba] = t;
            AppLogger.Info($"[Windows] SCSI 轨道枚举：{string.Join(',', scsi.Select(t => t.StartLba))}");
            AppLogger.Info($"[Windows] 轨道 {scsi.Count} 条，末轨 start={scsi[^1].StartLba} size={scsi[^1].SizeLba} nwa={scsi[^1].NwaLba}");
        }
        if (unformattedPlaceholder)
            AppLogger.Info("[Windows] 唯一见到的轨道是未格式化占位轨，按「无会话」处理");

        if (TryReadToc(driveLetter, out toc) && toc is not null)
        {
            if (leadOut == 0) leadOut = toc.LeadOutLba;
            // 直通成功时 TOC 只用于 lead-out 参考；TOC 轨道表在多会话 DVD-R 上不可信，不并入。
            // 未格式化介质更不能回填：那会把占位轨（或 LBA 0）包装成「会话」，触发对空白处的读取。
            if (scsi.Count == 0 && !unformattedPlaceholder)
                foreach (var s in toc.DataTrackStarts)
                    if (!merged.ContainsKey(s)) merged[s] = new DiscTrack(s, 0);
        }

        var tracks = merged.Values.OrderBy(t => t.StartLba).ToList();
        if (tracks.Count == 0) return (tracks, leadOut, toc);
        if (leadOut < tracks[^1].StartLba) leadOut = tracks[^1].StartLba; // lead-out 不可靠时按最后轨道兜底
        return (tracks, leadOut, toc);
    }

    /// <summary>SCSI 直通 READ TRACK INFORMATION（CDB 0x52）逐轨道枚举。失败即止。
    /// 第三个返回值 unformattedPlaceholder=true 表示唯一见到的轨道是未格式化介质的占位轨
    /// （2.6.24：DVD+RW 未格式化时首轨 start=0xFD0000、size=0、NWA_V=0），调用方不得再用 TOC 回填伪轨。</summary>
    private static (List<DiscTrack> Tracks, long LeadOut, bool UnformattedPlaceholder) EnumerateScsiTracks(string driveLetter)
    {
        var result = new List<DiscTrack>();
        long leadOutSeen = 0;
        bool placeholderSeen = false;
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

                if (!TryParseTrackInformation(data, dataStart, out var ti))
                    break;   // 无效描述符（length=0 等）→ 枚举结束

                int returned = ok && dataStart == 0 ? returnedC : returnedA;
                // 轨 1 / 异常轨打印诊断（start=0 是合法的：DVD-R 首轨从 LBA 0 开始）
                if (trackNumber == 1 || ti.StartLba < 0 || ti.Blank)
                    AppLogger.Info($"[Windows] SPT 轨 {trackNumber}（描述符轨号 {ti.TrackNumber} 会话 {ti.SessionNumber}）：start={ti.StartLba} size={ti.TrackSizeLba} fps={ti.FixedPacketSize} blank={(ti.Blank ? 1 : 0)} nwa_v={(ti.NwaValid ? 1 : 0)} dtl={returned} scsi={scsiStatus:X2} {sw.ElapsedMilliseconds}ms");

                if (ti.StartLba < 0) break;   // lead-in（负 LBA）→ 枚举结束

                // 未格式化可擦写介质的占位轨（首轨 start=0xFD0000、size=0、NWA_V=0）不是会话：
                // 计它会得出「sessions=1」，随后去读一个不存在的会话（2.6.23 真机日志）。
                if (IsUnformattedPlaceholder(ti.StartLba, ti.TrackSizeLba, ti.NwaValid))
                {
                    placeholderSeen = true;
                    break;
                }
                // 占位空轨（下一轨 = 尚未写入的会话区）：不算已录轨道，其起点即真实
                // 容量消耗边界（已录数据与下一会话起点之间的 run-out/引导区已不可用）。
                if (ti.Blank)
                {
                    leadOutSeen = Math.Max(leadOutSeen, ti.StartLba);
                    break;
                }
                if (prevStart > 0 && ti.StartLba <= prevStart) break; // 超出末轨后驱动器重复返回末轨信息 → 结束
                // lead-out（轨号 0xAA/0xFF）：记录其位置即末轨结束，不当作数据轨道
                if (ti.TrackNumber == 0xAA || ti.TrackNumber == 0xFF)
                {
                    leadOutSeen = Math.Max(leadOutSeen, ti.StartLba);
                    break;
                }
                result.Add(new DiscTrack(ti.StartLba, ti.TrackSizeLba,
                    ti.NwaValid ? ti.NwaLba : 0, ti.TrackNumber));
                prevStart = ti.StartLba;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] SCSI 轨道枚举失败（{driveLetter}）：{ex.Message}");
        }
        return (result, leadOutSeen, placeholderSeen);
    }

    /// <summary>未格式化可擦写介质的占位轨判据：READ TRACK INFORMATION 报 size=0、NWA 无效、
    /// 且轨道不在 LBA 0（未格式化 DVD+RW 的首轨 start=0xFD0000）。这类轨道不代表已写会话。</summary>
    internal static bool IsUnformattedPlaceholder(int startLba, int sizeLba, bool nwaValid)
        => sizeLba == 0 && !nwaValid && startLba != 0;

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

            // 已固定会话数（RESERVE TRACK 以轨号为目标，DVD-R 每会话一轨）。只数
            // blank=0 且 nwa_v=0 的轨：未完成轨（blank=0、nwa_v=1）是"写入后未固定"的
            // 滞留轨，不是已固定会话——把它数进去会让写前滞留检测读错轨号、绕过自愈。
            // 占位空轨（blank=1）与滞留轨都意味着后面不会再有已固定轨道，直接断开。
            // 同时记下最后一轨的描述符轨号（Close Track 要用真实轨号，2.6.19）。
            (int Session, int TrackNo) CountRecorded()
            {
                int last = 0, trackNo = 0;
                for (int n = 1; n <= 200; n++)
                {
                    if (!ReadTrackInfo(fs, n, out var ti, out _)) break;
                    if (ti.Blank || ti.NwaValid) break;   // 占位空轨 / 未完成滞留轨
                    last = n;
                    if (ti.TrackNumber > 0) trackNo = ti.TrackNumber;
                }
                return (last, trackNo);
            }

            var (lastSession, lastSessionTrack) = CountRecorded();

            if (!sequential)
            {
                // 可重写介质（DVD+RW 等）：从 LBA 0 覆写，单会话、不 RESERVE。
                // 2.6.22：覆写后必须固定（growisofs plus_rw_finalize 口径）——
                // SYNCHRONIZE CACHE → STOP DE-ICING（0x5B/0）→ CLOSE SESSION（0x5B/2）。
                // 2.6.21 及之前写完直接返回：数据在盘上但 lead-out/会话未固定，UDF 不完整。
                int nwa0 = 0;
                log?.Invoke($"[原生写入] 可重写介质覆写模式：从 LBA 0 写入 {totalSectors} 扇区");
                if (!WriteSectors(fs, isoPath, nwa0, totalSectors, progress, ct, log))
                    return false;
                if (!SyncCache(fs, out string syncError))
                    log?.Invoke($"[原生写入] SYNC CACHE 提示（继续固定）：{syncError}");
                StopDeIcing(fs, log);
                for (int closeNo = 1; closeNo <= 3; closeNo++)
                {
                    if (CloseSession(fs, log, out string closeError))
                    {
                        log?.Invoke($"[原生写入] 可重写介质已写入并关闭（{totalSectors} 扇区）");
                        return true;
                    }
                    if (closeNo == 1 && VerifyWrittenTrack(fs, nwa0))
                    {
                        log?.Invoke("[原生写入] CLOSE SESSION 等待超时，但复查确认可重写介质已固定");
                        log?.Invoke($"[原生写入] 可重写介质已写入并关闭（{totalSectors} 扇区）");
                        return true;
                    }
                    log?.Invoke($"[原生写入] CLOSE SESSION 失败：{closeError}");
                }
                return false;
            }

            int session = lastSession + 1;
            log?.Invoke($"[原生写入] 现有会话 {lastSession} 个，准备写入第 {session} 会话（{totalSectors} 扇区）");

            // 写前滞留检测（2.6.19）：下一轨非 blank 但 NWA_V=1 = 上一会话写入后未固定，
            // 数据滞留在未完成轨（2.6.18 真机 05/72/03 的现场；健康占位轨恒 blank=1）。
            // 此时直接写入会把新会话数据续进同一条未完成轨，ISO 结构损坏 —— 先补固定
            // （SYNC CACHE → CLOSE TRACK → CLOSE SESSION），成功则重数会话改写新会话；
            // 失败则放弃本次写入，绝不往滞留轨里续写。
            if (ReadTrackInfo(fs, session, out var stranded, out _)
                && !stranded.Blank && stranded.NwaValid)
            {
                int strandedNo = stranded.TrackNumber > 0 ? stranded.TrackNumber : session;
                log?.Invoke($"[原生写入] 检测到未固定的上一会话（轨 {strandedNo} 含滞留数据），先补固定");
                if (!SyncCache(fs, out string syncErr))
                    log?.Invoke($"[原生写入] SYNC CACHE 提示（忽略）：{syncErr}");
                bool trackClosed = CloseTrack(fs, strandedNo, log, out _);
                bool sessionClosed = false;
                for (int closeNo = 1; closeNo <= 3 && !sessionClosed; closeNo++)
                    sessionClosed = CloseSession(fs, log, out _);
                if (trackClosed || sessionClosed)
                {
                    (lastSession, lastSessionTrack) = CountRecorded();
                    session = lastSession + 1;
                    log?.Invoke($"[原生写入] 补固定完成，现有会话 {lastSession} 个，改写第 {session} 会话");
                }
                else
                {
                    log?.Invoke("[原生写入] 补固定失败：为避免把数据续进未完成轨，本次放弃写入");
                    return false;
                }
            }
            // 包边界补齐：DVD-R 增量按固定包写（增量包 16 扇区=32KB，预留块数会被驱动器按
            // 包边界取整）。RESERVE 58 块 → 驱动器实际保留 64 块，只写 58 会让最后一个包残缺
            // —— 驱动器随即以 05/72/04 EMPTY OR PARTIALLY WRITTEN RESERVED TRACK 拒绝 CLOSE
            // SESSION、05/72/05 拒绝新预留，盘片双重卡死（2.6.16 真机实测）。把写入补齐到包
            // 边界后轨道完整，固定才能成功；补齐块是 0 填充且位于 ISO 终止符之后，不影响解析。
            int totalPadded = ((totalSectors + 15) / 16) * 16;   // 先按 16 预补齐，读到描述符后按实际 FPS 修正

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                if (attempt > 1)
                {
                    // 自愈：旧版本（≤2.6.16）只闭轨不闭会话、或保留轨未写满，盘片会卡在
                    // 「会话 OPEN / 保留轨残缺」态 —— 驱动器以 05/72/05 拒预留、05/72/04 拒固定。
                    // 补发 Close Track（补齐上一轨）+ Close Session（固定上一会话）收尾；
                    // 对正常盘两条命令都会报错，忽略即可。这也同时救回被旧版本卡住的盘。
                    log?.Invoke("[原生写入] 尝试修复旧会话（Close Track + Close Session）");
                    if (!SyncCache(fs, out string healSyncError))
                        log?.Invoke($"[原生写入] SYNC CACHE 提示（忽略）：{healSyncError}");
                    int healTrackNo = lastSessionTrack > 0 ? lastSessionTrack : lastSession;
                    if (CloseTrack(fs, healTrackNo, log, out string healTrackError))
                        log?.Invoke($"[原生写入] 旧轨 {healTrackNo} 已补闭");
                    if (CloseSession(fs, log, out string healSessionError))
                        log?.Invoke("[原生写入] 旧会话已补充固定");
                }

                // 读下一轨（占位空轨）拿 NWA。占位轨必须可写（blank=1 或 NWA_V=1）：
                // 旧版本可能遗留"已闭的空会话轨"（blank=0 且 size=0，不可写）—— 那就预留新轨，
                // 预留出的轨编号 = 最后已存在轨 +1，未必等于 session（空会话占号），小范围探测。
                TrackInformation nextTrack;
                if (ReadTrackInfo(fs, session, out nextTrack, out string infoError)
                    && (nextTrack.Blank || nextTrack.NwaValid))
                {
                    // 占位轨直写，无需 RESERVE
                }
                else
                {
                    if (!ReserveTrack(fs, totalPadded, out string reserveError))
                    {
                        log?.Invoke($"[原生写入] RESERVE TRACK 失败：{reserveError}");
                        continue;   // attempt 2：先自愈再重试
                    }
                    bool found = false;
                    for (int probeNo = session; probeNo <= session + 2 && !found; probeNo++)
                    {
                        if (ReadTrackInfo(fs, probeNo, out nextTrack, out infoError)
                            && (nextTrack.Blank || nextTrack.NwaValid))
                            found = true;
                    }
                    if (!found)
                    {
                        // 预留成功但读不到可写描述符（怪态）：闭轨+固定清理，避免盘片卡在空保留轨态。
                        log?.Invoke($"[原生写入] 预留后读新轨信息失败：{infoError}，尝试清理预留轨");
                        CloseTrack(fs, session, log, out _);
                        CloseSession(fs, log, out _);
                        return false;
                    }
                }

                int fps = nextTrack.FixedPacketSize > 0 ? nextTrack.FixedPacketSize : 16;
                totalPadded = ((totalSectors + fps - 1) / fps) * fps;
                // NWA_V 有效用 NWA；占位空轨退回其起点（起点即可写位置，真机 DVD-R 实测一致）。
                int nwa = nextTrack.NwaValid ? nextTrack.NwaLba : nextTrack.StartLba;
                if (nwa < 0 || (lastSession > 0 && nwa <= 0))
                {
                    log?.Invoke("[原生写入] 新会话起始地址无效");
                    continue;   // attempt 2：自愈后重试
                }
                string padNote = totalPadded > totalSectors ? $"，补齐到 {totalPadded}" : "";
                log?.Invoke($"[原生写入] 第 {session} 会话从 LBA {nwa} 开始{padNote}");

                if (!WriteSectors(fs, isoPath, nwa, totalPadded, progress, ct, log)) return false;

                // flush_cache（growisofs minus_r_finalize 第一步）：把驱动器缓冲落盘再闭轨。
                // 2.6.18 真机缺这步：CLOSE SESSION 报 05/72/03 INCOMPLETE TRACK IN SESSION，
                // 且 CLOSE TRACK 返回 GOOD 但轨道未真正完成 —— 阻塞式 SYNC CACHE 后再固定。
                if (!SyncCache(fs, out string syncError))
                    log?.Invoke($"[原生写入] SYNC CACHE 提示（继续固定）：{syncError}");

                // 闭轨补齐最后一个包并完成轨道（保留轨已写满时驱动器可能报"已完整"，忽略）。
                // 轨号用描述符真实轨号（DVD-R 通常= 会话号，但不假设；growisofs 用 next_track）。
                int closeTrackNo = nextTrack.TrackNumber > 0 ? nextTrack.TrackNumber : session;
                if (!CloseTrack(fs, closeTrackNo, log, out string trackError))
                    log?.Invoke($"[原生写入] CLOSE TRACK 提示（忽略）：{trackError}");
                // 逐个固定所有待固定会话：一次 CLOSE SESSION 只固定"当前"会话；若盘上有旧版本
                // 遗留的 OPEN 会话（如 ≤2.6.17 的残轨盘），本次数据会话可能要第二次才轮到 ——
                // 只关一次会让新会话停留在驱动器内存态，弹盘后盘上 TOC 没有它，数据"隐身"
                //（2.6.17 真机实测：写入+SHA 校验全部成功，弹盘重插后会话消失）。
                // 循环固定直到驱动器报"无可固定会话"（首关失败才是真失败）。
                bool anyClosed = false;
                for (int closeNo = 1; closeNo <= 3; closeNo++)
                {
                    if (!CloseSession(fs, log, out string closeError))
                    {
                        if (anyClosed)
                            log?.Invoke($"[原生写入] 已无可固定会话，固定完毕（第 {closeNo - 1} 次 CLOSE SESSION）");
                        else
                        {
                            // 2.6.20：驱动器后台收尾可能超过 TUR 窗口（2.6.19 真机旧盘约 6 分钟，
                            // close 超时但盘上会话其实已完整）。先复查「新会话已固定」再判失败 ——
                            // 误判失败会触发 IMAPI 回退合并，反而破坏盘上数据。
                            if (VerifyWrittenTrack(fs, nwa))
                            {
                                log?.Invoke("[原生写入] CLOSE SESSION 等待超时，但复查确认新会话已落盘并固定");
                                log?.Invoke($"[原生写入] 第 {session} 会话已写入并关闭（{totalSectors} 扇区{padNote}）");
                                return true;
                            }
                            log?.Invoke($"[原生写入] CLOSE SESSION 失败：{closeError}（下次追加会自动补固定）");
                            return false;
                        }
                        break;
                    }
                    anyClosed = true;
                    log?.Invoke($"[原生写入] 会话固定完成（第 {closeNo} 次 CLOSE SESSION）");
                }
                log?.Invoke($"[原生写入] 第 {session} 会话已写入并关闭（{totalSectors} 扇区{padNote}）");
                return true;
            }
            return false;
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

    /// <summary>关闭超时后的复查（2.6.20）：以「StartLba==nwa 且 blank=0、NWA_V=0（轨已固定，
    /// 不再有可写 NWA）」的轨道作为新会话已落盘并固定的判据。驱动器后台收尾期间探测会失败，
    /// 轮询 60s（2s×30）等待其完成。</summary>
    private static bool VerifyWrittenTrack(FileStream fs, int startLba)
    {
        for (int attempt = 1; attempt <= 150; attempt++)
        {
            for (int n = 1; n <= 200; n++)
            {
                if (!ReadTrackInfo(fs, n, out TrackInformation ti, out _)) break;
                if (ti.Blank) break;
                if (ti.StartLba == startLba && !ti.NwaValid)
                    return true;
            }
            Thread.Sleep(2000);
        }
        return false;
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

    /// <summary>
    /// 原地擦除可擦写介质（MMC BLANK 0xA1，blocking）：quick=true 走快速擦除。
    /// 不弹盘、不依赖 format.com；失败时调用方回退 IMAPI 擦除。
    /// </summary>
    public static bool BlankDisc(string driveLetter, bool quick, Action<string>? log = null)
    {
        if (!PlatformHelper.IsWindows) return false;
        try
        {
            using var fs = new FileStream(ToVolumeDevice(driveLetter), FileMode.Open,
                FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.None);
            var packet = new byte[passthroughStructBytes + senseBytesForPacket];
            BuildBlank(packet, quick);
            if (!ExecPacket(fs, packet, null, 0, out string error))
            {
                log?.Invoke($"[原生写入] 原地擦除（BLANK）失败：{error}");
                return false;
            }
            log?.Invoke(quick ? "[原生写入] 原地快速擦除完成（光盘未弹出）" : "[原生写入] 原地完整擦除完成");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[原生写入] 原地擦除异常：{ex.Message}");
            return false;
        }
    }

    internal static void BuildBlank(byte[] b, bool quick)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;   // Length = 56
        b[6] = 6;                        // CDB 长度 6（BLANK）
        b[7] = senseBytesForPacket;      // SenseInfoLength
        WriteInt32(b, 12, 0);            // 无数据传输
        WriteInt32(b, 16, 300);          // TimeOutValue：擦除可能较久
        WriteInt32(b, 32, passthroughStructBytes);
        b[36] = 0xA1;                    // BLANK
        b[37] = quick ? (byte)0x01 : (byte)0x00; // blanking type：fast / full（bit4 Immed=0，阻塞等待完成）
    }

    /// <summary>READ FORMAT CAPACITIES（0x23）：读取介质可用的格式描述符表。
    /// growisofs 先读 12 字节取表长（data[3]），再按 4+表长 重读。</summary>
    internal static void BuildReadFormatCapacities(byte[] b, int allocationLength)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;   // Length = 56
        b[6] = 10;                       // CDB 长度 10
        b[7] = senseBytesForPacket;      // SenseInfoLength
        b[8] = 1;                        // DataIn：返回格式容量表
        WriteInt64(b, 24, passthroughStructBytes + senseBytesForPacket); // 数据在 88
        b[36] = 0x23;                    // READ FORMAT CAPACITIES
        b[43] = (byte)(allocationLength >> 8);   // 分配长度 BE16（CDB bytes 7-8）
        b[44] = (byte)allocationLength;
    }

    /// <summary>READ CAPACITY（0x25）：介质块容量（LastLBA+1）。READ FORMAT CAPACITIES
    /// 被 USB 桥接拒绝时用它给 FORMAT UNIT 的 0x26 描述符填块数。</summary>
    internal static void BuildReadCapacity(byte[] b)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;
        b[7] = senseBytesForPacket;
        b[8] = 1;                        // DataIn
        WriteInt32(b, 12, 8);            // 响应 8 字节：LastLBA(4) + BlockLength(4)
        WriteInt64(b, 24, passthroughStructBytes + senseBytesForPacket);
        b[36] = 0x25;                    // READ CAPACITY (10)
    }

    /// <summary>FORMAT UNIT（0x04）：格式化可重写介质。growisofs plus_rw_format 同口径：
    /// CDB {0x04, 0x11, 0,0,0,0}（FmtData + DefectListFormat=001，无长度字段，参数表自描述）；
    /// 参数表 12 字节：IMMED=1、缺陷列表长度 8、描述符块数 BE32、Format Type 0x26（DVD+RW）。
    /// +RW 不认 BLANK（05/30/05 INCOMPATIBLE MEDIUM）——格式化才是正确"擦除"。</summary>
    internal static void BuildFormatUnit(byte[] b, bool immed, int blocks, byte formatType = 0x26)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 6;                        // CDB 长度 6
        b[7] = senseBytesForPacket;
        b[8] = 0;                        // DataIn=0：参数表随命令下送
        WriteInt32(b, 12, 12);           // DataTransferLength = 参数表长度
        WriteInt32(b, 16, 900);          // TimeOutValue：格式化可能较久
        WriteInt64(b, 24, passthroughStructBytes + senseBytesForPacket); // 参数表在 88
        WriteInt32(b, 32, passthroughStructBytes);
        b[36] = 0x04;                    // FORMAT UNIT
        b[37] = immed ? (byte)0x11 : (byte)0x10;  // FmtData(bit4)=1；DefectListFormat(0-2)=001
        int p = passthroughStructBytes + senseBytesForPacket;
        b[p + 1] = immed ? (byte)0x02 : (byte)0x00; // IMMED：格式化在后台进行
        b[p + 3] = 0x08;                            // 缺陷列表长度（growisofs "Descriptor Length"=8）
        b[p + 4] = (byte)(blocks >> 24);
        b[p + 5] = (byte)(blocks >> 16);
        b[p + 6] = (byte)(blocks >> 8);
        b[p + 7] = (byte)blocks;
        b[p + 8] = (byte)(formatType << 2);          // Format Type（bits 7-2），subtype 0；0x26=+RW 格式化，0x00=基础格式化
    }

    /// <summary>解析 READ FORMAT CAPACITIES 返回表（4 字节头 + N×8 字节描述符）。
    /// 判据与 growisofs 一致：描述符 0 的 subtype（byte 4 低 2 位）== 2 表示已格式化；
    /// 未格式化时找 Format Type 0x26 描述符取块数（DVD+RW 的 FORMAT UNIT 参数）。
    /// 返回 false 表示"未格式化但找不到 0x26 描述符"（无法自动格式化）。</summary>
    internal static bool TryParseFormatCapacities(byte[] data, out bool unformatted, out int blocks)
    {
        unformatted = false;
        blocks = 0;
        if (data.Length < 12) return false;
        int len = data[3];
        if ((len & 7) != 0 || len < 16 || 4 + len > data.Length) return false;
        unformatted = (data[8] & 3) != 2;    // growisofs：subtype != 2 即未格式化
        if (!unformatted) return true;
        for (int i = 8; i < len; i += 8)     // 从第 2 个描述符找（第 1 个是"当前格式"）
        {
            if ((data[4 + i + 4] >> 2) == 0x26)
            {
                blocks = (data[4 + i] << 24) | (data[4 + i + 1] << 16)
                         | (data[4 + i + 2] << 8) | data[4 + i + 3];
                return true;
            }
        }
        return false;
    }

    /// <summary>读取格式容量表（两遍：先 12 字节取表长，再按 4+表长 重读）。</summary>
    private static bool TryReadFormatCapacities(FileStream fs, out byte[] formats, out string error)
    {
        formats = Array.Empty<byte>();
        var head = new byte[12];
        var packet = new byte[passthroughStructBytes + senseBytesForPacket + head.Length];
        BuildReadFormatCapacities(packet, head.Length);
        if (!ExecPacket(fs, packet, head, head.Length, out error)) return false;
        int len = head[3];
        if ((len & 7) != 0 || len < 16)
        {
            error = $"格式容量表长度异常（{len}）";
            return false;
        }
        var all = new byte[4 + len];
        packet = new byte[passthroughStructBytes + senseBytesForPacket + all.Length];
        BuildReadFormatCapacities(packet, all.Length);
        if (!ExecPacket(fs, packet, all, all.Length, out error)) return false;
        if (all[3] != len)
        {
            error = "格式容量表长度不一致";
            return false;
        }
        formats = all;
        return true;
    }

    /// <summary>READ CAPACITY 读取块容量（LastLBA+1，BigEndian）。失败返回 false。</summary>
    private static bool TryReadCapacity(FileStream fs, out int blocks, out string error)
    {
        blocks = 0;
        var data = new byte[8];
        var packet = new byte[passthroughStructBytes + senseBytesForPacket + data.Length];
        BuildReadCapacity(packet);
        if (!ExecPacket(fs, packet, data, data.Length, out error)) return false;
        int lastLba = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
        if (lastLba <= 0)
        {
            error = $"READ CAPACITY 异常（LastLBA={lastLba}）";
            return false;
        }
        blocks = lastLba + 1;
        return true;
    }

    /// <summary>FORMAT UNIT 执行（growisofs plus_rw_format）：IMMED 提交 → TUR 等就绪 → SYNCHRONIZE CACHE。
    /// 参数表 12 字节：IMMED、缺陷列表长度 8、0x26 描述符块数、Format Type 0x26。
    /// 2.6.24：immed=false 走阻塞式提交（部分 USB 桥接拒绝 IMMED 0x26 格式化，真机报 03/73/03）；
    /// blocks=0 表示由驱动器自行探测容量。</summary>
    private static bool FormatRewritable(FileStream fs, int blocks, bool immed, Action<string>? log, out string error,
        byte formatType = 0x26)
    {
        var packet = new byte[passthroughStructBytes + senseBytesForPacket + 12];
        BuildFormatUnit(packet, immed, blocks, formatType);
        var param = new byte[12];
        param[1] = immed ? (byte)0x02 : (byte)0x00;   // IMMED
        param[3] = 0x08;          // 缺陷列表长度
        param[4] = (byte)(blocks >> 24);
        param[5] = (byte)(blocks >> 16);
        param[6] = (byte)(blocks >> 8);
        param[7] = (byte)blocks;
        param[8] = (byte)(formatType << 2);   // Format Type（0x26=+RW 格式化，0x00=基础格式化）
        if (!ExecPacket(fs, packet, param, param.Length, out error, timeoutSec: immed ? 900 : 3600))
        {
            error = $"FORMAT UNIT 失败：{error}";
            return false;
        }
        if (!WaitUntilReady(fs, 900, "格式化", log, out error)) return false;
        if (!SyncCache(fs, out string syncError))
            log?.Invoke($"[原生写入] FORMAT 后 SYNC CACHE 提示（忽略）：{syncError}");
        return true;
    }

    /// <summary>可重写介质是否已格式化（轨道信息口径，不依赖 READ FORMAT CAPACITIES）：
    /// 已格式化 → 首轨 start=0；未格式化 DVD+RW → 首轨 start=0xFD0000(16580608)。
    /// 2.6.22 真机：USB 桥接对 0x23 返回 ERROR_NOT_SUPPORTED（ioctl 50），必须能绕开。</summary>
    public static bool IsFormattedRewritable(string driveLetter)
    {
        try
        {
            var (tracks, _, _) = GetDiscTracks(driveLetter);
            var first = tracks.FirstOrDefault();
            return first is not null && first.StartLba == 0;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Windows] 读取轨道信息失败（{driveLetter}）：{ex.Message}");
            return false;
        }
    }

    /// <summary>DVD+RW 整盘重写前的格式准备：已格式化直接返回 true；未格式化则 FORMAT UNIT。
    /// +RW 不认 BLANK（05/30/05）；写前必须保证介质已格式化（否则 WRITE 报 03/73/03 END-OF-DATA）。
    /// 判定顺序：READ FORMAT CAPACITIES（0x23）→ 失败则用轨道信息（部分 USB 桥接把 0x23
    /// 以 ERROR_NOT_SUPPORTED 拒掉，不能把"读不到容量表"当成"未格式化"）。被拒时格式化
    /// 由调用方回退 IMAPI 擦除（+RW 的擦除即格式化）。</summary>
    public static bool PrepareRewritableFormat(string driveLetter, Action<string>? log = null)
    {
        if (!PlatformHelper.IsWindows) return false;
        bool unformatted;
        int blocks = DefaultRwBlocks;
        try
        {
            using var fs = new FileStream(ToVolumeDevice(driveLetter), FileMode.Open,
                FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.None);
            if (TryReadFormatCapacities(fs, out byte[] formats, out string readError))
            {
                if (!TryParseFormatCapacities(formats, out bool u, out int b))
                {
                    log?.Invoke("[原生写入] 格式容量表无法解析（未格式化且无 0x26 描述符）");
                    return false;
                }
                unformatted = u;
                if (!unformatted) blocks = b;
                if (!unformatted)
                {
                    log?.Invoke("[原生写入] 介质已格式化，直接覆写");
                    return true;
                }
                log?.Invoke("[原生写入] 格式容量表：介质未格式化");
            }
            else
            {
                log?.Invoke($"[原生写入] 读取格式容量失败：{readError}（改用轨道信息判定）");
                unformatted = !IsFormattedRewritable(driveLetter);
                if (unformatted) blocks = TryReadCapacity(fs, out int cap, out _) ? cap : DefaultRwBlocks;
                if (!unformatted)
                {
                    log?.Invoke("[原生写入] 轨道信息：介质已格式化，直接覆写");
                    return true;
                }
                log?.Invoke("[原生写入] 轨道信息：介质未格式化");
            }
            // 2.6.24：FORMAT UNIT 重试（2.6.23 真机在「整盘块数 IMMED」上被拒 03/73/03；
            // 2.6.24 实测这张盘三档回 03/0C/00、03/73/03、05/24/00——都是驱动器/介质侧拒绝）。
            // 依次放宽：整盘块数 IMMED(0x26) → 0 块（驱动器自探测）IMMED(0x26) → 基础格式化 0x00。
            // 不要提交 IMMED=0 的 0x26：该驱动器直接回 05/24/00 INVALID FIELD IN CDB。
            var attempts = new (int Blocks, bool Immed, byte FormatType, string Label)[]
            {
                (blocks, true,  0x26, $"{blocks} 块 IMMED（0x26）"),
                (0,      true,  0x26, "块数自动 IMMED（0x26）"),
                (0,      true,  0x00, "基础格式化（0x00）"),
            };
            bool formatted = false;
            var errors = new List<string>();
            foreach (var (tryBlocks, tryImmed, tryType, label) in attempts)
            {
                log?.Invoke($"[原生写入] 开始 FORMAT UNIT（{label}）…");
                if (FormatRewritable(fs, tryBlocks, tryImmed, log, out string formatError, tryType))
                {
                    formatted = true;
                    break;
                }
                errors.Add($"{label} → {formatError}");
                log?.Invoke($"[原生写入] FORMAT UNIT 失败（{label}）：{formatError}");
                // 失败后驱动器可能停在「需要复位」的状态，等它就绪再试下一档。
                WaitUntilReady(fs, 60, "格式化失败后复位", log, out _);
            }
            if (!formatted)
            {
                log?.Invoke($"[原生写入] FORMAT UNIT 全部尝试失败：{string.Join("；", errors)}");
                // 05/24/00 = 驱动器不接受该格式类型（如基础格式化），属参数问题而非介质状态，
                // 汇报时优先用 0x26 的失败原因，别把「参数被拒」当成最终结论。
                log?.Invoke($"[原生写入] 判定用错误：{errors.FirstOrDefault(e => !e.Contains("05/24/00")) ?? errors[0]}");
                return false;
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[原生写入] 格式化异常：{ex.Message}");
            return false;
        }
        bool ok = IsFormattedRewritable(driveLetter);
        log?.Invoke(ok
            ? "[原生写入] FORMAT UNIT 完成（介质已格式化）"
            : "[原生写入] FORMAT UNIT 后仍读不到格式化轨道");
        return ok;
    }

    /// <summary>DVD+RW "Stop De-Icing"（growisofs plus_rw_finalize）：停止驱动器后台格式化，
    /// 再闭会话。best-effort：失败只记日志不中断。</summary>
    private static void StopDeIcing(FileStream fs, Action<string>? log)
    {
        var packet = new byte[passthroughStructBytes + senseBytesForPacket];
        BuildCloseSession(packet, immed: true, closeFunction: 0x00);
        if (!ExecPacket(fs, packet, null, 0, out string error, timeoutSec: 60))
            log?.Invoke($"[原生写入] STOP DE-ICING 提示（忽略）：{error}");
        WaitUntilReady(fs, 300, "停止后台格式化", log, out _);
    }

    /// <summary>SYNCHRONIZE CACHE (0x35)，阻塞式：把驱动器缓冲落盘。growisofs
    /// minus_r_finalize 在 CLOSE TRACK/SESSION 前必做 flush_cache —— 2.6.18 真机跳过它，
    /// CLOSE SESSION 报 05/72/03 INCOMPLETE TRACK IN SESSION 且 Close Track 空返回不生效。</summary>
    internal static void BuildSyncCache(byte[] b)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;                       // CDB 长度 10（libburn MMC_SYNC_CACHE 同为 10 字节）
        b[7] = senseBytesForPacket;
        WriteInt32(b, 12, 0);            // 无数据传输
        WriteInt32(b, 16, 120);          // TimeOutValue
        WriteInt32(b, 32, passthroughStructBytes);
        b[36] = 0x35;                    // SYNCHRONIZE CACHE
        b[37] = 0x00;                    // Immed=0：阻塞，返回即已落盘
    }

    /// <summary>TEST UNIT READY（CDB 长度 6）。Immed 命令后的就绪轮询
    /// （libburn spc_wait_unit_attention / growisofs wait_for_unit 同思路）。</summary>
    internal static void BuildTestUnitReady(byte[] b)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 6;                        // CDB 长度 6
        b[7] = senseBytesForPacket;
        WriteInt32(b, 12, 0);            // 无数据传输
        WriteInt32(b, 16, 10);           // TimeOutValue
        WriteInt32(b, 32, passthroughStructBytes);
        b[36] = 0x00;                    // TEST UNIT READY（CDB 其余全 0）
    }

    private static bool ReadTrackInfo(FileStream fs, int trackNumber, out TrackInformation info, out string error)
    {
        // 会话编址（10b）对"驱动器刚 RESERVE 出来的新轨"可能报 05/24/00（该轨所属会话尚无
        // lead-in，会话号不存在）—— 回退轨编址（01b）。对单轨/会话的 SimpleBurn 盘两者等价。
        info = new TrackInformation(0, 0, false, false, false, 0, 0, 0, 0, 0);
        if (TryReadTrackInfo(fs, trackNumber, 0x02, out info, out error)) return true;
        return TryReadTrackInfo(fs, trackNumber, 0x01, out info, out error);
    }

    private static bool TryReadTrackInfo(FileStream fs, int trackNumber, byte addressMode, out TrackInformation info, out string error)
    {
        info = new TrackInformation(0, 0, false, false, false, 0, 0, 0, 0, 0);
        var packet = new byte[passthroughStructBytes + senseBytesForPacket + 128];
        var data = new byte[128];
        BuildTrackInfo(packet, trackNumber, addressMode, data.Length);
        if (!ExecPacket(fs, packet, data, data.Length, out error)) return false;
        if (!TryParseTrackInformation(data, 0, out info))
        {
            error = "轨道信息为空";
            return false;
        }
        return true;
    }

    private static bool ReserveTrack(FileStream fs, int blocks, out string error)
    {
        var packet = new byte[passthroughStructBytes + senseBytesForPacket];
        BuildReserveTrack(packet, blocks);
        return ExecPacket(fs, packet, null, 0, out error);
    }

    /// <summary>SYNCHRONIZE CACHE（0x35 阻塞式）。驱动器还在后台收尾（写 lead-out 等）时
    /// 会以 02/04/07 OPERATION IN PROGRESS 立即拒绝 —— 忙态重试到 600s 上限，其余错误直接失败。</summary>
    private static bool SyncCache(FileStream fs, out string error)
    {
        var packet = new byte[passthroughStructBytes + senseBytesForPacket];
        BuildSyncCache(packet);
        var deadline = DateTime.UtcNow.AddSeconds(600);
        while (true)
        {
            if (ExecPacketSense(fs, packet, null, 0, out error, 120,
                    out byte key, out byte asc, out _))
                return true;
            if (!(key == 0x02 && asc == 0x04)) return false;
            if (DateTime.UtcNow >= deadline) return false;
            Thread.Sleep(500);
        }
    }

    /// <summary>轮询 TEST UNIT READY 直到驱动器就绪（Immed 命令的收尾等待）。继续等待的
    /// 忙态：02/04/xx（becoming ready / operation in progress / long write in progress）
    /// 与 UNIT ATTENTION（06/xx，第一次命令会消费掉）；其余错误立即失败。
    /// 上限由调用方给（2.6.21：真实驱动器固定会话实测约 15 分钟，上限放到 30 分钟）；
    /// 等待期间每 30 秒回一条进度日志 —— 原先静默等待在界面上看起来就像卡死。</summary>
    private static bool WaitUntilReady(FileStream fs, int timeoutSec, string what,
        Action<string>? log, out string error)
    {
        error = string.Empty;
        var packet = new byte[passthroughStructBytes + senseBytesForPacket];
        BuildTestUnitReady(packet);
        var started = DateTime.UtcNow;
        var deadline = started.AddSeconds(timeoutSec);
        string lastError = string.Empty;
        int lastLogSecond = 0;
        while (DateTime.UtcNow < deadline)
        {
            if (ExecPacketSense(fs, packet, null, 0, out lastError, 10,
                    out byte key, out byte busyAsc, out _))
                return true;
            if (!(key == 0x02 && busyAsc == 0x04) && key != 0x06)
            {
                error = lastError;
                return false;
            }
            int elapsed = (int)(DateTime.UtcNow - started).TotalSeconds;
            if (elapsed - lastLogSecond >= 30)
            {
                lastLogSecond = elapsed;
                log?.Invoke($"[原生写入] {what}：驱动器收尾中（已等 {elapsed} 秒，最长 {(int)(timeoutSec / 60)} 分钟，请勿关闭程序）");
            }
            Thread.Sleep(200);
        }
        error = $"等待驱动器就绪超时（{what}，已等 {timeoutSec} 秒，最后错误：{lastError}）";
        return false;
    }

    /// <summary>CLOSE SESSION（Immed=1 + TUR 轮询到固定完成，growisofs/libburn 同口径）。
    /// Pioneer 类固件对 Immed close 报 02/04/07 OPERATION IN PROGRESS，重试若干次；
    /// 提交成功后轮询就绪，确保固定真正落盘（阻塞式 GOOD 提前返回是 2.6.17 幽灵会话主嫌）。
    /// 2.6.21：等待上限 30 分钟（该驱动器固定会话实测约 15 分钟），期间每 30 秒输出进度。</summary>
    private static bool CloseSession(FileStream fs, Action<string>? log, out string error)
    {
        var packet = new byte[passthroughStructBytes + senseBytesForPacket];
        BuildCloseSession(packet, immed: true);
        for (int retry = 0; ; retry++)
        {
            bool ok = ExecPacketSense(fs, packet, null, 0, out error, 30,
                out byte key, out byte asc, out byte ascq);
            if (ok) break;
            if (retry < 8 && key == 0x02 && asc == 0x04 && ascq == 0x07)
            {
                Thread.Sleep(100);
                continue;
            }
            return false;
        }
        if (!WaitUntilReady(fs, 1800, "固定会话", log, out string readyError))
        {
            error = readyError;
            return false;
        }
        return true;
    }

    /// <summary>CLOSE TRACK（Immed=1 + TUR 轮询）。闭轨要写 run-out 把轨道完成，
    /// 同样等驱动器真正闲下来再返回（2.6.21：上限 30 分钟 + 30 秒一条进度日志）。</summary>
    private static bool CloseTrack(FileStream fs, int trackNumber, Action<string>? log, out string error)
    {
        var packet = new byte[passthroughStructBytes + senseBytesForPacket];
        BuildCloseTrack(packet, trackNumber, immed: true);
        for (int retry = 0; ; retry++)
        {
            bool ok = ExecPacketSense(fs, packet, null, 0, out error, 30,
                out byte key, out byte asc, out byte ascq);
            if (ok) break;
            if (retry < 8 && key == 0x02 && asc == 0x04 && ascq == 0x07)
            {
                Thread.Sleep(100);
                continue;
            }
            return false;
        }
        if (!WaitUntilReady(fs, 1800, "固定轨道", log, out string readyError))
        {
            error = readyError;
            return false;
        }
        return true;
    }

    /// <summary>发送直通包；buffered 失败自动退 direct。失败时 error 带 SCSI 状态与 sense。
    /// METHOD_BUFFERED 的命令数据内嵌在包内（DataBufferOffset，通常 = 88）：OUT 方向发送前要把
    /// 独立 data 数组预拷进包内，IN 方向成功后要把包内数据拷回独立 data 数组——否则调用方手里的
    /// data 永远是旧值/全 0（2.6.14 的 READ TRACK INFORMATION 就因此恒读出空描述符，
    /// 报"现有会话 0 个/轨道信息为空"，而旁路自己读包内偏移的枚举却一切正常）。</summary>
    private static bool ExecPacket(FileStream fs, byte[] packet, byte[]? data, int dataBytes,
        out string error, int timeoutSec = 30)
        => ExecPacketSense(fs, packet, data, dataBytes, out error, timeoutSec, out _, out _, out _);

    /// <summary>同 ExecPacket，另回传 sense 的 SK/ASC/ASCQ —— 忙态（如 Immed close 的
    /// 02/04/07 OPERATION IN PROGRESS）重试判据需要结构化 sense，不能解析错误字符串。</summary>
    private static bool ExecPacketSense(FileStream fs, byte[] packet, byte[]? data, int dataBytes,
        out string error, int timeoutSec, out byte senseKey, out byte asc, out byte ascq)
    {
        error = string.Empty;
        senseKey = 0; asc = 0; ascq = 0;
        WriteInt32(packet, 12, dataBytes);
        WriteInt32(packet, 16, timeoutSec);
        long dataBufferPosition = ReadInt64(packet, 24);
        bool buffered = dataBufferPosition == passthroughStructBytes + senseBytesForPacket
                        && dataBufferPosition + dataBytes <= packet.Length;
        // OUT（DataIn=0）：驱动从包内 DataBufferOffset 取数据 → 先把 data 拷进包。
        if (buffered && data is not null && dataBytes > 0 && packet[8] == 0)
            Array.Copy(data, 0, packet, dataBufferPosition, dataBytes);
        bool ok = DeviceIoControl(fs.SafeFileHandle, IOCTL_SCSI_PASS_THROUGH,
            packet, packet.Length, packet, packet.Length, out _, IntPtr.Zero);
        // IN（DataIn=1）：驱动把数据写进包内 → 成功后拷回独立数组（按驱动回填的实际 DTL 截断）。
        if (ok && buffered && data is not null && dataBytes > 0 && packet[8] == 1)
        {
            int transferred = ReadInt32(packet, 12);
            int copy = Math.Min(dataBytes, transferred > 0 ? transferred : dataBytes);
            Array.Copy(packet, dataBufferPosition, data, 0, copy);
        }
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
        senseKey = (byte)(packet[senseAt + 2] & 0x0F);
        asc = packet[senseAt + 12];
        ascq = packet[senseAt + 13];
        if (status != 0 || senseKey != 0)
        {
            error = $"SCSI 状态 0x{status:X2} sense {senseKey:X2}/{asc:X2}/{ascq:X2}";
            return false;
        }
        return true;
    }

    /// <summary>READ TRACK INFORMATION (0x52)。addressMode：CDB byte1 位 1-2 的编址类型
    /// （01b=轨号、10b=会话号），轨/会话号 BE16 在 CDB bytes 4-5。</summary>
    internal static void BuildTrackInfo(byte[] b, int sessionNumber, byte addressMode, int dataBytes)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;
        b[7] = senseBytesForPacket;
        b[8] = 1;
        WriteInt32(b, 32, passthroughStructBytes);
        WriteInt64(b, 24, passthroughStructBytes + senseBytesForPacket);
        b[36] = 0x52;
        b[37] = addressMode;
        b[41] = (byte)sessionNumber;
        b[43] = (byte)(dataBytes >> 8);
        b[44] = (byte)dataBytes;
    }

    /// <summary>RESERVE TRACK (0x53)。预留块数（BE32）在 CDB bytes 5-8（libburn mmc_reserve_track
    /// 同口径），bytes 1-4 留 0。2.6.15 及之前误把会话号填进 byte2（杂散值）。</summary>
    internal static void BuildReserveTrack(byte[] b, int blocks)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;
        b[7] = senseBytesForPacket;
        WriteInt32(b, 32, passthroughStructBytes);
        b[36] = 0x53;
        b[41] = (byte)(blocks >> 24);
        b[42] = (byte)(blocks >> 16);
        b[43] = (byte)(blocks >> 8);
        b[44] = (byte)blocks;
    }

    /// <summary>CLOSE TRACK/SESSION (0x5B)。Close Function 在 CDB byte2 低 3 位：
    /// 001b=闭轨、010b=闭会话、011b=终结盘（libburn mmc_close 同口径）。
    /// 这里固定发 010b=Close Session：闭当前 OPEN 会话并固定盘片，保持可追加。
    /// 不传会话号/轨号（libburn 也不传）；Immed=0 阻塞式，调用方用 120s 超时兜底。
    /// 2.6.15 及之前误发 byte2=0x01+轨号 255 = Close Track 255 —— 只闭轨不闭会话，
    /// 会话留在 OPEN 态，下次追加被驱动器以 sense 05/72/05 拒绝。</summary>
    internal static void BuildCloseSession(byte[] b, bool immed = false, byte closeFunction = 0x02)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;
        b[7] = senseBytesForPacket;
        WriteInt32(b, 32, passthroughStructBytes);
        b[36] = 0x5B;
        b[37] = immed ? (byte)0x01 : (byte)0x00;   // bit0 Immed：growisofs/libburn 用 1 + TUR 轮询
        b[38] = closeFunction;           // 010b=Close Session；000b=Stop De-Icing（+RW 收尾用）
    }

    /// <summary>CLOSE TRACK（0x5B，Close Function 001b）。轨号 BE16 在 CDB bytes 4-5
    /// （libburn mmc_close：opcode[4]=track&gt;&gt;8, opcode[5]=track&amp;0xFF）。用于把残缺的
    /// 保留轨收尾（驱动器自动补齐最后一个包）——2.6.16 真机实测：写 58 块进 64 块保留区后，
    /// 驱动器以 05/72/04 EMPTY OR PARTIALLY WRITTEN RESERVED TRACK 拒绝 Close Session，
    /// 必须先 Close Track 补齐该轨、再 Close Session 固定。</summary>
    internal static void BuildCloseTrack(byte[] b, int trackNumber, bool immed = false)
    {
        Array.Clear(b, 0, passthroughStructBytes);
        b[0] = passthroughStructBytes;
        b[6] = 10;
        b[7] = senseBytesForPacket;
        WriteInt32(b, 32, passthroughStructBytes);
        b[36] = 0x5B;
        b[37] = immed ? (byte)0x01 : (byte)0x00;   // bit0 Immed
        b[38] = 0x01;                     // Close Function 001b = Close Track
        b[40] = (byte)(trackNumber >> 8); // CDB bytes 4-5：轨号 BE16
        b[41] = (byte)trackNumber;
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
    /// <summary>DVD+RW 单层标准格式化容量（2295104 块 × 2048B ≈ 4.7GB）。
    /// FORMAT UNIT 的 0x26 描述符块数兜底值（READ FORMAT CAPACITIES 不可用时）。</summary>
    internal const int DefaultRwBlocks = 2295104;
    // 供测试断言的 IOCTL 常量别名
    internal const int IoctlScsiPassThrough = IOCTL_SCSI_PASS_THROUGH;
    internal const int IoctlScsiPassThroughDirect = IOCTL_SCSI_PASS_THROUGH_DIRECT;

    private static void WriteInt32(byte[] b, int off, int v)
    {
        b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
    }

    private static int ReadInt32(byte[] b, int off) =>
        b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24);

    private static void WriteInt64(byte[] b, int off, long v)
    {
        for (int i = 0; i < 8; i++) b[off + i] = (byte)(v >> (8 * i));
    }

    private static long ReadInt64(byte[] b, int off)
    {
        long v = 0;
        for (int i = 0; i < 8; i++) v |= (long)b[off + i] << (8 * i);
        return v;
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
