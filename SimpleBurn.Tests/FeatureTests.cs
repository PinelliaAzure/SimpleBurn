using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SimpleBurn.Models;
using SimpleBurn.Services;
using Xunit;

namespace SimpleBurn.Tests;

/// <summary>1.3.0 新功能：ISO 直烧参数、速度参数、文件名兼容性检查、会话目录解析。</summary>
public class FeatureTests
{
    // ---------- ISO 直烧参数 ----------

    [Fact]
    public void MacGrowisofs_IsoBurn_UsesDevEqualsImage()
    {
        var args = MacGrowisofsDriver.BuildIsoBurnArguments("/dev/rdisk4", "/tmp/movie.iso").ToArray();

        Assert.Equal(new[] { "-Z", "/dev/rdisk4=/tmp/movie.iso" }, args);
        Assert.DoesNotContain("-dvd-compat", args);
    }

    [Fact]
    public void MacGrowisofs_Speed_PrependedBeforeZ()
    {
        var args = MacGrowisofsDriver.BuildFirstSessionArguments("/dev/rdisk4", "SIMPLEBURN", "/tmp/stage", speed: 4).ToArray();

        Assert.Equal(new[] { "-speed", "4", "-Z", "/dev/rdisk4" }, args[..4]);
        Assert.DoesNotContain("-dvd-compat", args);
    }

    [Fact]
    public void MacGrowisofs_SpeedZero_NoSpeedArgument()
    {
        var args = MacGrowisofsDriver.BuildIsoBurnArguments("/dev/rdisk4", "/tmp/movie.iso", speed: 0).ToArray();
        Assert.DoesNotContain("-speed", args);

        var appendArgs = MacGrowisofsDriver.BuildAppendSessionArguments("/dev/rdisk4", "SIMPLEBURN", "/tmp/stage", speed: 8).ToArray();
        Assert.Equal("-speed", appendArgs[0]);
        Assert.Equal("8", appendArgs[1]);
        Assert.Equal("-M", appendArgs[2]);
    }

    // ---------- 文件名兼容性检查 ----------

    private static PendingFile FileItem(string path) => new()
    {
        Path = path,
        Name = Path.GetFileName(path.TrimEnd('/')),
        IsDirectory = false,
        SizeBytes = 1
    };

    [Fact]
    public void NameChecker_LongComponent_Warns()
    {
        string longName = new string('a', 65) + ".txt";
        var warnings = NameCompatibilityChecker.Check(new[] { FileItem("/tmp/" + longName) });
        Assert.Contains(warnings, w => w.Contains("64") && w.Contains(longName));
    }

    [Fact]
    public void NameChecker_WindowsInvalidChar_Warns()
    {
        var warnings = NameCompatibilityChecker.Check(new[] { FileItem("/tmp/re:port.txt") });
        Assert.Contains(warnings, w => w.Contains("Windows 不兼容字符"));
    }

    [Fact]
    public void NameChecker_TrailingDot_Warns()
    {
        var warnings = NameCompatibilityChecker.Check(new[] { FileItem("/tmp/abc.") });
        Assert.Contains(warnings, w => w.Contains("点结尾"));
    }

    [Fact]
    public void NameChecker_CleanNames_NoWarnings()
    {
        var warnings = NameCompatibilityChecker.Check(new[]
        {
            FileItem("/tmp/报告2026.docx"),
            FileItem("/tmp/照片 集/IMG_0001.jpg"),
        });
        Assert.Empty(warnings);
    }

