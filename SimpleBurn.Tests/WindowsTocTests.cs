using System.Collections.Generic;
using SimpleBurn.Native;

namespace SimpleBurn.Tests;

/// <summary>
/// CDROM_TOC 地址字段 LBA/MSF 二义性自动判别（纯逻辑，可在 mac 上跑）。
/// MMC：CD 的 TOC 地址是 MSF（b4=0、秒&lt;60、帧&lt;75），DVD/BD 是 32 位大端 LBA。
/// </summary>
public class WindowsTocTests
{
    private static byte[] BuildToc(params (int Track, int Control, byte B4, byte B5, byte B6, byte B7)[] entries)
    {
        var buffer = new byte[804];
        buffer[2] = 1;
        buffer[3] = (byte)entries.Length;
        for (int i = 0; i < entries.Length; i++)
        {
            int off = 4 + i * 8;
            buffer[off + 1] = (byte)entries[i].Control;
            buffer[off + 2] = (byte)entries[i].Track;
            buffer[off + 4] = entries[i].B4;
            buffer[off + 5] = entries[i].B5;
            buffer[off + 6] = entries[i].B6;
            buffer[off + 7] = entries[i].B7;
        }
        return buffer;
    }

    private static byte B(int v) => (byte)v;

    [Fact]
    public void DvdR_TocAddressesAreLba()
    {
        // DVD-R 两会话：196608(0x030000) / 500000(0x07A120)，lead-out 640000(0x09C400)。
        // track2 的秒字节 0xA1 ≥ 60 → 不可能是 MSF → 必须按 LBA 解。
        var toc = WindowsCdRom.ParseTocAuto(BuildToc(
            (1, 4, B(0), B(3), B(0), B(0)),
            (2, 4, B(0), B(7), B(0xA1), B(0x20)),
            (0xAA, 4, B(0), B(9), B(0xC4), B(0))))!;

        Assert.Equal(new[] { 196608, 500000 }, toc.DataTrackStarts);
        Assert.Equal(640000, toc.LeadOutLba);
        Assert.True(toc.HasAlternative);
    }

    [Fact]
    public void CdR_TocAddressesAreMsf()
    {
        // CD-R 两数据轨：MSF 02:10:00 与 30:00:00，lead-out 79:59:74。
        var toc = WindowsCdRom.ParseTocAuto(BuildToc(
            (1, 4, B(0), B(2), B(10), B(0)),
            (2, 4, B(0), B(30), B(0), B(0)),
            (0xAA, 4, B(0), B(79), B(59), B(74))))!;

        Assert.Equal(new[] { 9600, 134850 }, toc.DataTrackStarts); // (2*60+10)*75-150=9600; (30*60)*75-150=134850
        Assert.Equal(359849, toc.LeadOutLba);
        Assert.True(toc.HasAlternative); // 备选：同字段按 LBA 解释
    }

    [Fact]
    public void DvdR_AllMsfLookingAddresses_ProvidesLbaAlternative()
    {
        // 两会话 LBA 都恰好"长得像 MSF"（b6&lt;60、b7&lt;75、b4=0）：首选解会错成 MSF，
        // 但必须给出 LBA 备选（ReadDiscSessions 空结果时自动换解重试）。
        var toc = WindowsCdRom.ParseTocAuto(BuildToc(
            (1, 4, B(0), B(3), B(0), B(0)),    // LBA 196608
            (2, 4, B(0), B(3), B(16), B(32)),  // LBA 200224
            (0xAA, 4, B(0), B(3), B(40), B(0))))!;

        Assert.False(toc.DataTrackStarts.SequenceEqual(new[] { 196608, 200224 })); // 首选是 MSF 解
        Assert.True(toc.HasAlternative);
        Assert.Equal(new[] { 196608, 200736 }, toc.AlternativeStarts); // (3<<16)|(16<<8)|32 = 200736
    }

    [Fact]
    public void NonZeroB4_ForcesLba()
    {
        // b4 ≠ 0 的字段 MSF 语义下恒为 0 → 一定是 LBA。
        var toc = WindowsCdRom.ParseTocAuto(BuildToc(
            (1, 4, B(1), B(2), B(3), B(4))))!;

        Assert.Equal((1 << 24) | (2 << 16) | (3 << 8) | 4, Assert.Single(toc.DataTrackStarts));
    }

