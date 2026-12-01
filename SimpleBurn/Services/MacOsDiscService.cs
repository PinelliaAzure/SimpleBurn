using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Infrastructure;
using SimpleBurn.Models;
using SimpleBurn.Native;

namespace SimpleBurn.Services;

/// <summary>
/// macOS 实现。
/// 探测：drutil 状态解析（不碰裸设备，启动时不触发磁盘权限弹框）。
/// 写入：mkisofs 生成 ISO 9660 + Joliet，growisofs 直接写盘（不加 -dvd-compat，
/// 烧完光盘仍可追加）；追加用 growisofs -M，-M 会合并上一会话。
/// </summary>
public sealed class MacOsDiscService : UdfWriterBase, IDiscService
{
    private const string DiskUtil = "/usr/sbin/diskutil";
    private const string Drutil = "/usr/bin/drutil";
    private const string VolumeLabel = "SIMPLEBURN";

    protected override string ToolNotFoundMessage => "找不到工具：{0}";
    protected override string CommandFailedMessage => "命令执行失败：{0}";

    private static readonly Regex DiskNameRx = new(@"^disk\d+$", RegexOptions.Compiled);

    public IReadOnlyList<DiscDevice> ListDevices()
    {
        var result = new List<DiscDevice>();
        if (!PlatformHelper.IsMacOS) return result;

        var (_, listOut) = RunList(Drutil, "list");
        foreach (Match m in Regex.Matches(listOut, @"(?m)^[ \t]*(\d+)\b"))
        {
            int idx = int.Parse(m.Groups[1].Value);
            var (_, status) = RunList(Drutil, $"-drive {idx} status", timeoutMs: 6000);
            if (status.Length == 0) continue;

            string mediaType = Extract(status, @"Type:\s*([^\n\r]+)");
            string diskName = Extract(status, @"Name:\s*/dev/(disk\d+)");
            if (!DiskNameRx.IsMatch(diskName)) continue;
            int sessions = int.TryParse(Extract(status, @"Sessions:\s*(\d+)"), out int ses) ? ses : 0;
            long freeBytes = ParseDrutilBlocks(status, "Space Free");
            long usedBytes = ParseDrutilBlocks(status, "Space Used");

            result.Add(BuildDevice(diskName, mediaType, sessions, freeBytes, usedBytes));
        }
        return result;
    }

    private static DiscDevice BuildDevice(string disk, string mediaType, int sessions, long freeBytes, long usedBytes)
    {
        long capacity = freeBytes + usedBytes;
        // 已关闭的光盘没有总容量字段，用介质标称值回填。
        if (capacity < 1L * 1024 * 1024 * 1024)
            capacity = Math.Max(capacity, MediaSemantics.NominalCapacityBytes(mediaType));

        // 只用 drutil 会话信息判定状态：启动时不碰裸设备，
        // 避免触发 macOS「可移除宗卷」授权弹框导致界面等待。
        var state = sessions == 0
            ? DiscState.Blank
            : freeBytes > 0
                ? DiscState.ReadyUdf201
                : DiscState.NotRewritable;

        return new DiscDevice
        {
            DevicePath = "/dev/" + disk,
            DisplayName = $"{mediaType}（{disk}）",
            MediaType = mediaType,
            CapacityBytes = capacity,
            UsedBytes = usedBytes,
            Sessions = sessions,
            State = state
        };
    }


    public async Task WriteAsync(WriteRequest request, IProgress<WriteProgress> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PlatformHelper.IsMacOS)
            throw new InvalidOperationException("macOS 刻录只能在 macOS 上运行。");
        if (!MacGrowisofsDriver.IsAvailable())
            throw new InvalidOperationException(
                "缺少刻录组件：请先安装 Homebrew 的 dvd+rw-tools 与 cdrtools（brew install dvd+rw-tools cdrtools）。");

        var files = request.Files;
        bool isIsoBurn = !string.IsNullOrEmpty(request.IsoImagePath);
        if (!isIsoBurn && files.Count == 0) throw new ArgumentException("没有选择要写入的文件。");

        string raw = ToRawDevice(request.Device.DevicePath);
        string block = ToBlockDevice(request.Device.DevicePath);
        string driveIndex = QueryDriveIndex();
        string tempRoot = Path.Combine(Path.GetTempPath(), "simpleburn-" + Guid.NewGuid().ToString("N")[..8]);
        string staging = Path.Combine(tempRoot, "stage");
        string volumeLabel = MacGrowisofsDriver.SanitizeLabel(
            string.IsNullOrWhiteSpace(request.VolumeLabel) ? VolumeLabel : request.VolumeLabel);
        long total = ComputeTotalBytes(files);
        if (isIsoBurn && total <= 0)
        {
            try { total = new FileInfo(request.IsoImagePath!).Length; } catch { /* ignore */ }
        }
        var sw = Stopwatch.StartNew();
        bool appended = false;
        int sessionsBefore = 0;

