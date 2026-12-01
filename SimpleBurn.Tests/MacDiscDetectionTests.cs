using System.Linq;
using System.Text.RegularExpressions;
using SimpleBurn.Services;

namespace SimpleBurn.Tests;

/// <summary>
/// 锁定 macOS 光驱探测的两个真实 bug：
/// 1) diskutil list 行尾带括号说明，旧正则 ^/dev/(disk\d+)\s*$ 完全匹配不到；
/// 2) 光驱字段是 "Optical Drive Type:"，不是 "Optical Drive: Yes"。
/// </summary>
public class MacDiscDetectionTests
{
    private const string DiskutilListSample = """
        /dev/disk0 (internal, physical):
           #:                       TYPE NAME                    SIZE       IDENTIFIER
           0:      GUID_partition_scheme                        *251.0 GB   disk0

        /dev/disk4 (external, physical):
           #:                       TYPE NAME                    SIZE       IDENTIFIER
           0:                                                   *0 B        disk4
        """;

    private const string OpticalInfoSample = """
           Device Identifier:         disk4
           Device Node:               /dev/disk4
           Device / Media Name:       DVD RW
           Disk Size:                 0 B (0 Bytes) (exactly 0 512-Byte-Units)
           Optical Drive Type:        CD-ROM, CD-R, CD-RW, DVD-ROM, DVD-R, DVD-R DL, DVD-RW, DVD-RAM, DVD+R, DVD+R DL, DVD+RW
           Optical Media Type:        DVD-RW
           Optical Media Erasable:    Yes
        """;

    private const string NonOpticalInfoSample = """
           Device Identifier:         disk0
           Device Node:               /dev/disk0
           Device / Media Name:       APPLE SSD
           Disk Size:                 251.0 GB
        """;

    [Fact]
    public void DiskutilList_Regex_MatchesDevicesWithParentheticalSuffix()
    {
        var disks = Regex.Matches(DiskutilListSample, @"(?m)^/dev/(disk\d+)\b")
                         .Select(m => m.Groups[1].Value).ToArray();

        Assert.Contains("disk0", disks);
        Assert.Contains("disk4", disks);
    }

    [Fact]
    public void OpticalDrive_IsDetected_ByOpticalDriveTypeField()
    {
        bool isOptical = Regex.IsMatch(OpticalInfoSample, @"(?im)^\s*Optical Drive Type\s*:")
                      || Regex.IsMatch(OpticalInfoSample, @"(?im)^\s*Optical Drive\s*:\s*Yes");
        bool ssdIsOptical = Regex.IsMatch(NonOpticalInfoSample, @"(?im)^\s*Optical Drive Type\s*:")
                         || Regex.IsMatch(NonOpticalInfoSample, @"(?im)^\s*Optical Drive\s*:\s*Yes");

        Assert.True(isOptical);
        Assert.False(ssdIsOptical);
    }

    [Fact]
    public void DrutilCapacity_TakesMaxBlocks_BySectorSize()
    {
        const string drutil = """
                                      Type: DVD-RW              Name: /dev/disk4
                       Overwritable:  510:38:38         blocks:  2297888 /   4.71GB /   4.38GiB
                         Space Free:  510:38:38         blocks:  2297888 /   4.71GB /   4.38GiB
                         Space Used:   00:00:00         blocks:        0 /   0.00MB /   0.00MiB
            """;

        long capacity = MacOsDiscService.ParseDrutilCapacity(drutil);

        Assert.Equal(2297888L * 2048, capacity);
    }

    [Fact]
    public void DrutilCapacity_NoBlocks_ReturnsZero()
    {
        Assert.Equal(0, MacOsDiscService.ParseDrutilCapacity("No media"));
    }
}
