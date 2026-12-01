using System;
using System.Runtime.InteropServices;

namespace SimpleBurn.Native;

public static class PlatformHelper
{
    public static bool IsMacOS => OperatingSystem.IsMacOS();
    public static bool IsLinux => OperatingSystem.IsLinux();
    public static bool IsWindows => OperatingSystem.IsWindows();

    public static string CurrentName =>
        IsMacOS ? "macOS" : IsLinux ? "Linux" : IsWindows ? "Windows" : "Unknown";

    // geteuid()/getuid()：判断真实与有效 UID，麒麟上 pkexec 提权后 euid=0。
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetRealUserId();

    public static bool IsElevated
    {
        get
        {
            try
            {
                if (IsWindows)
                {
#pragma warning disable CA1416
                    using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                    var principal = new System.Security.Principal.WindowsPrincipal(identity);
                    return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
#pragma warning restore CA1416
                }
                return GetEffectiveUserId() == 0;
            }
            catch { return false; }
        }
    }

    /// <summary>真实用户是否为 root（区分 sudo 提权与本来就以 root 登录）。</summary>
    public static bool IsRealRoot
    {
        get
        {
            if (IsWindows) return IsElevated;
            try { return GetRealUserId() == 0; }
            catch { return false; }
        }
    }

    /// <summary>真实 UID。提权前读取并传给 root 实例，用于 launchctl asuser 唤起用户态 GUI。</summary>
    public static uint RealUid
    {
        get
        {
            try { return GetRealUserId(); }
            catch { return 0; }
        }
    }
}
