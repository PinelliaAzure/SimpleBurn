using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using SimpleBurn.Infrastructure;
using SimpleBurn.Models;
using SimpleBurn.Native;
using SimpleBurn.Services;

namespace SimpleBurn.ViewModels;

/// <summary>主窗口视图模型：状态自动探测、文件列表、写入流程。</summary>
public sealed class MainWindowViewModel : INotifyPropertyChanged
{
    private readonly IDiscService _disc;
    private readonly IWriteExecutor _executor;
    private readonly Action<Action> _marshal;
    private CancellationTokenSource? _writeCts;
    private CancellationTokenSource? _exportCts;
    private string _discSignature = string.Empty;
    private int _lastExportPercent = -1;

    /// <summary>0 = 空闲，1 = 正在后台探测光驱（防止定时刷新叠加）。</summary>
    private int _refreshing;

    /// <summary>0 = 空闲，1 = 正在读取盘上会话（防止并发互相覆盖结果）。</summary>
    private int _loadingSessions;

    public ObservableCollection<DiscDevice> Devices { get; } = new();
    public ObservableCollection<PendingFile> Files { get; } = new();
    public ObservableCollection<DiscSession> Sessions { get; } = new();

    /// <summary>统一文件区：待写入文件（亮）+ 盘上已有文件（浅，默认不勾选）。</summary>
    public ObservableCollection<DiskEntry> Entries { get; } = new();

    /// <summary>「新增文件」卡片：本次待写入的文件。</summary>
    public ObservableCollection<DiskEntry> PendingEntries { get; } = new();

    /// <summary>「最近会话」卡片：光盘上最近一次会话里的文件。</summary>
    public ObservableCollection<DiskEntry> RecentEntries { get; } = new();

    /// <summary>光盘上的全部会话（最新在前，默认只展开最新一个）。</summary>
    public ObservableCollection<SessionView> AllSessions { get; } = new();

    private bool _diskIconView = true;
    /// <summary>盘上文件用图标视图（Finder 式）；false 为列表。</summary>
    public bool IsDiskIconView
    {
        get => _diskIconView;
        set
        {
            if (_diskIconView == value) return;
            _diskIconView = value;
            Raise(nameof(IsDiskIconView));
            Raise(nameof(IsDiskListView));
        }
    }

    public bool IsDiskListView => !_diskIconView;

    private DiscDevice? _selectedDevice;
    public DiscDevice? SelectedDevice
    {
        get => _selectedDevice;
        set { if (Set(ref _selectedDevice, value)) OnSelectedDeviceChanged(); }
    }

    private bool _ejectAfterWrite = true;
    public bool EjectAfterWrite
    {
        get => _ejectAfterWrite;
        set => Set(ref _ejectAfterWrite, value);
    }

    private string _volumeLabel = "SIMPLEBURN";
    /// <summary>ISO 卷标（只保留大写字母数字连字符下划线，超 32 字符截断）。</summary>
    public string VolumeLabel
    {
        get => _volumeLabel;
        set => Set(ref _volumeLabel, value);
    }

    /// <summary>刻录速度选项（自动 = 光驱自己决定）。</summary>
    public IReadOnlyList<string> SpeedOptions { get; } = ["自动", "1×", "2×", "4×", "6×", "8×"];

    private string _selectedSpeed = "自动";
    public string SelectedSpeed
    {
        get => _selectedSpeed;
        set => Set(ref _selectedSpeed, value);
    }

    public int SelectedSpeedValue => SelectedSpeed switch
    {
        "1×" => 1, "2×" => 2, "4×" => 4, "6×" => 6, "8×" => 8,
        _ => 0
    };

    private bool _writeSha256;
    /// <summary>写盘时在根目录生成 SHA256SUMS.txt 校验清单。</summary>
    public bool WriteSha256
    {
        get => _writeSha256;
        set => Set(ref _writeSha256, value);
    }

    private bool _verifyAfterWrite = true;
    /// <summary>写完后重新读盘校验会话状态。</summary>
    public bool VerifyAfterWrite
    {
        get => _verifyAfterWrite;
        set => Set(ref _verifyAfterWrite, value);
    }

    private bool _keepExistingOnRewrite = true;
    /// <summary>可重写盘整盘重写时保留旧文件（默认 true）。</summary>
    public bool KeepExistingOnRewrite
    {
        get => _keepExistingOnRewrite;
        set
        {
            if (Set(ref _keepExistingOnRewrite, value))
            {
                Raise(nameof(PlanDetail));
                Raise(nameof(PlanTitle));
            }
        }
    }

