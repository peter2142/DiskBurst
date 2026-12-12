using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DiskBurst;

/// <summary>
/// Self-installer. DiskBurst ships as one self-contained exe; renamed to DiskBurst-Setup.exe (or run with --install)
/// it installs itself per-user, without admin rights:
///   - copies itself to %LOCALAPPDATA%\Programs\DiskBurst\DiskBurst.exe
///   - Start menu shortcut
///   - "Analyze with DiskBurst" on folders, folder backgrounds and drives (HKCU\Software\Classes)
///   - an entry in Settings > Apps so it can be uninstalled normally
/// </summary>
public static class Installer
{
    public const string AppName = "DiskBurst";
    private const string MenuText = "Analyze with DiskBurst";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DiskBurst";

    // Folder right-click, right-click on empty space inside a folder, and drive right-click.
    private static readonly (string key, string arg)[] MenuTargets =
    {
        (@"Software\Classes\Directory\shell\DiskBurst", "%1"),
        (@"Software\Classes\Directory\Background\shell\DiskBurst", "%V"),
        (@"Software\Classes\Drive\shell\DiskBurst", "%1"),
    };

    public static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);

    private static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");

    public static bool IsSetupExe =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "").StartsWith("DiskBurst-Setup", StringComparison.OrdinalIgnoreCase);

    public static void Install(bool quiet)
    {
        var src = Environment.ProcessPath!;
        var dst = Path.Combine(InstallDir, AppName + ".exe");
        try
        {
            Directory.CreateDirectory(InstallDir);
            if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                File.Copy(src, dst, overwrite: true);
        }
        catch (IOException)
        {
            Message("DiskBurst is running. Close it and run setup again.", error: true);
            return;
        }

        CreateShortcut(dst);
        RegisterMenu(dst);

        using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayIcon", dst + ",0");
            k.SetValue("DisplayVersion", typeof(Installer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0");
            k.SetValue("Publisher", AppName);
            k.SetValue("InstallLocation", InstallDir);
            k.SetValue("UninstallString", $"\"{dst}\" --uninstall");
            k.SetValue("QuietUninstallString", $"\"{dst}\" --uninstall --quiet");
            k.SetValue("EstimatedSize", (int)(new FileInfo(dst).Length / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        if (quiet) return;
        if (Message("DiskBurst is installed.\n\n" +
                    "Find it in the Start menu, or right-click a folder or drive and choose \"Analyze with DiskBurst\" " +
                    "(on Windows 11 it's under \"Show more options\").\n\nStart DiskBurst now?", ask: true))
            Process.Start(new ProcessStartInfo(dst) { UseShellExecute = true, WorkingDirectory = InstallDir });
    }

    public static void Uninstall(bool quiet)
    {
        if (!quiet && !Message("Remove DiskBurst from this computer?", ask: true)) return;

        UnregisterMenu();
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        try { File.Delete(ShortcutPath); } catch { }

        // The browser profile used by the app window.
        try { Directory.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName), true); } catch { }

        // We can't delete our own exe while running: let a hidden cmd do it once we've exited.
        var dir = InstallDir;
        if (Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{dir}\"")
            { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
        }
        if (!quiet) Message("DiskBurst has been removed.");
    }

    public static void RegisterMenu(string exe)
    {
        foreach (var (key, arg) in MenuTargets)
        {
            using var k = Registry.CurrentUser.CreateSubKey(key);
            k.SetValue("", MenuText);
            k.SetValue("Icon", $"\"{exe}\",0");
            using var cmd = k.CreateSubKey("command");
            cmd.SetValue("", $"\"{exe}\" \"{arg}\"");
        }
        NotifyShell();
    }

    public static void UnregisterMenu()
    {
        foreach (var (key, _) in MenuTargets)
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        NotifyShell();
    }

    /// <summary>
    /// Folder paths from the context menu can arrive mangled: a drive root comes in as "C:\" + quote, which the
    /// command line parser turns into C:" . Clean that up.
    /// </summary>
    public static string? CleanPathArg(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return null;
        p = p.Trim().Trim('"');
        if (p.Length == 2 && p[1] == ':') p += "\\";
        return p;
    }

    private static void CreateShortcut(string exe)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic lnk = shell.CreateShortcut(ShortcutPath);
            lnk.TargetPath = exe;
            lnk.WorkingDirectory = Path.GetDirectoryName(exe);
            lnk.Description = "Disk space visualizer";
            lnk.IconLocation = exe + ",0";
            lnk.Save();
            Marshal.FinalReleaseComObject(lnk);
            Marshal.FinalReleaseComObject(shell);
        }
        catch { /* shortcut is a convenience; the context menu still works */ }
    }

    [DllImport("shell32.dll")] private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
    private static void NotifyShell() => SHChangeNotify(0x08000000 /*SHCNE_ASSOCCHANGED*/, 0, IntPtr.Zero, IntPtr.Zero);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);

    public static bool Message(string text, bool ask = false, bool error = false)
    {
        uint type = (ask ? 0x4u /*YESNO*/ : 0u) | (error ? 0x10u /*ICONERROR*/ : 0x40u /*ICONINFO*/);
        return MessageBoxW(IntPtr.Zero, text, AppName, type) == 6 /*IDYES*/ || !ask;
    }

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);

    /// <summary>The app is built as a windowed exe (no console). For CLI modes, write to the terminal that launched us.</summary>
    public static void AttachParentConsole()
    {
        if (AttachConsole(-1))
        {
            var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
            Console.SetOut(stdout);
            Console.WriteLine();
        }
    }
}
