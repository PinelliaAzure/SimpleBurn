using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SimpleBurn.Models;

namespace SimpleBurn.Services;

/// <summary>
/// macOS 刻录引擎：mkisofs 生成 ISO 9660 + Joliet，growisofs 直接写 DVD-R 并保持可追加会话。
///
/// 为什么是 growisofs：
///   - growisofs 不加 -dvd-compat 时只关闭「当前会话」，不 finalize 光盘；实测
///     `drutil status` 仍显示 `Writability: appendable`、`Space Free` 几乎不变。
///   - drutil burn / hdiutil burn 即使加 -appendable / -noforceclose，实测都会把
///     DVD-R 写成 complete（Sessions 1 / Space Free 0 / DVD-ROM），无法追加。
///   - growisofs 走 Apple SCSI 传输（IOKit），普通用户即可写盘，不需要 sudo。
///
/// 已知兼容问题：growisofs 追加时会把上一会话镜像通过标准输入交给 mkisofs
/// （`mkisofs -M -`），而 Homebrew/cdrtools 的 mkisofs 不支持 stdin；
/// 这里生成一个包装脚本，把 stdin 转存为临时文件后转调真正的 mkisofs。
/// </summary>
internal static class MacGrowisofsDriver
{
    public const string GrowisofsTool = "growisofs";
    public const string MkisofsTool = "mkisofs";
    public const string MediaInfoTool = "dvd+rw-mediainfo";

    private static readonly string[] ToolDirs =
    {
        "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin"
    };

