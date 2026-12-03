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
    {
        RunSta(() =>
        {
            dynamic recorder = CreateCom(ProgIdDiscRecorder);
            dynamic erase = CreateCom(ProgIdFormat2Erase);
            try
            {
                recorder.InitializeDiscRecorder(uniqueId);
                erase.Recorder = recorder;
                erase.FullErase = false;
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
            dynamic recorder = CreateCom(ProgIdDiscRecorder);
            dynamic data = CreateCom(ProgIdFormat2Data);
            dynamic fsi = CreateCom(ProgIdFileSystemImage);
            try
            {
                recorder.InitializeDiscRecorder(uniqueId);
                data.Recorder = recorder;
                data.ClientName = ClientName;
                data.ForceMediaToBeClosed = false;
                data.DisableConsumerFirmwareSync = true;
                if (speedKbps > 0) data.RequestedSpeed = speedKbps;

                fsi.FileSystemsToCreate = FsiIso9660 | FsiJoliet;
                if (append)
                {
                    log?.Invoke("导入已有会话（多区段追加）…");
                    object[] multisession = (object[])data.MultisessionInterfaces;
                    fsi.MultisessionInterfaces = multisession;
                    int imported = fsi.ImportFileSystem();
                    log?.Invoke($"已导入既有会话（文件系统类型 {imported}）");
                }
                else
                {
                    fsi.ChooseImageDefaultsForMediaType(physicalType);
                }
                // 卷标放在导入/选默认之后设置，保证每个会话都用用户输入的卷标。
                fsi.VolumeName = volumeLabel;

                fsi.Root.AddTree(stagingDir, false);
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
            }
            finally
            {
                Marshal.ReleaseComObject(fsi);
                Marshal.ReleaseComObject(data);
                Marshal.ReleaseComObject(recorder);
            }
        });
        ThrowIfCancelled(ct);
    }

    /// <summary>把现成的 ISO 镜像直接烧录（仅空白盘，等价 growisofs -Z dev=image）。</summary>
    public static void BurnImage(string uniqueId, string isoPath, int speedKbps,
        CancellationToken ct, Action<string>? log = null)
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
                data.DisableConsumerFirmwareSync = true;
                if (speedKbps > 0) data.RequestedSpeed = speedKbps;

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