    [Fact]
    public void MsfToLba_Formula()
    {
        Assert.Equal(0, WindowsCdRom.MsfToLba(0, 2, 0)); // (0*60+2)*75+0-150 = 0，修正前导 150 后回 0 起点
        Assert.Equal((1 * 60 + 1) * 75 + 1 - 150, WindowsCdRom.MsfToLba(1, 1, 1));
    }

    [Fact]
    public void ScsiPassThrough_IoctlCodes_MatchNtddscsi()
    {
        // ntddscsi.h：CTL_CODE(4, 0x401/0x402, METHOD_BUFFERED, FILE_READ|WRITE_ACCESS)
        Assert.Equal(0x0004D004, WindowsCdRom.IoctlScsiPassThrough);
        Assert.Equal(0x0004D008, WindowsCdRom.IoctlScsiPassThroughDirect);
    }

    [Fact]
    public void ScsiPassThrough_ReadTrackInfoCdb()
    {
        // CDB 0x52：byte1=0x02（地址类型 10b=轨号）、bytes2-5=轨号 BE32、bytes7-8=分配长度 BE16
        var packet = new byte[56];
        WindowsCdRom.BuildPassthrough(packet, 47, 64, 88, isDirect: false, dataAddress: IntPtr.Zero);

        Assert.Equal(56, packet[0]);                       // Length
        Assert.Equal(10, packet[6]);                       // CdbLength
        Assert.Equal(1, packet[8]);                        // DataIn = SCSI_IOCTL_DATA_IN
        Assert.Equal(0x52, packet[36]);                    // READ TRACK INFORMATION(10)
        Assert.Equal(0x02, packet[37]);                    // 地址类型 10b = 轨号
        Assert.Equal(0, packet[38]);                       // 轨号 BE32（track 47）
        Assert.Equal(0, packet[39]);
        Assert.Equal(0, packet[40]);
        Assert.Equal(47, packet[41]);
        Assert.Equal(0, packet[43]);                       // 分配长度 BE16 = 64（bytes 7-8）
        Assert.Equal(64, packet[44]);
        Assert.Equal(88L, ReadLe64(packet, 24));           // DataBufferOffset = 88（buffered）
        Assert.Equal(56, ReadLe32(packet, 32));            // SenseInfoOffset = 56
    }

    [Fact]
    public void ScsiPassThroughDirect_UsesPointerDataBuffer()
    {
        var packet = new byte[56];
        var addr = new IntPtr(0x7FF0000000);
        WindowsCdRom.BuildPassthrough(packet, 1, 64, 0, isDirect: true, dataAddress: addr);

        Assert.Equal(addr.ToInt64(), ReadLe64(packet, 24)); // DataBuffer = 指针
        Assert.Equal(0x02, packet[37]);
    }

    [Fact]
    public void ScsiPassThrough_Read10Cdb()
    {
        // CDB 0x28 READ(10)：bytes2-5=LBA BE32、bytes7-8=传输扇区数 BE16（此处 lba=958608 扇区、32 扇区 = 64KB）
        var packet = new byte[56];
        WindowsCdRom.BuildRead10(packet, 958608, 32, 65536, 88, isDirect: false, dataAddress: IntPtr.Zero);

        Assert.Equal(56, packet[0]);
        Assert.Equal(10, packet[6]);
        Assert.Equal(1, packet[8]);
        Assert.Equal(0x28, packet[36]);                    // READ(10)
        Assert.Equal(0x00, packet[37]);
        Assert.Equal(0, packet[38]);                       // LBA BE32 = 958608 (0x000EA090)
        Assert.Equal(0x0E, packet[39]);
        Assert.Equal(0xA0, packet[40]);
        Assert.Equal(0x90, packet[41]);
        Assert.Equal(0, packet[43]);                       // 扇区数 BE16 = 32
        Assert.Equal(32, packet[44]);
        Assert.Equal(88L, ReadLe64(packet, 24));           // DataBufferOffset
        Assert.Equal(65536, ReadLe32(packet, 12));         // DataTransferLength
    }

    // ---- READ TRACK INFORMATION 描述符解析（MMC-5 / Linux cdrom.h track_information 布局）----

