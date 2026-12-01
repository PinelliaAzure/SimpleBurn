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

    /// <summary>0 = 空闲，1 = 正在后台探测光驱（防止定时刷新叠加）。</summary>
    private int _refreshing;

    /// <summary>0 = 空闲，1 = 正在读取盘上会话（防止并发互相覆盖结果）。</summary>
    private int _loadingSessions;

    public ObservableCollection<DiscDevice> Devices { get; } = new();
    public ObservableCollection<PendingFile> Files { get; } = new();
    public ObservableCollection<DiscSession> Sessions { get; } = new();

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

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set => Set(ref _isBusy, value);
    }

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
        set => Set(ref _progressStage, value);
    }

    private string _progressDetail = string.Empty;
    public string ProgressDetail
    {
        get => _progressDetail;
        set => Set(ref _progressDetail, value);
    }

    private string _logText = string.Empty;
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

    public string SessionsSummary => Sessions.Count == 0 ? string.Empty : $"盘上已有 {Sessions.Count} 个会话";

    public string SessionsCardTitle => HasSessions ? SessionsSummary : "盘上内容";

    /// <summary>文件名 / 层级对 ISO 9660 + Joliet 的兼容性警告（前 3 条）。</summary>
    public string CompatWarnings
    {
        get
        {
            var warnings = NameCompatibilityChecker.Check(Files);
            if (warnings.Count == 0) return string.Empty;
            string head = string.Join("；", warnings.Take(3));
            return warnings.Count > 3 ? $"{head} 等 {warnings.Count} 条警告" : head;
        }
    }

    public bool HasCompatWarnings => CompatWarnings.Length > 0;

    /// <summary>写入选项卡：有盘且选了文件（可写状态）才显示。</summary>
    public bool IsOptionsVisible => SelectedDevice is not null
        && Files.Count > 0
        && SelectedDevice.State is not DiscState.NotRewritable;

    /// <summary>读取盘上全部会话（macOS 挂载器只显示第一会话，这里直接解析 ISO 9660 目录）。</summary>
    /// <summary>会话扫描进行中（裸读期间暂停 drutil 轮询，避免 SCSI 抢占总线把光驱卡死）。</summary>
    public bool IsSessionScanInFlight => _loadingSessions != 0;

    public async Task LoadSessionsAsync()
    {
        var device = SelectedDevice;
        if (!PlatformHelper.IsMacOS || device is null || device.Sessions == 0)
        {
            ApplySessions(Array.Empty<DiscSession>());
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
            var readTask = Task.Run(() => ReadSessionsCore(device.DevicePath, device.Sessions));
            // 子进程扫描 140s 内会被 kill；这里 150s 只是 UI 兜底。
            var finished = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(150))).ConfigureAwait(true);
            var ok = finished == readTask && readTask.IsCompletedSuccessfully && readTask.Result is not null;
            Volatile.Write(ref _scanFailStreak, ok ? 0 : Volatile.Read(ref _scanFailStreak) + 1);
            _marshal(() => ApplySessions(ok ? readTask.Result! : Array.Empty<DiscSession>()));
        }
        catch
        {
            Volatile.Write(ref _scanFailStreak, Volatile.Read(ref _scanFailStreak) + 1);
            _marshal(() => ApplySessions(Array.Empty<DiscSession>()));
        }
        finally
        {
            Interlocked.Exchange(ref _loadingSessions, 0);
        }
    }

    private int _scanFailStreak;

    private IReadOnlyList<DiscSession>? ReadSessionsCore(string devicePath, int expectedSessions)
        => _disc is MacOsDiscService mac ? mac.ReadDiscSessions(devicePath, expectedSessions) : null;

    private void ApplySessions(IReadOnlyList<DiscSession> sessions)
    {
        Sessions.Clear();
        foreach (var session in sessions) Sessions.Add(session);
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
        : SelectedDevice.State == DiscState.Blank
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
        && SelectedDevice.State is DiscState.Blank or DiscState.ReadyUdf201 or DiscState.NeedsFormat
        && Files.Count > 0;

    public string PrimaryButtonText => SelectedDevice?.State switch
    {
        DiscState.Blank => IsIsoBurn ? "烧录镜像" : "初始化并写入",
        DiscState.ReadyUdf201 => "追加文件",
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
        Devices.Clear();
        foreach (var d in devices) Devices.Add(d);

        if (Devices.Count == 0)
        {
            SelectedDevice = null;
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
        Raise(nameof(CanWrite));
        Raise(nameof(PrimaryButtonText));
        Raise(nameof(IsPlanVisible));
        Raise(nameof(PlanTitle));
        Raise(nameof(PlanDetail));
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
            case DiscState.NeedsFormat:
                StatusTitle = "需要格式化";
                StatusDetail = "盘上有其他格式数据，写入前会先确认";
                StatusTone = "Warning";
                break;
            case DiscState.NotRewritable:
                StatusTitle = "光盘已关闭";
                StatusDetail = PlatformHelper.IsMacOS
                    ? "这张光盘已经封盘，无法继续追加；请换一张空白 DVD-R 或可擦写盘"
                    : "需要 DVD-RW / DVD+RW / DVD-RAM 这类可擦写介质";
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
        if (IsIsoBurn && SelectedDevice.State != DiscState.Blank)
            return "ISO 镜像只能写入空白光盘。如需追加，请先把镜像内容解压出来再作为文件添加。";

        long need = TotalFilesBytes;
        long available = SelectedDevice.State == DiscState.Blank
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

        var request = new WriteRequest
        {
            Device = SelectedDevice,
            Files = Files.ToList(),
            NeedsFormat = SelectedDevice.State is DiscState.Blank or DiscState.NeedsFormat,
            EjectAfterWrite = EjectAfterWrite,
            VolumeLabel = VolumeLabel,
            Speed = SelectedSpeedValue,
            VerifyAfterWrite = VerifyAfterWrite,
            WriteSha256Manifest = WriteSha256,
            IsoImagePath = IsoImagePath
        };

        IsBusy = true;
        Raise(nameof(CanWrite));
        _writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var progress = new Progress<WriteProgress>(p =>
        {
            ProgressPercent = p.Percent;
            ProgressStage = p.Stage;
            ProgressDetail = p.Detail;
            onProgress(p);
        });

        try
        {
            await _executor.WriteAsync(request, progress, _writeCts.Token);
            Log(IsIsoBurn
                ? $"写入完成：ISO 镜像（{FormatBytes(request.Files.Sum(f => f.SizeBytes))}）"
                : $"写入完成：{request.Files.Count} 项，{FormatBytes(request.Files.Sum(f => f.SizeBytes))}");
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
            Log($"写入失败：{ex.Message}");
            AppLogger.Error($"写入失败：{ex}");
            return false;
        }
        finally
        {
            IsBusy = false;
            ProgressPercent = 0;
            Raise(nameof(CanWrite));
        }
    }

    public void CancelWrite() => _writeCts?.Cancel();

    private void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogText = string.IsNullOrEmpty(LogText) ? line : LogText + Environment.NewLine + line;
        Raise(nameof(LogText));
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
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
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
