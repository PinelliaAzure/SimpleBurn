using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SimpleBurn.Infrastructure;

namespace SimpleBurn.Native;

/// <summary>
/// 进程内直接调用 AppKit 的 NSOpenPanel（多选文件+文件夹）。
/// Avalonia 12 在 macOS 上的托管文件对话框会渲染成空白窗口，因此绕过它，
/// 原生面板由本进程弹出，会正常置顶在应用窗口上方。
/// </summary>
internal static class MacOpenPanel
{
    private const string Objc = "/usr/lib/libobjc.A.dylib";

    [DllImport(Objc)] private static extern IntPtr objc_getClass(string name);
    [DllImport(Objc)] private static extern IntPtr sel_registerName(string name);

    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr M0(IntPtr r, IntPtr s);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr M1(IntPtr r, IntPtr s, IntPtr a);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr M1I(IntPtr r, IntPtr s, nint a);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr M1B(IntPtr r, IntPtr s, byte a);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint MN(IntPtr r, IntPtr s);
    [DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern nint MNI(IntPtr r, IntPtr s, nint a);

    private static IntPtr Cls(string name) => objc_getClass(name);
    private static IntPtr Sel(string name) => sel_registerName(name);

    private static IntPtr Str(string text)
    {
        IntPtr utf8 = Marshal.StringToHGlobalAnsi(text);
        try
        {
            return M1(Cls("NSString"), Sel("stringWithUTF8String:"), utf8);
        }
        finally
        {
            Marshal.FreeHGlobal(utf8);
        }
    }

    /// <summary>弹出系统「选择文件夹」面板，返回选中目录的绝对路径（取消时为空列表）。</summary>
    public static List<string> PickFolder(string title, string prompt)
    {
        var result = new List<string>();
        try
        {
            IntPtr panel = M0(Cls("NSOpenPanel"), Sel("openPanel"));
            M1B(panel, Sel("setCanChooseFiles:"), 0);
            M1B(panel, Sel("setCanChooseDirectories:"), 1);
            M1B(panel, Sel("setAllowsMultipleSelection:"), 0);
            M1B(panel, Sel("setCanCreateDirectories:"), 1);
            M1(panel, Sel("setTitle:"), Str(title));
            M1(panel, Sel("setPrompt:"), Str(prompt));

            M1B(M0(Cls("NSApplication"), Sel("sharedApplication")), Sel("activateIgnoringOtherApps:"), 1);

            if (MN(panel, Sel("runModal")) != 1) return result;
            IntPtr url = M1I(M0(panel, Sel("URLs")), Sel("objectAtIndex:"), 0);
            string? path = Marshal.PtrToStringUTF8(M0(M0(url, Sel("path")), Sel("UTF8String")));
            if (!string.IsNullOrEmpty(path)) result.Add(path);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"原生文件夹面板失败：{ex.Message}");
        }
        return result;
    }

    /// <summary>弹出系统选择面板，返回选中的绝对路径（用户取消时为空列表）。必须在主线程调用。</summary>
    public static List<string> Pick(string title, string prompt)
    {
        var result = new List<string>();
        try
        {
            IntPtr panel = M0(Cls("NSOpenPanel"), Sel("openPanel"));
            M1B(panel, Sel("setCanChooseFiles:"), 1);
            M1B(panel, Sel("setCanChooseDirectories:"), 1);
            M1B(panel, Sel("setAllowsMultipleSelection:"), 1);
            M1(panel, Sel("setTitle:"), Str(title));
            M1(panel, Sel("setPrompt:"), Str(prompt));

            M1B(M0(Cls("NSApplication"), Sel("sharedApplication")), Sel("activateIgnoringOtherApps:"), 1);

            if (MN(panel, Sel("runModal")) != 1)
                return result;

            IntPtr urls = M0(panel, Sel("URLs"));
            nint count = MN(urls, Sel("count"));
            for (nint i = 0; i < count; i++)
            {
                IntPtr url = M1I(urls, Sel("objectAtIndex:"), i);
                string? path = Marshal.PtrToStringUTF8(M0(M0(url, Sel("path")), Sel("UTF8String")));
                if (!string.IsNullOrEmpty(path))
                    result.Add(path);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"原生文件面板失败：{ex.Message}");
        }
        return result;
    }
}
