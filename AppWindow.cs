using System.Diagnostics;
using Microsoft.Win32;

namespace DiskBurst;

/// <summary>
/// Opens the UI in a standalone "app mode" window (no tabs or address bar) using Microsoft Edge, which ships with
/// Windows. Chrome is used if Edge is missing, and the default browser as a last resort.
/// The window gets its own browser profile. Edge hands the launch off to another process, so the window is
/// tracked through that profile's "lockfile", which the browser holds open while it runs.
/// </summary>
public sealed class AppWindow
{
    private readonly string _profile;
    private readonly DateTime _launched;

    private AppWindow(string profile) { _profile = profile; _launched = DateTime.Now.AddSeconds(-1); }

    /// <summary>Opens the window. Returns null when it fell back to a normal browser tab.</summary>
    public static AppWindow? Open(string url)
    {
        var browser = FindBrowser();
        if (browser == null)
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return null;
        }

        // Separate profile per elevation level: Chromium won't share one between admin and non-admin processes.
        var profile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DiskBurst", Environment.IsPrivilegedProcess ? "window-profile-admin" : "window-profile");

        var psi = new ProcessStartInfo(browser) { UseShellExecute = false };
        foreach (var a in new[]
        {
            $"--app={url}",
            $"--user-data-dir={profile}",
            "--window-size=1400,900",
            "--no-first-run",
            "--no-default-browser-check",
        }) psi.ArgumentList.Add(a);
        Process.Start(psi);
        return new AppWindow(profile);
    }

    /// <summary>Completes once the window has been opened and then closed again.</summary>
    public async Task WaitForCloseAsync(CancellationToken ct)
    {
        // wait (up to 30 s) for the browser to start and take the lock
        for (int i = 0; i < 60 && !IsRunning(); i++) await Task.Delay(500, ct);
        int notRunning = 0;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(1000, ct);
            notRunning = IsRunning() ? 0 : notRunning + 1;
            if (notRunning >= 2) return;
        }
    }

    private bool IsRunning()
    {
        var lockfile = Path.Combine(_profile, "lockfile");
        if (!File.Exists(lockfile)) return false;
        try
        {
            using var _ = new FileStream(lockfile, FileMode.Open, FileAccess.Read, FileShare.None);
            return false; // we could open it exclusively, so nobody holds it
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>Closes the window (used when the server shuts down, e.g. after "Restart as administrator").</summary>
    public void Close()
    {
        foreach (var name in new[] { "msedge", "chrome" })
        foreach (var p in Process.GetProcessesByName(name))
        {
            try
            {
                if (p.MainWindowTitle == "DiskBurst" && p.StartTime >= _launched) p.CloseMainWindow();
            }
            catch { /* access denied / exited */ }
            finally { p.Dispose(); }
        }
    }

    private static string? FindBrowser()
    {
        foreach (var exe in new[] { "msedge.exe", "chrome.exe" })
        {
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                using var key = hive.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
                if (key?.GetValue(null) is string path && File.Exists(path)) return path;
            }
        }
        var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe");
        return File.Exists(edge) ? edge : null;
    }
}