    /// <summary>只有可重写介质（DVD±RW/DVD-RAM）才显示“是否保留旧文件”。</summary>
    public bool CanChooseRewriteMode => SelectedDevice?.State == DiscState.Rewritable;

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            Set(ref _isBusy, value);
            Raise(nameof(IsOptionsVisible));
            Raise(nameof(CanEditOptions));
            Raise(nameof(IsIdle));
            Raise(nameof(CurrentOperation));
            Raise(nameof(BottomStage));
            Raise(nameof(CanWrite));
            Raise(nameof(PrimaryButtonText));
        }
    }

    public bool IsIdle => !_isBusy;

    public bool IsRefreshing => Volatile.Read(ref _refreshing) == 1;

    private string _statusTitle = "把光盘放进光驱";
    public string StatusTitle
    {
        get => _statusTitle;
        set => Set(ref _statusTitle, value);
    }

    private string _statusDetail = "插入后会自动识别，无需选择模式";
    public string StatusDetail
    {
        get => _statusDetail;
        set => Set(ref _statusDetail, value);
    }

    public string StatusTone { get; private set; } = "Secondary";

    /// <summary>介质类型（左下角信息卡）。</summary>
    public string MediaText
    {
        get
        {
            string t = SelectedDevice?.MediaType ?? string.Empty;
            int idx = t.IndexOf("Name:", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) t = t[..idx];
            return string.IsNullOrWhiteSpace(t) ? "无光盘" : t.Trim();
        }
    }

    /// <summary>会话数量与已用空间（左下角信息卡）。</summary>
    public string SessionsInfoText => SelectedDevice is null || SelectedDevice.Sessions == 0
        ? "暂无"
        : $"{SelectedDevice.Sessions} 个 · 已用 {FormatBytes(SelectedDevice.UsedBytes)}";

    /// <summary>驱动器概况：外置 USB 光驱（左下角信息卡）。</summary>
    public string DriveConnectedText => SelectedDevice is null ? "未检测到" : "已连接";

    public string DriveSummaryText => SelectedDevice is null
        ? "未检测到驱动器"
        : PlatformHelper.IsMacOS
            ? $"外置驱动器 · {System.IO.Path.GetFileName(SelectedDevice.DevicePath)}"
            : SelectedDevice.DisplayName;

    private string _lastWriteText = "—";
    /// <summary>最近一次写入结果（左下角信息卡）。</summary>
    public string LastWriteText
    {
        get => _lastWriteText;
        set => Set(ref _lastWriteText, value);
    }

    /// <summary>「新增文件」卡片标题里的数量文案。</summary>
    public string PendingCountText => PendingEntries.Count == 0
        ? "还没有文件"
        : $"{PendingEntries.Count} 个 · {FormatBytes(PendingEntries.Sum(e => e.SizeBytes))}";

    /// <summary>「最近会话」卡片标题里的摘要。</summary>
    public string RecentSummaryText
    {
        get
        {
            var recent = Sessions.OrderByDescending(x => x.Index).FirstOrDefault();
            return recent is null ? "这张盘还没有会话" : $"会话 {recent.Index} · {recent.Summary}";
        }
    }

    public int RecentSelectedCount => RecentEntries.Count(e => e.IsSelected);
    public string RecentSelectedText => $"已勾选 {RecentSelectedCount} 个";

    private bool _isSettingsPage = false;
    public bool IsSettingsPage
    {
        get => _isSettingsPage;
        set { if (Set(ref _isSettingsPage, value)) { Raise(nameof(IsBurnPage)); } }
    }

    public bool IsBurnPage => !_isSettingsPage;

    /// <summary>设置页「关于」里的版本号。</summary>
    public string VersionText => typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "2.0.0";

    /// <summary>设置页里展示的日志路径。</summary>
    public string LogPathText => AppLogger.CurrentLogPath;

    public IReadOnlyList<ThemeOption> ThemeOptions { get; } = Enumerable.Range(0, Services.ThemeService.Palettes.Count)
        .Select(i => new ThemeOption
        {
            Index = i,
            Name = Services.ThemeService.Palettes[i].Name,
            Desc = Services.ThemeService.Palettes[i].Desc,
            Preview = Services.ThemeService.PreviewBrush(i),
        })
        .ToList();

    private int _selectedTheme;
    public int SelectedTheme
    {
        get => _selectedTheme;
        set => Set(ref _selectedTheme, value);
    }

    private int _progressPercent;
    public int ProgressPercent
    {
        get => _progressPercent;
        set => Set(ref _progressPercent, value);
    }

    private string _progressStage = string.Empty;
    public string ProgressStage
    {
        get => _progressStage;
        set { Set(ref _progressStage, value); Raise(nameof(CurrentOperation)); Raise(nameof(BottomStage)); }
    }

    private string _progressDetail = string.Empty;
    public string ProgressDetail
    {
        get => _progressDetail;
        set { Set(ref _progressDetail, value); Raise(nameof(CurrentOperation)); }
    }

    private string _stageWord = string.Empty;
    /// <summary>当前阶段的状态词（读盘中/刻录中/校验中…），日志末行右侧闪烁显示。</summary>
    public string StageWord
    {
        get => _stageWord;
        set => Set(ref _stageWord, value);
    }

    private string _lastLoggedStage = string.Empty;

    /// <summary>把刻录阶段的英文/内部名换成用户能懂的状态词。</summary>
    private static string StageWordFor(string stage) => stage switch
    {
        "整理文件" or "整合文件" or "准备文件" => "准备文件中",
        "准备刻录" => "准备刻录",
        "刻录光盘" or "写入光盘" => "刻录中",
        "校验光盘" => "校验中",
        "收尾" or "整理光盘" => "收尾中",
        "完成" => "完成",
        _ => string.IsNullOrWhiteSpace(stage) ? "处理中" : stage
    };

    /// <summary>日志区顶部的「当前操作」提示，避免长时间读盘时看起来像卡死。</summary>
    /// <summary>底栏左侧阶段标题：空闲时固定「就绪」，进行中显示当前阶段。</summary>
    public string BottomStage => IsBusy
        ? string.IsNullOrWhiteSpace(ProgressStage) ? "处理中…" : ProgressStage
        : "就绪";

    public string CurrentOperation => IsBusy
        ? string.IsNullOrWhiteSpace(ProgressStage) ? "正在准备…" : $"{ProgressStage} · {ProgressDetail}"
        : string.Empty;

    private string _logText = string.Empty;
    /// <summary>日志区是否已有内容（为空时显示占位提示）。</summary>
    public bool HasLog => !string.IsNullOrEmpty(_logText);

    public string LogText
    {
        get => _logText;
        set => Set(ref _logText, value);
    }

#pragma warning disable CA1822 // 绑定需要实例属性，不能标为 static
    /// <summary>权限说明：mac 走系统 DiscRecording 框架，全程无需管理员权限；Windows/Linux 仍需提权写盘。</summary>
    public string PrivilegeHint => PlatformHelper.IsElevated
        ? "已获得管理员权限"
        : PlatformHelper.IsMacOS
            ? "无需管理员权限，写盘由 macOS 系统框架完成"
            : PlatformHelper.IsLinux
                ? "写入时会弹出一次管理员授权框，仅用于写盘"
                : "请以管理员身份运行本程序";
