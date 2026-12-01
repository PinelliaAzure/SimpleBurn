using System.IO;
using SimpleBurn.Services;

namespace SimpleBurn.Tests;

public class FileSafetyTests
{
    [Fact]
    public void RewritableMedia_IncludesDvdRw_DvdPlusRw_DvdRam()
    {
        Assert.True(MediaSemantics.IsRewritable("DVD-RW"));
        Assert.True(MediaSemantics.IsRewritable("DVD+RW"));
        Assert.True(MediaSemantics.IsRewritable("DVD-RAM"));
        Assert.True(MediaSemantics.IsRewritable("BD-RE"));
    }

    [Fact]
    public void WriteOnceMedia_IsNotRewritable()
    {
        Assert.False(MediaSemantics.IsRewritable("DVD-R"));
        Assert.False(MediaSemantics.IsRewritable("CD-R"));
        Assert.True(MediaSemantics.IsWriteOnce("DVD-R"));
        Assert.True(MediaSemantics.IsWriteOnce("DVD+R"));
        Assert.True(MediaSemantics.IsWriteOnce("BD-R"));
    }

    [Fact]
    public void PacketMedia_IsCdRw_AndDvdRw_Only()
    {
        Assert.True(MediaSemantics.IsPacketMedia("DVD-RW"));
        Assert.True(MediaSemantics.IsPacketMedia("CD-RW"));
        Assert.False(MediaSemantics.IsPacketMedia("DVD+RW"));
        Assert.False(MediaSemantics.IsPacketMedia("DVD-RAM"));
        Assert.False(MediaSemantics.IsPacketMedia("BD-RE"));
        Assert.False(MediaSemantics.IsPacketMedia(null));
    }

    [Fact]
    public void UniquePath_GivesSuffix_WhenFileExists()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sb_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "report.txt");
            File.WriteAllText(file, "old");

            string unique = UdfWriterBase.UniquePath(file);

            Assert.NotEqual(file, unique);
            Assert.True(File.Exists(file), "原文件必须保留");
            Assert.EndsWith(".txt", unique);
            Assert.Contains("report_", Path.GetFileName(unique));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void UniquePath_ReturnsSame_WhenNoConflict()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sb_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "new.txt");
            Assert.Equal(file, UdfWriterBase.UniquePath(file));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SanitizeLabel_KeepsAsciiOnly_Max16()
    {
        Assert.Equal("SIMPLEBURN", UdfWriterBase.SanitizeLabel(null));
        Assert.Equal("ABC_123-XYZ", UdfWriterBase.SanitizeLabel("ABC_123-XYZ"));
        Assert.Equal("ABCDEFGHIJKLMNOP", UdfWriterBase.SanitizeLabel("ABCDEFGHIJKLMNOPQRST"));
        Assert.Equal("SIMPLEBURN", UdfWriterBase.SanitizeLabel("中文"));
    }
}
