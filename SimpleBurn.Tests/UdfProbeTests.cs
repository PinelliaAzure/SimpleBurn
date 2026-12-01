using System;
using SimpleBurn.Services;

namespace SimpleBurn.Tests;

public class UdfProbeTests
{
    private const int Sector = UdfProbe.SectorSize;

    private static byte[] BlankSector()
    {
        var s = new byte[Sector];
        Array.Fill(s, (byte)0xFF);
        return s;
    }

    private static void WriteU16(byte[] b, int off, ushort v)
    {
        b[off] = (byte)v;
        b[off + 1] = (byte)(v >> 8);
    }

    private static void WriteU32(byte[] b, int off, uint v)
    {
        b[off] = (byte)v;
        b[off + 1] = (byte)(v >> 8);
        b[off + 2] = (byte)(v >> 16);
        b[off + 3] = (byte)(v >> 24);
    }

    private static byte[] MakeAnchor(int vdsLba)
    {
        var a = BlankSector();
        WriteU16(a, 0, 2);          // AVDP tag
        WriteU32(a, 16, (uint)vdsLba);
        WriteU32(a, 20, 16);        // VDS 长度（扇区数）
        return a;
    }

    private static byte[] MakeLvdBlock(ushort revision, string label)
    {
        var vds = new byte[Sector];
        WriteU16(vds, 0, 9);        // LVD tag
        var domain = System.Text.Encoding.ASCII.GetBytes("OSTA UDF Compliant");
        Array.Copy(domain, 0, vds, 196, domain.Length);
        WriteU16(vds, 228, revision);
        // dstring：0x10 + UTF-16BE
        vds[32] = 0x10;
        var chars = System.Text.Encoding.BigEndianUnicode.GetBytes(label);
        Array.Copy(chars, 0, vds, 33, Math.Min(chars.Length, 124));
        return vds;
    }

    [Fact]
    public void BlankSector_IsDetectedAsBlank()
    {
        var result = UdfProbe.Probe((_, _) => BlankSector());
        Assert.Equal(ProbeKind.Blank, result.Kind);
    }

    [Fact]
    public void Udf201_IsDetectedWithVolumeLabel()
    {
        var anchor = MakeAnchor(256);
        var lvd = MakeLvdBlock(0x0201, "MYDISC");
        var result = UdfProbe.Probe((lba, _) => lba == 16 ? anchor : lvd);
        Assert.Equal(ProbeKind.Udf201, result.Kind);
        Assert.True(result.IsUdf201);
        Assert.Equal("MYDISC", result.VolumeLabel);
        Assert.Equal((ushort)0x0201, result.Revision);
    }

    [Fact]
    public void Udf250_IsDetectedAsOther_NotReady()
    {
        var anchor = MakeAnchor(256);
        var lvd = MakeLvdBlock(0x0250, "WINVOL");
        var result = UdfProbe.Probe((lba, _) => lba == 16 ? anchor : lvd);
        Assert.Equal(ProbeKind.UdfOther, result.Kind);
        Assert.False(result.IsUdf201);
        Assert.Equal((ushort)0x0250, result.Revision);
    }

    [Fact]
    public void Iso9660_IsDetectedAsNonUdfData()
    {
        var iso = BlankSector();
        iso[0] = 0x01;
        iso[1] = (byte)'C'; iso[2] = (byte)'D'; iso[3] = (byte)'0'; iso[4] = (byte)'0'; iso[5] = (byte)'1';
        var result = UdfProbe.Probe((_, _) => iso);
        Assert.Equal(ProbeKind.NonUdfData, result.Kind);
    }

    [Fact]
    public void UnreadableDevice_ReturnsUnreadable()
    {
        var result = UdfProbe.Probe((_, _) => throw new IOException("no media"));
        Assert.Equal(ProbeKind.Unreadable, result.Kind);
    }
}

internal sealed class IOException : Exception
{
    public IOException(string message) : base(message) { }
}