#pragma warning restore CA1822

    public long TotalFilesBytes => Files.Sum(f => f.SizeBytes);

    public string TotalFilesText => FormatBytes(TotalFilesBytes);

    public string CapacityText => SelectedDevice is null || SelectedDevice.CapacityBytes <= 0
        ? "—"
        : SelectedDevice.State == DiscState.NotRewritable
            ? $"{FormatBytes(SelectedDevice.UsedBytes)} 已用 / 光盘已关闭"
            : SelectedDevice.State == DiscState.Rewritable
                ? $"{FormatBytes(SelectedDevice.UsedBytes)} 已用 / 可重写"
                : $"{FormatBytes(SelectedDevice.FreeBytes)} 可用 / {FormatBytes(SelectedDevice.CapacityBytes)}";

    public double CapacityRatio => SelectedDevice is null || SelectedDevice.CapacityBytes <= 0
        ? 0
        : Math.Clamp((double)SelectedDevice.UsedBytes / SelectedDevice.CapacityBytes, 0, 1);

    // ------------------------------------------------------------------
    // ISO 直烧 / 会话历史 / 兼容性警告
    // ------------------------------------------------------------------

    /// <summary>只添加了一个 .iso/.img 文件时启用直烧（跳过整理，直接 growisofs 写镜像）。</summary>
    public string? IsoImagePath
    {
        get
        {
            if (Files.Count != 1 || Files[0].IsDirectory) return null;
            string ext = Path.GetExtension(Files[0].Path).ToLowerInvariant();
            return ext is ".iso" or ".img" ? Files[0].Path : null;
        }
    }

    public bool IsIsoBurn => IsoImagePath is not null;

    public bool HasSessions => Sessions.Count > 0;

    public string SessionsSummary => Entries.Count == 0
        ? string.Empty
        : $"待写入 {Entries.Count(e => !e.IsOnDisc)} · 盘上 {Entries.Count(e => e.IsOnDisc)}";

    public string SessionsCardTitle => Entries.Count == 0 ? "文件" : $"文件（{SessionsSummary}）";

    public bool EmptyEntriesHintVisible => Entries.Count == 0;

    /// <summary>文件名 / 层级对 ISO 9660 + Joliet 的兼容性警告（前 3 条）。</summary>
    public string CompatWarnings
    {
        get
        {
            var warnings = new List<string>(NameCompatibilityChecker.Check(Files));
            // 会话多 + 待写大文件：追加前要先读回整盘旧内容，耗时随会话线性增长，容易中途掉线。
            if (PlatformHelper.IsMacOS && SelectedDevice is { Sessions: >= 5 })
            {
                long pending = Files.Sum(f => f.SizeBytes);
                if (pending >= 100L * 1024 * 1024)
                {
                    warnings.Insert(0,
                        $"这张盘已有 {SelectedDevice.Sessions} 个会话，追加前需先读回全部旧内容（约 {SelectedDevice.Sessions * 40} 秒以上），"
                        + "写入大文件容易中途失败；建议换一张空光盘写这次的大文件。");
                }
            }
            if (warnings.Count == 0) return string.Empty;
            string head = string.Join("；", warnings.Take(3));
            return warnings.Count > 3 ? $"{head} 等 {warnings.Count} 条警告" : head;
        }
    }

    public bool HasCompatWarnings => CompatWarnings.Length > 0;

    /// <summary>刻录选项常显（没放光盘也能看到，先调好卷标/速度再放盘）。</summary>
    public bool IsOptionsVisible => true;

    /// <summary>刻录选项是否可编辑：只有刻录进行中置灰，避免中途改卷标/速度；放盘前也可正常编辑。</summary>
    public bool CanEditOptions => !IsBusy;

    /// <summary>读取盘上全部会话（macOS 挂载器只显示第一会话，这里直接解析 ISO 9660 目录）。</summary>
    /// <summary>会话扫描进行中（裸读期间暂停 drutil 轮询，避免 SCSI 抢占总线把光驱卡死）。</summary>
    public bool IsSessionScanInFlight => _loadingSessions != 0;

    public async Task LoadSessionsAsync()
    {
        var device = SelectedDevice;
        // macOS / Linux 走独立子进程裸读设备（IsoSessionReader.RunCliScan）；
        // Windows 由 WindowsDiscService.ReadDiscSessions 经 SCSI 直通轨道起点同步读取。
        if (!PlatformHelper.IsMacOS && !PlatformHelper.IsLinux && !PlatformHelper.IsWindows) return;
        if (device is null) return;   // 刷新间隙保持上次列表，真正没盘时由 ApplyDevices 清空
        if (device.Sessions == 0)
        {
            ApplySessions(Array.Empty<DiscSession>());
            _scannedKey = null;
            return;
        }
        // 防并发：上一轮还没读完时不叠加（否则 ApplySessions(empty) 会互相覆盖）。
        // 连续失败退避：子进程扫描两次拿不到结果就停手，等用户手动刷新，避免死循环拖垮光驱。
        if (Volatile.Read(ref _scanFailStreak) >= 2) return;
        if (Interlocked.CompareExchange(ref _loadingSessions, 1, 0) != 0) return;
        try
        {
            // 等进行中的 drutil 轮询彻底结束再开裸读：两者并发抢 SCSI 总线会把光驱卡死。
            // 30s 上限内等不到就放弃本轮（标志未清说明设备刷新异常，由下次轮询重新触发扫描）。
            int spins = 0;
            while (IsRefreshing && spins++ < 150)
                await Task.Delay(200).ConfigureAwait(true);
            if (IsRefreshing) return;
            string key = device.DevicePath + "|" + device.Sessions;
            if (_scannedKey == key && Sessions.Count > 0) return;
            var readTask = Task.Run(() => ReadSessionsCore(device.DevicePath, device.Sessions));
            // 子进程扫描 140s 内会被 kill；这里 150s 只是 UI 兜底。
            var finished = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(150))).ConfigureAwait(true);
            var ok = finished == readTask && readTask.IsCompletedSuccessfully && readTask.Result is not null;
            Volatile.Write(ref _scanFailStreak, ok ? 0 : Volatile.Read(ref _scanFailStreak) + 1);
            if (ok)
            {
                _scannedKey = device.DevicePath + "|" + device.Sessions;
                _marshal(() => ApplySessions(readTask.Result!));
            }
            // 失败时保留上次的会话列表，不清空：否则面板会「反复出现和消失」。
        }
        catch
        {
            Volatile.Write(ref _scanFailStreak, Volatile.Read(ref _scanFailStreak) + 1);
        }
        finally
        {
            Interlocked.Exchange(ref _loadingSessions, 0);
        }
    }

    private int _scanFailStreak;

    /// <summary>上次成功扫描的「设备+会话数」键：定时刷新重建设备对象时不重复扫描，避免面板闪动。</summary>
    private string? _scannedKey;

    /// <summary>把一个会话的全部文件导出到目标目录（后台线程读裸盘，结果写日志）。</summary>
    public async Task ExportSessionAsync(DiscSession session, string targetDir, CancellationToken ct = default)
    {
        var device = SelectedDevice;
        if (device is null) return;
        Log($"开始导出会话 {session.Index}（{session.VolumeLabel}）→ {targetDir}");
        try
        {
            var service = _disc;
            int count = await Task.Run(() =>
                service is MacOsDiscService mac
                    ? mac.ExportSession(session, device.DevicePath, targetDir)
                    : service is WindowsDiscService win
                        ? win.ExportSession(session, device.DevicePath, targetDir)
                        : IsoSessionReader.ExportVolume(device.DevicePath, session.StartLba, targetDir),
                ct).ConfigureAwait(true);
            Log($"导出完成：会话 {session.Index} 共 {count} 个文件 → {targetDir}");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"导出会话失败：{ex.Message}");
            Log($"导出失败：{ex.Message}");
        }
    }

    private void RebuildEntries()
    {
        Entries.Clear();
        PendingEntries.Clear();
        RecentEntries.Clear();
        foreach (var f in Files)
        {
            var pendingEntry = new DiskEntry
            {
                Kind = EntryKind.Pending,
                Name = f.Name,
                Badge = DiskEntry.BadgeFor(f.Name),
                RelPath = f.Path,
                SizeBytes = f.SizeBytes,
            };
            Entries.Add(pendingEntry);
            PendingEntries.Add(pendingEntry);
        }

        var recent = Sessions.OrderByDescending(x => x.Index).FirstOrDefault();
        if (recent is not null)
        {
            var seenRecent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rel in recent.Files)
            {
                string name = System.IO.Path.GetFileName(rel);
                if (!seenRecent.Add(name)) continue;
                RecentEntries.Add(new DiskEntry
                {
                    Kind = EntryKind.OnDisc,
                    Name = name,
                    Badge = DiskEntry.BadgeFor(name),
                    SessionIndex = recent.Index,
                    RelPath = rel,
                });
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in Sessions.OrderByDescending(x => x.Index))
            foreach (string rel in session.Files)
            {
                string name = System.IO.Path.GetFileName(rel);
                if (!seen.Add(name)) continue;
                Entries.Add(new DiskEntry
                {
                    Kind = EntryKind.OnDisc,
                    Name = name,
                    Badge = DiskEntry.BadgeFor(name),
                    SessionIndex = session.Index,
                    RelPath = rel,
                });
            }
        Raise(nameof(SessionsSummary));
        Raise(nameof(SessionsCardTitle));
        Raise(nameof(EmptyEntriesHintVisible));
        Raise(nameof(IsOptionsVisible));
        Raise(nameof(HasSessions));
        Raise(nameof(PendingCountText));
        Raise(nameof(RecentSummaryText));
        Raise(nameof(RecentSelectedCount));
        Raise(nameof(RecentSelectedText));

        AllSessions.Clear();
        foreach (var session in Sessions.OrderByDescending(x => x.Index))
        {
            var view = new SessionView { Session = session, IsExpanded = AllSessions.Count == 0 };
            for (int i = 0; i < session.Files.Count; i++)
            {
                long size = i < session.FileSizes.Count ? session.FileSizes[i] : 0;
                var item = new SessionFileItem { Path = session.Files[i], SizeBytes = size };
                item.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(SessionFileItem.IsSelected))
                        Raise(nameof(HasSelectedFiles));
                };
                view.Files.Add(item);
            }
            AllSessions.Add(view);
        }
        Raise(nameof(HasSessions));
        Raise(nameof(SessionsSummaryText));
        Raise(nameof(HasSelectedFiles));
        Raise(nameof(HasPendingFiles));
        Raise(nameof(NoPendingFiles));
    }

    public string SessionsSummaryText =>
        $"{Sessions.Count} 个会话 · {Sessions.Sum(x => x.Files.Count)} 个文件";

    public bool HasPendingFiles => Files.Count > 0;
    public bool NoPendingFiles => Files.Count == 0;

    public bool HasSelectedFiles => AllSessions.Any(v => v.Files.Any(f => f.IsSelected));


    /// <summary>导出某个历史会话：勾选了文件就只导勾选的，否则整会话导出。</summary>
    public async Task ExportEarlierAsync(SessionView view, string targetDir, CancellationToken ct = default)
    {
        var picked = view.Files.Where(f => f.IsSelected).Select(f => f.Path).ToList();
        try
        {
            Log(picked.Count == 0 || picked.Count == view.Files.Count
                ? $"开始导出会话 {view.Index}（{view.Files.Count} 个文件）→ {targetDir}"
                : $"开始导出会话 {view.Index} 的 {picked.Count} 个文件 → {targetDir}");
            await ExportSessionSelectedAsync(view.Session, picked, targetDir, ct);
        }
        catch (Exception ex)
        {
            Log($"导出失败：{ex.Message}");
        }
    }

    /// <summary>导出「最近会话」：勾选了则只导勾选的，没勾选就整会话导出。</summary>
    public async Task ExportRecentAsync(string targetDir, CancellationToken ct = default)
    {
        var session = Sessions.OrderByDescending(x => x.Index).FirstOrDefault();
        if (session is null) { Log("这张盘上还没有可导出的会话。"); return; }
        var picked = RecentEntries.Where(e => e.IsSelected).Select(e => e.RelPath).ToList();
        try
        {
            Log(picked.Count == 0
                ? $"开始导出整个会话 {session.Index} → {targetDir}"
                : $"开始导出会话 {session.Index} 的 {picked.Count} 个文件 → {targetDir}");
            await ExportSessionSelectedAsync(session, picked, targetDir, ct);
        }
        catch (Exception ex)
        {
            Log($"导出失败：{ex.Message}");
        }
    }

    /// <summary>导出统一文件区里勾选的盘上文件（按会话分批）。</summary>
    public async Task ExportSelectedEntriesAsync(string targetDir, CancellationToken ct = default)
    {
        var device = SelectedDevice;
        if (device is null) return;
        var selected = Entries.Where(e => e.IsOnDisc && e.IsSelected).ToList();
        if (selected.Count == 0) { Log("没有勾选任何文件。"); return; }

        Log($"开始导出 {selected.Count} 个文件 → {targetDir}");
        try
        {
            var service = _disc;
            int total = 0;
            foreach (var group in selected.GroupBy(e => e.SessionIndex))
            {
                var session = Sessions.FirstOrDefault(s => s.Index == group.Key);
                if (session is null) continue;
                var paths = group.Select(e => e.RelPath).ToList();
                total += await Task.Run(() =>
                    service is MacOsDiscService mac
                        ? mac.ExportSession(session, device.DevicePath, targetDir, paths)
                        : service is WindowsDiscService win
                            ? win.ExportSession(session, device.DevicePath, targetDir, paths)
                            : IsoSessionReader.ExportVolume(device.DevicePath, session.StartLba, targetDir, paths),
                    ct).ConfigureAwait(true);
            }
            Log($"导出完成：共 {total} 个文件 → {targetDir}");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"导出文件失败：{ex.Message}");
            Log($"导出失败：{ex.Message}");
        }
    }

    /// <summary>拖拽到 Finder：把指定盘上文件解到临时目录，返回本地路径。</summary>
    public async Task<List<string>> PrepareDragEntriesAsync(IReadOnlyList<DiskEntry> rows, string tempDir,
        CancellationToken ct = default)
    {
        var device = SelectedDevice;
        var result = new List<string>();
        if (device is null || rows.Count == 0) return result;
        Directory.CreateDirectory(tempDir);
        try
        {
            var service = _disc;
            foreach (var group in rows.GroupBy(e => e.SessionIndex))
            {
                var session = Sessions.FirstOrDefault(s => s.Index == group.Key);
                if (session is null) continue;
                var paths = group.Select(e => e.RelPath).ToList();
                await Task.Run(() =>
                    service is MacOsDiscService mac
                        ? mac.ExportSession(session, device.DevicePath, tempDir, paths)
                        : service is WindowsDiscService win
                            ? win.ExportSession(session, device.DevicePath, tempDir, paths)
                            : IsoSessionReader.ExportVolume(device.DevicePath, session.StartLba, tempDir, paths),
                    ct).ConfigureAwait(true);
                foreach (var e in group)
                {
                    string local = System.IO.Path.Combine(tempDir, e.Name);
                    if (System.IO.File.Exists(local)) result.Add(local);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"拖拽导出失败：{ex.Message}");
            Log($"拖拽导出失败：{ex.Message}");
        }
        return result;
    }

    /// <summary>导出整个会话（所有文件，落到 targetDir 根下）。</summary>
    public async Task ExportWholeSessionAsync(SessionView view, string targetDir, CancellationToken ct = default)
    {
        if (view.Files.Count == 0) { Log($"会话 {view.Index} 里没有可导出的文件。"); return; }
        Log($"开始导出会话 {view.Index}（{view.Files.Count} 个文件）→ {targetDir}");
        await ExportPairsAsync(targetDir, new[] { (view.Session, (List<string>?)null) }, false, ct);
    }

    /// <summary>导出所有会话里勾选的文件；跨会话同名文件按会话分目录，避免互相覆盖。</summary>
    public async Task ExportSelectedFilesAsync(string targetDir, CancellationToken ct = default)
    {
        var groups = AllSessions
            .SelectMany(v => v.Files.Where(f => f.IsSelected).Select(f => (View: v, f.Path)))
            .GroupBy(x => x.View.Session)
            .Select(g => (Session: g.Key, Only: (List<string>?)g.Select(x => x.Path).ToList()))
            .ToList();
        if (groups.Count == 0) { Log("没有勾选任何文件。"); return; }
        Log($"开始导出所选 {groups.Sum(g => g.Only!.Count)} 个文件 → {targetDir}");
        await ExportPairsAsync(targetDir, groups, true, ct);
    }

    private async Task ExportPairsAsync(string targetDir,
        IReadOnlyList<(DiscSession Session, List<string>? Only)> pairs, bool perSessionFolder, CancellationToken ct)
    {
        var device = SelectedDevice;
        if (device is null || pairs.Count == 0) return;

        long totalBytes = 0;
        foreach (var (session, only) in pairs) totalBytes += SessionBytes(session, only);

        long doneBytes = 0;
        _lastExportPercent = -1;
        _exportCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _exportCts.Token;
        IsBusy = true;
        ProgressPercent = 0;
        StageWord = "导出";
        ProgressStage = "导出中";
        ProgressDetail = "准备导出…";
        try
        {
            var service = _disc;
            int files = 0;
            foreach (var (session, only) in pairs)
            {
                token.ThrowIfCancellationRequested();
                string dir = perSessionFolder ? Path.Combine(targetDir, $"会话 {session.Index}") : targetDir;
                Directory.CreateDirectory(dir);
                var sessionCopy = session;
                files += await Task.Run(() =>
                {
                    Action<long> onBytes = b =>
                    {
                        long done = Interlocked.Add(ref doneBytes, b);
                        ReportExportProgress(done, totalBytes, sessionCopy.Index);
                    };
                    return service is MacOsDiscService mac
                        ? mac.ExportSession(sessionCopy, device.DevicePath, dir, only, null, onBytes)
                        : service is WindowsDiscService win
                            ? win.ExportSession(sessionCopy, device.DevicePath, dir, only, null, onBytes)
                            : IsoSessionReader.ExportVolume(device.DevicePath, sessionCopy.StartLba, dir, only, null, onBytes);
                }, token).ConfigureAwait(true);
            }
            Log($"导出完成：共 {files} 个文件 → {targetDir}");
        }
        catch (OperationCanceledException)
        {
            Log("导出已取消。");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"导出失败：{ex.Message}");
            Log($"导出失败：{ex.Message}");
        }
        finally
        {
            _exportCts?.Dispose();
            _exportCts = null;
            IsBusy = false;
            ProgressPercent = 0;
            Raise(nameof(CanWrite));
        }
    }

    private static long SessionBytes(DiscSession session, IReadOnlyCollection<string>? only)
    {
        if (only is null || only.Count == 0) return session.FileSizes.Sum();
        long sum = 0;
        for (int i = 0; i < session.Files.Count; i++)
        {
            if (!only.Contains(session.Files[i])) continue;
            sum += i < session.FileSizes.Count ? session.FileSizes[i] : 0;
        }
        return sum;
    }

    private void ReportExportProgress(long done, long total, int sessionIndex)
    {
        int pct = total <= 0 ? 0 : (int)Math.Min(100, done * 100 / total);
        if (pct == _lastExportPercent) return;
        _lastExportPercent = pct;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ProgressPercent = pct;
            ProgressStage = "导出中";
            ProgressDetail = $"会话 {sessionIndex} · {pct}%";
        });
    }

    private void TrackDiscSignature(DiscDevice? device)
    {
        // 只看“盘本身”是否变化：写入会改变 Sessions/State，不能因此清空刚生成的日志。
        // 只有拔盘/换盘（含同一张盘重新放入）才清空；下一次刻录开始时再清一次。
        string sig = device is null ? "" : $"{device.DevicePath}|{device.MediaType}|{device.CapacityBytes}";
        if (sig == _discSignature) return;
        bool hadDisc = _discSignature.Length > 0;
        _discSignature = sig;
        if (hadDisc || device is not null) ClearDisplayedLog();
    }

    private void ClearDisplayedLog()
    {
        LogText = string.Empty;
        Raise(nameof(LogText));
        Raise(nameof(HasLog));
    }

    /// <summary>导出会话里勾选的若干文件（only 为相对路径集合）。</summary>
    public async Task ExportSessionSelectedAsync(DiscSession session, IReadOnlyCollection<string> paths,
        string targetDir, CancellationToken ct = default)
    {
        var device = SelectedDevice;
        if (device is null || paths.Count == 0) return;
        Log($"开始导出会话 {session.Index} 的 {paths.Count} 个文件 → {targetDir}");
        try
        {
            var service = _disc;
            int count = await Task.Run(() =>
                service is MacOsDiscService mac
                    ? mac.ExportSession(session, device.DevicePath, targetDir, paths)
                    : service is WindowsDiscService win
                        ? win.ExportSession(session, device.DevicePath, targetDir, paths)
                        : IsoSessionReader.ExportVolume(device.DevicePath, session.StartLba, targetDir, paths),
                ct).ConfigureAwait(true);
            Log($"导出完成：会话 {session.Index} 共 {count} 个文件 → {targetDir}");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"导出文件失败：{ex.Message}");
            Log($"导出失败：{ex.Message}");
        }
    }

    private IReadOnlyList<DiscSession>? ReadSessionsCore(string devicePath, int expectedSessions)
        => _disc switch
        {
            MacOsDiscService mac => mac.ReadDiscSessions(devicePath, expectedSessions),
            LinuxDiscService linux => linux.ReadDiscSessions(devicePath, expectedSessions),
            WindowsDiscService win => win.ReadDiscSessions(devicePath, expectedSessions),
            _ => null,
        };

    private void ApplySessions(IReadOnlyList<DiscSession> sessions)
    {
        Sessions.Clear();
        foreach (var session in sessions) Sessions.Add(session);
        RebuildEntries();
        Raise(nameof(HasSessions));
        Raise(nameof(SessionsSummary));
        Raise(nameof(SessionsCardTitle));
    }

    // ------------------------------------------------------------------
    // 介质体检 / 本次写入预览
    // ------------------------------------------------------------------

    public bool IsPlanVisible => SelectedDevice is not null && Files.Count > 0;

    private long PlannedNeed => TotalFilesBytes;

    private long PlannedAvailable => SelectedDevice is null
        ? 0
        : SelectedDevice.State is DiscState.Blank or DiscState.Rewritable
            ? SelectedDevice.CapacityBytes
            : SelectedDevice.FreeBytes;

    private bool PlanBlocked => SelectedDevice is { State: DiscState.NotRewritable }
        || (PlannedAvailable > 0 && PlannedNeed > PlannedAvailable);

    public string PlanTitle
    {
        get
        {
            var device = SelectedDevice;
            if (device is null || Files.Count == 0) return string.Empty;
            if (device.State == DiscState.NotRewritable) return "这张光盘已关闭，无法再写入";
            if (device.State == DiscState.Rewritable)
                return $"可重写光盘：本次会整盘重写（旧文件保留），可写 {FormatBytes(PlannedAvailable)}";
            if (IsIsoBurn)
            {
                return device.State == DiscState.Blank
                    ? "直接烧录 ISO 镜像（第 1 会话，烧完仍可追加）"
                    : "ISO 镜像只能写入空白光盘";
            }
            if (PlannedAvailable > 0 && PlannedNeed > PlannedAvailable)
                return "空间不足，换一张盘或减少文件";
            return device.Sessions > 0
                ? $"本次将追加为第 {device.Sessions + 1} 会话"
                : "本次将新建第 1 会话";
        }
    }

    public string PlanDetail
    {
        get
        {
            var device = SelectedDevice;
            if (device is null || Files.Count == 0) return string.Empty;
            string media = string.IsNullOrWhiteSpace(device.MediaType) ? "光盘" : device.MediaType;
            if (device.State == DiscState.NotRewritable)
                return $"{media} · 已用 {FormatBytes(device.UsedBytes)} · 请换一张空白 DVD-R 或可擦写盘";
            if (device.State == DiscState.Rewritable)
            {
                string mode = KeepExistingOnRewrite
                    ? "旧文件先读回再合并"
                    : "只写本次文件，旧文件将被清除";
                return $"{media} · 整盘重写 · {mode}（本盘已用 {FormatBytes(device.UsedBytes)}）";
            }
            if (IsIsoBurn)
            {
                string hint = device.State == DiscState.Blank
                    ? $"容量 {FormatBytes(device.CapacityBytes)}"
                    : "换一张空白盘后重试";
                return $"{media} · 镜像 {TotalFilesText} · {hint}";
            }
            string availText = device.State == DiscState.Blank
                ? $"容量 {FormatBytes(device.CapacityBytes)}"
                : $"可用 {FormatBytes(PlannedAvailable)}";
            return $"{media} · 需 {FormatBytes(PlannedNeed)} · {availText}";
        }
    }

    public string PlanTone => PlanBlocked ? "Warning" : "Success";

    public bool CanWrite => !IsBusy && SelectedDevice is not null
        && SelectedDevice.State is DiscState.Blank or DiscState.ReadyUdf201 or DiscState.NeedsFormat or DiscState.Rewritable
        && Files.Count > 0;

    public string PrimaryButtonText => SelectedDevice?.State switch
    {
        DiscState.Blank => IsIsoBurn ? "烧录镜像" : "初始化并写入",
        DiscState.ReadyUdf201 => "追加文件",
        DiscState.Rewritable => "重写光盘",
        DiscState.NeedsFormat => "格式化并写入",
        _ => "写入光盘"
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    public ICommand ClearFilesCommand { get; }
    public ICommand RemoveFileCommand { get; }

    public MainWindowViewModel() : this(ServiceFactory.Create()) { }

    internal MainWindowViewModel(IDiscService disc) : this(disc, executor: null, marshal: null) { }

    /// <summary>
    /// executor：进程内直写（Windows manifest 提权 / 已 sudo）或弹授权框的提权 runner。
    /// marshal：把探测结果封送回 UI 线程；测试可注入直调版本。
    /// </summary>
    internal MainWindowViewModel(IDiscService disc, IWriteExecutor? executor, Action<Action>? marshal)
    {
        _disc = disc;
        _executor = executor ?? CreateDefaultExecutor(disc);
        _marshal = marshal ?? (action => Dispatcher.UIThread.Post(action));
        Files.CollectionChanged += (_, _) => RebuildEntries();
        ClearFilesCommand = new RelayCommand(_ => ClearFiles());
        RemoveFileCommand = new RelayCommand(p =>
        {
            if (p is PendingFile file) RemoveFile(file);
        });
    }

    /// <summary>默认执行方式：Windows 用 manifest 已提权直写；mac 由 mkisofs + drutil
    /// 以登录用户身份直接写盘（Apple 框架，无需管理员权限）；
    /// Linux GUI 以普通用户运行，写盘时弹一次授权框，由 root worker 完成整条写盘链路。</summary>
    private static IWriteExecutor CreateDefaultExecutor(IDiscService disc)
    {
        if (PlatformHelper.IsWindows || PlatformHelper.IsElevated || PlatformHelper.IsMacOS)
            return new DirectWriteExecutor(disc);
        return new ElevatedWriteRunner();
    }

    /// <summary>后台探测光驱，结果封送回 UI 线程应用。可重入安全（探测中直接跳过）。</summary>
    public async Task RefreshDevicesAsync()
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;
        Raise(nameof(IsRefreshing));
        try
        {
            var devices = await Task.Run(() => _disc.ListDevices()).ConfigureAwait(true);
            _marshal(() => ApplyDevices(devices));
        }
        catch (Exception ex)
        {
            AppLogger.Error($"探测光驱失败：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
            Raise(nameof(IsRefreshing));
        }
    }

    private void ApplyDevices(IReadOnlyList<DiscDevice> devices)
    {
        // 原地替换：直接 Clear+Add 会让 ComboBox 的选中项瞬间变成 null，
        // 触发 LoadSessionsAsync 清空会话列表 → 面板「反复出现和消失」。
        bool same = Devices.Count == devices.Count
            && Devices.Select(DeviceKey).SequenceEqual(devices.Select(DeviceKey));
        if (!same)
        {
            Devices.Clear();
            foreach (var d in devices) Devices.Add(d);
        }

        TrackDiscSignature(null);

        if (Devices.Count == 0)
        {
            SelectedDevice = null;
            ApplySessions(Array.Empty<DiscSession>());
            _scannedKey = null;
            UpdateStatusForNoDisc();
            RaiseCapacity();
            return;
        }

        // 优先选中可写的盘，否则选第一张；选中状态不变时也刷新容量相关绑定。
        var pick = Devices.FirstOrDefault(d => d.State is DiscState.Blank or DiscState.ReadyUdf201)
                   ?? Devices[0];

        // 关键：只有设备（路径/状态/会话数）真的变化时才走 setter。
        // setter 会触发 LoadSessionsAsync（macOS 上要卸载/回挂光盘），
        // 定时刷新每 4 秒重建对象，若不拦截会反复弹挂载，访达图标不停闪。
        TrackDiscSignature(pick);

        if (DeviceKey(pick) != DeviceKey(SelectedDevice))
        {
            SelectedDevice = pick;
        }
        else
        {
            _selectedDevice = pick;
            Raise(nameof(SelectedDevice));
        }
        RaiseCapacity();
    }

    private static string DeviceKey(DiscDevice? d)
        => d is null ? string.Empty : $"{d.DevicePath}|{d.State}|{d.Sessions}";

    private void OnSelectedDeviceChanged()
    {
        UpdateStatusFromDevice();
        RaiseCapacity();
        _ = LoadSessionsAsync();
    }

    private void RaiseCapacity()
    {
        Raise(nameof(CapacityText));
        Raise(nameof(CapacityRatio));
        Raise(nameof(MediaText));
        Raise(nameof(SessionsInfoText));
        Raise(nameof(DriveSummaryText));
        Raise(nameof(DriveConnectedText));
        Raise(nameof(CanWrite));
        Raise(nameof(PrimaryButtonText));
        Raise(nameof(IsPlanVisible));
        Raise(nameof(PlanTitle));
        Raise(nameof(PlanDetail));
        Raise(nameof(CanChooseRewriteMode));
        Raise(nameof(PlanTone));
        Raise(nameof(IsOptionsVisible));
    }

    /// <summary>文件列表变化后刷新所有派生绑定。</summary>
    private void RaiseFilesChanged()
    {
        Raise(nameof(CanWrite));
        Raise(nameof(TotalFilesBytes));
        Raise(nameof(TotalFilesText));
        Raise(nameof(IsoImagePath));
        Raise(nameof(IsIsoBurn));
        Raise(nameof(CompatWarnings));
        Raise(nameof(HasCompatWarnings));
        RaiseCapacity();
    }

    private void UpdateStatusForNoDisc()
    {
        StatusTitle = "没有检测到光盘";
        StatusDetail = "把可擦写光盘（DVD-RW / DVD+RW / DVD-RAM）放进光驱";
        StatusTone = "Secondary";
        Raise(nameof(StatusTitle));
        Raise(nameof(StatusDetail));
        Raise(nameof(StatusTone));
    }

    private void UpdateStatusFromDevice()
    {
        switch (SelectedDevice?.State)
        {
            case DiscState.Blank:
                StatusTitle = "空白光盘";
                StatusDetail = "首次写入会自动建立光盘文件系统";
                StatusTone = "Secondary";
                break;
            case DiscState.ReadyUdf201:
                StatusTitle = "可追加";
                StatusDetail = "已有数据 · 新文件作为新会话追加，原有文件保留";
                StatusTone = "Success";
                break;
            case DiscState.Rewritable:
                StatusTitle = "可重写";
                StatusDetail = "这块盘不能再追加会话；写入时会先读回旧文件，再整盘重写（旧文件保留）";
                StatusTone = "Success";
                break;
            case DiscState.NeedsFormat:
                StatusTitle = "需要格式化";
                StatusDetail = "盘上有其他格式数据，写入前会先确认";
                StatusTone = "Warning";
                break;
            case DiscState.NotRewritable:
                StatusTitle = "光盘已关闭";
                StatusDetail = PlatformHelper.IsMacOS
                    ? "这张光盘已经封盘，无法继续追加；请换一张空白 DVD-R 或可擦写盘"
                    : "需要 DVD-RW / DVD+RW / DVD-RAM 这类可擦写介质（整盘重写，旧文件保留）";
                StatusTone = "Warning";
                break;
            default:
                UpdateStatusForNoDisc();
                return;
        }
        Raise(nameof(StatusTitle));
        Raise(nameof(StatusDetail));
        Raise(nameof(StatusTone));
    }

    /// <summary>添加文件/文件夹。重复路径自动跳过。</summary>
    public void AddFiles(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
                continue;
            if (Files.Any(f => f.Path == path)) continue;

            bool isDir = Directory.Exists(path);
            long size = 0;
            try
            {
                size = isDir
                    ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(p => SafeLength(p))
                    : SafeLength(path);
            }
            catch { }

            Files.Add(new PendingFile
            {
                Path = path,
                Name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)),
                IsDirectory = isDir,
                SizeBytes = size
            });
        }
        RaiseFilesChanged();
    }

    public void RemoveFile(PendingFile file)
    {
        Files.Remove(file);
        RaiseFilesChanged();
    }

    public void ClearFiles()
    {
        Files.Clear();
        RaiseFilesChanged();
    }

    /// <summary>写入前校验：容量是否足够。返回 null 表示可以写，否则返回阻止原因。</summary>
    public string? ValidateWrite()
    {
        if (SelectedDevice is null) return "请先选择光盘。";
        if (Files.Count == 0) return "请先添加要写入的文件。";
        if (SelectedDevice.State == DiscState.NotRewritable)
            return PlatformHelper.IsMacOS
                ? "这张光盘已经关闭（不可追加），请换一张空白 DVD-R 或可擦写盘。"
                : "这张光盘不可反复写，请换用 DVD-RW / DVD+RW / DVD-RAM。";

        // ISO 直烧只能在空白盘上（追加会话无法直接合并现成镜像）。
        if (IsIsoBurn && SelectedDevice.State is not (DiscState.Blank or DiscState.Rewritable))
            return "ISO 镜像只能写入空白光盘或可重写光盘。如需追加，请先把镜像内容解压出来再作为文件添加。";

        long need = TotalFilesBytes;
        long available = SelectedDevice.State is DiscState.Blank or DiscState.Rewritable
            ? SelectedDevice.CapacityBytes
            : SelectedDevice.FreeBytes;
        if (available > 0 && need > available)
            return $"光盘空间不足：需要 {FormatBytes(need)}，可用 {FormatBytes(available)}。";

        return null;
    }

    /// <summary>执行写入。进度回调在 UI 线程触发（Progress 借同步上下文封送）。</summary>
    public async Task<bool> WriteAsync(Action<WriteProgress> onProgress, CancellationToken ct)
    {
        if (SelectedDevice is null) return false;

        // 上一轮的日志保留到下一次真正开始刻录时再清空。
        ClearDisplayedLog();

        var request = new WriteRequest
        {
            Device = SelectedDevice,
            Files = Files.ToList(),
            NeedsFormat = SelectedDevice.State is DiscState.NeedsFormat,
            EjectAfterWrite = EjectAfterWrite,
            VolumeLabel = VolumeLabel,
            Speed = SelectedSpeedValue,
            VerifyAfterWrite = VerifyAfterWrite,
            WriteSha256Manifest = WriteSha256,
            KeepExistingOnRewrite = KeepExistingOnRewrite,
            IsoImagePath = IsoImagePath
        };

        // 写入前必须停掉轮询并等正在跑的刷新结束：刷新会起 drutil 子进程，
        // 卡住的 drutil 会让 growisofs 申请独占失败（ObtainExclusiveAccess）。
        for (int i = 0; i < 40 && (IsRefreshing || IsSessionScanInFlight); i++)
            await Task.Delay(100).ConfigureAwait(false);
        IsBusy = true;
        await Task.Delay(200).ConfigureAwait(false);
        Raise(nameof(CanWrite));
        _writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        _lastLoggedStage = string.Empty;
        var progress = new Progress<WriteProgress>(p =>
        {
            ProgressPercent = p.Percent;
            ProgressStage = p.Stage;
            ProgressDetail = p.Detail;
            string word = StageWordFor(p.Stage);
            StageWord = word;
            if (word != _lastLoggedStage)
            {
                _lastLoggedStage = word;
                Log(string.IsNullOrWhiteSpace(p.Detail) ? word : $"{word}：{p.Detail}");
            }
            onProgress(p);
        });

        try
        {
            await _executor.WriteAsync(request, progress, _writeCts.Token);
            Log(IsIsoBurn
                ? $"写入完成：ISO 镜像（{FormatBytes(request.Files.Sum(f => f.SizeBytes))}）"
                : $"写入完成：{request.Files.Count} 项，{FormatBytes(request.Files.Sum(f => f.SizeBytes))}");
            LastWriteText = $"{DateTime.Now:HH:mm} 成功";
            await RefreshDevicesAsync(); // 写完后重新探测，状态应从空白变成可追加
            await LoadSessionsAsync();   // 并刷新盘上会话历史
            return true;
        }
        catch (OperationCanceledException)
        {
            Log("写入已取消，重新检测光盘状态");
            await RefreshDevicesAsync();
            return false;
        }
        catch (Exception ex)
        {
            string msg = ex.Message;
            if (msg.Contains("exists=no", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase))
            {
                msg = "光驱在刻录过程中掉线了（USB 连接断开，常见于供电不足或接口松动）。请把光驱拔下重插到 Mac 的 USB 口（不要经 hub），再点「诊断」确认能识别；数据没有写入，可以重新导入后再试。"
                    + "请重新插好光驱、确认光盘还在，再试一次。";
            }
            Log($"写入失败：{msg}");
            LastWriteText = $"{DateTime.Now:HH:mm} 失败";
            AppLogger.Error($"写入失败：{ex}");
            return false;
        }
        finally
        {
            IsBusy = false;
            StageWord = string.Empty;
            _lastLoggedStage = string.Empty;
            ProgressPercent = 0;
            Raise(nameof(CanWrite));
        }
    }

    public void CancelWrite()
    {
        _writeCts?.Cancel();
        _exportCts?.Cancel();
    }

    public void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogText = string.IsNullOrEmpty(LogText) ? line : LogText + Environment.NewLine + line;
        Raise(nameof(LogText));
        Raise(nameof(HasLog));
        AppLogger.Info(message);
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0L; }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1000 && i < units.Length - 1) { v /= 1000; i++; }
        return $"{v:0.#} {units[i]}";
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    private void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}


/// <summary>设置页里的一个外观选项。</summary>
public sealed class ThemeOption
{
    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Desc { get; init; } = string.Empty;
    public Avalonia.Media.Brush Preview { get; init; } = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Transparent);
}
