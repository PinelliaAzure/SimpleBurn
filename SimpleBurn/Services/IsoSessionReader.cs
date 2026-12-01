using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

using SimpleBurn.Models;

namespace SimpleBurn.Services;

/// <summary>
/// 直接从裸设备读取每个会话的 ISO 9660 / Joliet 卷描述与目录树。
/// macOS 挂载器只挂第一会话，这里绕过挂载器，让「会话历史」能看到盘上全部内容。
/// 读不到设备（无授权等）时降级为只报会话位置，不抛异常。
/// </summary>
public static class IsoSessionReader
{
    public const int SectorSize = 2048;

    private const int MaxDepth = 5;
    private const int MaxFiles = 300;
    private const int MaxDirectoryBytes = 4 * 1024 * 1024;

    /// <summary>读取全部会话。设备读不了时 FileListComplete=false，只保留位置信息。</summary>
    public static IReadOnlyList<DiscSession> ReadSessions(
        string rawDevice, IReadOnlyList<int> trackStarts, int lastRecordedExtent)
    {
        var sessions = new List<DiscSession>();
        if (trackStarts.Count == 0) return sessions;

        FileStream? stream = null;
        try
        {
            // FileShare.ReadWrite：挂载状态下也允许打开裸设备普通读。
            stream = new FileStream(rawDevice, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                SectorSize, FileOptions.None);
        }
        catch
        {
            stream = null;
        }

        try
        {
            for (int i = 0; i < trackStarts.Count; i++)
            {
                int start = trackStarts[i];
                int end = i + 1 < trackStarts.Count ? trackStarts[i + 1] : lastRecordedExtent + 1;
                long sizeBytes = Math.Max(0, (long)(end - start) * SectorSize);

                string label = string.Empty;
                string recordedAt = string.Empty;
                var files = new List<string>();
                bool complete = false;

                if (stream is not null)
                {
                    try
                    {
                        var volume = ReadVolume(stream, start);
                        if (volume is not null)
                        {
                            label = volume.Value.Label;
                            recordedAt = volume.Value.RecordedAt;
                            // 会话间隙（~190MB）不属于任何会话：优先用卷自报的空间大小当会话体积。
                            if (volume.Value.SpaceSize > 0)
                                sizeBytes = (long)volume.Value.SpaceSize * SectorSize;
                            WalkDirectory(stream, volume.Value.RootLba, volume.Value.RootSize, volume.Value.Joliet, files);
                            complete = true;
                        }
                    }
                    catch
                    {
                        complete = false;
                    }
                }

                sessions.Add(new DiscSession
                {
                    Index = i + 1,
                    StartLba = start,
                    SizeBytes = sizeBytes,
                    VolumeLabel = label,
                    RecordedAt = recordedAt,
                    Files = files,
                    FileListComplete = complete
                });
            }
        }
        finally
        {
            stream?.Dispose();
        }
        return sessions;
    }

    // ------------------------------------------------------------------
    // 卷描述符（PVD / Joliet SVD）
    // ------------------------------------------------------------------

    internal readonly record struct VolumeInfo(string Label, string RecordedAt, int RootLba, int RootSize, int SpaceSize, bool Joliet);

    /// <summary>读会话起始处的 PVD（sector+16）与 Joliet SVD（sector+17）。有 Joliet 时目录走 SVD 根。</summary>
    internal static VolumeInfo? ReadVolume(FileStream stream, int sessionStart)
    {
        byte[] pvd = ReadSectors(stream, sessionStart + 16, 1);
        if (!IsDescriptor(pvd, 1)) return null;

        // Joliet：类型 2 的补充卷描述符，转义序列在偏移 88（"%/@E" "%/C" "%/@"）。
        byte[]? svd = null;
        try
        {
            byte[] candidate = ReadSectors(stream, sessionStart + 17, 1);
            if (IsDescriptor(candidate, 2) && IsJolietEscape(candidate))
                svd = candidate;
        }
        catch { /* 没有 SVD 也没关系 */ }

        byte[] source = svd ?? pvd;
        bool joliet = svd is not null;
        string label = ReadLabel(source);
        string recordedAt = ReadRecordedAt(pvd);
        var root = ParseDirectoryRecord(source, 156, joliet);
        if (root is null || !root.Value.IsDirectory) return null;

        // 卷空间大小（偏移 80，both-endian：80-83 是 LE、84-87 是 BE）：本会话占用的扇区数。
        int spaceSize = pvd[80] | (pvd[81] << 8) | (pvd[82] << 16) | (pvd[83] << 24);
        return new VolumeInfo(label, recordedAt, root.Value.Lba, root.Value.Size, spaceSize, joliet);
    }

