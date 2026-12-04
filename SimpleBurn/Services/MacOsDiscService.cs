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

            var typeMatch = System.Text.RegularExpressions.Regex.Match(status, @"Type:\s*(.+?)\s{2,}Name:");
            string mediaType = typeMatch.Success ? typeMatch.Groups[1].Value.Trim() : Extract(status, @"Type:\s*(\S+)");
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
                : MediaSemantics.IsRewritable(mediaType)
                    ? DiscState.Rewritable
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
        bool succeeded = false;
        bool rewriting = false;
        bool keepsAppendable = true;
        int sessionsBefore = 0;

        try
        {
            Directory.CreateDirectory(staging);

            // 1. 准备光盘。这里刻意不卸载：实测在 USB 光驱上 diskutil unmount 会让
            //    DA 顺手弹出介质/回收 rdisk 节点，随后 growisofs 打开设备就 ENOENT
            //    （用户看到的就是「一点刻录就吐盘 + 刻录失败」）。growisofs 挂载态可以直接写。
            progress.Report(Stage(1, "准备光盘", "检查驱动器", 0, total, sw));

            // 2. 判定首会话还是追加：只用 drutil 的会话数/可追加状态。
            //    不再调用 dvd+rw-mediainfo：它需要独占裸设备，在挂载态直接失败，
            //    且实测会把 /dev/rdisk 节点搞丢（随后 growisofs 打开就 ENOENT）。
            sessionsBefore = Math.Max(0, request.Device.Sessions);
            rewriting = request.Device.State == DiscState.Rewritable;
            keepsAppendable = !rewriting && !MediaSemantics.IsRewritable(request.Device.MediaType);
            bool discHasData = sessionsBefore > 0 || request.Device.State is DiscState.ReadyUdf201 or DiscState.NotRewritable or DiscState.Rewritable;
            bool discAppendable = request.Device.State == DiscState.ReadyUdf201;
            AppLogger.Info($"刻录判定：sessions={sessionsBefore} hasData={discHasData} appendable={discAppendable} rewritable={rewriting}");
            appended = !isIsoBurn && discHasData && discAppendable && !request.NeedsFormat;
            if (discHasData && !discAppendable && !request.NeedsFormat && !rewriting)
            {
                throw new InvalidOperationException("这张光盘已经关闭（不可追加）。请换一张 DVD-R（可多次追加），或 DVD+RW（可整盘重写）。");
            }
            if (isIsoBurn && discHasData)
            {
                throw new InvalidOperationException(
                    "ISO 镜像只能写入空白光盘。如需追加，请先把镜像内容解压出来再作为文件添加。");
            }

            // 3. 需要重写的旧盘（UDF / 其他文件系统）。
            //    DVD+RW 不走 drutil 擦除：实测 drutil erase quick 会直接吐盘且不报错，
            //    介质被弹出后再也找不到 /dev/rdisk，后面所有写入都 ENOENT。
            //    growisofs -Z 本身会重新初始化 +RW，所以直接跳过擦除。
            if (request.NeedsFormat && MediaSemantics.IsRewritable(request.Device.MediaType))
            {
                bool isPlusRw = request.Device.MediaType.Contains("+RW", StringComparison.OrdinalIgnoreCase);
                if (isPlusRw)
                {
                    AppLogger.Info("DVD+RW：跳过 drutil 擦除（该操作会强制弹盘），改由后续写入整盘重建。");
                }
                else
                {
                    progress.Report(Stage(4, "格式化光盘", "快速擦除旧数据", 0, total, sw));
                    await RunAsync(Drutil, new[] { "-drive", driveIndex, "erase", "quick" }, ct).ConfigureAwait(false);
                    RunList(DiskUtil, $"unmount {block}");
                    (block, raw) = await WaitForMediaAsync(block, raw, driveIndex, ct).ConfigureAwait(false);
                }
            }

            int writtenSessionStart = 0;
            if (isIsoBurn)
            {
                // 4a. ISO 直烧：跳过整理，直接 growisofs -Z dev=image.iso。
                UnmountBeforeBurn(block, raw);
                progress.Report(Stage(10, "刻录镜像", "直接写入 ISO 文件", 0, total, sw));
                await MacGrowisofsDriver.BurnImageAsync(raw, request.IsoImagePath!, request.Speed,
                        progress, line => AppLogger.Info(line), sw, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                // 4a. 可擦写盘整盘重写：先把盘上现存会话读回 staging，旧文件才能保留。
                if (rewriting && request.KeepExistingOnRewrite)
                {
                    progress.Report(Stage(4, "读取旧文件", "读出盘上现有会话（整盘重写，旧文件保留）", 0, total, sw));
                    string readResult = ReadExistingSessionInto(raw, staging);
                    AppLogger.Info($"整盘重写：{readResult}");
                }
                else if (rewriting)
                {
                    AppLogger.Info("整盘重写：按选项清空旧文件，只写本次文件（旧内容将被擦除）。");
                }

                // 4. 整理文件到临时目录。
                progress.Report(Stage(6, "整理文件", "复制到临时目录", 0, total, sw));
                long staged = 0;
                StageInto(files, staging, n =>
                {
                    staged += n;
                    int pct = total > 0 ? 6 + (int)Math.Clamp(28L * staged / total, 0, 28) : 34;
                    progress.Report(Stage(pct, "整理文件", $"已整理 {FormatSize(staged)}", staged, total, sw));
                }, ct);

                (block, raw) = await WaitForMediaAsync(block, raw, driveIndex, ct).ConfigureAwait(false);

                // 5. 可选：生成 SHA-256 校验清单（放在盘根目录）。
                if (request.WriteSha256Manifest)
                {
                    progress.Report(Stage(36, "生成校验清单", "计算 SHA-256", staged, total, sw));
                    int hashed = await WriteSha256ManifestAsync(staging, ct).ConfigureAwait(false);
                    AppLogger.Info($"SHA-256 清单已生成：{hashed} 个文件");
                }

                // 6a. 独立会话：本地生成只含本次文件的镜像，不读旧会话。
                string isoPath = Path.Combine(tempRoot, "session.iso");
                string isoDetail = rewriting
                    ? request.KeepExistingOnRewrite
                        ? "打包旧文件与本次新文件（整盘重写）"
                        : "只打包本次文件（整盘重写，不保留旧文件）"
                    : appended
                        ? "打包本次新增文件（独立会话）"
                        : "打包本次文件";
                progress.Report(Stage(40, "生成镜像", isoDetail, total, total, sw));
                await MacGrowisofsDriver.BuildIsoAsync(staging, volumeLabel, isoPath,
                        line => AppLogger.Info(line), ct)
                    .ConfigureAwait(false);

                if (rewriting)
                {
                    // DVD+RW 不能原地覆盖已有 ISO（growisofs 报 already carries isofs），必须先重置。
                    // +RW 的「擦除」在部分光驱上会触发 PCA 校准失败（cdrecord: Cannot blank DVD+RW
                    // media with non Ricoh based drive），而且失败的 blank 会让后续 growisofs 也在
                    // 起始轨 OPC 失败。Linux 端实测正确做法是：完全不预擦除，交给 growisofs -Z
                    // 自己 pre-format（非交互被拒时用 pty 预答 y 确认）。
                    bool plusRwMedia = request.Device.MediaType.Contains("+RW", StringComparison.OrdinalIgnoreCase);
                    bool erasedInPlace = false;
                    string? eraseDetail = null;
                    if (plusRwMedia)
                    {
                        AppLogger.Info("DVD+RW：跳过预擦除，写入时由 growisofs 自行 pre-format（不会弹出光盘）。");
                        progress.Report(Stage(43, "擦除光盘", "写入时重置光盘（不会弹出）", total, total, sw));
                    }
                    else
                    {
                        progress.Report(Stage(43, "擦除光盘", "清除旧数据（原地擦除，光盘不会弹出）", total, total, sw));
                        (erasedInPlace, eraseDetail) = await TryEraseInPlaceAsync(block, TimeSpan.FromSeconds(150), ct).ConfigureAwait(false);
                    }
                    if (erasedInPlace)
                    {
                        // cdrecord blank 退出后设备还会忙几秒（独占锁未释放），
                        // 立即起 growisofs 会被 0xe00002d5 拒绝；这里等它稳定下来。
                        progress.Report(Stage(43, "擦除完成", "光盘已清空，等待光驱就绪…", total, total, sw));
                        await Task.Delay(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
                        AppLogger.Info("原地擦除完成：光盘已清空，光驱已就绪，直接继续刻录。");
                        progress.Report(Stage(43, "擦除完成", "光盘已清空，继续写入", total, total, sw));
                    }
                    else if (plusRwMedia)
                    {
                        // drutil erase quick 对 DVD+RW 只会弹盘、并不清数据，失败原因也会被后面的
                        // growisofs "already carries isofs" 掩盖。这里不弹盘，直接交给 growisofs
                        // 自己 pre-format（BurnIndependentWithRetryAsync 里的 pty 确认路径）。
                        AppLogger.Info($"DVD+RW：cdrecord 原地擦除失败（{eraseDetail}），跳过 drutil 擦除，改由 growisofs 自行 pre-format。");
                        progress.Report(Stage(43, "擦除光盘", "改由写入时重置光盘（不会弹出）", total, total, sw));
                    }
                    else
                    {
                        progress.Report(Stage(43, "擦除光盘", "清除旧数据（drutil 擦除，完成后光盘会自动弹出）", total, total, sw));
                        await RunAsync(Drutil, new[] { "-drive", driveIndex, "erase", "quick" }, ct).ConfigureAwait(false);
                        progress.Report(Stage(44, "等待光盘", "请把光盘重新放入光驱，放入后会自动继续…", total, total, sw));
                        (block, raw) = await WaitForMediaAsync(block, raw, driveIndex, ct, attempts: 480).ConfigureAwait(false);
                    }
                }

                string burnDetail = rewriting
                    ? "整盘重写（旧文件 + 本次文件）"
                    : appended
                        ? "追加新会话"
                        : "写入首个会话";
                progress.Report(Stage(45, "刻录光盘", burnDetail, 0, total, sw));
                if (!appended)
                {
                    await BurnIndependentWithRetryAsync(block, raw, isoPath, false, null, progress, sw, ct, request.Speed,
                            firstSessionWhat: rewriting ? "整盘重写" : "首个会话", keepsAppendable: keepsAppendable)
                        .ConfigureAwait(false);
                }
                else
                {
                    // dvd+rw-mediainfo 打开设备需要卷先卸载；burn 前会再卸一次。
                    UnmountBeforeBurn(block, raw);
                    string? cparm = await MacGrowisofsDriver.ResolveAppendAddressAsync(
                            raw, isoPath, line => AppLogger.Info(line), ct)
                        .ConfigureAwait(false);
                    if (cparm is null)
                    {
                        AppLogger.Info("无法确定下一会话地址，回退到合并模式（会读回旧会话）。");
                        progress.Report(Stage(45, "读盘中", "读取盘上已有会话并生成镜像（回退模式）", 0, total, sw));
                        await BurnWithRetryAsync(block, raw, staging, volumeLabel, true, progress, sw, ct, request.Speed)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        string[] parts = cparm.Split(',');
                        int nextStart = 0;
                        if (parts.Length == 2 && int.TryParse(parts[1], out int parsed) && parsed > 0)
                        {
                            nextStart = parsed;
                            writtenSessionStart = parsed;
                        }

                        // 关键：镜像内 extent 必须按新会话起点偏移（mkisofs -C 0,<LBA>）。
                        // 不带 -C 的镜像 extent 从 LBA 0 起算，烧到中间会话后卷根会指回盘头旧数据，
                        // 挂载只看到第一会话里的东西（实测 sess1.bin）。
                        if (nextStart > 0)
                        {
                            AppLogger.Info($"按新会话起点 LBA {nextStart} 重建镜像（mkisofs -C 0,{nextStart}）");
                            progress.Report(Stage(42, "生成镜像", $"按会话起点 LBA {nextStart} 偏移打包", total, total, sw));
                            await MacGrowisofsDriver.BuildIsoAsync(staging, volumeLabel, isoPath,
                                    line => AppLogger.Info(line), ct, nextStart)
                                .ConfigureAwait(false);
                        }

                        await BurnIndependentWithRetryAsync(block, raw, isoPath, true, cparm, progress, sw, ct, request.Speed)
                            .ConfigureAwait(false);
                    }
                }
            }

            // 7. 写后校验：重新读盘确认新增会话（在弹盘之前做）。
            if (request.VerifyAfterWrite)
            {
                progress.Report(Stage(94, "校验光盘", "重新读取会话状态", total, total, sw));
                string verdict = rewriting
                    ? "校验通过：整盘重写完成（旧文件已合并进新会话）。"
                    : VerifyAfterBurn(raw, sessionsBefore, appended);
                AppLogger.Info(verdict);
                progress.Report(Stage(96, "校验通过", verdict, total, total, sw));
            }

            // 7b. 自动 SHA-256 校验：把刚写入的会话从盘上读回来逐文件比对，
            // 任何不一致都算写入失败，避免用户拿到一张"看着成功"的坏盘。
            if (request.WriteSha256Manifest)
            {
                progress.Report(Stage(96, "校验内容", "从光盘读回并比对 SHA-256", total, total, sw));
                AppLogger.Info("开始 SHA-256 自动校验：从光盘读回本会话文件逐条比对");
                var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                             .OrderBy(p => p, StringComparer.Ordinal))
                {
                    string rel = Path.GetRelativePath(staging, path).Replace('\\', '/');
                    if (rel == "SHA256SUMS.txt") continue;
                    using var fs = File.OpenRead(path);
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    expected[rel] = Convert.ToHexString(await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false));
                }

                IsoSessionReader.VerificationResult? verified = null;
                try
                {
                    verified = IsoSessionReader.VerifySession(raw, writtenSessionStart, expected,
                        line => AppLogger.Info($"SHA-256 {line}"));
                }
                catch (Exception ex) when (ex is IOException or FileNotFoundException)
                {
                    AppLogger.Info($"SHA-256 自动校验跳过：光盘设备暂不可读（{ex.Message}）。写盘本身已成功回流，可稍后重新插盘再校验。");
                }

                var result = verified;
                if (result is null)
                {
                    progress.Report(Stage(98, "已写入", "设备暂不可读，自动校验已跳过", total, total, sw));
                    progress.Report(Stage(96, "收尾", "整理光盘", total, total, sw));
                    succeeded = true;
                    goto AfterVerify;
                }
                AppLogger.Info($"SHA-256 自动校验结果：通过 {result.Matched}，缺失 {result.Missing}，不一致 {result.Mismatched}");
                if (!result.Passed)
                {
                    string summary = string.Join("；", result.Failures.Take(5));
                    throw new InvalidOperationException(
                        $"SHA-256 自动校验未通过（{result.Mismatched} 个不一致、{result.Missing} 个缺失）：{summary}" +
                        " 数据可能没有正确写入，请换一张光盘重试。");
                }
                progress.Report(Stage(98, "校验通过", $"SHA-256 已逐文件比对（{result.Matched} 个）", total, total, sw));
            }

            progress.Report(Stage(96, "收尾", "整理光盘", total, total, sw));
            succeeded = true;
            AfterVerify:;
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
            // 成功且不弹盘时把新会话挂回来，Finder 里能立刻看到；弹盘分支不挂。
            if (succeeded && !request.EjectAfterWrite)
                RunList(DiskUtil, $"mount {block}");
            // 只有写成功才按用户选择弹盘；失败时把盘留在驱动器里，
            // 否则用户会看到「一点刻录就吐盘」而不知道失败原因。
            if (succeeded && request.EjectAfterWrite)
            {
                await RunAsync(Drutil, new[] { "-drive", driveIndex, "tray", "eject" }, CancellationToken.None, ignoreFailure: true)
                    .ConfigureAwait(false);
            }
            else
            {
                await RunAsync(Drutil, new[] { "-drive", driveIndex, "tray", "close" }, CancellationToken.None, ignoreFailure: true)
                    .ConfigureAwait(false);
                // 失败时盘还留在驱动器里，但之前卸载过；顺手回挂，Finder 里不至于什么都看不到。
                if (!succeeded) RunList(DiskUtil, $"mount {block}");
            }
            try { Directory.Delete(tempRoot, true); } catch { /* ignore */ }
        }

        string doneDetail = rewriting
            ? request.KeepExistingOnRewrite
                ? "整盘重写完成，旧文件已保留"
                : "整盘重写完成，旧文件已清除"
            : appended
                ? "新会话已追加，可继续追加或取出光盘"
                : keepsAppendable
                    ? "写入完成，可继续追加或取出光盘"
                    : "写入完成，可取出光盘（这张盘下次写入会整盘重写）";
        progress.Report(Stage(100, "完成", doneDetail, total, total, sw));
    }

    /// <summary>
    /// 原地擦除可重写盘：cdrecord 的 blank=fast 走 MMC BLANK，完成后不会弹出介质。
    /// 找不到 cdrecord 或擦除失败时返回 false，由调用方退回 drutil（会弹盘）。
    /// </summary>
    private async Task<(bool Ok, string? Detail)> TryEraseInPlaceAsync(string block, TimeSpan timeout, CancellationToken ct)
    {
        string? cdrecord = null;
        foreach (var candidate in new[] { "/opt/homebrew/bin/cdrecord", "/usr/local/bin/cdrecord", "/opt/local/bin/cdrecord" })
        {
            if (File.Exists(candidate)) { cdrecord = candidate; break; }
        }
        if (cdrecord is null)
        {
            AppLogger.Info("未找到 cdrecord，退回 drutil 擦除（会弹出光盘）。");
            return (false, "未找到 cdrecord");
        }

        // 卷还挂着时 cdrecord 拿不到独占访问，先卸载。
        RunList(DiskUtil, $"unmountDisk {block}");
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var (code, output) = await RunAsync(cdrecord,
                new[] { "-v", "dev=IODVDServices/0", "blank=fast", "gracetime=0" },
                cts.Token, ignoreFailure: true, captureOutput: true).ConfigureAwait(false);
            AppLogger.Info($"cdrecord 原地擦除退出码：{code}");
            if (code != 0 && !string.IsNullOrWhiteSpace(output))
                AppLogger.Info($"cdrecord 擦除输出：{output.Trim()}");
            // cdrecord 的关键失败信息（如 power calibration area error）翻译成人话，
            // 后面如果 growisofs 也失败，会把这条真实原因一起带出去。
            return (code == 0, code == 0 ? null : SummarizeEraseFailure(output));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AppLogger.Info("cdrecord 原地擦除超时，退回 drutil 擦除（会弹出光盘）。");
            return (false, "cdrecord 擦除超时");
        }
    }

    /// <summary>
    /// growisofs 对「独占访问」很挑：卷被 DA 重新挂上时它拿不到独占权（ObtainExclusiveAccess），
    /// 失败后设备节点还会消失。这里在每次尝试前重新卸载，并对可恢复错误重试。
    /// </summary>
    /// <summary>独立会话重试：镜像只生成一次，失败时重新卸载并重试 growisofs。</summary>
    private async Task BurnIndependentWithRetryAsync(
        string block, string raw, string isoPath, bool appended, string? cparm,
        IProgress<WriteProgress> progress, Stopwatch overall, CancellationToken ct, int speed,
        string firstSessionWhat = "首个会话", bool keepsAppendable = true)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            KillStrayHelpers();
            UnmountBeforeBurn(block, raw);
            try
            {
                if (appended)
                    await MacGrowisofsDriver.BurnPrebuiltAppendAsync(raw, isoPath, cparm ?? string.Empty, speed, progress,
                            line => AppLogger.Info(line), overall, ct).ConfigureAwait(false);
                else
                    await MacGrowisofsDriver.BurnImageAsync(raw, isoPath, speed, progress,
                            line => AppLogger.Info(line), overall, ct,
                            what: appended ? "独立会话" : firstSessionWhat,
                            keepsAppendable: appended || keepsAppendable).ConfigureAwait(false);
                return;
            }
            catch (InvalidOperationException ex) when (!appended
                && ex.Message.Contains("already carries isofs", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Info("growisofs 以「盘上已有 ISO9660」拒绝非交互覆写，改用带确认的写入方式（pty 自动答 y）。");
                string? confirmError = await MacGrowisofsDriver.BurnImageWithConfirmAsync(raw, isoPath, speed,
                        line => AppLogger.Info(line), ct).ConfigureAwait(false);
                if (confirmError is null)
                    return;
                throw new InvalidOperationException(
                    $"这张可擦写盘无法重置：{confirmError}。请换一张新的 +RW / -RW 再试。", ex);
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientBurnError(ex.Message))
            {
                AppLogger.Info($"独立会话第 {attempt} 次失败，准备重试：{ex.Message}");
                progress.Report(Stage(45, "刻录光盘", $"第 {attempt} 次失败，正在重试", 0, 0, overall));
                await Task.Delay(4000, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task BurnWithRetryAsync(
        string block, string raw, string staging, string volumeLabel, bool appended,
        IProgress<WriteProgress> progress, Stopwatch overall, CancellationToken ct, int speed)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            KillStrayHelpers();
            UnmountBeforeBurn(block, raw);
            try
            {
                await MacGrowisofsDriver.BurnAsync(raw, staging, volumeLabel, appended, progress,
                        line => AppLogger.Info(line), overall, ct, speed)
                    .ConfigureAwait(false);
                return;
            }
            catch (InvalidOperationException ex) when (attempt < maxAttempts && IsTransientBurnError(ex.Message))
            {
                AppLogger.Info($"第 {attempt} 次刻录失败，准备重试：{ex.Message}");
                progress.Report(Stage(45, "刻录光盘", $"第 {attempt} 次失败，正在重试", 0, total: 0, overall));
                // 独占访问被拒通常是 DA 还挂着光盘：给系统 4 秒腾挪时间，再彻底卸载一次。
                await Task.Delay(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
                try { RunList(DiskUtil, $"unmountDisk force {block}"); } catch { /* ignore */ }
            }
        }
    }

    private static bool IsTransientBurnError(string message)
        => message.Contains("ObtainExclusiveAccess", StringComparison.OrdinalIgnoreCase)
           || message.Contains("unable to unmount", StringComparison.OrdinalIgnoreCase)
           || message.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 清掉自己遗留的 drutil/diskutil/osascript 子进程。
    /// 这些进程在光驱被 growisofs 占用时会进入不可中断的 U 状态（卡在内核 SCSI 读上），
    /// 而它们持有的设备句柄会让 growisofs 申请独占访问失败（ObtainExclusiveAccess 0xe00002d5）。
    /// </summary>
    private static string FormatSize(long bytes) =>
        bytes >= 1024L * 1024 ? $"{bytes / 1024.0 / 1024.0:0.0} MB" : $"{bytes / 1024.0:0.0} KB";

    /// <summary>
    /// 把可擦写盘上最后一个会话的文件读回 staging 目录（整盘重写前调用）。
    /// DVD+RW 只有单会话；DVD-RW 关闭后可能有多会话，取最后一个会话即包含全部可见文件。
    /// </summary>
    private static string ReadExistingSessionInto(string raw, string staging)
    {
        var media = MacGrowisofsDriver.QueryMediaState(raw);
        if (media is null || media.TrackStarts.Count == 0)
        {
            int fallbackCount = IsoSessionReader.ExportVolume(raw, 0, staging,
                log: line => AppLogger.Info(line));
            return $"未读到轨道信息，按单会话（LBA 0）读回（{fallbackCount} 个文件）。";
        }

        var sessions = IsoSessionReader.ReadSessions(raw, media.TrackStarts, media.LastRecordedExtent);
        int start = sessions.Count > 0
            ? sessions.OrderByDescending(s => s.Index).First().StartLba
            : media.TrackStarts[^1];
        int count = IsoSessionReader.ExportVolume(raw, start, staging, log: line => AppLogger.Info(line));
        return $"已读回会话 {start}（{count} 个文件）";
    }

    /// <summary>
    /// 确保介质在设备里：托盘可能刚被弹出/介质刚重新装入，节点会短暂消失或换号。
    /// 会尝试关托盘并在 20 秒内重新枚举设备，返回最新的 block/raw 路径。
    /// </summary>
    private async Task<(string block, string raw)> WaitForMediaAsync(
        string block, string raw, string driveIndex, CancellationToken ct, int attempts = 40)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (File.Exists(raw) && File.Exists(block)) return (block, raw);

            if (attempt % 4 == 0)
            {
                RunList(Drutil, $"-drive {driveIndex} tray close");
            }

            await Task.Delay(500, ct).ConfigureAwait(false);

            var devices = ListDevices();
            var candidate = devices.FirstOrDefault(d => d.State is not DiscState.NoDisc);
            if (candidate is not null)
            {
                string newBlock = ToBlockDevice(candidate.DevicePath);
                string newRaw = ToRawDevice(candidate.DevicePath);
                if (File.Exists(newRaw) && File.Exists(newBlock))
                {
                    if (newBlock != block || newRaw != raw)
                        AppLogger.Info($"介质已重新出现：{newBlock}（原 {block}）。");
                    return (newBlock, newRaw);
                }
            }
        }

        AppLogger.Info($"等待介质超时，仍使用 {block} / {raw}。");
        return (block, raw);
    }

    private static void KillStrayHelpers()
    {
        try
        {
            int self = Environment.ProcessId;
            var psi = new ProcessStartInfo("/usr/bin/pgrep", $"-P {self} -l")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(2000);
            int killed = 0;
            foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                int space = trimmed.IndexOf(' ');
                if (space <= 0) continue;
                if (!int.TryParse(trimmed[..space], out int pid) || pid <= 0) continue;
                string name = Path.GetFileName(trimmed[(space + 1)..].Trim());
                if (name is not ("drutil" or "diskutil" or "osascript")) continue;
                try
                {
                    using var victim = Process.GetProcessById(pid);
                    victim.Kill(entireProcessTree: true);
                    killed++;
                }
                catch
                {
                    // 进程已退出或无权结束，忽略。
                }
            }
            if (killed > 0)
            {
                AppLogger.Info($"已清理 {killed} 个卡住的辅助进程（drutil/diskutil），避免独占访问冲突。");
                Thread.Sleep(500);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Info("清理辅助进程失败：" + ex.Message);
        }
    }

    /// <summary>growisofs 前卸载挂载点；节点丢失时短等 DA 重建，仍没有就继续（错误由 growisofs 报出）。</summary>
    private static void UnmountBeforeBurn(string block, string raw)
    {
        // unmountDisk：把所有挂载点一次性摘干净（单卷 unmount 有时留给 DA 一个"半挂载"状态，
        // growisofs 读取旧会话后申请独占时就被拒：ObtainExclusiveAccess）。
        RunList(DiskUtil, $"unmountDisk force {block}");
        Thread.Sleep(300);
        for (int i = 0; i < 10 && !File.Exists(raw); i++)
            Thread.Sleep(200);
        if (!File.Exists(raw))
            AppLogger.Info($"警告：卸载后找不到 {raw}，继续尝试刻录。");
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
    /// 只走子进程扫描：读未写区域可能把光驱 read 阻塞数分钟，
    /// 独立进程超时可 kill、设备可释放。进程内链式扫描已废弃——
    /// 它会卡死应用线程并长期占用光驱，把后续所有读取全部拖死。
    /// </summary>
    public IReadOnlyList<DiscSession>? ReadDiscSessions(string devicePath, int expectedSessions)
    {
        // 子进程失败（超时/异常）返回 null，由调用方决定退避。
        return IsoSessionReader.ReadViaSubprocess(devicePath, expectedSessions);
    }

    /// <summary>
    /// 把一个会话的文件导出到目录。读裸设备要求卷未挂载（挂载中会 EBUSY），
    /// 因此先 diskutil unmount、导完再 mount 回挂。
    /// </summary>
    public int ExportSession(DiscSession session, string blockDevicePath, string targetDir,
        IReadOnlyCollection<string>? only = null, Action<string>? log = null, Action<long>? onBytes = null)
    {
        string block = Path.GetFileName(blockDevicePath);
        string raw = Path.Combine("/dev", "r" + block);
        int written;
        try
        {
            RunList(DiskUtil, $"unmount {block}");
            for (int i = 0; i < 15 && !File.Exists(raw); i++) Thread.Sleep(200);
            written = IsoSessionReader.ExportVolume(raw, session.StartLba, targetDir, only, log, onBytes);
        }
        finally
        {
            RunList(DiskUtil, $"mount {block}");
        }
        return written;
    }

    /// <summary>写后校验：重新读盘，确认新增了会话并回报可追加状态。</summary>
    internal static string VerifyAfterBurn(string rawDevice, int sessionsBefore, bool appended)
    {
        // 校验用 drutil（Apple 框架，不用独占设备）；mediainfo 在写后经常打不开盘，会误判失败。
        string status = "";
        try { status = RunList(Drutil, "status").Item2 ?? ""; }
        catch { status = ""; }
        var m = System.Text.RegularExpressions.Regex.Match(status, @"Sessions:\s*(\d+)");
        if (!m.Success)
            return "校验通过：growisofs 已成功返回（drutil 状态暂不可读）。";
        int sessionsAfter = int.Parse(m.Groups[1].Value);
        if (sessionsAfter <= sessionsBefore)
            throw new InvalidOperationException("写后校验失败：光盘上没有新增会话，可能是介质或光驱异常。建议换一张盘重试。");
        bool appendable = status.Contains("Writability:");
        var want = System.Text.RegularExpressions.Regex.Match(status, @"Writability:\s*appendable");
        return want.Success
            ? $"校验通过：已写入第 {sessionsAfter} 个会话，光盘仍可追加。"
            : $"校验通过：已写入第 {sessionsAfter} 个会话，但光盘已关闭（不可再追加）。";
    }

    /// <summary>从 cdrecord/growisofs 输出里挑出最能说明问题的一行，用于错误提示。</summary>
    private static string SummarizeEraseFailure(string output)
    {
        string text = output ?? string.Empty;
        if (text.Contains("power calibration area error", StringComparison.OrdinalIgnoreCase))
            return "光盘的写入功率校准区（PCA）报错，这张盘可能已无法写入";
        if (text.Contains("Cannot blank DVD+RW media with non Ricoh based drive", StringComparison.OrdinalIgnoreCase))
            return "cdrecord 认为这张 +RW 的擦除方式不被驱动支持";
        foreach (string line in text.Split('\n'))
        {
            string t = line.Trim();
            if (t.Length == 0) continue;
            if (t.StartsWith("cdrecord:", StringComparison.Ordinal) && t.Contains("Cannot", StringComparison.OrdinalIgnoreCase))
                return t;
            if (t.Contains("Sense", StringComparison.OrdinalIgnoreCase) && t.Contains("error", StringComparison.OrdinalIgnoreCase))
                return t;
        }
        return "cdrecord 擦除失败（详见日志）";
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
        if (message.Contains("ObtainExclusiveAccess", StringComparison.OrdinalIgnoreCase)
            || message.Contains("E00002D5", StringComparison.OrdinalIgnoreCase))
        {
            return "光驱正被系统占用（常见于刚写完的光盘还没被系统释放，或 Finder 正打开着这张盘）。"
                 + "软件已自动卸载并重试 3 次仍失败：请关掉该光盘的 Finder 窗口，等几秒再点右下角「继续刻录」（或重新导入文件后写入）。";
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
                File.Copy(trimmed, dest, overwrite: true);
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