    private static byte[] TrackInfo(int length, int trackNo, int sessionNo, byte mode6, byte flags7,
        int start, int nwa, int freeBlocks, int fps, int trackSize, int lra)
    {
        var d = new byte[64];
        d[0] = (byte)(length >> 8); d[1] = (byte)length;
        d[2] = (byte)trackNo; d[3] = (byte)sessionNo;
        d[5] = 0x05;                       // Track Mode 5（DVD-R 数据）
        d[6] = mode6; d[7] = flags7;
        W32(d, 8, start); W32(d, 12, nwa); W32(d, 16, freeBlocks);
        W32(d, 20, fps); W32(d, 24, trackSize); W32(d, 28, lra);
        return d;
    }

    private static void W32(byte[] b, int off, int v)
    {
        b[off] = (byte)(v >> 24); b[off + 1] = (byte)(v >> 16); b[off + 2] = (byte)(v >> 8); b[off + 3] = (byte)v;
    }

    [Fact]
    public void TrackInformation_DvdR_Session1Recorded()
    {
        // 真机 DVD-R 轨 1：已录、start=0、TrackSize=40034、FPS=16、NWA_V=0（会话已闭）。
        var ok = WindowsCdRom.TryParseTrackInformation(
            TrackInfo(30, 1, 1, 0x02, 0x02, 0, 0, 0, 16, 40034, 40033), 0, out var ti);

        Assert.True(ok);
        Assert.False(ti.Blank);
        Assert.False(ti.NwaValid);
        Assert.True(ti.LraValid);
        Assert.Equal(1, ti.TrackNumber);
        Assert.Equal(1, ti.SessionNumber);
        Assert.Equal(0, ti.StartLba);
        Assert.Equal(40034, ti.TrackSizeLba);
        Assert.Equal(16, ti.FixedPacketSize);
    }

    [Fact]
    public void TrackInformation_DvdR_NextTrackIsBlankPlaceholder()
    {
        // 真机 DVD-R 轨 2（占位空轨）：start=93952、FPS=16、TrackSize=0、blank=1。
        // 该轨不算已录轨道（2.6.14 把它计入 → 状态卡"2 个会话"、写入跑到第 3 会话）。
        var ok = WindowsCdRom.TryParseTrackInformation(
            TrackInfo(30, 2, 2, 0x42, 0x00, 93952, 93952, 2295381, 16, 0, 0), 0, out var ti);

        Assert.True(ok);
        Assert.True(ti.Blank);
        Assert.Equal(2, ti.TrackNumber);
        Assert.Equal(93952, ti.StartLba);
        Assert.Equal(0, ti.TrackSizeLba);
        Assert.Equal(16, ti.FixedPacketSize);
        Assert.False(ti.NwaValid);
    }

    [Fact]
    public void TrackInformation_NwaValid_ReadsFromBytes12To15()
    {
        // NWA_V=1（byte7 bit0）：NWA 在 bytes 12-15（2.6.14 曾错读 bytes 33-36 的越界垃圾）。
        var ok = WindowsCdRom.TryParseTrackInformation(
            TrackInfo(30, 1, 1, 0x02, 0x03, 93952, 93968, 2295365, 16, 58, 0), 0, out var ti);

        Assert.True(ok);
        Assert.True(ti.NwaValid);
        Assert.Equal(93968, ti.NwaLba);
    }

    [Fact]
    public void TrackInformation_TrackSizeLivesAt24To27_NotAt20To23()
    {
        // 回归：20-23 是 FixedPacketSize、24-27 才是 TrackSize（2.6.14 读反，把包大小 16 当轨长）。
        var ok = WindowsCdRom.TryParseTrackInformation(
            TrackInfo(30, 1, 1, 0x02, 0x00, 0, 0, 0, 16, 40034, 40033), 0, out var ti);

        Assert.True(ok);
        Assert.Equal(16, ti.FixedPacketSize);
        Assert.Equal(40034, ti.TrackSizeLba);
        Assert.Equal(40033, ti.LastRecordedLba);
    }

    [Fact]
    public void TrackInformation_ZeroLength_IsInvalid()
    {
        Assert.False(WindowsCdRom.TryParseTrackInformation(new byte[64], 0, out _));
    }

    [Fact]
    public void TrackInformation_BufferedOffset_Works()
    {
        // 直通包内嵌数据（dataStart=88）与独立缓冲（dataStart=0）走同一解析入口。
        var packet = new byte[152];
        var desc = TrackInfo(30, 1, 1, 0x02, 0x00, 0, 0, 0, 16, 40034, 40033);
        Array.Copy(desc, 0, packet, 88, 32);

        Assert.True(WindowsCdRom.TryParseTrackInformation(packet, 88, out var ti));
        Assert.Equal(40034, ti.TrackSizeLba);
        Assert.False(ti.Blank);
    }