        try
        {
            Directory.CreateDirectory(staging);

            // 1. 卸载已挂载的盘（DA 会独占裸设备，导致 mediainfo/dd 读不到）。
            progress.Report(Stage(1, "准备光盘", "卸载现有挂载", 0, total, sw));
            RunList(DiskUtil, $"unmount {block}");

            // 2. 读取媒体状态，决定首会话还是追加。
            var state = MacGrowisofsDriver.QueryMediaState(raw);
            sessionsBefore = state?.TrackStarts.Count ?? 0;
            appended = !isIsoBurn && state is { HasData: true } && state.IsAppendable && !request.NeedsFormat;
            if (state is { HasData: true } && !state.IsAppendable && !request.NeedsFormat)
            {
                throw new InvalidOperationException("这张光盘已经关闭（不可追加）。请换一张新的 DVD-R，或改用可擦写的 DVD-RW。");
            }
            if (isIsoBurn && state is { HasData: true })
            {
                throw new InvalidOperationException(
                    "ISO 镜像只能写入空白光盘。如需追加，请先把镜像内容解压出来再作为文件添加。");
            }

            // 3. 需要重写的旧盘（UDF / 其他文件系统）：可擦写介质先快速擦除。
            if (request.NeedsFormat && MediaSemantics.IsRewritable(request.Device.MediaType))
            {
                progress.Report(Stage(4, "格式化光盘", "快速擦除旧数据", 0, total, sw));
                await RunAsync(Drutil, new[] { "-drive", driveIndex, "erase", "quick" }, ct).ConfigureAwait(false);
                RunList(DiskUtil, $"unmount {block}");
            }

            if (isIsoBurn)
            {
                // 4a. ISO 直烧：跳过整理，直接 growisofs -Z dev=image.iso。
                progress.Report(Stage(10, "刻录镜像", "直接写入 ISO 文件", 0, total, sw));
                await MacGrowisofsDriver.BurnImageAsync(raw, request.IsoImagePath!, request.Speed,
                        progress, line => AppLogger.Info(line), sw, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                // 4. 整理文件到临时目录。
                progress.Report(Stage(6, "整理文件", "复制到临时目录", 0, total, sw));
                long staged = 0;
                StageInto(files, staging, n =>
                {
                    staged += n;
                    int pct = total > 0 ? 6 + (int)Math.Clamp(28L * staged / total, 0, 28) : 34;
                    progress.Report(Stage(pct, "整理文件", $"已整理 {staged / 1024 / 1024} MB", staged, total, sw));
                }, ct);

                // 5. 可选：生成 SHA-256 校验清单（放在盘根目录）。
                if (request.WriteSha256Manifest)
                {
                    progress.Report(Stage(36, "生成校验清单", "计算 SHA-256", staged, total, sw));
                    int hashed = await WriteSha256ManifestAsync(staging, ct).ConfigureAwait(false);
                    AppLogger.Info($"SHA-256 清单已生成：{hashed} 个文件");
                }

                // 6. growisofs 烧录（首会话 -Z / 追加 -M；都不加 -dvd-compat，光盘保持可追加）。
                progress.Report(Stage(45, "刻录光盘", appended ? "追加新会话" : "写入首个会话", 0, total, sw));
                await MacGrowisofsDriver.BurnAsync(raw, staging, volumeLabel, appended, progress,
                        line => AppLogger.Info(line), sw, ct, request.Speed)
                    .ConfigureAwait(false);
            }

            // 7. 写后校验：重新读盘确认新增会话（在弹盘之前做）。
            if (request.VerifyAfterWrite)
            {
                progress.Report(Stage(94, "校验光盘", "重新读取会话状态", total, total, sw));
                string verdict = VerifyAfterBurn(raw, sessionsBefore, appended);
                AppLogger.Info(verdict);
                progress.Report(Stage(96, "校验通过", verdict, total, total, sw));
            }

            progress.Report(Stage(96, "收尾", "整理光盘", total, total, sw));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(TranslateBurnError(ex.Message), ex);
        }
        finally
        {
            if (request.EjectAfterWrite)
            {
                await RunAsync(Drutil, new[] { "-drive", driveIndex, "tray", "eject" }, CancellationToken.None, ignoreFailure: true)
                    .ConfigureAwait(false);
            }
            else
            {
                // 用户选择不弹盘：把盘收回并重新挂载（hdiutil 已用 -noeject 留在驱动器中）。
                await RunAsync(Drutil, new[] { "-drive", driveIndex, "tray", "close" }, CancellationToken.None, ignoreFailure: true)
                    .ConfigureAwait(false);
            }
            try { Directory.Delete(tempRoot, true); } catch { /* ignore */ }
        }

        progress.Report(Stage(100, "完成",
            appended ? "已追加新会话，可继续追加或取出光盘" : "写入完成，可继续追加或取出光盘",
            total, total, sw));
    }

