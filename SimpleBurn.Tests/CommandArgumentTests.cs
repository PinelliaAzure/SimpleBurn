using System.Linq;
using SimpleBurn.Models;
using SimpleBurn.Services;

namespace SimpleBurn.Tests;

/// <summary>锁定三端格式化/挂载参数组合（核心承诺：三端产出同一结构）。</summary>
public class CommandArgumentTests
{
    // ---------- macOS（mkisofs + growisofs 引擎）----------

    [Fact]
    public void MacGrowisofs_FirstSession_UsesZ_AndNoDvdCompat()
    {
        var args = MacGrowisofsDriver.BuildFirstSessionArguments("/dev/rdisk4", "simpleburn", "/tmp/stage").ToArray();

        Assert.Equal("-Z", args[0]);
        Assert.Equal("/dev/rdisk4", args[1]);
        Assert.Contains("-R", args);
        Assert.Contains("-J", args);
        Assert.Equal("SIMPLEBURN", args[args.ToList().IndexOf("-V") + 1]);
        // growisofs 参数里不能直接放 -input-charset：回退到 cdrtools 3.02a09 的 mkisofs 时
        // 会把中文 Joliet 名截断并补 NUL，Windows CDFS 整个目录枚举失败。
        // 字符集由 MKISOFS 包装脚本按实际生成器补（优先 xorriso -as mkisofs）。
        Assert.DoesNotContain("-input-charset", args);
        // 关键不变量：绝不能带 -dvd-compat，否则光盘会被封盘。
        Assert.DoesNotContain("-dvd-compat", args);
        Assert.Equal("/tmp/stage", args[^1]);
    }

    [Fact]
    public void MacGrowisofs_Append_UsesM_AndNoDvdCompat()
    {
        var args = MacGrowisofsDriver.BuildAppendSessionArguments("/dev/rdisk4", "SIMPLEBURN", "/tmp/stage").ToArray();

        Assert.Equal("-M", args[0]);
        Assert.Equal("/dev/rdisk4", args[1]);
        Assert.DoesNotContain("-Z", args);
        Assert.DoesNotContain("-dvd-compat", args);
        Assert.Equal("/tmp/stage", args[^1]);
    }

    [Fact]
    public void MacGrowisofs_IsoImage_WithoutSessionStart_NoOffset()
    {
        var args = MacGrowisofsDriver.BuildIsoArguments("/tmp/stage", "simpleburn", "/tmp/session.iso").ToArray();

        // 空白盘/首会话：extent 从 LBA 0 起算，不能带 -C。
        Assert.DoesNotContain("-C", args);
        Assert.Contains("-J", args);
        Assert.Equal("SIMPLEBURN", args[args.ToList().IndexOf("-V") + 1]);
        Assert.Equal("/tmp/session.iso", args[args.ToList().IndexOf("-o") + 1]);
        Assert.Equal("/tmp/stage", args[^1]);
    }

    [Fact]
    public void MacGrowisofs_IsoImage_WithSessionStart_OffsetsExtents()
    {
        var args = MacGrowisofsDriver.BuildIsoArguments("/tmp/stage", "simpleburn", "/tmp/session.iso", 475072).ToArray();
        var list = args.ToList();

        // 关键不变量：烧进第 N 会话的镜像必须带 -C 0,<该会话起点>，
        // 否则卷根仍指向盘头旧会话的数据（实测挂载只看到 sess1.bin）。
        int cIndex = list.IndexOf("-C");
        Assert.True(cIndex >= 0, "镜像必须带 -C 0,<新会话起点>");
        Assert.Equal("0,475072", args[cIndex + 1]);
        Assert.True(cIndex < list.IndexOf("-o"), "-C 必须在 -o 之前");
        Assert.DoesNotContain("-dvd-compat", args);
    }

    [Fact]
    public void MacGrowisofs_WrapperRedirectsStdinImageToTempFile()
    {
        string script = MacGrowisofsDriver.BuildMkisofsWrapperScript("/opt/homebrew/bin/mkisofs", "/dev/rdisk4");

        Assert.Contains("mktemp", script);
        Assert.Contains("cat > \"$tmp\"", script);
        Assert.Contains("-M|-dev", script);
        // 读完旧会话后立刻卸载卷，缩小「独占申请」被系统重新挂载打断的窗口。
        Assert.Contains("diskutil unmountDisk /dev/disk4", script);
        // 用完即删，避免残留上一会话镜像（曾累计 7GB）。
        Assert.Contains("[ -n \"$tmp\" ] && rm -f \"$tmp\"", script);
        Assert.DoesNotContain("exec ", script);
    }