    [Fact]
    public void BuildCloseSession_EncodesFunction010b_NotCloseTrack255()
    {
        // 回归（2.6.15 及之前）：byte2=0x01+轨号 255 实际是 Close Track 255——只闭轨不闭会话，
        // 会话留在 OPEN 态，下次追加被驱动器以 sense 05/72/05 拒绝。
        // MMC CLOSE TRACK/SESSION：Close Function 在 CDB byte2 低 3 位，010b=Close Session。
        var b = new byte[88];
        WindowsCdRom.BuildCloseSession(b);

        Assert.Equal(0x5B, b[36]);         // CDB[0] 操作码
        Assert.Equal(0x00, b[37]);         // CDB[1] Immed=0（阻塞式）
        Assert.Equal(0x02, b[38]);         // CDB[2] Close Function 010b = Close Session
        Assert.Equal(0x00, b[39]);         // CDB[3] 轨号高字节
        Assert.Equal(0x00, b[40]);         // CDB[4] 轨号低字节
        Assert.Equal(0x00, b[41]);         // CDB[5] 不再是 0xFF（旧 bug 的轨号 255）
    }

    [Fact]
    public void BuildReserveTrack_SizeAtCdbBytes5to8_AndByte2Zero()
    {
        // libburn mmc_reserve_track 同口径：块数 BE32 在 CDB bytes 5-8，bytes 1-4 留 0
        //（2.6.15 及之前误把会话号填进 byte2）。
        var b = new byte[88];
        WindowsCdRom.BuildReserveTrack(b, 60);

        Assert.Equal(0x53, b[36]);         // CDB[0] 操作码
        Assert.Equal(0x00, b[37]);         // CDB[1] RV=0
        Assert.Equal(0x00, b[38]);         // CDB[2] 留 0
        Assert.Equal(0, b[39]);            // CDB[3] 留 0
        Assert.Equal(0, b[40]);            // CDB[4] 留 0
        Assert.Equal(0x00, b[41]);         // CDB[5] 块数 MSB（60 = 0x0000003C）
        Assert.Equal(0x00, b[42]);
        Assert.Equal(0x00, b[43]);
        Assert.Equal(0x3C, b[44]);         // CDB[8] 块数 LSB
    }

    [Fact]
    public void BuildCloseTrack_Function001b_TrackNumberAtCdbBytes4to5()
    {
        // libburn mmc_close 同口径：Close Function 001b=闭轨，轨号 BE16 在 CDB bytes 4-5
        //（opcode[4]=track>>8, opcode[5]=track&0xFF）。用于补齐残缺保留轨（05/72/04 的唯一出路）。
        var b = new byte[88];
        WindowsCdRom.BuildCloseTrack(b, 2);

        Assert.Equal(0x5B, b[36]);         // CDB[0] 操作码
        Assert.Equal(0x00, b[37]);         // CDB[1] Immed=0（阻塞式）
        Assert.Equal(0x01, b[38]);         // CDB[2] Close Function 001b = Close Track
        Assert.Equal(0x00, b[39]);         // CDB[3] 留 0
        Assert.Equal(0x00, b[40]);         // CDB[4] 轨号 MSB（2 = 0x0002）
        Assert.Equal(0x02, b[41]);         // CDB[5] 轨号 LSB
    }

    [Fact]
    public void BuildTrackInfo_AddressModeIsParameterized_AndTrackNumberAtCdbBytes4to5()
    {
        // 回归（2.6.17 真机）：对刚 RESERVE 出来的新轨用会话编址（10b）报 05/24/00
        //（INVALID FIELD IN CDB——该轨所属会话尚无 lead-in）。修复后编址模式为参数，
        // ReadTrackInfo 先试 10b 再回退 01b（轨编址）。轨号/会话号 BE16 在 CDB bytes 4-5。
        var b = new byte[88];
        WindowsCdRom.BuildTrackInfo(b, 3, 0x02, 128);   // 会话编址（原行为）
        Assert.Equal(0x52, b[36]);
        Assert.Equal(0x02, b[37]);         // CDB[1] 编址 10b = 会话号
        Assert.Equal(0x00, b[40]);         // CDB[4] 编号 MSB（3 = 0x0003）
        Assert.Equal(0x03, b[41]);         // CDB[5] 编号 LSB
        Assert.Equal(0x00, b[43]);         // 分配长度 BE16 = 128（CDB bytes 7-8）
        Assert.Equal(0x80, b[44]);

        var c = new byte[88];
        WindowsCdRom.BuildTrackInfo(c, 3, 0x01, 128);   // 轨编址（回退路径）
        Assert.Equal(0x01, c[37]);         // CDB[1] 编址 01b = 轨号
    }

