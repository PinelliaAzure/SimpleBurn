using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace SimpleBurn.Installer;

[SupportedOSPlatform("windows")]
internal static class Program
{
    private const string AppName = "简单刻录";
    private const string Version = "1.0.1";
    private const string ExeName = "SimpleBurn.exe";
    private const string UninstallKey = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\SimpleBurn";
    private const uint MbYesNo = 0x4;
    private const uint MbIconQuestion = 0x20;
    private const uint MbIconError = 0x10;
    private const int IdYes = 6;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private const uint BffmInitialized = 1;
    private const uint BffmSetSelectionW = 0x400 + 103;
    private const uint BifReturnOnlyFsDirs = 0x0001;
    private const uint BifNewDialogStyle = 0x0040;
    private const uint BifEditBox = 0x0010;

    private delegate int BrowseCallbackProc(IntPtr hwnd, uint msg, IntPtr lParam, IntPtr lpData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BrowseInfo
    {
        public IntPtr hwndOwner;
        public IntPtr pidlRoot;
        public IntPtr pszDisplayName;
        public string lpszTitle;
        public uint ulFlags;
        public BrowseCallbackProc lpfn;
        public IntPtr lParam;
        public int iImage;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHBrowseForFolderW(ref BrowseInfo lpbi);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, StringBuilder pszPath);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [STAThread]
    private static int Main()
    {
        string logPath = Path.Combine(Path.GetTempPath(), "SimpleBurnSetup.log");
        void Log(string message)
        {
            try
            {
                File.AppendAllText(logPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
            catch { /* 日志失败不能影响安装 */ }
        }

        Log($"start version={Version}");
        string programFiles = Environment.GetEnvironmentVariable("ProgramW6432") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(programFiles))
            programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrWhiteSpace(programFiles))
            programFiles = @"C:\Program Files";
        Log($"programFiles={programFiles}");

        if (Process.GetProcessesByName("SimpleBurn").Length > 0)
        {
            Log("SimpleBurn is running, abort");
            _ = MessageBoxW(IntPtr.Zero, "简单刻录正在运行，请先退出应用再安装。", $"{AppName} 安装程序", MbIconError);
            return 1;
        }

        string? selected = null;
        try
        {
            Log("open folder picker");
            selected = BrowseForFolder(programFiles,
                "选择简单刻录安装位置（将在其中创建 SimpleBurn 文件夹）");
            Log($"folder picker result={selected ?? "<null>"}");
        }
        catch (Exception ex)
        {
            Log($"folder picker failed: {ex}");
        }

        if (selected is null)
        {
            string fallback = Path.Combine(programFiles, "SimpleBurn");
            int useDefault = MessageBoxW(IntPtr.Zero,
                $"没有选择安装文件夹。\n\n是否使用默认路径？\n{fallback}",
                $"{AppName} 安装程序", MbYesNo | MbIconQuestion);
            if (useDefault != IdYes)
            {
                Log("user cancelled at fallback");
                return 0;
            }
            selected = programFiles;
        }

        string trimmed = selected.TrimEnd('\\');
        string installDir = string.Equals(Path.GetFileName(trimmed), "SimpleBurn", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : Path.Combine(trimmed, "SimpleBurn");
        string exePath = Path.Combine(installDir, ExeName);
        string uninstallPath = Path.Combine(installDir, "Uninstall.ps1");
        Log($"installDir={installDir}");

        int answer = MessageBoxW(IntPtr.Zero,
            $"将安装 {AppName} {Version} 到：\n{installDir}\n\n继续安装吗？",
            $"{AppName} 安装程序", MbYesNo | MbIconQuestion);
        if (answer != IdYes)
        {
            Log("user cancelled at confirm");
            return 0;
        }

        try
        {
            Directory.CreateDirectory(installDir);
            Log("extract payload");
            ExtractPayload(exePath);
            Log("write uninstall script");
            WriteUninstallScript(uninstallPath);
            Log("create shortcuts");
            CreateShortcuts(installDir, exePath, uninstallPath);
            Log("write uninstall registry");
            WriteUninstallRegistry(installDir, exePath, uninstallPath);
            Log("install complete");

            int run = MessageBoxW(IntPtr.Zero,
                $"{AppName} {Version} 安装完成。\n\n是否立即启动？",
                $"{AppName} 安装程序", MbYesNo | MbIconQuestion);
            if (run == IdYes)
                Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
            return 0;
        }
        catch (Exception ex)
        {
            Log($"install failed: {ex}");
            _ = MessageBoxW(IntPtr.Zero,
                $"安装失败：\n{ex.Message}\n\n日志：{logPath}",
                $"{AppName} 安装程序", MbIconError);
            return 1;
        }
    }

    private static string? BrowseForFolder(string initialPath, string title)
    {
        IntPtr display = Marshal.AllocHGlobal(260 * 2);
        try
        {
            var info = new BrowseInfo
            {
                hwndOwner = IntPtr.Zero,
                pidlRoot = IntPtr.Zero,
                pszDisplayName = display,
                lpszTitle = title,
                ulFlags = BifReturnOnlyFsDirs | BifNewDialogStyle | BifEditBox,
                lpfn = (hwnd, msg, _, _) =>
                {
                    if (msg == BffmInitialized)
                        SendMessageW(hwnd, BffmSetSelectionW, (IntPtr)1, initialPath);
                    return 0;
                },
                lParam = IntPtr.Zero,
                iImage = 0,
            };

            IntPtr pidl = SHBrowseForFolderW(ref info);
            if (pidl == IntPtr.Zero) return null;
            try
            {
                var path = new StringBuilder(260);
                return SHGetPathFromIDListW(pidl, path) ? path.ToString() : null;
            }
            finally
            {
                CoTaskMemFree(pidl);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(display);
        }
    }

    private static void ExtractPayload(string exePath)
    {
        using Stream? payload = Assembly.GetExecutingAssembly().GetManifestResourceStream(ExeName);
        if (payload is null)
            throw new InvalidOperationException("安装包缺少应用载荷，请重新下载。");

        string temp = exePath + ".new";
        using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            payload.CopyTo(output);
        if (File.Exists(exePath)) File.Delete(exePath);
        File.Move(temp, exePath);
    }

    private static void WriteUninstallScript(string path)
    {
        const string script = """
$ErrorActionPreference = 'SilentlyContinue'
$dir = $PSScriptRoot
Get-Process -Name 'SimpleBurn' | Stop-Process -Force
Remove-Item -LiteralPath "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\简单刻录" -Recurse -Force
Remove-Item -LiteralPath "$env:PUBLIC\Desktop\简单刻录.lnk" -Force
Remove-Item -LiteralPath 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SimpleBurn' -Recurse -Force
Start-Process -FilePath 'cmd.exe' -ArgumentList '/c', ('timeout /t 2 /nobreak >nul & rmdir /s /q "' + $dir + '"') -WindowStyle Hidden
""";
        File.WriteAllText(path, script.Replace("\n", "\r\n"), new UTF8Encoding(true));
    }

    private static void CreateShortcuts(string installDir, string exePath, string uninstallPath)
    {
        string startMenu = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            "Programs", "简单刻录");
        Directory.CreateDirectory(startMenu);

        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        CreateShortcut(Path.Combine(startMenu, "简单刻录.lnk"), exePath, installDir, icon: exePath);
        CreateShortcut(Path.Combine(desktop, "简单刻录.lnk"), exePath, installDir, icon: exePath);
        CreateShortcut(Path.Combine(startMenu, "卸载简单刻录.lnk"), "powershell.exe", installDir,
            arguments: $"-NoProfile -ExecutionPolicy Bypass -File \"{uninstallPath}\"", icon: exePath);
    }

    private static void CreateShortcut(string shortcutPath, string target, string workingDir,
        string? arguments = null, string? icon = null)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
            throw new InvalidOperationException("WScript.Shell 不可用，无法创建快捷方式。");

        dynamic shell = Activator.CreateInstance(shellType)
            ?? throw new InvalidOperationException("无法创建 WScript.Shell。");
        dynamic link = shell.CreateShortcut(shortcutPath);
        try
        {
            link.TargetPath = target;
            link.WorkingDirectory = workingDir;
            link.Description = AppName;
            if (!string.IsNullOrEmpty(arguments)) link.Arguments = arguments;
            if (!string.IsNullOrEmpty(icon)) link.IconLocation = icon + ",0";
            link.Save();
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void WriteUninstallRegistry(string installDir, string exePath, string uninstallPath)
    {
        RegAdd("DisplayName", "REG_SZ", AppName);
        RegAdd("DisplayVersion", "REG_SZ", Version);
        RegAdd("Publisher", "REG_SZ", "PinelliaAzure");
        RegAdd("InstallLocation", "REG_SZ", installDir);
        RegAdd("DisplayIcon", "REG_SZ", exePath + ",0");
        RegAdd("UninstallString", "REG_SZ",
            $"powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"{uninstallPath}\"");
        RegAdd("URLInfoAbout", "REG_SZ", "https://github.com/PinelliaAzure/SimpleBurn");
        RegAdd("NoModify", "REG_DWORD", "1");
        RegAdd("NoRepair", "REG_DWORD", "1");
        long sizeKb = Math.Max(1, new FileInfo(exePath).Length / 1024);
        RegAdd("EstimatedSize", "REG_DWORD", sizeKb.ToString());
    }

    private static void RegAdd(string name, string type, string value)
    {
        var psi = new ProcessStartInfo("reg.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("add");
        psi.ArgumentList.Add(UninstallKey);
        psi.ArgumentList.Add("/v");
        psi.ArgumentList.Add(name);
        psi.ArgumentList.Add("/t");
        psi.ArgumentList.Add(type);
        psi.ArgumentList.Add("/d");
        psi.ArgumentList.Add(value);
        psi.ArgumentList.Add("/f");

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 reg.exe。");
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"写入卸载信息失败：{name}（reg.exe 退出码 {p.ExitCode}）。");
    }
}