    [Fact]
    public void MacGrowisofs_WrapperUsesXorrisoMkisofsPrefix()
    {
        string script = MacGrowisofsDriver.BuildMkisofsWrapperScript(
            "/opt/homebrew/bin/xorriso", "/dev/rdisk4",
            new[] { "-as", "mkisofs", "-input-charset", "utf-8" });

        // xorriso 必须进入 mkisofs 兼容模式并显式声明 UTF-8，否则中文名会被当成 Latin-1。
        Assert.Contains("'/opt/homebrew/bin/xorriso' '-as' 'mkisofs' '-input-charset' 'utf-8' \"${args[@]}\"", script);
        Assert.Contains("diskutil unmountDisk /dev/disk4", script);
    }

    [Fact]
    public void MacGrowisofs_LabelSanitized_AsciiUpper()
    {
        Assert.Equal("SIMPLEBURN", MacGrowisofsDriver.SanitizeLabel("simpleburn"));
        Assert.Equal("MYDISC", MacGrowisofsDriver.SanitizeLabel("my disc!"));
    }

    [Fact]
    public void MacGrowisofs_ParsesAppendableState()
    {
        const string text =
            "Disc status: appendable\n" +
            "Mounted Media: 11h, DVD-R Sequential\n" +
            "Track #1: 0\n" +
            "Track #2: 93952\n" +
            "Last Recorded Extent: 98255\n" +
            "Next Writable Address: 104416";

        var state = MacGrowisofsDriver.ParseMediaState(text);

        Assert.Equal("appendable", state.DiscStatus);
        Assert.True(state.HasData);
        Assert.True(state.IsAppendable);
        Assert.Equal(93952, MacGrowisofsDriver.LastSessionStart(state));
        Assert.Equal(104416, state.NextWritableAddress);
    }

    [Fact]
    public void MacGrowisofs_ParsesDriveIndex()
    {
        const string output =
            "   Vendor   Product           Rev   Bus SupportLevel  Interconnect\n" +
            "1  HL-DT-ST DVD-RAM GSA-H55L 1.03  USB Unsupported   USB\n" +
            "2  MATSHITA DVD-R   UJ-898  1.00  ATA Supported     ATA";

        Assert.Equal("1", MacGrowisofsDriver.ParseDriveIndex(output));
    }

    [Fact]
    public void MacGrowisofs_ParsesCompletedDisc_AsNotAppendable()
    {
        const string text =
            "Disc status: complete\n" +
            "Mounted Media: 10h, DVD-ROM\n" +
            "Track #1: 0\n" +
            "Last Recorded Extent: 4288";

        var state = MacGrowisofsDriver.ParseMediaState(text);

        Assert.True(state.HasData);
        Assert.False(state.IsAppendable);
    }

    // ---------- Linux ----------

    [Fact]
    public void LinuxMkudffs_UsesUdf201_Sparable_BootareaErase()
    {
        var args = LinuxDiscService.BuildMkudffsArguments("/dev/sr0", "DVD-RW").ToArray();

        Assert.Equal("--media-type", args[0]);
        Assert.Equal("dvdrw", args[1]);
        Assert.True(args.ToList().IndexOf("--media-type") < args.ToList().IndexOf("--udfrev"));
        Assert.Equal("0x0201", args[args.ToList().IndexOf("--udfrev") + 1]);
        Assert.Contains("--spartable", args);
        Assert.Contains("--packetlen", args);
        Assert.Equal("erase", args[args.ToList().IndexOf("--bootarea") + 1]);
        Assert.Equal("/dev/sr0", args[^1]);
    }

    [Fact]
    public void LinuxMkudffs_DvdRam_UsesDvdramMediaType()
    {
        var args = LinuxDiscService.BuildMkudffsArguments("/dev/sr0", "DVD-RAM").ToArray();
        Assert.Equal("dvdram", args[1]);
    }

    [Theory]
    [InlineData("DVD-RW", true)]
    [InlineData("DVD+RW", true)] // 实现侧当前对 ±RW 都走 dvd+rw-format 预格式化
    [InlineData("DVD-RAM", false)]
    [InlineData("BD-RE", false)]
    [InlineData(null, false)]
    public void LinuxPreFormat_DvdRwAndPlusRw(string? media, bool expected)
    {
        Assert.Equal(expected, LinuxDiscService.NeedsPreFormat(media));
    }

    [Fact]
    public void LinuxMediaInfo_ParsesSuspendedBackgroundFormat()
    {
        string text = "READ DISC INFORMATION:\n  Disc status:\t\tcomplete\n  Number of Sessions:\t1\n  BG Format Status:\tsuspended\n";
        Assert.Contains("suspended", SimpleBurn.Services.LinuxDiscService.ParseBackgroundFormatStatus(text));
    }