    /// <summary>工具查找顺序：SIMPLEBURN_TOOLS_DIR → Homebrew(Apple Silicon/Intel) → 系统目录 → PATH。</summary>
    public static string ResolveTool(string name)
    {
        string? dir = Environment.GetEnvironmentVariable("SIMPLEBURN_TOOLS_DIR");
        if (!string.IsNullOrWhiteSpace(dir))
        {
            string p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        foreach (string d in ToolDirs)
        {
            string p = Path.Combine(d, name);
            if (File.Exists(p)) return p;
        }
        return name;
    }

    public static bool IsAvailable() =>
        File.Exists(ResolveTool(GrowisofsTool)) && File.Exists(ResolveTool(MkisofsTool));

    // ------------------------------------------------------------------
    // 媒体信息
    // ------------------------------------------------------------------

    /// <summary>dvd+rw-mediainfo 的解析结果。</summary>
    internal sealed record MediaState(
        string DiscStatus,
        string MountedMedia,
        int NextWritableAddress,
        int LastRecordedExtent,
        IReadOnlyList<int> TrackStarts,
        int CapacityBlocks = 0)
    {
        public bool HasData => LastRecordedExtent > 0 && TrackStarts.Count > 0;

        public bool IsAppendable =>
            DiscStatus.Equals("appendable", StringComparison.OrdinalIgnoreCase)
            || DiscStatus.Equals("incomplete", StringComparison.OrdinalIgnoreCase)
            || DiscStatus.Equals("blank", StringComparison.OrdinalIgnoreCase);
    }

    internal static MediaState? ParseMediaState(string text)
    {
        // mediainfo 打不开设备时只输出错误行（unable to open），没有 Disc status——
        // 此时必须返回 null，不能让「未知」被当成「空白盘」。
        var statusMatch = Regex.Match(text, @"Disc status:\s*(\S+)", RegexOptions.IgnoreCase);
        if (!statusMatch.Success) return null;
        string status = statusMatch.Groups[1].Value;
        string media = Regex.Match(text, @"Mounted Media:\s*(.+)", RegexOptions.IgnoreCase).Groups[1].Value.Trim();
        int nwa = ParseInt(text, @"Next Writable Address:\s*(\d+)");
        int lre = ParseInt(text, @"Last Recorded Extent:\s*(\d+)");

        var tracks = new List<int>();
        foreach (Match m in Regex.Matches(text, @"Track Start Address:\s*(\d+)\*2KB"))
        {
            if (int.TryParse(m.Groups[1].Value, out int start)) tracks.Add(start);
        }
        if (tracks.Count == 0)
        {
            foreach (Match m in Regex.Matches(text, @"Track #\d+:\s*(\d+)"))
            {
                if (int.TryParse(m.Groups[1].Value, out int start)) tracks.Add(start);
            }
        }
        int capacity = ParseInt(text, @"READ CAPACITY:\s*(\d+)");
        return new MediaState(status.Trim(), media, nwa, lre, tracks, capacity);
    }

    /// <summary>读取 drive 当前媒体状态（需要设备未被 DA 独占；失败返回 null）。</summary>
    public static MediaState? QueryMediaState(string rawDevice)
    {
        string exe = ResolveTool(MediaInfoTool);
        if (!File.Exists(exe)) return null;
        try
        {
            var psi = new ProcessStartInfo(exe, rawDevice)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            string text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(20000))
            {
                try { p.Kill(true); } catch { /* ignore */ }
                return null;
            }
            return ParseMediaState(text);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>最后一个数据会话的起始 LBA（Track 列表中起始 ≤ 最后写入位置的报文）。</summary>
    internal static int LastSessionStart(MediaState state)
    {
        int start = 0;
        foreach (int trackStart in state.TrackStarts)
        {
            if (trackStart <= state.LastRecordedExtent && trackStart > start) start = trackStart;
        }
        return start;
    }

    // ------------------------------------------------------------------
    // 命令行参数
    // ------------------------------------------------------------------

    /// <summary>ISO 卷标：仅大写 ASCII 字母数字连字符下划线，空则用默认值。</summary>
    public static string SanitizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "SIMPLEBURN";
        var builder = new StringBuilder();
        foreach (char c in label.ToUpperInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-') builder.Append(c);
        }
        string result = builder.ToString();
        return string.IsNullOrEmpty(result) ? "SIMPLEBURN" : result[..Math.Min(32, result.Length)];
    }

    /// <summary>首会话：growisofs -Z 直接写盘（不加 -dvd-compat，光盘保持可追加）。</summary>
    internal static IReadOnlyList<string> BuildFirstSessionArguments(string rawDevice, string volumeLabel, string stagingDirectory, int speed = 0) =>
        WithSpeed(speed,
        [
            "-Z", rawDevice,
            // 不传 -input-charset utf-8：mkisofs 3.02a09 会把 UTF-8 字节数当成 Joliet 名长度，
            // 中文名写成「内容截断 + 尾随 NUL」，Windows CDFS 解析整目录失败（2026-12-13 真机复现；
            // 去掉该参数后 -R -J 产出的 Joliet 名正确）。
            "-R", "-J",
            "-V", SanitizeLabel(volumeLabel),
            stagingDirectory,
        ]);

    /// <summary>追加会话：growisofs -M 在现有会话后继续写（mkisofs 参数与首会话一致）。</summary>
    internal static IReadOnlyList<string> BuildAppendSessionArguments(string rawDevice, string volumeLabel, string stagingDirectory, int speed = 0) =>
        WithSpeed(speed,
        [
            "-M", rawDevice,
            "-R", "-J",
            "-V", SanitizeLabel(volumeLabel),
            stagingDirectory,
        ]);

    /// <summary>直接烧录现成 ISO 镜像：growisofs -Z dev=image（同样不加 -dvd-compat，保持可追加）。</summary>
    internal static IReadOnlyList<string> BuildIsoBurnArguments(string rawDevice, string isoPath, int speed = 0) =>
        WithSpeed(speed, ["-Z", $"{rawDevice}={isoPath}"]);

    /// <summary>
    /// 独立会话镜像的 mkisofs 参数。sessionStartLba &gt; 0 时加 <c>-C 0,&lt;LBA&gt;</c>：
    /// 镜像内所有 extent 按"即将落盘的会话起点"偏移，否则卷根仍指向 LBA 0 附近，
    /// 挂载时看到的是盘头旧会话的数据（实测就是 sess1.bin）。
    /// </summary>
    internal static IReadOnlyList<string> BuildIsoArguments(
        string staging, string volumeLabel, string isoPath, int sessionStartLba = 0)
    {
        var args = new List<string>
        {
            // 同上：不加 -input-charset utf-8，避免中文 Joliet 名被写坏。
            "-R", "-J", "-V", SanitizeLabel(volumeLabel),
        };
        if (sessionStartLba > 0)
        {
            args.Add("-C");
            args.Add($"0,{sessionStartLba}");
        }
        args.Add("-o");
        args.Add(isoPath);
        args.Add(staging);
        return args;
    }

    /// <summary>速度 > 0 时在最前面加 -speed 参数（growisofs 选项要放在 -Z/-M 之前）。</summary>
    internal static IReadOnlyList<string> WithSpeed(int speed, IReadOnlyList<string> args)
    {
        if (speed <= 0) return args;
        var merged = new List<string>(args.Count + 2) { "-speed", speed.ToString() };
        merged.AddRange(args);
        return merged;
    }

    /// <summary>growisofs 的输出文件：调用传入的 mkisofs，但把 `-M -`（stdin）转成临时文件。</summary>
    internal static string BuildMkisofsWrapperScript(string realMkisofsPath, string rawDevice = "")
    {
        string quoted = realMkisofsPath.Replace("'", "'\\''");
        string block = System.Text.RegularExpressions.Regex.Match(rawDevice, @"r?(disk\d+)").Groups[1].Value;
        return "#!/bin/bash\n" +
               "# growisofs 追加会话时用 \"-M -\" 从 stdin 传上一会话镜像；cdrtools 的 mkisofs\n" +
               "# 不支持 stdin，这里转存为临时文件再交给真正的 mkisofs。\n" +
               "args=()\n" +
               "tmp=\"\"\n" +
               "while [ $# -gt 0 ]; do\n" +
               "  case \"$1\" in\n" +
               "    -M|-dev)\n" +
               "      if [ \"$2\" = \"-\" ]; then\n" +
               "        tmp=$(mktemp \"${TMPDIR:-/tmp}/simpleburn-prev.XXXXXX\")\n" +
               "        echo \"[SIMPLEBURN] 正在把上一会话读回本地：这一步要读整盘旧内容（这台 USB 光驱约 1 MB/s，可能需要几分钟），读完后才开始写新数据。\" >&2\n" +
               "        cat > \"$tmp\"\n" +
               "        echo \"[SIMPLEBURN] 上一会话已读回，开始生成合并镜像。\" >&2\n" +
               (string.IsNullOrEmpty(block) ? "" : "        diskutil unmountDisk /dev/" + block + " >/dev/null 2>&1 || true\n") +
               "        args+=(\"$1\" \"$tmp\")\n" +
               "        shift 2\n" +
               "      else\n" +
               "        args+=(\"$1\" \"$2\"); shift 2\n" +
               "      fi\n" +
               "      ;;\n" +
               "    *) args+=(\"$1\"); shift ;;\n" +
               "  esac\n" +
               "done\n" +
               "'" + quoted + "' \"${args[@]}\"\n" +
               "status=$?\n" +
               "[ -n \"$tmp\" ] && rm -f \"$tmp\"\n" +
               "exit $status\n";
    }

    /// <summary>drutil list 输出里找第一个可刻录驱动器编号；找不到返回 "1"（drutil 默认）。</summary>
    internal static string ParseDriveIndex(string listOutput)
    {
        foreach (string line in listOutput.Split('\n'))
        {
            var m = Regex.Match(line, @"^\s*(\d+)\s+.*(USB|ATA|SATA|SCSI|FireWire)", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
        }
        return "1";
    }

    // ------------------------------------------------------------------
    // 刻录
    // ------------------------------------------------------------------

    /// <summary>
    /// 用 growisofs 烧录 staging 目录。进度按「已用时间 / 估算时间」推进（40%–97%）。
    /// </summary>
    internal static Task BurnAsync(
        string rawDevice, string stagingDirectory, string volumeLabel, bool append,
        IProgress<WriteProgress>? progress, Action<string> logLine,
        Stopwatch overall, CancellationToken ct, int speed = 0)
    {
        var args = append
            ? BuildAppendSessionArguments(rawDevice, volumeLabel, stagingDirectory, speed)
            : BuildFirstSessionArguments(rawDevice, volumeLabel, stagingDirectory, speed);
        long stagingBytes = DirectorySize(stagingDirectory);
        return RunGrowisofsAsync(rawDevice, args, stagingBytes, append ? "追加会话" : "首个会话",
            progress, logLine, overall, ct, fromImage: false, keepsAppendable: true, readsOldSessions: append);
    }

    /// <summary>独立会话：先用 mkisofs 生成只含本次文件的镜像（不合并旧会话）。</summary>
    internal static async Task BuildIsoAsync(
        string staging, string volumeLabel, string isoPath,
        Action<string> logLine, CancellationToken ct, int sessionStartLba = 0)
    {
        string mkisofs = ResolveTool(MkisofsTool);
        var psi = new ProcessStartInfo(mkisofs)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in BuildIsoArguments(staging, volumeLabel, isoPath, sessionStartLba))
            psi.ArgumentList.Add(a);

        logLine("生成镜像：用 mkisofs 打包临时目录（可由上层脚本调用合并或独立镜像）。");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 mkisofs。");
        using var killReg = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { /* ignore */ } });
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        string err = await p.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        string stdout = await outTask.ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        if (p.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(err) ? stdout : err;
            if (detail.Length > 600) detail = detail[^600..];
            throw new InvalidOperationException($"生成镜像失败（mkisofs 退出码 {p.ExitCode}）：{detail.Trim()}");
        }
        long size = 0;
        try { size = new FileInfo(isoPath).Length; } catch { /* ignore */ }
        logLine(size >= 1024L * 1024
            ? $"镜像已生成：{size / 1024.0 / 1024.0:0.0} MB。"
            : $"镜像已生成：{size / 1024.0:0.0} KB。");
    }

    /// <summary>把现成镜像追加为新会话（growisofs -M dev=image，不合并旧会话）。</summary>
    internal static Task BurnPrebuiltAppendAsync(
        string rawDevice, string isoPath, string cparm, int speed,
        IProgress<WriteProgress>? progress, Action<string> logLine,
        Stopwatch overall, CancellationToken ct)
    {
        isoPath = Canonicalize(isoPath);
        long imageBytes = 0;
        try { imageBytes = new FileInfo(isoPath).Length; } catch { /* ignore */ }
        return RunGrowisofsAsync(rawDevice, BuildAppendImageArguments(rawDevice, isoPath, cparm, speed),
            imageBytes, "独立会话", progress, logLine, overall, ct);
    }

    private static IReadOnlyList<string> BuildAppendImageArguments(string rawDevice, string isoPath, string cparm, int speed)
    {
        // growisofs 对现成镜像要求 -C 必须出现在 -M 之前，且第二项要与设备报告的
        // 下一可写地址一致（否则报 "-C argument is insane/undefined"）。
        var args = new List<string> { "-C", cparm, "-M", $"{rawDevice}={isoPath}" };
        if (speed > 0) { args.Add("-speed"); args.Add(speed.ToString()); }
        return args;
    }

    /// <summary>
    /// 为「预生成镜像」找到 growisofs 认可的 -C 参数：把介质上各轨道起点与 READ CAPACITY
    /// 作为候选，用 -dry-run 逐个验证（不写盘，很快），第一个通过的就是下一会话地址。
    /// </summary>
    public static async Task<string?> ResolveAppendAddressAsync(
        string rawDevice, string isoPath, Action<string> logLine, CancellationToken ct, int nextHint = 0)
    {
        isoPath = Canonicalize(isoPath);
        MediaState? state = QueryMediaState(rawDevice);
        if (state is null || state.TrackStarts.Count == 0)
        {
            logLine("无法读取介质轨道信息（设备可能仍被挂载），回退到合并模式。");
            return null;
        }

        var candidates = new List<int>();
        // Next Writable Address 是首选（invisible 轨道的起点就是它）；其次各轨道起点；最后容量。
        if (state.NextWritableAddress > 0) candidates.Add(state.NextWritableAddress);
        foreach (int start in state.TrackStarts.OrderByDescending(t => t))
            if (!candidates.Contains(start)) candidates.Add(start);
        if (state.CapacityBlocks > 0 && !candidates.Contains(state.CapacityBlocks))
            candidates.Add(state.CapacityBlocks);

        if (nextHint > 0 && !candidates.Contains(nextHint))
            candidates.Insert(0, nextHint);

        // -C 的第一个值是"上一会话/轨道起点"：Linux 的 growisofs 会拿它跟设备 TOC 核对，
        // 传 0（首轨起点）在麒麟上会被拒；优先用最后一个会话起点，再退回首轨起点。
        int lastSession = LastSessionStart(state);
        var startCandidates = new List<int> { lastSession };
        if (state.TrackStarts.Count > 0 && state.TrackStarts[0] != lastSession)
            startCandidates.Add(state.TrackStarts[0]);

        string exe = ResolveTool(GrowisofsTool);
        // mediainfo 刚打开过设备，稍等系统释放句柄，否则 growisofs 立刻打开会拿到 ENOENT。
        await Task.Delay(3000, ct).ConfigureAwait(false);
        foreach (int start in startCandidates)
        foreach (int next in candidates)
        {
            ct.ThrowIfCancellationRequested();
            string cparm = $"{start},{next}";
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-dry-run");
                psi.ArgumentList.Add("-C");
                psi.ArgumentList.Add(cparm);
                psi.ArgumentList.Add("-M");
                psi.ArgumentList.Add($"{rawDevice}={isoPath}");
                using var p = Process.Start(psi);
                if (p is null) continue;
                Task<string> outTask = p.StandardOutput.ReadToEndAsync(ct);
                Task<string> errTask = p.StandardError.ReadToEndAsync(ct);
                await p.WaitForExitAsync(ct).ConfigureAwait(false);
                _ = await outTask.ConfigureAwait(false);
                string err = await errTask.ConfigureAwait(false);
                string reason = err.Contains("insane", StringComparison.OrdinalIgnoreCase) ? "（insane）"
                    : err.Contains("undefined", StringComparison.OrdinalIgnoreCase) ? "（undefined）"
                    : string.IsNullOrWhiteSpace(err) ? "" : $"（{err.Trim().Split('\n')[0]}）";
                logLine($"试位置 -C {cparm} → 退出码 {p.ExitCode}{reason}");
                if (p.ExitCode == 0 && !err.Contains("insane", StringComparison.OrdinalIgnoreCase)
                                   && !err.Contains("undefined", StringComparison.OrdinalIgnoreCase))
                {
                    logLine($"已确定下一会话地址：{next}（-C {cparm}）");
                    return cparm;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 换下一个候选 */ }
        }

        // dry-run 全部被拒但 mediainfo 给了 Next Writable Address：按它写，growisofs 落笔前
        // 仍会自己核对 -C，不匹配会立刻报错（不会写坏盘），比静默退回"合并模式"好。
        if (state.NextWritableAddress > 0)
        {
            string cparm = $"{lastSession},{state.NextWritableAddress}";
            logLine($"dry-run 未通过，按 mediainfo 的 NWA 直接使用 -C {cparm}（由 growisofs 落笔前自行校验）");
            return cparm;
        }
        return null;
    }

    /// <summary>
    /// growisofs 对 /var/... 这类符号链接路径会报 ENOENT（/var → /private/var），
    /// 写盘前统一换成 realpath 展开后的绝对路径。
    /// </summary>
    private static string Canonicalize(string path)
    {
        try
        {
            var psi = new ProcessStartInfo("/bin/realpath", path)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            string? resolved = p?.StandardOutput.ReadLine()?.Trim();
            if (p is not null) p.WaitForExit(3000);
            return string.IsNullOrWhiteSpace(resolved) ? path : resolved;
        }
        catch
        {
            return path;
        }
    }

    /// <summary>直接烧录现成 ISO 镜像（growisofs -Z dev=image），同样保持光盘可追加。</summary>
    internal static Task BurnImageAsync(
        string rawDevice, string isoPath, int speed,
        IProgress<WriteProgress>? progress, Action<string> logLine,
        Stopwatch overall, CancellationToken ct,
        string what = "ISO 镜像", bool keepsAppendable = true)
    {
        long imageBytes = 0;
        try { imageBytes = new FileInfo(isoPath).Length; } catch { /* ignore */ }
        return RunGrowisofsAsync(rawDevice, BuildIsoBurnArguments(rawDevice, isoPath, speed),
            imageBytes, what, progress, logLine, overall, ct,
            fromImage: true, keepsAppendable: keepsAppendable, readsOldSessions: false);
    }

    /// <summary>
    /// growisofs 在非交互环境遇到「盘上已有 ISO9660」会直接 FATAL（exit 144），
    /// 但它只在交互环境才询问；用 BSD script 给一个 pty 并预答 y，growisofs 就会
    /// 自己 pre-format（+RW 的复位）后覆写。可擦写盘整盘重写时作为擦除失败的兜底。
    /// </summary>
    /// <returns>null 表示成功；否则返回可直接展示给用户的失败原因。</returns>
    internal static async Task<string?> BurnImageWithConfirmAsync(string rawDevice, string isoPath, int speed,
        Action<string> logLine, CancellationToken ct)
    {
        const string ScriptTool = "/usr/bin/script";
        if (!File.Exists(ScriptTool)) return "系统缺少 /usr/bin/script，无法走带确认的写入路径";

        string growisofs = ResolveTool(GrowisofsTool);
        var psi = new ProcessStartInfo(ScriptTool)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // BSD script：script [-q] [file [command ...]]
        psi.ArgumentList.Add("-q");
        psi.ArgumentList.Add("/dev/null");
        psi.ArgumentList.Add(growisofs);
        psi.ArgumentList.Add("-use-the-force-luke=notray");
        foreach (string a in BuildIsoBurnArguments(rawDevice, isoPath, speed))
            psi.ArgumentList.Add(a);

        logLine($"growisofs 拒绝非交互覆写，改用带确认的写入（pty，自动答 y）：{rawDevice}={isoPath}");
        using var p = Process.Start(psi);
        if (p is null) return "无法启动带确认写入进程";
        try
        {
            await p.StandardInput.WriteAsync("y\ny\ny\n").ConfigureAwait(false);
            await p.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            string stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            string stderr = await p.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            string combined = (stderr + " " + stdout).Trim();
            if (p.ExitCode == 0
                && !combined.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                && !combined.Contains("write failed", StringComparison.OrdinalIgnoreCase))
                return null;
            logLine($"带确认写入失败（退出码 {p.ExitCode}）：{combined}");
            return $"growisofs 带确认写入失败（退出码 {p.ExitCode}）：{Shorten(combined)}";
        }
        catch (Exception ex)
        {
            logLine($"带确认写入异常：{ex.Message}");
            return $"growisofs 带确认写入异常：{ex.Message}";
        }
    }

    /// <summary>启动 growisofs 并推进进度（按数据量估算时长，40%–97%）。</summary>
    private static async Task RunGrowisofsAsync(
        string rawDevice, IReadOnlyList<string> args, long bytes, string what,
        IProgress<WriteProgress>? progress, Action<string> logLine,
        Stopwatch overall, CancellationToken ct, bool fromImage = false,
        bool keepsAppendable = true, bool readsOldSessions = false)
    {
        string growisofs = ResolveTool(GrowisofsTool);
        string mkisofs = ResolveTool(MkisofsTool);
        string wrapperDir = Path.Combine(Path.GetTempPath(), "simpleburn-growisofs-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(wrapperDir);
        string wrapper = Path.Combine(wrapperDir, "mkisofs");
        File.WriteAllText(wrapper, BuildMkisofsWrapperScript(mkisofs));
        // growisofs 会 exec 这个脚本：必须可执行（App 以普通用户启动时默认 0644 → Permission denied）。
        try
        {
            File.SetUnixFileMode(wrapper,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch { /* 非 Unix 平台忽略 */ }
        try
        {
            var psi = new ProcessStartInfo(growisofs)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // growisofs 默认写完会把托盘弹出来（"reloading tray" 之后就是 eject），
            // 导致我们随后的写后校验读不到盘（ENOMEDIUM）。交给应用自己控制弹盘时机。
            psi.ArgumentList.Add("-use-the-force-luke=notray");
            foreach (string a in args) psi.ArgumentList.Add(a);
            psi.Environment["MKISOFS"] = wrapper;

            string appendState = keepsAppendable ? "光盘保持可追加" : "本次写入后不可再追加会话";
            logLine($"开始写入{what}（growisofs {rawDevice}，{appendState}）。");
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 growisofs。");
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            using var killReg = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { /* ignore */ } });

            // growisofs 的实际进度打在 stderr：`builtin_dd: 1234*2KiB (3.1%) @ 4.1x ...`。
            // 之前只按时间估算，追加会话要先读回整盘旧会话，估算对不上 → 看上去"卡在 40%"。
            double estimatedSeconds = Math.Max(5, bytes / (1024.0 * 1024.0) / 5.5);
            var progressRx = new System.Text.RegularExpressions.Regex(@"(\d+)\*2KiB");
            var percentRx = new System.Text.RegularExpressions.Regex(@"\((\d+(?:\.\d+)?)%\)");
            string stageText = "准备刻录";
            string waitingDetail = readsOldSessions
                ? "读取盘上已有会话并生成镜像"
                : fromImage
                    ? "生成镜像并准备写入"
                    : "初始化光盘并准备写入";
            string lastLine = string.Empty;
            long lastBlocks = -1;
            int lastPct = 45;
            int lastLogged = 45;

            var errAll = new System.Text.StringBuilder();
            string? errLine;
            while ((errLine = await p.StandardError.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                string line = errLine.Trim();
                if (line.Length == 0) continue;
                lastLine = line;
                if (errAll.Length < 8000) errAll.AppendLine(line);
                if (line.Contains("[SIMPLEBURN]")) logLine(line.Replace("[SIMPLEBURN] ", ""));
                var pm = percentRx.Match(line);
                var bm = progressRx.Match(line);
                if (pm.Success && double.TryParse(pm.Groups[1].Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double pct))
                {
                    stageText = "刻录光盘";
                    int mapped = 45 + (int)Math.Clamp(50 * pct / 100, 0, 50);
                    if (mapped >= lastPct)
                    {
                        lastPct = mapped;
                        progress?.Report(new WriteProgress
                        {
                            Percent = Math.Min(97, mapped),
                            Stage = stageText,
                            Detail = $"正在写入数据（{pct:0.0}%）",
                            BytesWritten = bytes,
                            TotalBytes = bytes,
                            Elapsed = overall.Elapsed,
                            Remaining = TimeSpan.Zero,
                        });
                    }
                }
                else if (bm.Success)
                {
                    stageText = "刻录光盘";
                    long blocks = long.Parse(bm.Groups[1].Value);
                    if (blocks != lastBlocks)
                    {
                        lastBlocks = blocks;
                        progress?.Report(new WriteProgress
                        {
                            Percent = lastPct,
                            Stage = stageText,
                            Detail = $"已写入 {blocks * 2} KB",
                            BytesWritten = bytes,
                            TotalBytes = bytes,
                            Elapsed = overall.Elapsed,
                            Remaining = TimeSpan.Zero,
                        });
                    }
                }
                else if (stageText == "准备刻录")
                {
                    // 还没进入 builtin_dd：正在读回旧会话、生成新会话镜像（追加会话的固有开销）。
                    progress?.Report(new WriteProgress
                    {
                        Percent = 45,
                        Stage = "准备刻录",
                        Detail = waitingDetail,
                        BytesWritten = 0,
                        TotalBytes = bytes,
                        Elapsed = overall.Elapsed,
                        Remaining = TimeSpan.FromSeconds(Math.Max(0, estimatedSeconds - overall.Elapsed.TotalSeconds)),
                    });
                }

                // 进度行不逐条写日志，只保留关键行，避免日志爆炸。
                if (!bm.Success && !pm.Success)
                    logLine("growisofs: " + line);

                if (lastPct / 10 != lastLogged / 10)
                {
                    lastLogged = lastPct;
                    logLine($"刻录进行中：{lastPct}%");
                }
            }
            logLine("growisofs: " + (lastLine.Length > 0 ? lastLine : "（无输出）"));
            string errText = errAll.ToString();
            string stdout = await outTask.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(stdout)) logLine("growisofs: " + stdout.Trim());
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            logLine($"growisofs 退出码 {p.ExitCode}。");
            if (p.ExitCode != 0)
            {
                string probe = ProbeDevice(rawDevice);
                logLine("设备诊断：" + probe);
                string detail = string.IsNullOrWhiteSpace(errText) ? lastLine : errText.Trim();
                if (detail.Length > 1500) detail = detail[^1500..];
                throw new InvalidOperationException($"刻录失败（growisofs 退出码 {p.ExitCode}）：{detail}。设备诊断：{probe}");
            }
            logLine($"growisofs 刻录完成（{what}已写入，{appendState}）。");
        }
        finally
        {
            try { Directory.Delete(wrapperDir, true); } catch { /* ignore */ }
        }
    }

    /// <summary>失败现场诊断：设备节点是否存在、权限、mediainfo 能否打开、进程环境。</summary>
    internal static string ProbeDevice(string rawDevice)
    {
        var sb = new StringBuilder();
        try
        {
            sb.Append("exists=").Append(File.Exists(rawDevice) ? "yes" : "no");
        }
        catch (Exception ex)
        {
            sb.Append(" stat-err=").Append(ex.Message);
        }
        try
        {
            var psi = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"ls -l {rawDevice} 2>&1; echo '---'; {ResolveTool(MediaInfoTool)} {rawDevice} 2>&1 | tail -3; echo '---'; echo PATH=$PATH HOME=$HOME");
            using var p = Process.Start(psi);
            if (p is not null)
            {
                var output = p.StandardOutput.ReadToEndAsync();
                if (p.WaitForExit(8000))
                {
                    string text = output.Result.Replace('\n', ' ').Replace("\r", string.Empty).Trim();
                    if (text.Length > 800) text = text[..800];
                    sb.Append(' ').Append(text);
                }
            }
        }
        catch (Exception ex)
        {
            sb.Append(" probe-err=").Append(ex.Message);
        }
        return sb.ToString();
    }

    private static long DirectorySize(string directory)
    {
        long total = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { /* ignore */ }
        }
        return total;
    }

    private static int ParseInt(string text, string pattern)
    {
        var m = Regex.Match(text, pattern);
        return m.Success && int.TryParse(m.Groups[1].Value, out int value) ? value : 0;
    }

    private static string Shorten(string text, int max = 220)
    {
        text = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        while (text.Contains("  ")) text = text.Replace("  ", " ");
        return text.Length <= max ? text : text[..max] + "…";
    }
}