    /// <summary>在 staging 根目录生成 SHA256SUMS.txt（相对路径，sha256sum 兼容格式）。</summary>
    private static async Task<int> WriteSha256ManifestAsync(string staging, CancellationToken ct)
    {
        string manifestPath = Path.Combine(staging, "SHA256SUMS.txt");
        int count = 0;
        await using (var writer = new StreamWriter(manifestPath, append: false))
        {
            var files = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal);
            foreach (string path in files)
            {
                ct.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(staging, path);
                if (relative == "SHA256SUMS.txt") continue;
                await using var stream = File.OpenRead(path);
                using var sha = System.Security.Cryptography.SHA256.Create();
                string hash = Convert.ToHexString(await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false));
                await writer.WriteLineAsync($"{hash}  {relative}").ConfigureAwait(false);
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// 读取盘上全部会话的文件清单。
    /// 优先直接裸读（挂载状态下普通读可行，避免卸载打断用户）；
    /// 实在读不了才降级为「卸载 → 读 → 回挂」。
    /// </summary>
    public IReadOnlyList<DiscSession> ReadDiscSessions(string devicePath, int expectedSessions)
    {
        string raw = ToRawDevice(devicePath);
        string block = ToBlockDevice(devicePath);

        var starts = IsoSessionReader.ScanSessionStarts(raw, expectedSessions, out int lastExtent);
        if (starts.Count == 0)
        {
            bool unmounted = false;
            try
            {
                var (code, _) = RunList(DiskUtil, $"unmount {block}");
                if (code != 0) RunList(DiskUtil, $"unmountDisk {block}");
                unmounted = true;
                starts = IsoSessionReader.ScanSessionStarts(raw, expectedSessions, out lastExtent);
            }
            finally
            {
                if (unmounted)
                    RunList(DiskUtil, $"mountDisk {block.Replace("/dev/", "")}", timeoutMs: 8000);
            }
        }

        if (starts.Count == 0) return Array.Empty<DiscSession>();
        return IsoSessionReader.ReadSessions(raw, starts, lastExtent);
    }

    /// <summary>写后校验：重新读盘，确认新增了会话并回报可追加状态。</summary>
    internal static string VerifyAfterBurn(string rawDevice, int sessionsBefore, bool appended)
    {
        var after = MacGrowisofsDriver.QueryMediaState(rawDevice);
        int sessionsAfter = after?.TrackStarts.Count ?? 0;
        if (sessionsAfter <= sessionsBefore)
            throw new InvalidOperationException("写后校验失败：光盘上没有新增会话，可能是介质或光驱异常。建议换一张盘重试。");
        return after!.IsAppendable
            ? $"校验通过：已写入第 {sessionsAfter} 个会话，光盘仍可追加。"
            : $"校验通过：已写入第 {sessionsAfter} 个会话，但光盘已关闭（不可再追加）。";
    }

    /// <summary>把 hdiutil / drutil 的底层报错翻译成用户能理解的提示。</summary>
    private static string TranslateBurnError(string message)
    {
        if (message.Contains("not appendable", StringComparison.OrdinalIgnoreCase)
            || message.Contains("cannot append", StringComparison.OrdinalIgnoreCase)
            || message.Contains("media is not blank", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not blank", StringComparison.OrdinalIgnoreCase))
        {
            return "这张光盘已经关闭（不可追加）。请换一张新的 DVD-R，或改用可擦写的 DVD-RW。";
        }
        if (message.Contains("no CD/DVD drives present", StringComparison.OrdinalIgnoreCase)
            || message.Contains("no CD/DVD drives", StringComparison.OrdinalIgnoreCase))
        {
            return "没有检测到刻录光驱（或光驱里没有光盘），请插入光盘后重试。";
        }
        if (message.Contains("操作不被设备支持", StringComparison.Ordinal))
        {
            return "光驱不支持这次刻录操作，请检查介质类型或重试。";
        }
        if (message.Contains("No space left", StringComparison.OrdinalIgnoreCase)
            || message.Contains("no space", StringComparison.OrdinalIgnoreCase))
        {
            return "光盘空间不足，请减少文件后重试。";
        }
        return message;
    }

    /// <summary>把待写入条目复制进临时目录（保持原文件名，支持中文/空格）。</summary>
    private static void StageInto(IReadOnlyList<PendingFile> files, string staging,
        Action<long> onCopied, CancellationToken ct)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string trimmed = file.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(name)) name = "item";

            string targetName = name;
            int n = 1;
            while (!used.Add(targetName))
            {
                string ext = Path.GetExtension(name);
                string stem = Path.GetFileNameWithoutExtension(name);
                targetName = $"{stem}_{++n}{ext}";
            }

            string dest = Path.Combine(staging, targetName);
            if (Directory.Exists(trimmed))
            {
                CopyTree(trimmed, dest, onCopied, ct);
            }
            else if (File.Exists(trimmed))
            {
                File.Copy(trimmed, dest);
                onCopied(new FileInfo(trimmed).Length);
            }
        }
    }

