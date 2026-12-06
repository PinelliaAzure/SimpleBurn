using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using SimpleBurn.Infrastructure;
using System.Threading;

using System.Linq;
using System.Text.Json;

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
    /// <summary>裸设备扇区读取器：读 lba 起 count 个 2048 字节扇区，返回至少 count×2048 字节（不足视为读到尾部）。</summary>
    public delegate byte[] SectorReader(int lba, int count);

    public static IReadOnlyList<DiscSession> ReadSessions(
        string rawDevice, IReadOnlyList<int> trackStarts, int lastRecordedExtent)
    {
        FileStream? stream;
        try
        {
            // FileShare.ReadWrite：挂载状态下也允许打开裸设备普通读。
            stream = new FileStream(rawDevice, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                SectorSize, FileOptions.None);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[IsoSessionReader] 打开裸设备失败：{rawDevice} → {ex.Message}");
            return Array.Empty<DiscSession>();
        }
        using (stream)
            return ReadSessionsCore((lba, count) => ReadSectors(stream, lba, count), trackStarts, lastRecordedExtent, null);
    }

    /// <summary>
    /// 用外部扇区读取器读全部会话（Windows 用 SCSI 直通 READ(10)，不依赖 FileStream 打开卷设备）。
    /// </summary>
    public static IReadOnlyList<DiscSession> ReadSessions(SectorReader reader,
        IReadOnlyList<int> trackStarts, int lastRecordedExtent, string? diagTag = null)
        => ReadSessionsCore(reader, trackStarts, lastRecordedExtent, diagTag);

    private static IReadOnlyList<DiscSession> ReadSessionsCore(SectorReader read,
        IReadOnlyList<int> trackStarts, int lastRecordedExtent, string? diagTag)
    {
        var sessions = new List<DiscSession>();
        if (trackStarts.Count == 0) return sessions;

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
                var sizes = new List<long>();
                bool complete = false;

                try
                {
                    var volume = ReadVolume(read, start);
                    if (volume is not null)
                    {
                        label = volume.Value.Label;
                        recordedAt = volume.Value.RecordedAt;
                        // 会话间隙（~190MB）不属于任何会话：优先用卷自报的空间大小当会话体积。
                        if (volume.Value.SpaceSize > 0)
                            sizeBytes = (long)volume.Value.SpaceSize * SectorSize;
                        // 合并写入的镜像（mkisofs -M -C）目录里是绝对 LBA；独立会话镜像
                        // （mkisofs 直接生成）目录里是相对会话起点的 LBA，需要加偏移。
                        int baseOffset = volume.Value.RootLba < start ? start : 0;
                        WalkDirectory(read, volume.Value.RootLba + baseOffset, volume.Value.RootSize,
                            volume.Value.Joliet, baseOffset, files, sizes);
                        complete = true;
                    }
                }
                catch (Exception ex)
                {
                    if (i == 0)
                        AppLogger.Warn($"[IsoSessionReader] 会话 {start} 读取失败：{ex.Message}");
                }

                sessions.Add(new DiscSession
                {
                    Index = i + 1,
                    StartLba = start,
                    SizeBytes = sizeBytes,
                    VolumeLabel = label,
                    RecordedAt = recordedAt,
                    Files = files,
                    FileSizes = sizes,
                    FileListComplete = complete
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[IsoSessionReader] 会话读取中断{(diagTag is null ? string.Empty : $"（{diagTag}）")}：{ex.Message}");
        }

        // 幽灵尾轨清理：dvd+rw-mediainfo 常把介质末尾"下一可写位置"当成一条额外轨道
        // （没有卷、没有文件、体积按整盘算），会让界面多出「会话 N · 0 个文件 · 3.4 GB」。
        if (sessions.Count > 0)
        {
            var last = sessions[^1];
            if (last.VolumeLabel.Length == 0 && last.Files.Count == 0)
                sessions.RemoveAt(sessions.Count - 1);
        }
        return sessions;
    }

    // ------------------------------------------------------------------
    // 会话内容导出（macOS 只挂第一会话，其余会话只能靠这里读出来）
    // ------------------------------------------------------------------

    /// <summary>把一个会话的完整文件树导出到 targetDir（还原目录结构），返回写入文件数。</summary>
    public static int ExportVolume(string rawDevice, int sessionStart, string targetDir,
        IReadOnlyCollection<string>? only = null, Action<string>? log = null, Action<long>? onBytes = null)
    {
        using var stream = new FileStream(rawDevice, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            256 * 1024, FileOptions.None);
        return ExportVolume((lba, count) => ReadSectors(stream, lba, count), sessionStart, targetDir, only, log, onBytes);
    }

    /// <summary>用外部扇区读取器导出会话（Windows SCSI 直通路径）。</summary>
    public static int ExportVolume(SectorReader read, int sessionStart, string targetDir,
        IReadOnlyCollection<string>? only = null, Action<string>? log = null, Action<long>? onBytes = null)
    {
        var volume = ReadVolume(read, sessionStart)
                     ?? throw new InvalidOperationException("无法识别这个会话的卷结构（可能是空白或已损坏）。");
        return ExportWalk(read, sessionStart, volume, targetDir, only, log, onBytes);
    }

    private static int ExportWalk(SectorReader read, int sessionStart, VolumeInfo volume, string targetDir,
        IReadOnlyCollection<string>? only, Action<string>? log, Action<long>? onBytes)
    {
        // 独立会话镜像内 LBA 相对会话起点；合并会话镜像内为绝对 LBA（见 WalkDirectory 注释）。
        int baseOffset = volume.RootLba < sessionStart ? sessionStart : 0;
        var queue = new Queue<(int Lba, int Size, string Rel)>();
        queue.Enqueue((volume.RootLba + baseOffset, Math.Max(volume.RootSize, SectorSize), string.Empty));
        int written = 0;

        while (queue.Count > 0 && written < MaxFiles)
        {
            var (lba, size, rel) = queue.Dequeue();
            int sectorCount = Math.Clamp((size + SectorSize - 1) / SectorSize, 1, MaxDirectoryBytes / SectorSize);
            byte[] data;
            try { data = read(lba, sectorCount); }
            catch { continue; }

            foreach (var record in ParseDirectory(data, volume.Joliet))
            {
                if (written >= MaxFiles) break;
                string name = Sanitize(record.Name);
                if (name.Length == 0) continue;
                string childRel = rel.Length == 0 ? name : rel + "/" + name;
                string target = Path.Combine(targetDir, childRel);

                if (record.IsDirectory)
                {
                    if (only is not null && !only.Any(p => p == childRel || p.StartsWith(childRel + "/", StringComparison.Ordinal)))
                        continue;
                    Directory.CreateDirectory(target);
                    queue.Enqueue((record.Lba + baseOffset, Math.Max(record.Size, SectorSize), childRel));
                }
                else
                {
                    if (only is not null && !only.Contains(childRel)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    try
                    {
                        CopyFileRange(read, record.Lba + baseOffset, record.Size, target, onBytes);
                        written++;
                        log?.Invoke(childRel);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        log?.Invoke($"{childRel}（lba={record.Lba + baseOffset} size={record.Size} 读取失败，跳过：{ex.Message}）");
                    }
                }
            }
        }
        return written;
    }

    /// <summary>
    /// 用 xorriso 补齐"读不到目录"的会话文件清单。
    /// growisofs 关会话后内核块设备在盘尾直接返回 0 字节（不是报错），新会话目录读出来是空的；
    /// 但 xorriso 走 SCSI 直读同一时刻就能读，所以用它列目录，避免靠"开仓关仓"刷新。
    /// 返回原列表或替换了空会话后的新列表。
    /// </summary>
    public static IReadOnlyList<DiscSession> EnrichViaXorriso(string rawDevice, IReadOnlyList<DiscSession> sessions)
    {
        List<DiscSession>? replaced = null;
        for (int i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (session.Files.Count > 0 || session.SizeBytes <= 0) continue;

            var (files, sizes) = ListSessionViaXorriso(rawDevice, session.StartLba);
            if (files.Count == 0) continue;

            replaced ??= new List<DiscSession>(sessions);
            replaced[i] = new DiscSession
            {
                Index = session.Index,
                StartLba = session.StartLba,
                SizeBytes = session.SizeBytes,
                VolumeLabel = session.VolumeLabel,
                RecordedAt = session.RecordedAt,
                Files = files,
                FileSizes = sizes,
                FileListComplete = true,
            };
        }
        return replaced ?? sessions;
    }

    /// <summary>xorriso -find / -exec lsdl 解析：目录 + 文件（相对路径、字节数）。</summary>
    private static (IReadOnlyList<string> Files, IReadOnlyList<long> Sizes) ListSessionViaXorriso(
        string rawDevice, int sessionStart)
    {
        var files = new List<string>();
        var sizes = new List<long>();
        try
        {
            string? xorriso = null;
            foreach (string candidate in new[] { "/usr/bin/xorriso", "/bin/xorriso" })
                if (File.Exists(candidate)) { xorriso = candidate; break; }
            if (xorriso is null) return (files, sizes);

            var psi = new System.Diagnostics.ProcessStartInfo(xorriso)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-indev"); psi.ArgumentList.Add(rawDevice);
            psi.ArgumentList.Add("-load"); psi.ArgumentList.Add("sbsector"); psi.ArgumentList.Add(sessionStart.ToString());
            psi.ArgumentList.Add("-find"); psi.ArgumentList.Add("/"); psi.ArgumentList.Add("-exec"); psi.ArgumentList.Add("lsdl");

            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return (files, sizes);
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(60000)) { try { p.Kill(entireProcessTree: true); } catch { } }
            if (p.ExitCode != 0) return (files, sizes);

            // 形如：-rw-r--r--    1 501      0            5120 Dec  3 10:13 '/d1/a.txt'
            var rx = new System.Text.RegularExpressions.Regex(
                @"^(?<type>[-dlpscb])\S*\s+\S+\s+\S+\s+\S+\s+(?<size>\d+)\s+.*?'(?<path>[^']*)'\s*$");
            foreach (string line in output.Split('\n'))
            {
                var m = rx.Match(line.TrimEnd());
                if (!m.Success) continue;
                string path = m.Groups["path"].Value;
                if (path == "/" || path.Length == 0) continue;
                string rel = path.TrimStart('/');
                bool isDir = m.Groups["type"].Value == "d";
                files.Add(rel);
                sizes.Add(isDir ? 0 : long.Parse(m.Groups["size"].Value));
            }
            if (files.Count > 0)
                AppLogger.Info($"会话起点 {sessionStart} 的内核读取为空，已用 xorriso 补出 {files.Count} 个条目。");
        }
        catch (Exception ex)
        {
            AppLogger.Info($"xorriso 补目录失败（{ex.Message}）。");
        }
        return (files, sizes);
    }

    /// <summary>
    /// 读不到卷结构 / 设备读失败这类"校验暂时做不了"的情况。
    /// 与"校验不通过"（内容不一致）区分：调用方可以降级到其它读取方式，而不是判写入失败。
    /// </summary>
    public sealed class VerificationUnavailableException(string message) : Exception(message);

    /// <summary>
    /// 在提示位置附近找真正的卷起点：growisofs 的 -C 提示与实际落盘起点可能差几个扇区
    /// （实测差 16 扇区时提示点读不到 PVD，导致写后校验报"无法识别会话卷结构"）。
    /// 返回提示点、提示点附近第一个能读出卷结构的位置；都不行时返回 null。
    /// </summary>
    public static int? FindVolumeStartNear(FileStream stream, int hint, int windowSectors = 256)
        => FindVolumeStartNear((lba, count) => ReadSectors(stream, lba, count), hint, windowSectors);

    public static int? FindVolumeStartNear(SectorReader read, int hint, int windowSectors = 256)
    {
        if (hint < 0) return null;
        if (ReadVolume(read, hint) is not null) return hint;
        for (int offset = 1; offset <= windowSectors; offset++)
        {
            foreach (int candidate in new[] { hint - offset, hint + offset })
            {
                if (candidate < 0) continue;
                try
                {
                    if (ReadVolume(read, candidate) is not null) return candidate;
                }
                catch
                {
                    // 越界或读失败：继续试下一个候选。
                }
            }
        }
        return null;
    }

    /// <summary>打开设备并在提示点附近定位真实会话起点；完全定位不到时原样返回 hint。</summary>
    public static int ResolveSessionStartLenient(string rawDevice, int hint, Action<string>? log = null)
    {
        try
        {
            using var stream = new FileStream(rawDevice, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                256 * 1024, FileOptions.None);
            int? found = FindVolumeStartNear(stream, hint);
            if (found is null) return hint;
            if (found.Value != hint)
                log?.Invoke($"会话起点修正：提示 {hint} 处读不到卷结构，实际定位到 {found.Value}"
                    + $"（差 {found.Value - hint:+#;-#;0} 扇区）。");
            return found.Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return hint;
        }
    }

    /// <summary>把盘上某个会话的文件哈希，与期望清单（相对路径 → 大写十六进制）逐条比对。</summary>
    public static VerificationResult VerifySession(string rawDevice, int sessionStart,
        IReadOnlyDictionary<string, string> expected, Action<string>? log = null)
    {
        FileStream? opened = null;
        for (int attempt = 0; attempt < 20 && opened is null; attempt++)
        {
            try
            {
                opened = new FileStream(rawDevice, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                    256 * 1024, FileOptions.None);
            }
            catch (Exception ex) when (ex is FileNotFoundException or IOException && attempt < 19)
            {
                Thread.Sleep(300);
            }
        }
        using FileStream stream = opened
            ?? throw new FileNotFoundException($"光盘设备暂不可读：{rawDevice}");
        return VerifySession((lba, count) => ReadSectors(stream, lba, count), sessionStart, expected, log);
    }

    /// <summary>
    /// 同上，但由调用方直接提供扇区读取器。Windows 的 SCSI 直通场景用这个重载：
    /// IMAPI 挂载态下卷句柄 FileStream 直读不可靠（见 WindowsDiscService），必须走
    /// WindowsCdRom.ReadSectors（SCSI READ(10)）。
    /// </summary>
    public static VerificationResult VerifySession(SectorReader read, int sessionStart,
        IReadOnlyDictionary<string, string> expected, Action<string>? log = null)
    {
        var volume = ReadVolume(read, sessionStart);
        if (volume is null)
        {
            int? found = FindVolumeStartNear(read, sessionStart);
            if (found is null)
                throw new VerificationUnavailableException(
                    $"无法识别新会话的卷结构，无法校验 SHA-256（会话起点 {sessionStart} 附近也没有有效卷描述符）。");
            log?.Invoke($"会话起点修正：提示 {sessionStart} 处读不到卷结构，实际定位到 {found.Value}");
            sessionStart = found.Value;
            volume = ReadVolume(read, sessionStart)
                     ?? throw new VerificationUnavailableException("无法识别新会话的卷结构，无法校验 SHA-256。");
        }
        var vol = volume.Value;
        int baseOffset = vol.RootLba < sessionStart ? sessionStart : 0;
        var queue = new Queue<(int Lba, int Size, string Rel)>();
        queue.Enqueue((vol.RootLba + baseOffset, Math.Max(vol.RootSize, SectorSize), string.Empty));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<string>();
        int matched = 0, mismatched = 0, checkedFiles = 0;

        while (queue.Count > 0 && checkedFiles < MaxFiles)
        {
            var (lba, size, rel) = queue.Dequeue();
            int sectorCount = Math.Clamp((size + SectorSize - 1) / SectorSize, 1, MaxDirectoryBytes / SectorSize);
            byte[] data;
            try { data = read(lba, sectorCount); }
            catch { continue; }

            foreach (var record in ParseDirectory(data, vol.Joliet))
            {
                if (checkedFiles >= MaxFiles) break;
                string name = Sanitize(record.Name);
                if (name.Length == 0) continue;
                string childRel = rel.Length == 0 ? name : rel + "/" + name;

                if (record.IsDirectory)
                {
                    queue.Enqueue((record.Lba + baseOffset, Math.Max(record.Size, SectorSize), childRel));
                    continue;
                }

                if (!expected.TryGetValue(childRel, out string? want)) continue;
                seen.Add(childRel);
                checkedFiles++;

                try
                {
                    string got = HashRange(read, record.Lba + baseOffset, record.Size);
                    if (string.Equals(got, want, StringComparison.OrdinalIgnoreCase))
                    {
                        matched++;
                        log?.Invoke($"校验通过：{childRel}");
                    }
                    else
                    {
                        mismatched++;
                        failures.Add($"内容不一致：{childRel}");
                        log?.Invoke($"校验失败：{childRel}（清单 {want[..12]}…，盘上 {got[..12]}…）");
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    mismatched++;
                    failures.Add($"读取失败：{childRel}（{ex.Message}）");
                    log?.Invoke($"校验失败：{childRel} 读取异常：{ex.Message}");
                }
            }
        }

        var missing = expected.Keys.Where(k => !seen.Contains(k)).ToList();
        failures.AddRange(missing.Select(k => $"盘上缺少文件：{k}"));
        return new VerificationResult(matched, missing.Count, mismatched, failures);
    }

    private static string HashRange(SectorReader read, int startLba, long size)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        const int chunkBytes = 1 << 20;
        long left = size;
        int lba = startLba;
        while (left > 0)
        {
            int want = (int)Math.Min(chunkBytes, left);
            int sectors = Math.Max(1, (want + SectorSize - 1) / SectorSize);
            byte[] data = read(lba, sectors);
            if (data.Length == 0)
                throw new IOException($"读扇区失败（lba={lba} count={sectors}）");
            int use = (int)Math.Min(want, data.Length);
            hash.AppendData(data, 0, use);
            left -= use;
            lba += sectors;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public sealed record VerificationResult(int Matched, int Missing, int Mismatched, IReadOnlyList<string> Failures)
    {
        public bool Passed => Mismatched == 0 && Missing == 0;
    }

    private static void CopyFileRange(SectorReader read, int startLba, long size, string dest, Action<long>? onBytes = null)
    {
        using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        // 裸设备按扇区读：请求长度向上取整到 2048，写入时再裁掉尾部多余字节。
        long padded = (size + SectorSize - 1) / SectorSize * SectorSize;
        long remaining = padded;
        long left = size;
        int offset = 0;
        while (remaining > 0)
        {
            int want = (int)Math.Min(1 << 20, remaining);
            int sectors = Math.Max(1, (want + SectorSize - 1) / SectorSize);
            byte[] data;
            try
            {
                data = read(startLba + offset, sectors);
            }
            catch
            {
                // 会话尾部可能落在未写入区域（光驱对越界读返回 EIO/EINVAL）：
                // 已经拿到的部分照常保留，不再当作整个文件失败。
                break;
            }
            if (data.Length <= 0) break;
            int toWrite = (int)Math.Min(data.Length, left);
            if (toWrite > 0)
            {
                dst.Write(data, 0, toWrite);
                left -= toWrite;
                onBytes?.Invoke(toWrite);
            }
            int used = Math.Min(data.Length, want);
            remaining -= used;
            offset += Math.Max(1, used / SectorSize);
        }
    }

    internal static string Sanitize(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        // ISO 9660 文件标识带版本后缀 ";1"（IMAPI 连 Joliet 名字也加），显示前去掉
        int semi = name.LastIndexOf(';');
        if (semi > 0 && name[(semi + 1)..].Trim().All(char.IsDigit)) name = name[..semi];
        var chars = name.Select(c => c is '/' or ':' || c == '\\' || c == (char)0 ? '_' : c).ToArray();
        return new string(chars).Trim().Trim('.');
    }

    // ------------------------------------------------------------------
    // 卷描述符（PVD / Joliet SVD）
    // ------------------------------------------------------------------

    internal readonly record struct VolumeInfo(string Label, string RecordedAt, int RootLba, int RootSize, int SpaceSize, bool Joliet);

    /// <summary>读会话起始处的 PVD（sector+16）与 Joliet SVD（sector+17）。有 Joliet 时目录走 SVD 根。</summary>
    internal static VolumeInfo? ReadVolume(SectorReader read, int sessionStart)
    {
        byte[] pvd = read(sessionStart + 16, 1);
        if (!IsDescriptor(pvd, 1)) return null;

        // Joliet：类型 2 的补充卷描述符，转义序列在偏移 88（"%/@E" "%/C" "%/@"）。
        byte[]? svd = null;
        try
        {
            byte[] candidate = read(sessionStart + 17, 1);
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

    internal static VolumeInfo? ReadVolume(FileStream stream, int sessionStart) =>
        ReadVolume((lba, count) => ReadSectors(stream, lba, count), sessionStart);

    // ------------------------------------------------------------------
    // 会话起点扫描（不依赖 dvd+rw-mediainfo：挂载时它拿不到裸设备）
    // ------------------------------------------------------------------

    /// <summary>
    /// DVD-R 会话间隙实测可达 ~190MB（真机 GSESS1→GSESS2 相距 92746 扇区），
    /// 扫描窗口给 256MB 余量；流式顺序读 + 时间预算兜底。
    /// </summary>
    private const int SessionGapScanSectors = 131072;
    private const int ScanChunkSectors = 512;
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
                var read = (SectorReader)((lba, count) => ReadSectors(stream, lba, count));
                var volume = ReadVolume(read, cursor);
                if (volume is null) break;
                starts.Add(cursor);
                cursorSpace = volume.Value.SpaceSize;
                if (starts.Count >= expectedSessions) break;

                int? nextDescriptor = FindNextDescriptor(read, cursor + cursorSpace + 1);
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
    private static int? FindNextDescriptor(SectorReader read, int hint)
    {
        int lba = hint;
        int limit = hint + SessionGapScanSectors;
        var clock = Stopwatch.StartNew();
        while (lba < limit)
        {
            if (clock.Elapsed > ScanTimeBudget) return null;
            int count = Math.Min(ScanChunkSectors, limit - lba);
            byte[] data;
            try { data = read(lba, count); }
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

    private static void WalkDirectory(SectorReader read, int rootLba, int rootSize, bool joliet,
        int baseOffset, List<string> files, List<long> sizes)
    {
        var queue = new Queue<(int Lba, int Size, string Rel, int Depth)>();
        queue.Enqueue((rootLba, Math.Max(rootSize, SectorSize), string.Empty, 0));
        int count = 0;

        while (queue.Count > 0 && count < MaxFiles)
        {
            var (lba, size, rel, depth) = queue.Dequeue();
            int sectorCount = Math.Clamp((size + SectorSize - 1) / SectorSize, 1, MaxDirectoryBytes / SectorSize);
            byte[] data;
            try { data = read(lba, sectorCount); }
            catch { continue; }

            foreach (var record in ParseDirectory(data, joliet))
            {
                if (count >= MaxFiles) break;
                string name = Sanitize(record.Name);
                if (name.Length == 0) continue;
                string childRel = rel.Length == 0 ? name : rel + "/" + name;
                if (record.IsDirectory)
                {
                    if (depth + 1 < MaxDepth) queue.Enqueue((record.Lba + baseOffset, record.Size, childRel, depth + 1));
                }
                else
                {
                    files.Add(childRel);
                    sizes.Add(record.Size);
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

    // ---------- 子进程扫描（防卡死） ----------
    //
    // 裸读未写入区域时，光驱可能把单次 read 阻塞数分钟，且 in-process FileStream
    // 无法取消（内核 read 不响应 CancellationToken），卡住的扫描会一直占着 /dev/rdiskN，
    // 挡住后续刻录。把整条扫描链放进独立进程，父进程超时即 Kill(entireProcessTree)，
    // 设备随之释放。

    private const int SubprocessScanTimeoutMs = 140_000;

    /// <summary>
    /// 在独立进程里跑会话扫描。成功返回会话列表（可能空表 = 没扫到），失败返回 null。
    /// </summary>
    public static IReadOnlyList<DiscSession>? ReadViaSubprocess(string devicePath, int expectedSessions)
    {
        string exe = Environment.ProcessPath ?? "SimpleBurn";
        var args = new List<string>();
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            args.Add(Path.Combine(AppContext.BaseDirectory, "SimpleBurn.dll"));
        args.Add("scan-sessions");
        args.Add(devicePath);
        args.Add(expectedSessions.ToString());

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = new Process { StartInfo = psi, EnableRaisingEvents = false };
            proc.Start();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(SubprocessScanTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 进程已退出 */ }
                return null;
            }
            string stdout = stdoutTask.GetAwaiter().GetResult();
            foreach (var line in stdout.Split('\n'))
                if (line.StartsWith("SESSIONS:", StringComparison.Ordinal))
                    return JsonSerializer.Deserialize<List<DiscSession>>(line["SESSIONS:".Length..]);
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 经 DiscRecording 框架（osascript + AppleScriptObjC）读取已录制轨道的起始地址。
    /// drutil 同款框架，不要求设备独占锁；返回（各会话起点列表, 最后已记录扇区号）。
    /// </summary>
    private static (List<int> starts, int lastExtent)? QueryTrackStartsViaDiscRecording()
    {
        const string script = """
            use framework "Foundation"
            use framework "DiscRecording"
            set ca to current application
            set devs to ca's DRDevice's devices()
            if (count of devs) = 0 then return "NODEV"
            set dev to item 1 of devs
            set status to dev's status()
            set media to (status's objectForKey:"DRDeviceMediaInfoKey")
            if media is missing value then return "NOMEDIA"
            set trackInfo to (media's objectForKey:"DRDeviceTrackInfoKey")
            if trackInfo is missing value then return "NOTRACKS"
            set out to {}
            set maxEnd to 0
            repeat with t in (trackInfo's allKeys())
                set p to (trackInfo's objectForKey:t)
                set isEmpty to ((p's objectForKey:"DRTrackIsEmptyKey") as integer)
                if isEmpty = 0 then
                    set s to ((p's objectForKey:"DRTrackStartAddressKey") as integer)
                    set l to ((p's objectForKey:"DRTrackLengthKey") as integer)
                    set e to s + l - 1
                    if e > maxEnd then set maxEnd to e
                    set end of out to s
                end if
            end repeat
            return {out, maxEnd}
            """;
        string tmp = Path.Combine(Path.GetTempPath(), $"sb_tracks_{Guid.NewGuid():N}.applescript");
        File.WriteAllText(tmp, script);
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo("/usr/bin/osascript", $"\"{tmp}\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                },
            };
            p.Start();
            string stdout = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            if (!p.WaitForExit(15000))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
                return null;
            }
            var tokens = stdout.Trim().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            // 输出形状：k 个已录制轨道起点 + 1 个 lastExtent。
            if (tokens.Length < 2) return null;
            if (!int.TryParse(tokens[^1], out int lastExtent) || lastExtent <= 0) return null;
            var starts = new List<int>();
            for (int i = 0; i < tokens.Length - 1; i++)
            {
                if (!int.TryParse(tokens[i], out int s)) return null;
                if (s <= lastExtent && !starts.Contains(s)) starts.Add(s);
            }
            starts.Sort();
            if (starts.Count == 0 || starts[0] != 0) return null; // 首会话必须从 0 开始
            return (starts, lastExtent);
        }
        catch
        {
            return null;
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* 临时文件清理失败忽略 */ }
        }
    }

    /// <summary>
    /// Linux 快路径：dvd+rw-mediainfo 只读打开设备读 TOC（不需要独占锁、不需要 root，
    /// 光驱里没盘或设备忙时返回 null）。macOS 上它会被挂载/幽灵锁挡住，故只在 Linux 用。
    /// </summary>
    private static (List<int> starts, int lastExtent)? QueryTrackStartsViaMediaInfo(string rawDevice)
    {
        // 内核/udisks2 若已把盘挂载到 /media/<用户>/<卷标>，mediainfo 会被 O_EXCL 挡住、
        // 会话数变成 0。先尽力卸载（未挂载时无副作用）。
        bool unmounted = LinuxDiscService.TryUnmountDevice(rawDevice);
        if (unmounted) LogStage("unmounted-before-mediainfo");

        string output;
        string stderr;
        int exitCode;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = File.Exists("/usr/bin/dvd+rw-mediainfo") ? "/usr/bin/dvd+rw-mediainfo" : "dvd+rw-mediainfo",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(rawDevice);
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            output = proc.StandardOutput.ReadToEnd();
            stderr = stderrTask.GetAwaiter().GetResult();
            if (!proc.WaitForExit(20_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
                LogStage("mediainfo-timeout");
                return null;
            }
            exitCode = proc.ExitCode;
        }
        catch (Exception ex)
        {
            LogStage($"mediainfo-throw {ex.GetType().Name}");
            return null;
        }

        if (exitCode != 0)
        {
            LogStage($"mediainfo-exit={exitCode} out={Head(output)} err={Head(stderr)}");
            return null;
        }

        var toc = ParseMediaInfoToc(output);
        if (toc is null) LogStage($"mediainfo-parse-failed out={Head(output)}");
        return toc;
    }

    /// <summary>诊断日志用的短预览（单行、限长）</summary>
    private static string Head(string text)
    {
        if (string.IsNullOrEmpty(text)) return "<空>";
        string single = text.Replace('\r', ' ').Replace('\n', ' ');
        return single.Length <= 240 ? single : single[..240] + "…";
    }

    /// <summary>
    /// 从 dvd+rw-mediainfo 输出解析各轨道（= 各会话）起点与最后已记录范围。
    /// 优先用权威的 "Track Start Address" 段；只有 FABRICATED TOC 时按 TOC 值 -16
    /// （TOC 指向会话内卷描述符，会话起点在其前 16 扇区）换算。
    /// </summary>
    internal static (List<int> starts, int lastExtent)? ParseMediaInfoToc(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var trackStarts = new List<int>();
        var trackSizes = new List<long>();
        var tocStarts = new List<int>();
        var rxStart = new System.Text.RegularExpressions.Regex(@"Track Start Address:\s*(\d+)");
        var rxSize = new System.Text.RegularExpressions.Regex(@"Track Size:\s*(\d+)");
        var rxToc = new System.Text.RegularExpressions.Regex(@"^\s*Track#\d+\s*:\s*(\d+)\s*$");

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            var m = rxStart.Match(line);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int st)) { trackStarts.Add(st); continue; }
            var s = rxSize.Match(line);
            if (s.Success && long.TryParse(s.Groups[1].Value, out long sz)) { trackSizes.Add(sz); continue; }
            var t = rxToc.Match(line);
            if (t.Success && int.TryParse(t.Groups[1].Value, out int tocLba)) tocStarts.Add(tocLba);
        }

        List<int> starts;
        if (trackStarts.Count > 0 && trackStarts[0] == 0)
        {
            starts = trackStarts;
        }
        else if (tocStarts.Count > 0)
        {
            starts = tocStarts.Select(v => v - 16).Where(v => v >= 0).ToList();
            if (starts.Count > 0) starts.Sort();
        }
        else
        {
            return null;
        }

        if (starts.Count == 0 || starts[0] != 0) return null; // 首会话必须从 0 开始

        int lastExtent = starts[^1] + 1;
        if (trackSizes.Count > 0)
        {
            long candidate = starts[^1] + trackSizes[^1];
            if (candidate > starts[^1]) lastExtent = (int)Math.Min(candidate, int.MaxValue);
        }
        return (starts, lastExtent);
    }

    private static void LogStage(string message)
    {
        try
        {
            File.AppendAllText(
                "/tmp/simpleburn_scan.log",
                $"{DateTime.Now:HH:mm:ss.fff} pid={Environment.ProcessId} {message}\n");
        }
        catch
        {
            // 日志失败不影响扫描
        }
    }

    /// <summary>scan-sessions CLI 模式：打印 SESSIONS:{json} 后退出，绝不初始化 GUI。</summary>
    public static int RunCliScan(string devicePath, int expectedSessions)
    {
        try
        {
            string raw = devicePath.Contains("/dev/rdisk", StringComparison.Ordinal)
                ? devicePath
                : devicePath.Replace("/dev/disk", "/dev/rdisk");
            // 快路径（秒级）：保持挂载原样，mediainfo 只读打开设备拿各轨道起点，
            // 然后只读各会话的目录数据。既不卸载挂载（unmount 在慢光驱上会挂死），
            // 也不流式读 ~190MB 会话间隙（读未写区域可能把光驱卡死数分钟）。
            LogStage("start");
            // 轨道起点改走 DiscRecording 框架（经 osascript）：它像 drutil 一样不需要
            // 设备独占锁——dvd+rw-mediainfo 的 O_EXLOCK 会与挂载/幽灵锁冲突（Resource busy）。
            (List<int> starts, int lastExtent)? toc =
                Native.PlatformHelper.IsMacOS
                    ? QueryTrackStartsViaDiscRecording()
                    : Native.PlatformHelper.IsLinux
                        ? QueryTrackStartsViaMediaInfo(raw)
                        : null;
            if (toc is null && Native.PlatformHelper.IsMacOS)
            {
                // 兜底：DiscRecording 拿不到时退回 mediainfo（mac 上偶尔可用），仍不行就放弃。
                toc = QueryTrackStartsViaMediaInfo(raw);
            }
            LogStage($"toc-done starts={(toc is null ? -1 : toc.Value.starts.Count)} last={(toc is null ? -1 : toc.Value.lastExtent)}");
            if (toc is { starts.Count: > 0 })
            {
                var sessions = ReadSessions(raw, toc.Value.starts, toc.Value.lastExtent);
                LogStage("read-done");
                Console.Out.WriteLine("SESSIONS:" + JsonSerializer.Serialize(sessions));
                return 0;
            }

            // 无兜底：拿不到轨道起点就放弃本轮（链式间隙扫描会卡死慢光驱，禁止在运行时使用）。
            LogStage("no-starts");
            Console.Error.WriteLine("DiscRecording 未返回可用轨道起点");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }


}