    [Fact]
    public void BuildSyncCache_Opcode0x35_ImmedZero_NoDataTransfer()
    {
        // growisofs minus_r_finalize 在 CLOSE TRACK/SESSION 前必做 flush_cache（2.6.18 真机
        // 缺这步：CLOSE SESSION 报 05/72/03，CLOSE TRACK 返回 GOOD 但轨道未完成）。
        // 阻塞式（Immed=0）：返回即已落盘；无数据传输（DTL=0）。
        var b = new byte[88];
        WindowsCdRom.BuildSyncCache(b);

        Assert.Equal(0x35, b[36]);         // CDB[0] SYNCHRONIZE CACHE
        Assert.Equal(0x00, b[37]);         // CDB[1] Immed=0（阻塞）
        Assert.Equal(0, ReadLe32(b, 12));  // DataTransferLength = 0（无数据）
        Assert.Equal(120, ReadLe32(b, 16));// TimeOutValue = 120s
        Assert.Equal(10, b[6]);            // CDB 长度 10
    }

    [Fact]
    public void BuildTestUnitReady_SixByteCdb_NoDataTransfer()
    {
        // Immed close 后的就绪轮询（libburn spc_wait_unit_attention / growisofs
        // wait_for_unit 同思路）：TEST UNIT READY，CDB 长度 6，无数据传输。
        var b = new byte[88];
        WindowsCdRom.BuildTestUnitReady(b);

        Assert.Equal(0x00, b[36]);         // CDB[0] TEST UNIT READY
        Assert.Equal(0, b[37]);            // CDB[1] 留 0
        Assert.Equal(6, b[6]);             // CDB 长度 6
        Assert.Equal(0, ReadLe32(b, 12));  // DataTransferLength = 0
        Assert.Equal(10, ReadLe32(b, 16)); // TimeOutValue = 10s
    }

    [Fact]
    public void BuildReadFormatCapacities_Opcode0x23_DataIn_AllocationAtCdbBytes7to8()
    {
        // growisofs get_2k_capacity：0x23 读格式容量表；分配长度 BE16 在 CDB bytes 7-8。
        var b = new byte[100];
        WindowsCdRom.BuildReadFormatCapacities(b, 12);

        Assert.Equal(0x23, b[36]);         // CDB[0] READ FORMAT CAPACITIES
        Assert.Equal(10, b[6]);            // CDB 长度 10
        Assert.Equal(1, b[8]);             // DataIn：返回数据
        Assert.Equal(0, b[43]);            // 分配长度 MSB（12 = 0x000C）
        Assert.Equal(12, b[44]);           // 分配长度 LSB
        Assert.Equal(88, ReadLe64(b, 24)); // 数据落在包内偏移 88
    }

    [Fact]
    public void BuildFormatUnit_Opcode0x04_FormatCode1_ParamTableAt88()
    {
        // growisofs plus_rw_format：FORMAT UNIT CDB {0x04, 0x11, 0,0,0,0}；
        // 参数表 12 字节：IMMED、缺陷列表长度 8、0x26 描述符块数、Format Type 0x26。
        var b = new byte[100];
        WindowsCdRom.BuildFormatUnit(b, immed: true, blocks: 2295104);

        Assert.Equal(0x04, b[36]);         // CDB[0] FORMAT UNIT
        Assert.Equal(0x11, b[37]);         // CDB[1] FmtData + DefectListFormat 001
        Assert.Equal(6, b[6]);             // CDB 长度 6（无长度字段）
        const int p = 88;                  // 参数表偏移
        Assert.Equal(0x02, b[p + 1]);      // IMMED
        Assert.Equal(0x08, b[p + 3]);      // 缺陷列表长度 8
        Assert.Equal(0x00, b[p + 4]);      // 块数 MSB（2295104 = 0x00230540）
        Assert.Equal(0x23, b[p + 5]);
        Assert.Equal(0x05, b[p + 6]);
        Assert.Equal(0x40, b[p + 7]);
        Assert.Equal(0x98, b[p + 8]);      // Format Type 0x26 << 2
    }