    private static void CopyTree(string source, string dest, Action<long> onCopied, CancellationToken ct)
    {
        Directory.CreateDirectory(dest);
        foreach (string entry in Directory.EnumerateFileSystemEntries(source))
        {
            ct.ThrowIfCancellationRequested();
            string target = Path.Combine(dest, Path.GetFileName(entry));
            if (Directory.Exists(entry))
            {
                CopyTree(entry, target, onCopied, ct);
            }
            else if (File.Exists(entry))
            {
                File.Copy(entry, target);
                onCopied(new FileInfo(entry).Length);
            }
        }
    }

    private static string ToRawDevice(string path)
    {
        var name = path.Trim();
        if (name.StartsWith("/dev/", StringComparison.OrdinalIgnoreCase)) name = name[5..];
        name = name.TrimStart('r');
        return "/dev/r" + name;
    }

    private static string ToBlockDevice(string path)
    {
        var name = path.Trim();
        if (name.StartsWith("/dev/", StringComparison.OrdinalIgnoreCase)) name = name[5..];
        name = name.TrimStart('r');
        return "/dev/" + name;
    }

    private static string QueryDriveIndex()
    {
        var (_, output) = RunList(Drutil, "list");
        return MacGrowisofsDriver.ParseDriveIndex(output);
    }

    private static (int, string) RunList(string exe, string cmd, int timeoutMs = 5000)
    {
        try
        {
            var psi = ProcessRunner.CreateStartInfo(exe, cmd);
            using var p = Process.Start(psi);
            if (p is null) return (-1, string.Empty);

            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();

            // 关键：磁盘有 TCC 权限未决时 diskutil 会一直挂着等授权，
            // 不能无限 WaitForExit，否则界面永远停在"没有检测到光盘"。
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return (-1, string.Empty);
            }
            return (p.ExitCode, outTask.Result + errTask.Result);
        }
        catch { return (-1, string.Empty); }
    }

    private static string Extract(string text, string pattern)
    {
        var m = Regex.Match(text, pattern, RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
    }

    /// <summary>
    /// 从 drutil status 解析容量：取所有 "blocks: N" 中的最大值 × 2048。
    /// 输出含 Overwritable / Space Free / Space Used 三行，最大值即总容量。
    /// </summary>
    internal static long ParseDrutilCapacity(string output)
    {
        long maxBlocks = 0;
        foreach (Match m in Regex.Matches(output, @"blocks:\s*(\d+)", RegexOptions.IgnoreCase))
        {
            if (long.TryParse(m.Groups[1].Value, out long blocks) && blocks > maxBlocks)
                maxBlocks = blocks;
        }
        return maxBlocks > 0 ? maxBlocks * UdfProbe.SectorSize : 0;
    }

    // drutil status 中 "Space Free:" / "Space Used:" 行里的 blocks 数。
    private static long ParseDrutilBlocks(string output, string label)
    {
        var m = Regex.Match(output, Regex.Escape(label) + @"[^\n]*?blocks:\s*(\d+)", RegexOptions.IgnoreCase);
        return m.Success && long.TryParse(m.Groups[1].Value, out long blocks)
            ? blocks * UdfProbe.SectorSize
            : 0;
    }

    private static long ParseCapacity(string info)
    {
        var m = Regex.Match(info, @"Disk Size:\s*([\d.]+)\s*([KMGT]?B)", RegexOptions.IgnoreCase);
        if (!m.Success) return 0;
        double value = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        string unit = m.Groups[2].Value.ToUpperInvariant();
        return unit switch
        {
            "KB" => (long)(value * 1024),
            "MB" => (long)(value * 1024 * 1024),
            "GB" => (long)(value * 1024 * 1024 * 1024),
            "TB" => (long)(value * 1024L * 1024 * 1024 * 1024),
            _ => (long)value
        };
    }
}