    [Fact]
    public void NameChecker_DepthLimit_DirectoryBounded()
    {
        // 构造 10 层目录（真实存在，让 EnumerateRelativePaths 能走到）。
        string root = Path.Combine(Path.GetTempPath(), "sb-depth-" + Guid.NewGuid().ToString("N")[..8]);
        string deep = root;
        for (int i = 0; i < 10; i++) deep = Path.Combine(deep, "层" + i);
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "file.txt"), "x");
        try
        {
            var item = new PendingFile { Path = root, Name = Path.GetFileName(root), IsDirectory = true, SizeBytes = 0 };
            var warnings = NameCompatibilityChecker.Check(new[] { item });
            Assert.Contains(warnings, w => w.Contains("层级过深"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NameChecker_WarningsCappedAtTen()
    {
        var files = Enumerable.Range(0, 30)
            .Select(i => FileItem($"/tmp/bad:file{i}.txt"))
            .ToList();
        var warnings = NameCompatibilityChecker.Check(files);
        Assert.True(warnings.Count <= 10);
    }

    // ---------- ISO 9660 目录解析（合成数据） ----------

    private static byte[] MakePvd(string label, int rootLba, int rootSize, int spaceSize = 0)
    {
        var sector = new byte[IsoSessionReader.SectorSize];
        sector[0] = 1;
        Encoding.ASCII.GetBytes("CD001").CopyTo(sector, 1);
        Encoding.ASCII.GetBytes(label.PadRight(32)[..32]).CopyTo(sector, 40);
        // 卷空间大小（偏移 80，both-endian：80-83 LE、84-87 BE，与真实 ISO 一致）
        sector[80] = (byte)spaceSize;
        sector[81] = (byte)(spaceSize >> 8);
        sector[82] = (byte)(spaceSize >> 16);
        sector[83] = (byte)(spaceSize >> 24);
        sector[84] = (byte)(spaceSize >> 24);
        sector[85] = (byte)(spaceSize >> 16);
        sector[86] = (byte)(spaceSize >> 8);
        sector[87] = (byte)spaceSize;
        // 根目录记录（偏移 156）：长度 34、LBA、大小、flags=2（目录）
        sector[156] = 34;
        sector[158] = (byte)rootLba;
        sector[159] = (byte)(rootLba >> 8);
        sector[160] = (byte)(rootLba >> 16);
        sector[161] = (byte)(rootLba >> 24);
        sector[166] = (byte)rootSize;
        sector[167] = (byte)(rootSize >> 8);
        sector[181] = 2; // 156+25 = flags：目录
        Encoding.ASCII.GetBytes("20261201090000" + "00" + "\x08\x00").CopyTo(sector, 813);
        return sector;
    }

    private static byte[] MakeDirectory(params (string Name, int Lba, int Size, bool IsDir)[] entries)
    {
        var data = new List<byte>();
        foreach (var (name, lba, size, isDir) in entries)
        {
            byte nameLength = (byte)Encoding.ASCII.GetByteCount(name);
            int recordLength = 33 + nameLength + (nameLength % 2 == 0 ? 1 : 0);
            var record = new byte[recordLength];
            record[0] = (byte)recordLength;
            record[2] = (byte)lba;
            record[3] = (byte)(lba >> 8);
            record[4] = (byte)(lba >> 16);
            record[5] = (byte)(lba >> 24);
            record[10] = (byte)size;
            record[11] = (byte)(size >> 8);
            record[25] = isDir ? (byte)2 : (byte)0;
            record[32] = nameLength;
            Encoding.ASCII.GetBytes(name).CopyTo(record, 33);
            data.AddRange(record);
        }
        // 补齐到 2048（记录间 length==0 会跳到下一扇区边界）。
        var sector = new byte[IsoSessionReader.SectorSize];
        data.CopyTo(sector, 0);
        return sector;
    }

    [Fact]
    public void IsoSessionReader_ParseDirectory_ParsesNamesAndTypes()
    {
        byte[] data = MakeDirectory(
            ("\0", 100, 2048, true),
            ("\x01", 90, 2048, true),
            ("README.TXT;1", 200, 1234, false),
            ("报告.TXT;1", 300, 456, false), // ISO 模式下按 ASCII 解，字节会被丢 —— 用 Joliet 才有中文
            ("DATA.DAT;1", 400, 789, false));

        var records = IsoSessionReader.ParseDirectory(data, joliet: false);

        // 自引用/父目录被过滤，名字剥掉 ";1"
        Assert.Equal(3, records.Count);
        Assert.Equal("README.TXT", records[0].Name);
        Assert.Equal(200, records[0].Lba);
        Assert.False(records[0].IsDirectory);
        Assert.Equal("DATA.DAT", records[2].Name);
    }

    [Fact]
    public void IsoSessionReader_JolietNames_DecodedAsUtf16Be()
    {
        // Joliet 名字是 UTF-16BE："报告.TXT"
        string name = "报告.TXT";
        byte[] nameBytes = Encoding.BigEndianUnicode.GetBytes(name);
        var record = new byte[33 + nameBytes.Length + 1];
        record[0] = (byte)record.Length;
        int lba = 512;
        record[2] = (byte)lba; record[3] = (byte)(lba >> 8);
        record[10] = 42;
        record[25] = 0;
        record[32] = (byte)nameBytes.Length;
        nameBytes.CopyTo(record, 33);
        var sector = new byte[IsoSessionReader.SectorSize];
        record.CopyTo(sector, 0);

        var records = IsoSessionReader.ParseDirectory(sector, joliet: true);

        Assert.Single(records);
        Assert.Equal(name, records[0].Name);
    }

    [Fact]
    public void IsoSessionReader_ReadSessions_EndToEnd_FromSyntheticDisc()
    {
        // 合成一张两会话的"光盘"镜像：
        //   会话 1 起点 LBA 0   → PVD 在 16，根目录在 100，含 A.TXT
        //   会话 2 起点 LBA 20  → PVD 在 36，根目录在 120，含 B.TXT
        //   lastRecordedExtent = 40
        string imagePath = Path.Combine(Path.GetTempPath(), "sb-iso-" + Guid.NewGuid().ToString("N")[..8] + ".img");
        try
        {
            using (var writer = new FileStream(imagePath, FileMode.Create, FileAccess.Write))
        {
            void WriteSector(int lba, byte[] data)
            {
                writer.Seek(lba * IsoSessionReader.SectorSize, SeekOrigin.Begin);
                writer.Write(data, 0, data.Length);
            }

            WriteSector(16, MakePvd("ONE", 100, IsoSessionReader.SectorSize));
            WriteSector(36, MakePvd("TWO", 120, IsoSessionReader.SectorSize));
            WriteSector(100, MakeDirectory(
                ("\0", 100, 2048, true),
                ("\x01", 100, 2048, true),
                ("A.TXT;1", 150, 10, false)));
            WriteSector(120, MakeDirectory(
                ("\0", 120, 2048, true),
                ("\x01", 120, 2048, true),
                ("B.TXT;1", 160, 20, false)));
        }

        var sessions = IsoSessionReader.ReadSessions(imagePath, new[] { 0, 20 }, 40);

        Assert.Equal(2, sessions.Count);

        Assert.Equal(1, sessions[0].Index);
        Assert.Equal(0, sessions[0].StartLba);
        Assert.Equal(20L * 2048, sessions[0].SizeBytes);
        Assert.Equal("ONE", sessions[0].VolumeLabel);
        Assert.Equal("2026-12-01 09:00", sessions[0].RecordedAt);
        Assert.True(sessions[0].FileListComplete);
        Assert.Equal(new[] { "A.TXT" }, sessions[0].Files);

        Assert.Equal(2, sessions[1].Index);
        Assert.Equal(20, sessions[1].StartLba);
        Assert.Equal(21L * 2048, sessions[1].SizeBytes);
        Assert.Equal("TWO", sessions[1].VolumeLabel);
        Assert.Equal(new[] { "B.TXT" }, sessions[1].Files);
        }
        finally
        {
            try { File.Delete(imagePath); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void IsoSessionReader_ScanSessionStarts_ChainsPvdsAcrossSessionGap()
    {
        // 模拟真实 DVD-R 多会话布局：会话间隙 ~6750 扇区。
        //   会话 1 起点 0     ：PVD@16（spaceSize=100），根目录@100 → A.TXT
        //   会话 2 起点 6850  ：PVD@6866（spaceSize=50），根目录@6950 → B.TXT
        string imagePath = Path.Combine(Path.GetTempPath(), "sb-scan-" + Guid.NewGuid().ToString("N")[..8] + ".img");
        int session2Start = 100 + 6750;
        int session2Pvd = session2Start + 16;
        int session2Root = session2Pvd + 84;
        try
        {
            using (var writer = new FileStream(imagePath, FileMode.Create, FileAccess.Write))
            {
                void WriteSector(int lba, byte[] data)
                {
                    writer.Seek(lba * IsoSessionReader.SectorSize, SeekOrigin.Begin);
                    writer.Write(data, 0, data.Length);
                }

                WriteSector(16, MakePvd("ONE", 100, IsoSessionReader.SectorSize, spaceSize: 100));
                WriteSector(100, MakeDirectory(
                    ("\0", 100, 2048, true),
                    ("\x01", 100, 2048, true),
                    ("A.TXT;1", 150, 10, false)));
                WriteSector(session2Pvd, MakePvd("TWO", session2Root, IsoSessionReader.SectorSize, spaceSize: 50));
                WriteSector(session2Root, MakeDirectory(
                    ("\0", session2Root, 2048, true),
                    ("\x01", session2Root, 2048, true),
                    ("B.TXT;1", 160, 20, false)));
            }

            var starts = IsoSessionReader.ScanSessionStarts(imagePath, 2, out int lastExtent);

            Assert.Equal(new[] { 0, session2Start }, starts);
            Assert.Equal(session2Start + 50, lastExtent);

            var sessions = IsoSessionReader.ReadSessions(imagePath, starts, lastExtent);
            Assert.Equal(2, sessions.Count);
            Assert.Equal("ONE", sessions[0].VolumeLabel);
            Assert.Equal(new[] { "A.TXT" }, sessions[0].Files);
            Assert.Equal("TWO", sessions[1].VolumeLabel);
            Assert.Equal(new[] { "B.TXT" }, sessions[1].Files);
        }
        finally
        {
            try { File.Delete(imagePath); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void IsoSessionReader_JolietRealDirectory_SelfParentFilteredAndNamesClean()
    {
        // 按真实 mkisofs Joliet 根目录的字节形状构造（对拍 /dev/disk4 会话 1 @LBA29）：
        //   "."  长度 34、nameLength=1、字节 0x00
        //   ".." 长度 34、nameLength=1、字节 0x01
        //   "sess1.bin" 记录长度 52、nameLength=18、UTF-16BE
        // 修复前：0x00/0x01 会被 BigEndianUnicode 解成 U+FFFD，父目录被当成子目录无限递归。
        var data = new List<byte>();

        byte[] SelfParent(int lba, byte marker)
        {
            var r = new byte[34];
            r[0] = 34;
            r[2] = (byte)lba; r[3] = (byte)(lba >> 8); r[4] = (byte)(lba >> 16); r[5] = (byte)(lba >> 24);
            r[10] = 0x08; // 2048
            r[25] = 2;
            r[32] = 1;
            r[33] = marker;
            return r;
        }

        data.AddRange(SelfParent(29, 0x00));
        data.AddRange(SelfParent(29, 0x01));
        byte[] nameBytes = Encoding.BigEndianUnicode.GetBytes("sess1.bin");
        var file = new byte[52];
        file[0] = 52;
        file[2] = 31; file[3] = 0; file[4] = 0; file[5] = 0;
        file[32] = (byte)nameBytes.Length;
        nameBytes.CopyTo(file, 33);
        data.AddRange(file);

        var sector = new byte[IsoSessionReader.SectorSize];
        data.CopyTo(sector, 0);

        var records = IsoSessionReader.ParseDirectory(sector, joliet: true);

        Assert.Single(records);
        Assert.Equal("sess1.bin", records[0].Name);
        Assert.False(records[0].IsDirectory);
    }

    [Fact]
    public void IsoSessionReader_VolumeSpaceSize_ReadsLittleEndianHalf()
    {
        // 真实 PVD dump（GSESS1）：80-83 = b5 04 00 00（LE=1205）、84-87 = 00 00 04 b5（BE）。
        string imagePath = Path.Combine(Path.GetTempPath(), "sb-le-" + Guid.NewGuid().ToString("N")[..8] + ".img");
        try
        {
            using (var writer = new FileStream(imagePath, FileMode.Create, FileAccess.Write))
            {
                writer.Seek(16 * IsoSessionReader.SectorSize, SeekOrigin.Begin);
                writer.Write(MakePvd("GSESS1", 28, IsoSessionReader.SectorSize, spaceSize: 1205), 0, IsoSessionReader.SectorSize);
            }

            using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var volume = IsoSessionReader.ReadVolume(stream, 0);

            Assert.NotNull(volume);
            Assert.Equal(1205, volume.Value.SpaceSize);
        }
        finally
        {
            try { File.Delete(imagePath); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void IsoSessionReader_ScanSessionStarts_SingleSession()
    {
        string imagePath = Path.Combine(Path.GetTempPath(), "sb-scan1-" + Guid.NewGuid().ToString("N")[..8] + ".img");
        try
        {
            using (var writer = new FileStream(imagePath, FileMode.Create, FileAccess.Write))
            {
                writer.Seek(16 * IsoSessionReader.SectorSize, SeekOrigin.Begin);
                writer.Write(MakePvd("ONLY", 100, IsoSessionReader.SectorSize, spaceSize: 200), 0, IsoSessionReader.SectorSize);
            }

            var starts = IsoSessionReader.ScanSessionStarts(imagePath, 1, out int lastExtent);

            Assert.Equal(new[] { 0 }, starts);
            Assert.Equal(200, lastExtent);
        }
        finally
        {
            try { File.Delete(imagePath); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void DiskEntry_BadgeFor_FolderShowsDirectory()
    {
        Assert.Equal("目录", DiskEntry.BadgeFor("gate0-cd", isDirectory: true));
        Assert.Equal("文件", DiskEntry.BadgeFor("gate0-cd", isDirectory: false));
        Assert.Equal("ISO", DiskEntry.BadgeFor("gate0-cd.iso", isDirectory: false));
    }
}