    // ------------------------------------------------------------------
    // 会话起点扫描（不依赖 dvd+rw-mediainfo：挂载时它拿不到裸设备）
    // ------------------------------------------------------------------

    /// <summary>
    /// DVD-R 会话间隙实测可达 ~190MB（真机 GSESS1→GSESS2 相距 92746 扇区），
    /// 扫描窗口给 256MB 余量；流式顺序读 + 时间预算兜底。
    /// </summary>
    private const int SessionGapScanSectors = 131072;
    private const int ScanChunkSectors = 256;
    private static readonly TimeSpan ScanTimeBudget = TimeSpan.FromSeconds(120);

    /// <summary>
    /// 链式扫描每个会话的卷描述符，返回各会话起始 LBA。
    /// 规则：会话 k 的 PVD（sessionStart+16）带卷空间大小 N，
    /// 下一会话起点在 N+1 之后 9500 扇区内的下一个 "CD001" 描述符处（其起点 = 描述符 LBA - 16）。
    /// 读不了设备时返回空表。
    /// </summary>
    public static IReadOnlyList<int> ScanSessionStarts(string rawDevice, int expectedSessions, out int lastExtent)
    {
        lastExtent = 0;
        var starts = new List<int>();
        int cursorSpace = 0;
        try
        {
            using var stream = new FileStream(rawDevice, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, 256 * 1024, FileOptions.None);

            int cursor = 0;
            while (starts.Count < Math.Clamp(expectedSessions, 1, 20))
            {
                var volume = ReadVolume(stream, cursor);
                if (volume is null) break;
                starts.Add(cursor);
                cursorSpace = volume.Value.SpaceSize;
                if (starts.Count >= expectedSessions) break;

                int? nextDescriptor = FindNextDescriptor(stream, cursor + cursorSpace + 1);
                if (nextDescriptor is null) break;
                cursor = nextDescriptor.Value - 16;
            }
        }
        catch
        {
            return Array.Empty<int>();
        }

        if (starts.Count > 0) lastExtent = starts[^1] + Math.Max(1, cursorSpace);
        return starts;
    }

    /// <summary>从 hint 起向后扫描下一个卷描述符（PVD/SVD），返回其 LBA；找不到或超预算返回 null。</summary>
    private static int? FindNextDescriptor(FileStream stream, int hint)
    {
        int lba = hint;
        int limit = hint + SessionGapScanSectors;
        var clock = Stopwatch.StartNew();
        while (lba < limit)
        {
            if (clock.Elapsed > ScanTimeBudget) return null;
            int count = Math.Min(ScanChunkSectors, limit - lba);
            byte[] data;
            try { data = ReadSectors(stream, lba, count); }
            catch { return null; }

            for (int i = 0; i < count; i++)
            {
                int off = i * SectorSize;
                if (off + SectorSize > data.Length) break;
                if (IsDescriptorAt(data, off, 1) || IsDescriptorAt(data, off, 2))
                    return lba + i;
            }
            lba += count;
        }
        return null;
    }

    private static bool IsDescriptorAt(byte[] data, int offset, byte type) =>
        data[offset] == type
        && data[offset + 1] == (byte)'C' && data[offset + 2] == (byte)'D'
        && data[offset + 3] == (byte)'0' && data[offset + 4] == (byte)'0'
        && data[offset + 5] == (byte)'1';

    private static bool IsDescriptor(byte[] sector, byte type) =>
        sector.Length >= SectorSize
        && sector[0] == type
        && sector[1] == (byte)'C' && sector[2] == (byte)'D'
        && sector[3] == (byte)'0' && sector[4] == (byte)'0' && sector[5] == (byte)'1';

    private static bool IsJolietEscape(byte[] sector)
    {
        // 偏移 88 起是转义序列（UCS-2 level）："%/@" "%/C" "%/E"
        return sector[88] == (byte)'%' && sector[89] == (byte)'/'
            && (sector[90] == (byte)'@' || sector[90] == (byte)'C' || sector[90] == (byte)'E');
    }

    private static string ReadLabel(byte[] descriptor)
    {
        // 偏移 40，32 字节卷标。Joliet 是 UTF-16BE，ISO 是 ASCII（右侧空格填充）。
        string raw = IsJolietEscape(descriptor)
            ? Encoding.BigEndianUnicode.GetString(descriptor, 40, 32)
            : Encoding.ASCII.GetString(descriptor, 40, 32);
        return raw.TrimEnd(' ', '\0').Trim();
    }

