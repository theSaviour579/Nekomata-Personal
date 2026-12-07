using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;
using Nekomata.Core.Guardian.Desktop;

namespace Nekomata.UI.Services;

/// <summary>
/// Guardian Desktop Control: the only things Guardian does to the PC itself. Each is a fixed, non-destructive operation
/// through normal Windows means: start an installed app from its Start menu shortcut, bring a window forward, size two
/// windows side by side, change the system volume, list and open recently used documents (Windows' own Recent list),
/// and show a file in Explorer. No shell commands, no scripts, nothing closed, deleted or changed.
/// </summary>
public static class DesktopControl
{
    public sealed record AppWindow(IntPtr Handle, string Title, string Process);
    public sealed record RecentItem(string Name, string ShortcutPath, DateTime Used);

    // ---- Apps ---------------------------------------------------------------------------------------------------

    private static readonly string[] StartMenus =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
    ];

    /// <summary>Installed apps by their Start menu name, mapped to the shortcut.</summary>
    public static IReadOnlyDictionary<string, string> InstalledApps()
    {
        var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in StartMenus.Where(Directory.Exists))
            foreach (var lnk in SafeFiles(root, "*.lnk"))
                apps.TryAdd(Path.GetFileNameWithoutExtension(lnk), lnk);
        // Built into Windows, with no Start menu shortcut of their own.
        apps.TryAdd("File Explorer", "explorer.exe");
        apps.TryAdd("Notepad", "notepad.exe");
        apps.TryAdd("Calculator", "calc.exe");
        apps.TryAdd("Settings", "ms-settings:");
        return apps;
    }

    /// <returns>The app's name as installed, or null when nothing matches.</returns>
    public static string? Launch(string spoken)
    {
        var apps = InstalledApps();
        var name = AppMatcher.Best(spoken, apps.Keys);
        if (name is null) return null;
        Process.Start(new ProcessStartInfo(apps[name]) { UseShellExecute = true });
        return name;
    }

    // ---- Windows ------------------------------------------------------------------------------------------------

    public static IReadOnlyList<AppWindow> Windows()
    {
        var list = new List<AppWindow>();
        var own = Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
            var length = GetWindowTextLength(hwnd);
            if (length == 0) return true;
            var text = new StringBuilder(length + 1);
            GetWindowText(hwnd, text, text.Capacity);
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == own) return true;
            string process;
            try { process = Process.GetProcessById((int)pid).ProcessName; } catch { return true; }
            if (process is "TextInputHost" or "ShellExperienceHost" or "SearchHost" or "StartMenuExperienceHost") return true;
            list.Add(new AppWindow(hwnd, text.ToString(), process));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>The open window for a spoken app name: by process name, then by title.</summary>
    public static AppWindow? FindWindow(string spoken)
    {
        var windows = Windows();
        var byProcess = AppMatcher.Best(spoken, windows.Select(w => w.Process).Distinct());
        if (byProcess is not null) return windows.First(w => w.Process == byProcess);
        var byTitle = AppMatcher.Best(spoken, windows.Select(w => w.Title));
        if (byTitle is not null) return windows.First(w => w.Title == byTitle);
        // "Outlook" matches "Inbox - the user Myers - Outlook": the app name usually ends the title.
        var wanted = AppMatcher.Normalise(spoken);
        return windows.FirstOrDefault(w => AppMatcher.Normalise(w.Title).EndsWith(" " + wanted, StringComparison.Ordinal));
    }

    public static void BringToFront(AppWindow window)
    {
        if (IsIconic(window.Handle)) ShowWindow(window.Handle, SW_RESTORE);
        // Windows only lets the foreground app hand focus on; Nekomata is the foreground app when the user asks.
        if (!SetForegroundWindow(window.Handle)) SwitchToThisWindow(window.Handle, true);
    }

    /// <summary>Restores the window and fills the left or right half of the screen it's on.</summary>
    public static void Snap(AppWindow window, bool left)
    {
        ShowWindow(window.Handle, SW_RESTORE);
        var monitor = MonitorFromWindow(window.Handle, MONITOR_DEFAULTTONEAREST);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var work = info.Work;
        var half = (work.Right - work.Left) / 2;
        SetWindowPos(window.Handle, IntPtr.Zero, left ? work.Left : work.Left + half, work.Top, half, work.Bottom - work.Top, SWP_NOZORDER | SWP_SHOWWINDOW);
    }

    // ---- Volume -------------------------------------------------------------------------------------------------

    /// <returns>The volume afterwards (0-100), and whether it's muted.</returns>
    public static (int Percent, bool Muted) Volume(string change)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var endpoint = device.AudioEndpointVolume;
        switch (change)
        {
            case "mute": endpoint.Mute = true; break;
            case "unmute": endpoint.Mute = false; break;
            default:
                var current = (int)Math.Round(endpoint.MasterVolumeLevelScalar * 100);
                var target = change.StartsWith('+') || change.StartsWith('-') ? current + int.Parse(change) : int.Parse(change);
                endpoint.MasterVolumeLevelScalar = Math.Clamp(target, 0, 100) / 100f;
                if (endpoint.Mute && target > 0) endpoint.Mute = false;
                break;
        }
        return ((int)Math.Round(endpoint.MasterVolumeLevelScalar * 100), endpoint.Mute);
    }

    // ---- Recent documents ---------------------------------------------------------------------------------------

    private static readonly HashSet<string> DocumentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "docx", "doc", "xlsx", "xls", "xlsm", "csv", "pptx", "ppt", "pdf", "txt", "md", "rtf", "vsdx", "msg", "eml", "sql", "json", "xml",
        "ps1", "cs", "sln", "png", "jpg", "jpeg", "zip", "one"
    };

    /// <summary>Windows' own Recent list (what Explorer's Quick access shows), newest first.</summary>
    public static IReadOnlyList<RecentItem> RecentDocuments()
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
        if (!Directory.Exists(folder)) return [];
        return SafeFiles(folder, "*.lnk", recursive: false)
            .Select(p => (Path: p, Name: Path.GetFileNameWithoutExtension(p)))
            .Where(x => Path.GetExtension(x.Name).TrimStart('.') is { Length: > 0 } ext && DocumentTypes.Contains(ext))
            .Select(x => new RecentItem(x.Name, x.Path, File.GetLastWriteTime(x.Path)))
            .OrderByDescending(x => x.Used)
            .ToList();
    }

    public static void OpenRecent(RecentItem item) => Process.Start(new ProcessStartInfo(item.ShortcutPath) { UseShellExecute = true });

    /// <summary>The file a Recent shortcut points to (via the Windows shell), or null.</summary>
    public static string? TargetOf(RecentItem item)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) return null;
            dynamic shell = Activator.CreateInstance(type)!;
            var shortcut = shell.CreateShortcut(item.ShortcutPath);
            string target = shortcut.TargetPath;
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch { return null; }
    }

    /// <summary>Opens Explorer with the file selected.</summary>
    public static bool ShowInExplorer(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        return true;
    }

    private static IEnumerable<string> SafeFiles(string root, string pattern, bool recursive = true)
    {
        try { return Directory.EnumerateFiles(root, pattern, new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true }).ToList(); }
        catch { return []; }
    }

    // ---- Win32 --------------------------------------------------------------------------------------------------

    private const int SW_RESTORE = 9, GW_OWNER = 4;
    private const uint MONITOR_DEFAULTTONEAREST = 2, SWP_NOZORDER = 0x0004, SWP_SHOWWINDOW = 0x0040;
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr hwnd, bool altTab);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