    [Fact]
    public void TryParseFormatCapacities_UnformattedWith26Descriptor_ReturnsBlocks()
    {
        // 描述符 0（data[8]）subtype=1 → 未格式化；0x26 描述符在第二个（i=8）→ 块数 BE32 @ data[12..15]。
        var data = new byte[20];
        data[3] = 16;              // 表长 16 = 2 个描述符
        data[8] = 0x01;            // 描述符 0 subtype 1
        data[12] = 0x00; data[13] = 0x23; data[14] = 0x05; data[15] = 0x40; // 2295104 块
        data[16] = 0x26 << 2;      // 描述符 1 的 Format Type 0x26

        bool ok = WindowsCdRom.TryParseFormatCapacities(data, out bool unformatted, out int blocks);
        Assert.True(ok);
        Assert.True(unformatted);
        Assert.Equal(2295104, blocks);
    }

    [Fact]
    public void TryParseFormatCapacities_FormattedSubtype2_NoFormatNeeded()
    {
        var data = new byte[20];
        data[3] = 16;
        data[8] = 0x02;            // subtype 2 = 已格式化

        bool ok = WindowsCdRom.TryParseFormatCapacities(data, out bool unformatted, out int blocks);
        Assert.True(ok);
        Assert.False(unformatted);
        Assert.Equal(0, blocks);
    }

    [Fact]
    public void TryParseFormatCapacities_UnformattedWithout26_ReturnsFalse()
    {
        var data = new byte[20];
        data[3] = 16;
        data[8] = 0x01;
        data[16] = 0x00;           // 第二个描述符不是 0x26

        Assert.False(WindowsCdRom.TryParseFormatCapacities(data, out bool unformatted, out _));
        Assert.True(unformatted);
    }

    [Fact]
    public void BuildReadCapacity_Opcode0x25_DataIn_EightByteTransfer()
    {
        // 0x23 被 USB 桥接以 ERROR_NOT_SUPPORTED 拒绝时（2.6.22 真机 ioctl 50），
        // 用 READ CAPACITY 取块容量给 FORMAT UNIT 的 0x26 描述符填块数。
        var b = new byte[96];
        WindowsCdRom.BuildReadCapacity(b);

        Assert.Equal(0x25, b[36]);         // CDB[0] READ CAPACITY (10)
        Assert.Equal(0x01, b[8]);          // DataIn
        Assert.Equal(10, b[6]);            // CDB 长度 10
        Assert.Equal(8, ReadLe32(b, 12));  // DataTransferLength = 8
        Assert.Equal(88L, ReadLe64(b, 24));// 数据区偏移 = 88
    }

    [Fact]
    public void IsUnformattedPlaceholder_UnformattedPlusRw_IsNotASession()
    {
        // 2.6.23 真机日志：首轨 start=16580608(0xFD0000)、size=0、nwa_v=0，曾被当成 1 个会话，
        // 随后去读 LBA 16580608 的「旧会话」并失败。
        Assert.True(WindowsCdRom.IsUnformattedPlaceholder(0xFD0000, 0, nwaValid: false));
    }

    [Fact]
    public void IsUnformattedPlaceholder_FormattedOrWrittenTracks_AreNotPlaceholders()
    {
        Assert.False(WindowsCdRom.IsUnformattedPlaceholder(0, 0, nwaValid: true));       // 已格式化首轨
        Assert.False(WindowsCdRom.IsUnformattedPlaceholder(0, 2048, nwaValid: true));    // 已写会话
        Assert.False(WindowsCdRom.IsUnformattedPlaceholder(0xFD0000, 0, nwaValid: true)); // NWA 有效
    }

    private static long ReadLe64(byte[] b, int off)
    {
        long v = 0;
        for (int i = 7; i >= 0; i--) v = (v << 8) | b[off + i];
        return v;
    }

    private static int ReadLe32(byte[] b, int off) => b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24);
}

public class IsoNameTests
{
    [Theory]
    [InlineData("2026.6.30电针.docx;1", "2026.6.30电针.docx")]
    [InlineData("SIMPLEBURN.ZIP;1", "SIMPLEBURN.ZIP")]
    [InlineData("plain.txt", "plain.txt")]
    [InlineData("a;b.txt", "a;b.txt")]
    public void Sanitize_StripsIsoVersionSuffix(string raw, string expected)
        => Assert.Equal(expected, SimpleBurn.Services.IsoSessionReader.Sanitize(raw));
}