    private static string ReadRecordedAt(byte[] pvd)
    {
        // 偏移 813，17 字节："YYYYMMDDHHMMSSFF±偏移"。
        try
        {
            string raw = Encoding.ASCII.GetString(pvd, 813, 17);
            if (raw.Length >= 14 && long.TryParse(raw[..14], out _))
                return $"{raw[0..4]}-{raw[4..6]}-{raw[6..8]} {raw[8..10]}:{raw[10..12]}";
        }
        catch { /* ignore */ }
        return string.Empty;
    }

    // ------------------------------------------------------------------
    // 目录记录
    // ------------------------------------------------------------------

    internal readonly record struct DirRecord(string Name, int Lba, int Size, bool IsDirectory);

    /// <summary>解析一个目录扇区数据里的全部记录（ISO 或 Joliet 命名）。</summary>
    internal static IReadOnlyList<DirRecord> ParseDirectory(byte[] data, bool joliet)
    {
        var records = new List<DirRecord>();
        int offset = 0;
        while (offset < data.Length)
        {
            byte length = data[offset];
            if (length == 0)
            {
                // 记录不跨扇区：补齐到下一个 2048 边界。
                offset = ((offset / SectorSize) + 1) * SectorSize;
                continue;
            }
            if (offset + length > data.Length) break;
            var record = ParseDirectoryRecord(data, offset, joliet);
            if (record is not null && !IsSelfOrParent(record.Value.Name)) records.Add(record.Value);
            offset += length;
        }
        return records;
    }

    private static DirRecord? ParseDirectoryRecord(byte[] data, int offset, bool joliet)
    {
        byte length = data[offset];
        if (length < 34) return null;
        int lba = data[offset + 2] | (data[offset + 3] << 8) | (data[offset + 4] << 16) | (data[offset + 5] << 24);
        int size = data[offset + 10] | (data[offset + 11] << 8) | (data[offset + 12] << 16) | (data[offset + 13] << 24);
        bool isDir = (data[offset + 25] & 0x02) != 0;
        byte nameLength = data[offset + 32];

        string name;
        if (joliet)
        {
            // Joliet 的 "."/".." 也是单字节 0x00/0x01（不是合法 UTF-16），
            // 直接解码会变成 U+FFFD 导致父目录当子目录无限递归，先按原始字节判定。
            if (nameLength == 1 && data[offset + 33] <= 1)
                name = data[offset + 33] == 0 ? "\0" : "\x01";
            else
                name = Encoding.BigEndianUnicode.GetString(data, offset + 33, nameLength).TrimEnd('\0');
        }
        else
        {
            name = Encoding.ASCII.GetString(data, offset + 33, nameLength);
            int semicolon = name.IndexOf(';');
            if (semicolon > 0) name = name[..semicolon];
            if (nameLength == 1 && data[offset + 33] == 0) name = "\0";
            if (nameLength == 1 && data[offset + 33] == 1) name = "\x01";
        }
        return new DirRecord(name, lba, size, isDir);
    }

    private static bool IsSelfOrParent(string name) => name is "\0" or "\x01" or "." or "..";

    // ------------------------------------------------------------------
    // 目录树遍历
    // ------------------------------------------------------------------

    private static void WalkDirectory(FileStream stream, int rootLba, int rootSize, bool joliet, List<string> files)
    {
        var queue = new Queue<(int Lba, int Size, string Rel, int Depth)>();
        queue.Enqueue((rootLba, Math.Max(rootSize, SectorSize), string.Empty, 0));
        int count = 0;

        while (queue.Count > 0 && count < MaxFiles)
        {
            var (lba, size, rel, depth) = queue.Dequeue();
            int sectorCount = Math.Clamp((size + SectorSize - 1) / SectorSize, 1, MaxDirectoryBytes / SectorSize);
            byte[] data;
            try { data = ReadSectors(stream, lba, sectorCount); }
            catch { continue; }

            foreach (var record in ParseDirectory(data, joliet))
            {
                if (count >= MaxFiles) break;
                string childRel = rel.Length == 0 ? record.Name : rel + "/" + record.Name;
                if (record.IsDirectory)
                {
                    if (depth + 1 < MaxDepth) queue.Enqueue((record.Lba, record.Size, childRel, depth + 1));
                }
                else
                {
                    files.Add(childRel);
                    count++;
                }
            }
        }
    }

    private static byte[] ReadSectors(FileStream stream, int lba, int count)
    {
        var buffer = new byte[count * SectorSize];
        stream.Seek((long)lba * SectorSize, SeekOrigin.Begin);
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer, read, buffer.Length - read);
            if (n <= 0) break;
            read += n;
        }
        return buffer;
    }
}
