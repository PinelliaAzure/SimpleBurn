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
