using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
        IReadOnlyList<int> TrackStarts)
    {
        public bool HasData => LastRecordedExtent > 0 && TrackStarts.Count > 0;

        public bool IsAppendable =>
            DiscStatus.Equals("appendable", StringComparison.OrdinalIgnoreCase)
            || DiscStatus.Equals("incomplete", StringComparison.OrdinalIgnoreCase)
            || DiscStatus.Equals("blank", StringComparison.OrdinalIgnoreCase);
    }

    internal static MediaState ParseMediaState(string text)
    {
        string status = Regex.Match(text, @"Disc status:\s*(\S+)", RegexOptions.IgnoreCase).Groups[1].Value;
        string media = Regex.Match(text, @"Mounted Media:\s*(.+)", RegexOptions.IgnoreCase).Groups[1].Value.Trim();
        int nwa = ParseInt(text, @"Next Writable Address:\s*(\d+)");
        int lre = ParseInt(text, @"Last Recorded Extent:\s*(\d+)");

        var tracks = new List<int>();
        foreach (Match m in Regex.Matches(text, @"Track #\d+:\s*(\d+)"))
        {
            if (int.TryParse(m.Groups[1].Value, out int start)) tracks.Add(start);
        }
        return new MediaState(status.Trim(), media, nwa, lre, tracks);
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
            "-R", "-J",
            "-V", SanitizeLabel(volumeLabel),
            "-input-charset", "utf-8",
            stagingDirectory,
        ]);

    /// <summary>追加会话：growisofs -M 在现有会话后继续写（mkisofs 参数与首会话一致）。</summary>
    internal static IReadOnlyList<string> BuildAppendSessionArguments(string rawDevice, string volumeLabel, string stagingDirectory, int speed = 0) =>
        WithSpeed(speed,
        [
            "-M", rawDevice,
            "-R", "-J",
            "-V", SanitizeLabel(volumeLabel),
            "-input-charset", "utf-8",
            stagingDirectory,
        ]);

    /// <summary>直接烧录现成 ISO 镜像：growisofs -Z dev=image（同样不加 -dvd-compat，保持可追加）。</summary>
    internal static IReadOnlyList<string> BuildIsoBurnArguments(string rawDevice, string isoPath, int speed = 0) =>
        WithSpeed(speed, ["-Z", $"{rawDevice}={isoPath}"]);

    /// <summary>速度 > 0 时在最前面加 -speed 参数（growisofs 选项要放在 -Z/-M 之前）。</summary>
    internal static IReadOnlyList<string> WithSpeed(int speed, IReadOnlyList<string> args)
    {
        if (speed <= 0) return args;
        var merged = new List<string>(args.Count + 2) { "-speed", speed.ToString() };
        merged.AddRange(args);
        return merged;
    }

    /// <summary>growisofs 的输出文件：调用传入的 mkisofs，但把 `-M -`（stdin）转成临时文件。</summary>
    internal static string BuildMkisofsWrapperScript(string realMkisofsPath)
    {
        string quoted = realMkisofsPath.Replace("'", "'\\''");
        return "#!/bin/bash\n" +
               "# growisofs 追加会话时用 \"-M -\" 从 stdin 传上一会话镜像；cdrtools 的 mkisofs\n" +
               "# 不支持 stdin，这里转存为临时文件再交给真正的 mkisofs。\n" +
               "args=()\n" +
               "while [ $# -gt 0 ]; do\n" +
               "  case \"$1\" in\n" +
               "    -M|-dev)\n" +
               "      if [ \"$2\" = \"-\" ]; then\n" +
               "        tmp=$(mktemp \"${TMPDIR:-/tmp}/simpleburn-prev.XXXXXX\")\n" +
               "        cat > \"$tmp\"\n" +
               "        args+=(\"$1\" \"$tmp\")\n" +
               "        shift 2\n" +
               "      else\n" +
               "        args+=(\"$1\" \"$2\"); shift 2\n" +
               "      fi\n" +
               "      ;;\n" +
               "    *) args+=(\"$1\"); shift ;;\n" +
               "  esac\n" +
               "done\n" +
               "exec '" + quoted + "' \"${args[@]}\"\n";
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
            progress, logLine, overall, ct);
    }

    /// <summary>直接烧录现成 ISO 镜像（growisofs -Z dev=image），同样保持光盘可追加。</summary>
    internal static Task BurnImageAsync(
        string rawDevice, string isoPath, int speed,
        IProgress<WriteProgress>? progress, Action<string> logLine,
        Stopwatch overall, CancellationToken ct)
    {
        long imageBytes = 0;
        try { imageBytes = new FileInfo(isoPath).Length; } catch { /* ignore */ }
        return RunGrowisofsAsync(rawDevice, BuildIsoBurnArguments(rawDevice, isoPath, speed),
            imageBytes, "ISO 镜像", progress, logLine, overall, ct);
    }

    /// <summary>启动 growisofs 并推进进度（按数据量估算时长，40%–97%）。</summary>
    private static async Task RunGrowisofsAsync(
        string rawDevice, IReadOnlyList<string> args, long bytes, string what,
        IProgress<WriteProgress>? progress, Action<string> logLine,
        Stopwatch overall, CancellationToken ct)
    {
        string growisofs = ResolveTool(GrowisofsTool);
        string mkisofs = ResolveTool(MkisofsTool);
        string wrapperDir = Path.Combine(Path.GetTempPath(), "simpleburn-growisofs-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(wrapperDir);
        string wrapper = Path.Combine(wrapperDir, "mkisofs");
        File.WriteAllText(wrapper, BuildMkisofsWrapperScript(mkisofs));
        try
        {
            var psi = new ProcessStartInfo(growisofs)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            psi.Environment["MKISOFS"] = wrapper;

            logLine($"开始写入{what}（growisofs {rawDevice}，光盘保持可追加）。");
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 growisofs。");
            var errTask = p.StandardError.ReadToEndAsync(ct);

            // growisofs 不输出百分比，按数据体积估算时间（4x ≈ 5.5MB/s）。
            double estimatedSeconds = Math.Max(5, bytes / (1024.0 * 1024.0) / 5.5);
            var sw = Stopwatch.StartNew();
            string? line;
            string lastLine = string.Empty;
            while ((line = await p.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                line = line.Trim();
                if (line.Length > 0)
                {
                    logLine("growisofs: " + line);
                    lastLine = line;
                }
                double fraction = Math.Clamp(sw.Elapsed.TotalSeconds / estimatedSeconds, 0, 1);
                int pct = 40 + (int)(55 * fraction);
                progress?.Report(new WriteProgress
                {
                    Percent = Math.Min(97, pct),
                    Stage = "刻录光盘",
                    Detail = "正在刻录（" + Math.Min(100, (int)(fraction * 100)) + "%）",
                    BytesWritten = bytes,
                    TotalBytes = bytes,
                    Elapsed = overall.Elapsed,
                    Remaining = TimeSpan.FromSeconds(Math.Max(0, estimatedSeconds - sw.Elapsed.TotalSeconds))
                });
            }
            string err = await errTask.ConfigureAwait(false);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            logLine($"growisofs 退出码 {p.ExitCode}。");
            if (p.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(err) ? lastLine : err.Trim();
                if (detail.Length > 600) detail = detail[^600..];
                throw new InvalidOperationException($"刻录失败（growisofs 退出码 {p.ExitCode}）：{detail}");
            }
            logLine($"growisofs 刻录完成（{what}已写入，光盘保持可追加）。");
        }
        finally
        {
            try { Directory.Delete(wrapperDir, true); } catch { /* ignore */ }
        }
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
}
