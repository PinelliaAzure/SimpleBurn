using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using SimpleBurn.Infrastructure;
using SimpleBurn.Native;

namespace SimpleBurn.Services;

/// <summary>
/// Windows 内置 IMAPI2 / IMAPI2FS 的薄封装（COM 后期绑定，dynamic）。
/// 职责：光驱枚举与介质状态探测、ISO9660+Joliet 多会话烧录（DVD-R/+R 等一次性介质）、
/// ISO 镜像直烧、DVD±RW 快速擦除。所有 COM 调用在专用 STA 线程上执行；
/// 刻录/擦除为阻塞调用，由调用方（WindowsDiscService）包 Task 并按时间估算进度。
/// 一次性介质烧录保持 appendable（ForceMediaToBeClosed=false），与 mac/麒麟的 growisofs 行为对齐。
/// </summary>
internal static class WindowsImapi
{
    // IMAPI_FORMAT2_DATA_MEDIA_STATE 位标志（imapi2.h）
    public const int MediaUnsupported = 0x1;
    public const int MediaBlank = 0x2;
    public const int MediaAppendable = 0x4;
    public const int MediaFinalized = 0x8;
    public const int MediaDamaged = 0x100;
    public const int MediaEraseRequired = 0x800;
    public const int MediaNonEmptySession = 0x1000;
    public const int MediaBlankSession = 0x2000;
    public const int MediaOverwriteAllowed = 0x8000;
    public const int MediaRandomWritable = 0x10000;

    // FsiFileSystemTypes 位标志：ISO9660=1，Joliet=2，UDF=4
    private const int FsiIso9660 = 0x1;
    private const int FsiJoliet = 0x2;

    private const string ProgIdDiscMaster = "IMAPI2.MsftDiscMaster2";
    private const string ProgIdDiscRecorder = "IMAPI2.MsftDiscRecorder2";
    private const string ProgIdFormat2Data = "IMAPI2.MsftDiscFormat2Data";
    private const string ProgIdFormat2Erase = "IMAPI2.MsftDiscFormat2Erase";
    private const string ProgIdFileSystemImage = "IMAPI2FS.MsftFileSystemImage";
    private const string ClientName = "SimpleBurn";

    private static readonly object Gate = new();
    private static dynamic? _cancelTarget;

    public sealed record RecorderInfo(string UniqueId, string[] VolumePaths, string Name);
    public sealed record MediaInfo(int Status, int PhysicalType, string[] VolumePaths);

    /// <summary>IMAPI2 COM 组件是否注册可用（Win11 自带，个别精简系统可能被裁剪）。</summary>
    public static bool IsAvailable() =>
        Type.GetTypeFromProgID(ProgIdDiscMaster, throwOnError: false) is not null
        && Type.GetTypeFromProgID(ProgIdFormat2Data, throwOnError: false) is not null
        && Type.GetTypeFromProgID(ProgIdFileSystemImage, throwOnError: false) is not null;

    /// <summary>枚举全部刻录机（不独占设备，轮询安全）。</summary>
    public static IReadOnlyList<RecorderInfo> EnumerateRecorders()
    {
        var result = new List<RecorderInfo>();
        if (!PlatformHelper.IsWindows) return result;
        RunSta(() =>
        {
            dynamic master = CreateCom(ProgIdDiscMaster);
            try
            {
                int count = master.Count;
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        string uniqueId = GetRecorderId(master, i);
                        result.Add(DescribeRecorder(uniqueId));
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn($"[IMAPI] 枚举光驱 {i} 失败：{ex.Message}");
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(master);
            }
        });
        return result;
    }