    [Fact]
    public void LinuxMediaInfo_NoBackgroundFormatLine_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, SimpleBurn.Services.LinuxDiscService.ParseBackgroundFormatStatus("READ DISC INFORMATION:\n  Disc status:\tblank\n"));
        Assert.Equal(string.Empty, SimpleBurn.Services.LinuxDiscService.ParseBackgroundFormatStatus(null));
    }

    [Fact]
    public void LinuxMediaInfo_AppendableMultisession()
    {
        const string text =
            "GET [CURRENT] CONFIGURATION:\n" +
            " Mounted Media:         11h, DVD-R Sequential\n" +
            "READ DISC INFORMATION:\n" +
            " Disc status:           appendable\n" +
            " Number of Sessions:    26\n" +
            " State of Last Session: complete\n" +
            " Number of Tracks:      26\n" +
            "FABRICATED TOC:\n" +
            " Track#1  :             16\n" +
            " Track#27 :             505456";

        var info = LinuxDiscService.ParseMediaInfo(text);

        Assert.NotNull(info);
        Assert.Equal("DVD-R Sequential", info!.MediaType);
        Assert.Equal(26, info.Sessions);
        Assert.False(info.Blank);
        Assert.True(info.Appendable);
    }

    [Fact]
    public void LinuxMediaInfo_BlankDisc()
    {
        const string text =
            " Mounted Media:         11h, DVD-RW Restricted Overwrite\n" +
            "READ DISC INFORMATION:\n" +
            " Disc status:           blank\n" +
            " Number of Sessions:    0";

        var info = LinuxDiscService.ParseMediaInfo(text);

        Assert.NotNull(info);
        Assert.True(info!.Blank);
        Assert.False(info.Appendable);
        Assert.Equal(0, info.Sessions);
    }

    [Fact]
    public void LinuxMediaInfo_ClosedDisc()
    {
        const string text = " Disc status:           complete\n Number of Sessions:    3";
        var info = LinuxDiscService.ParseMediaInfo(text);
        Assert.NotNull(info);
        Assert.False(info!.Appendable);
        Assert.False(info.Blank);
        Assert.Equal(3, info.Sessions);
    }

    [Fact]
    public void LinuxMediaInfo_Garbage_ReturnsNull() =>
        Assert.Null(LinuxDiscService.ParseMediaInfo("no optical device here"));

    [Fact]
    public void MediaInfoToc_UsesTrackStartAddresses()
    {
        const string output =
            "INQUIRY:                [HL-DT-ST][DVDRAM DB65SL1][1.01]\n" +
            "READ DISC INFORMATION:\n" +
            "\tDisc status:           appendable\n" +
            "\tNumber of Sessions:    2\n" +
            "READ TRACK INFORMATION[#1]:\n" +
            "\tTrack Start Address:   0*2KB\n" +
            "\tTrack Size:            1205*2KB\n" +
            "READ TRACK INFORMATION[#2]:\n" +
            "\tTrack Start Address:   93952*2KB\n" +
            "\tTrack Size:            6000*2KB\n" +
            "FABRICATED TOC:\n" +
            "\tTrack#1  :             16\n" +
            "\tTrack#2  :          93968\n";

        var toc = IsoSessionReader.ParseMediaInfoToc(output);

        Assert.NotNull(toc);
        Assert.Equal(new[] { 0, 93952 }, toc!.Value.starts);
        Assert.Equal(93952 + 6000, toc.Value.lastExtent);
    }

    [Fact]
    public void MediaInfoToc_FallsBackToFabricatedTocMinus16()
    {
        const string output =
            "FABRICATED TOC:\n" +
            "\tTrack#1  :             16\n" +
            "\tTrack#2  :          93968\n" +
            "\tTrack#3  :         100832\n";

        var toc = IsoSessionReader.ParseMediaInfoToc(output);

        Assert.NotNull(toc);
        Assert.Equal(new[] { 0, 93952, 100816 }, toc!.Value.starts);
    }

    [Fact]
    public void MediaInfoToc_EmptyDrive_ReturnsNull() =>
        Assert.Null(IsoSessionReader.ParseMediaInfoToc("INQUIRY: [HL-DT-ST][DVDRAM][1.01]\nNO MEDIA\n"));

    // ---------- Linux 写盘（growisofs 链路）----------

    [Theory]
    [InlineData("0,475072", 475072)]
    [InlineData(" 0 , 475072 ", 475072)]
    [InlineData("0,0", 0)]
    [InlineData("0", 0)]
    [InlineData("", 0)]
    [InlineData("garbage,", 0)]
    public void LinuxGrowisofs_ParseNextStart_ReadsSecondField(string cparm, int expected) =>
        Assert.Equal(expected, LinuxDiscService.ParseNextStart(cparm));

    [Theory]
    [InlineData("DVD-R Sequential", true)]
    [InlineData("DVD+R", true)]
    [InlineData("CD-R", true)]
    [InlineData("DVD-RW Restricted Overwrite", false)]
    [InlineData("DVD+RW", false)]
    [InlineData("DVD-RAM", false)]
    public void LinuxGrowisofs_WriteOnceMedia_UsesIsoSessions(string mediaType, bool expected)
    {
        var device = new DiscDevice
        {
            DevicePath = "/dev/sr0",
            DisplayName = "test",
            MediaType = mediaType
        };

        Assert.Equal(expected, LinuxDiscService.ShouldUseIsoSessions(device));
    }

    // ---------- Linux 可擦写盘（整盘重写，口径同 mac 2.5.1）----------

    [Fact]
    public void LinuxDisc_HeadSignature_MissingDeviceUnreadable()
    {
        Assert.Equal("unreadable",
            SimpleBurn.Services.LinuxDiscService.ReadHeadSignatureHex("/dev/definitely-not-a-device"));
    }

    [Fact]
    public void LinuxDisc_HasIso9660AtHead_MissingDeviceReturnsFalse()
    {
        Assert.False(SimpleBurn.Services.LinuxDiscService.HasIso9660AtHead("/dev/definitely-not-a-device"));
    }

    [Fact]
    public void LinuxDisc_ClearHead_ClearsFirst64KB()
    {
        var args = SimpleBurn.Services.LinuxDiscService.BuildClearHeadArguments("/dev/sr0");
        Assert.Contains("if=/dev/zero", args);
        Assert.Contains("of=/dev/sr0", args);
        Assert.Contains("bs=32768", args);
        Assert.Contains("count=2", args);
    }

    [Fact]
    public void LinuxDisc_BlankArguments_FastBlankOnDevice()
    {
        var args = SimpleBurn.Services.LinuxDiscService.BuildBlankArguments("/dev/sr0");
        Assert.Contains("dev=/dev/sr0", args);
        Assert.Contains("blank=fast", args);
    }

    [Fact]
    public void LinuxDisc_ClosedRewritable_MapsToRewritable()
    {
        var info = new LinuxDiscService.MediaInfo("DVD-RW Sequential", 3, Blank: false, Appendable: false);
        Assert.Equal(DiscState.Rewritable, LinuxDiscService.StateFromMediaInfo(info, info.MediaType));
    }

    [Fact]
    public void LinuxDisc_ClosedWriteOnce_MapsToNotRewritable()
    {
        var info = new LinuxDiscService.MediaInfo("DVD-R Sequential", 5, Blank: false, Appendable: false);
        Assert.Equal(DiscState.NotRewritable, LinuxDiscService.StateFromMediaInfo(info, info.MediaType));
    }

    [Fact]
    public void LinuxDisc_OpenDisc_MapsToAppendable()
    {
        var info = new LinuxDiscService.MediaInfo("DVD-R Sequential", 2, Blank: false, Appendable: true);
        Assert.Equal(DiscState.ReadyUdf201, LinuxDiscService.StateFromMediaInfo(info, info.MediaType));
    }

    [Fact]
    public void LinuxDisc_Blank_MapsToBlank()
    {
        var info = new LinuxDiscService.MediaInfo("DVD+RW", 0, Blank: true, Appendable: false);
        Assert.Equal(DiscState.Blank, LinuxDiscService.StateFromMediaInfo(info, info.MediaType));
    }

    [Fact]
    public void LinuxDisc_BlankArguments_UsesBlankFast_AndNoEject()
    {
        var args = LinuxDiscService.BuildBlankArguments("/dev/sr0").ToArray();

        Assert.Contains("dev=/dev/sr0", args);
        Assert.Contains("blank=fast", args); // 快擦除：不重写整盘，也不弹盘
        Assert.DoesNotContain("eject", args);
        Assert.DoesNotContain("-eject", args);
    }

    // ---------- Windows ----------

    [Fact]
    public void WindowsFormat_UsesUdf201_FullFormatNoQuick()
    {
        var args = WindowsDiscService.BuildFormatArguments("D:\\").ToArray();

        Assert.Equal("D:", args[0]);
        Assert.Contains("/FS:UDF", args);
        Assert.Contains("/R:2.01", args);
        Assert.Contains("/Y", args);
        Assert.DoesNotContain("/Q", args); // 快速格式化会让结构不完整，绝不能出现
    }
}