    /// <summary>
    /// 探测一张光盘的介质状态（blank / appendable / finalized 等）与物理类型。
    /// 不独占设备；探测失败时仍尽量返回盘符，status=0 表示状态未知。
    /// </summary>
    public static MediaInfo? ProbeMedia(string uniqueId)
    {
        MediaInfo? info = null;
        RunSta(() =>
        {
            dynamic recorder = CreateCom(ProgIdDiscRecorder);
            try
            {
                recorder.InitializeDiscRecorder(uniqueId);
                string[] letters = ToStringArray(recorder.VolumePathNames);
                int status = 0;
                int phys = 0;
                try
                {
                    dynamic fmt = CreateCom(ProgIdFormat2Data);
                    try
                    {
                        fmt.Recorder = recorder;
                        status = fmt.CurrentMediaStatus;
                        phys = fmt.CurrentPhysicalMediaType;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(fmt);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Info($"[IMAPI] 介质状态探测失败（可能无盘）：{ex.Message}");
                }
                info = new MediaInfo(status, phys, letters);
            }
            finally
            {
                Marshal.ReleaseComObject(recorder);
            }
        });
        return info;
    }

    /// <summary>快速擦除可擦写盘（FullErase=false，几分钟内完成）。</summary>
    public static void QuickErase(string uniqueId, CancellationToken ct)
        => EraseMedia(uniqueId, fullErase: false, ct);

    /// <summary>擦除可擦写介质。对 DVD+RW，IMAPI 的擦除即"格式化"（未格式化盘也能成型）——
    /// SPTI FORMAT UNIT 被 USB 桥接拒绝时的回退路径。fullErase=true 为完整擦除（较慢）。</summary>
    public static void EraseMedia(string uniqueId, bool fullErase, CancellationToken ct)
    {
        RunSta(() =>
        {
            dynamic recorder = CreateCom(ProgIdDiscRecorder);
            dynamic erase = CreateCom(ProgIdFormat2Erase);
            try
            {
                recorder.InitializeDiscRecorder(uniqueId);
                erase.Recorder = recorder;
                erase.FullErase = fullErase;
                erase.ClientName = ClientName;
                SetCancelTarget(erase);
                try
                {
                    using var reg = ct.Register(RequestCancel);
                    erase.EraseMedia();
                }
                finally
                {
                    ClearCancelTarget();
                }
            }
            finally
            {
                Marshal.ReleaseComObject(erase);
                Marshal.ReleaseComObject(recorder);
            }
        });
        ThrowIfCancelled(ct);
    }

    /// <summary>
    /// 把 staging 目录烧成 ISO9660+Joliet 会话。append=true 时先导入既有会话（多区段），
    /// 新文件作为独立会话追加，旧文件保留在原会话里；ForceMediaToBeClosed=false 保持盘片可继续追加。
    /// </summary>
    public static void BurnTree(string uniqueId, string stagingDir, string volumeLabel, bool append,
        int speedKbps, int physicalType, CancellationToken ct, Action<string>? log = null)
    {
        RunSta(() =>
        {
            // 顺序不能变：IMAPI 要求先 ChooseImageDefaults 定好块大小/物理类型，
            // 再挂 MultisessionInterfaces（否则挂接口报 0xC0AAB162），最后 ImportFileSystem。
            // 注意：IMAPI 只支持"导入旧会话再写"，因此新会话的目录里会包含旧文件（合并语义）；
            // 想要每会话独立，需要绕开 IMAPI 自己写盘（见后续版本）。
            Exception? lastError = null;
            for (int tryNo = 0; tryNo < 2; tryNo++)
            {
                if (tryNo > 0) Thread.Sleep(2000);
                dynamic? recorder = null, data = null, fsi = null;
                try
                {
                    recorder = CreateCom(ProgIdDiscRecorder);
                    data = CreateCom(ProgIdFormat2Data);
                    fsi = CreateCom(ProgIdFileSystemImage);
                    recorder.InitializeDiscRecorder(uniqueId);
                    data.Recorder = recorder;
                    data.ClientName = ClientName;
                    data.ForceMediaToBeClosed = false;
                    try { data.DisableConsumerFirmwareSync = true; }
                    catch (Exception ex) { log?.Invoke($"跳过 DisableConsumerFirmwareSync（{ex.GetType().Name}）"); }
                    TrySetWriteSpeed(data, speedKbps, log);
                    try { log?.Invoke($"[IMAPI] 盘片状态：heuristicallyBlank={data.MediaHeuristicallyBlank}"); }
                    catch { /* 旧接口无此属性 */ }

                    if (physicalType > 0) fsi.ChooseImageDefaultsForMediaType(physicalType);
                    else fsi.ChooseImageDefaults(recorder);
                    log?.Invoke("[IMAPI] 已选镜像默认值");
                    fsi.FileSystemsToCreate = FsiIso9660 | FsiJoliet;

                    if (append)
                    {
                        object[] multisession = (object[])data.MultisessionInterfaces;
                        log?.Invoke($"[IMAPI] 多会话接口 {multisession.Length} 个");
                        fsi.MultisessionInterfaces = multisession;
                        log?.Invoke("[IMAPI] 多会话接口已挂到文件系统镜像");
                    }

                    // 卷标要在导入之后设置，保证新会话用用户输入的卷标。
                    if (append)
                    {
                        log?.Invoke("[IMAPI] 导入已有会话（合并）…");
                        int imported = fsi.ImportFileSystem();
                        log?.Invoke($"[IMAPI] 已导入既有会话（文件系统类型 {imported}）");
                    }
                    fsi.VolumeName = volumeLabel;

                    fsi.Root.AddTree(stagingDir, false);
                    log?.Invoke("[IMAPI] 文件已入镜像目录，生成结果镜像…");
                    dynamic result = fsi.CreateResultImage();
                    log?.Invoke($"镜像生成完毕（{result.TotalBlocks} 块），开始写入…");

                    SetCancelTarget(data);
                    try
                    {
                        using var reg = ct.Register(RequestCancel);
                        data.Write(result.ImageStream);
                    }
                    finally
                    {
                        ClearCancelTarget();
                    }
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    log?.Invoke($"写入失败（0x{ex.HResult:X8}）：{ex.Message}");
                    bool retryable = ex.HResult == unchecked((int)0xC0AAB162);
                    if (!retryable || tryNo == 1) break;
                    log?.Invoke("多会话参数无效，重试一次…");
                }
                finally
                {
                    if (fsi != null) Marshal.ReleaseComObject(fsi);
                    if (data != null) Marshal.ReleaseComObject(data);
                    if (recorder != null) Marshal.ReleaseComObject(recorder);
                }
            }
            if (lastError != null) throw lastError;
        });
        ThrowIfCancelled(ct);
    }

    /// <summary>
    /// 只生成镜像文件（不导入旧会话）：给原生 SPT 写盘用，新会话只含本次文件。
    /// 调用方负责删除返回的临时文件。
    /// </summary>
    public static string CreateIsoFile(string uniqueId, string stagingDir, string volumeLabel,
        int physicalType, Action<string>? log = null)
    {
        string path = Path.Combine(Path.GetTempPath(),
            "simpleburn-" + Guid.NewGuid().ToString("N")[..8] + ".iso");
        RunSta(() =>
        {
            dynamic? recorder = null;
            dynamic fsi = CreateCom(ProgIdFileSystemImage);
            try
            {
                if (physicalType > 0)
                {
                    fsi.ChooseImageDefaultsForMediaType(physicalType);
                }
                else
                {
                    recorder = CreateCom(ProgIdDiscRecorder);
                    recorder.InitializeDiscRecorder(uniqueId);
                    fsi.ChooseImageDefaults(recorder);
                }
                fsi.FileSystemsToCreate = FsiIso9660 | FsiJoliet;
                fsi.VolumeName = volumeLabel;
                fsi.Root.AddTree(stagingDir, false);
                dynamic result = fsi.CreateResultImage();
                log?.Invoke($"[IMAPI] 独立会话镜像已生成（{result.TotalBlocks} 块）");

                IStream stream = (IStream)result.ImageStream;
                using FileStream file = File.Create(path);
                var buffer = new byte[64 * 1024];
                IntPtr readPtr = Marshal.AllocHGlobal(4);
                try
                {
                    while (true)
                    {
                        stream.Read(buffer, buffer.Length, readPtr);
                        int n = Marshal.ReadInt32(readPtr);
                        if (n <= 0) break;
                        file.Write(buffer, 0, n);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(readPtr);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(fsi);
                if (recorder != null) Marshal.ReleaseComObject(recorder);
            }
        });
        return path;
    }

    public static void BurnImage(string uniqueId, string isoPath, int speedKbps,
        CancellationToken ct, Action<string>? log = null, bool forceOverwrite = false)
    {
        RunSta(() =>
        {
            dynamic recorder = CreateCom(ProgIdDiscRecorder);
            dynamic data = CreateCom(ProgIdFormat2Data);
            try
            {
                recorder.InitializeDiscRecorder(uniqueId);
                data.Recorder = recorder;
                data.ClientName = ClientName;
                data.ForceMediaToBeClosed = false;
                // +RW 等可擦写盘在 IMAPI 眼里经常「非空白」（未格式化也算非空白），
                // 不设 ForceOverwrite 会直接抛 0xC0AA0405（2026-12-06 真机实测）。
                try { data.ForceOverwrite = forceOverwrite; }
                catch (Exception ex) { log?.Invoke($"跳过 ForceOverwrite（{ex.GetType().Name}）"); }
                // 旧版 IMAPI2 typelib 没有 DisableConsumerFirmwareSync，直接绑定会抛
                // RuntimeBinderException 导致 ISO 刻录在设置阶段就失败（2026-12-06 真机实测）。
                try { data.DisableConsumerFirmwareSync = true; }
                catch (Exception ex) { log?.Invoke($"跳过 DisableConsumerFirmwareSync（{ex.GetType().Name}）"); }
                TrySetWriteSpeed(data, speedKbps, log);
                IStream stream = OpenIsoStream(isoPath);
                log?.Invoke("开始写入 ISO 镜像…");
                SetCancelTarget(data);
                try
                {
                    using var reg = ct.Register(RequestCancel);
                    data.Write(stream);
                }
                finally
                {
                    ClearCancelTarget();
                }
            }
            finally
            {
                Marshal.ReleaseComObject(data);
                Marshal.ReleaseComObject(recorder);
            }
        });
        ThrowIfCancelled(ct);
    }

    /// <summary>
    /// 设置刻录速度。IMAPI2 的类型库里没有 <c>RequestedSpeed</c> 属性，设置速度是
    /// <c>SetWriteSpeed(speed, out VARIANT_BOOL rotationTypeIsSetBySpeed)</c> 两个参数
    /// （照属性写或按单参调用都会抛 RuntimeBinderException / TargetParameterCountException，2026-12-06 真机实测）。
    /// </summary>
    private static void TrySetWriteSpeed(dynamic data, int speedKbps, Action<string>? log)
    {
        if (speedKbps <= 0) return;
        try
        {
            bool rotationTypeIsSetBySpeed;
            data.SetWriteSpeed(speedKbps, out rotationTypeIsSetBySpeed);
        }
        catch (Exception ex) { log?.Invoke($"设置刻录速度 {speedKbps} KB/s 失败（{ex.GetType().Name}），沿用默认"); }
    }

    /// <summary>取消正在进行的刻录/擦除（可在任意线程调用；IMAPI 的 Cancel 设计为跨线程可用）。</summary>
    public static void RequestCancel()
    {
        dynamic? target;
        lock (Gate) target = _cancelTarget;
        if (target is null) return;
        try
        {
            target.Cancel();
            AppLogger.Info("[IMAPI] 已请求取消刻录");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[IMAPI] 取消请求失败：{ex.Message}");
        }
    }

    /// <summary>IMAPI_MEDIA_PHYSICAL_TYPE → 界面媒体名（与 WMI 名称风格一致）。</summary>
    public static string PhysicalTypeName(int physicalType) => physicalType switch
    {
        2 => "CD-R",
        3 => "CD-RW",
        4 => "DVD-R",
        5 => "DVD-RAM",
        6 => "DVD+R",
        7 => "DVD+RW",
        8 => "DVD+R DL",
        9 => "DVD-R",
        10 => "DVD-R DL",
        11 => "DVD-RW",
        12 => "DVD-RW",
        13 => "BD-ROM",
        14 => "BD-R",
        15 => "BD-R",
        16 => "BD-RE",
        17 => "HD DVD-ROM",
        18 => "HD DVD-R",
        19 => "HD DVD-RAM",
        _ => string.Empty
    };

    // ------------------------------------------------------------------
    // 内部
    // ------------------------------------------------------------------

    private static RecorderInfo DescribeRecorder(string uniqueId)
    {
        dynamic recorder = CreateCom(ProgIdDiscRecorder);
        try
        {
            recorder.InitializeDiscRecorder(uniqueId);
            string[] letters = ToStringArray(recorder.VolumePathNames);
            string name = $"{recorder.VendorId} {recorder.ProductId}".Trim();
            return new RecorderInfo(uniqueId, letters, name);
        }
        finally
        {
            Marshal.ReleaseComObject(recorder);
        }
    }

    private static dynamic CreateCom(string progId)
    {
        Type? type = Type.GetTypeFromProgID(progId, throwOnError: false)
            ?? throw new InvalidOperationException($"Windows 刻录组件 {progId} 不可用（系统可能被精简）。");
        return Activator.CreateInstance(type)
            ?? throw new InvalidOperationException($"无法创建 Windows 刻录组件 {progId} 的实例。");
    }

    private static string GetRecorderId(dynamic master, int index)
    {
        try
        {
            return (string)master[index];
        }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return (string)master.Item(index);
        }
    }

    private static string[] ToStringArray(object? value)
    {
        if (value is string s) return s.Length > 0 ? new[] { s } : Array.Empty<string>();
        if (value is not IEnumerable enumerable) return Array.Empty<string>();
        return enumerable.Cast<object>()
            .Select(v => v?.ToString() ?? string.Empty)
            .Where(v => v.Length > 0)
            .ToArray();
    }

    private static void SetCancelTarget(dynamic target)
    {
        lock (Gate) _cancelTarget = target;
    }

    private static void ClearCancelTarget()
    {
        lock (Gate) _cancelTarget = null;
    }

    /// <summary>诊断用：打印多会话接口的类型与顺序流位置，定位 0xC0AAB162 时看链条是否断裂。</summary>
    private static string DescribeMultisession(object ms)
    {
        var sb = new System.Text.StringBuilder(ms.GetType().Name);
        foreach (string prop in new[]
                 {
                     "IsSequential", "IsFirstSessionBlank", "FixedPacketSize",
                     "StartAddressOfFirstSession", "LastWrittenAddress", "NextWritableAddress",
                 })
        {
            try
            {
                object? v = ms.GetType().InvokeMember(prop,
                    System.Reflection.BindingFlags.GetProperty, null, ms, null);
                sb.Append(' ').Append(prop).Append('=').Append(v);
            }
            catch
            {
                // 接口没有该属性（或需要强类型转换），跳过
            }
        }
        return sb.ToString();
    }

    private static void ThrowIfCancelled(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
    }

    private static IStream OpenIsoStream(string isoPath)
    {
        // STGM_READ | STGM_SHARE_DENY_WRITE；SHCreateStreamOnFileEx 返回 IStream。
        const uint StgmRead = 0x00000000;
        const uint StgmShareDenyWrite = 0x00000020;
        int hr = SHCreateStreamOnFileEx(isoPath, StgmRead | StgmShareDenyWrite, 0,
            fCreate: false, reserved: IntPtr.Zero, out IStream? stream);
        if (hr != 0 || stream is null)
            throw new IOException($"无法打开 ISO 镜像（HRESULT 0x{hr:X8}）：{isoPath}");
        return stream;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateStreamOnFileEx(string fileName, uint grfMode,
        uint dwAttributes, bool fCreate, IntPtr reserved, out IStream? stream);

    /// <summary>把一段闭包放到专用 STA 线程跑完并回传异常（COM 需要消息泵/STA 语义）。</summary>
    private static void RunSta(Action body)
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
            finally { done.Set(); }
        })
        {
            IsBackground = true,
            Name = "simpleburn-imapi"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        done.Wait();
        thread.Join();
        if (failure is not null) throw failure;
    }
}
