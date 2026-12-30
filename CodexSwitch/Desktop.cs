using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace CodexSwitch;

internal static class DesktopInstall
{
    private const string Packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    internal static IEnumerable<string> Folders()
    {
        var folders = new List<string>();
        try
        {
            using var packages = Registry.CurrentUser.OpenSubKey(Packages);
            if (packages != null)
                foreach (var id in packages.GetSubKeyNames()
                    .Where(id => id.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) &&
                                 id.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(id => Version.TryParse(id.Split('_')[1], out var v) ? v : null))
                {
                    using var package = packages.OpenSubKey(id);
                    if (package?.GetValue("PackageRootFolder") is string root && Profiles.IsLocal(root))
                        folders.Add(Path.Combine(root, "app"));
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }

        foreach (var root in new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            folders.Add(Path.Combine(root, "Codex"));
            folders.Add(Path.Combine(root, "OpenAI", "Codex"));
        }
        return folders;
    }

    public static string? Locate(string? chosen = null)
    {
        if (chosen == null) return Folders().Select(EntryPoint).FirstOrDefault(path => path != null);
        return IsDesktop(chosen) ? chosen : null;
    }

    internal static string? EntryPoint(string folder)
    {
        // Newer OpenAI.Codex packages ship both a Codex.exe shim and a ChatGPT.exe GUI.
        var parent = Path.GetDirectoryName(folder);
        if (parent == null) return null;
        var manifest = Path.Combine(parent, "AppxManifest.xml");
        if (File.Exists(manifest))
        {
            try
            {
                var executable = XDocument.Load(manifest).Descendants()
                    .FirstOrDefault(x => x.Name.LocalName == "Application" && (string?)x.Attribute("Id") == "App")
                    ?.Attribute("Executable")?.Value;
                if (!string.IsNullOrEmpty(executable))
                {
                    var path = Path.GetFullPath(executable, parent);
                    if (Profiles.SamePath(Path.GetDirectoryName(path)!, folder) && IsDesktop(path)) return path;
                }
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return new[] { "ChatGPT.exe", "Codex.exe" }.Select(name => Path.Combine(folder, name)).FirstOrDefault(IsDesktop);
    }

    public static bool IsDesktop(string path)
    {
        if (!Profiles.IsLocal(path) || !File.Exists(path)) return false;
        var name = Path.GetFileName(path);
        var folder = Path.GetDirectoryName(path)!;
        if (!name.Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("Codex.exe", StringComparison.OrdinalIgnoreCase)) return false;
        return File.Exists(Path.Combine(folder, "resources", "app.asar")) ||
               File.Exists(Path.Combine(folder, "resources", "codex.exe"));
    }

    public static string? BundledCli(string desktop)
    {
        var exe = Path.Combine(Path.GetDirectoryName(desktop)!, "resources", "codex.exe");
        return CodexCli.IsCli(exe) ? exe : null;
    }

    public static ProcessStartInfo Prepare(string exe, Profiles profiles, Profile target)
    {
        if (!IsDesktop(exe)) throw new FileNotFoundException();
        if (!profiles.All.Contains(target)) throw new InvalidOperationException();
        if (target.Id == "default") Directory.CreateDirectory(target.Home);
        if (!Directory.Exists(target.Home)) throw new DirectoryNotFoundException();
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false
        };
        CodexCli.UseHome(start, target);
        start.Environment.Remove("ELECTRON_RUN_AS_NODE");
        if (target.Id != profiles.Native.Id)
        {
            // Keep the native desktop's UI state intact. Each additional account gets
            // its own desktop data directory as well as its own Codex home.
            var data = Path.Combine(profiles.Root, "desktop", target.Id);
            Directory.CreateDirectory(data);
            start.Environment["CODEX_ELECTRON_USER_DATA_PATH"] = data;
            start.ArgumentList.Add("--user-data-dir=" + data);
        }
        return start;
    }
}

internal sealed record DesktopId(int Pid, long StartedUtcTicks);
internal sealed record DesktopInstance(DesktopId Id, bool HasWindow);
internal sealed record DesktopSession(string ProfileId, string Home, DesktopId Process)
{
    public bool Matches(Profile profile, IReadOnlyList<DesktopInstance> running) =>
        profile.Id == ProfileId && Profiles.IsLocal(Home) && Profiles.SamePath(Home, profile.Home) &&
        running.Any(p => p.Id == Process);
}

internal interface IDesktop
{
    IReadOnlyList<DesktopInstance> Running();
    void RequestClose(DesktopId id);
    DesktopId Launch(ProcessStartInfo start);
}

internal sealed class WindowsDesktop : IDesktop
{
    private readonly string exe;
    private readonly int session;

    public WindowsDesktop(string executable)
    {
        if (!DesktopInstall.IsDesktop(executable)) throw new FileNotFoundException();
        exe = Path.GetFullPath(executable);
        using var self = Process.GetCurrentProcess();
        session = self.SessionId;
    }

    private DesktopId? Identify(Process p)
    {
        if (p.SessionId != session || p.MainModule?.FileName is not string path ||
            !string.Equals(Path.GetFileName(path), Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase) ||
            !Profiles.SamePath(Path.GetDirectoryName(path)!, Path.GetDirectoryName(exe)!)) return null;
        return new DesktopId(p.Id, p.StartTime.ToUniversalTime().Ticks);
    }

    public IReadOnlyList<DesktopInstance> Running()
    {
        var result = new List<DesktopInstance>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (p)
            {
                try
                {
                    if (Identify(p) is DesktopId id) result.Add(new(id, p.MainWindowHandle != IntPtr.Zero));
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { } // exited or inaccessible
            }
        }
        return result;
    }

    public void RequestClose(DesktopId id)
    {
        try
        {
            using var p = Process.GetProcessById(id.Pid);
            if (Identify(p) == id && p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { } // already exited
    }

    public DesktopId Launch(ProcessStartInfo start)
    {
        if (!string.Equals(start.FileName, exe, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
        using var launched = Process.Start(start) ?? throw new InvalidOperationException();
        return new DesktopId(launched.Id, launched.StartTime.ToUniversalTime().Ticks);
    }
}

internal sealed class DesktopTimeout : TimeoutException
{
    public DesktopTimeout(string message) : base(message) { }
}

internal static class DesktopSwitch
{
    // Only ask windows the user confirmed to close. Never kill a process tree, a
    // similarly named CLI, or a client that appears while waiting for shutdown.
    public static async Task<DesktopId> Restart(IDesktop desktop, ProcessStartInfo start,
        IReadOnlyList<DesktopInstance> confirmed, Action<string> status, CancellationToken stop,
        int timeoutMs = 30000)
    {
        stop.ThrowIfCancellationRequested();
        if (confirmed.Count != 0)
        {
            status("正在退出桌面版。如仍在托盘运行，请从托盘退出或在客户端按 Ctrl+Q。");
            foreach (var p in confirmed.Where(p => p.HasWindow)) desktop.RequestClose(p.Id);
            var timer = Stopwatch.StartNew();
            while (desktop.Running().Count != 0)
            {
                if (timer.ElapsedMilliseconds >= timeoutMs)
                    throw new DesktopTimeout("桌面版仍在运行，未启动新账号。请保存工作并从托盘完全退出后重试。");
                await Task.Delay(250, stop);
            }
        }
        stop.ThrowIfCancellationRequested();
        if (desktop.Running().Count != 0)
            throw new InvalidOperationException("桌面版在切换期间重新打开，请核对后重试。");
        status("正在启动桌面版，等待新窗口…");
        var id = desktop.Launch(start);
        var clock = Stopwatch.StartNew();
        // Windows may not be able to resolve MainModule during early startup.
        // Do not commit a launch based on a transient splash window.
        bool seenWindow = false;
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var instance = desktop.Running().FirstOrDefault(p => p.Id == id);
            if (instance?.HasWindow == true && seenWindow) return id;
            seenWindow = instance?.HasWindow == true;
            if (clock.ElapsedMilliseconds >= timeoutMs || (instance == null && clock.ElapsedMilliseconds >= 2500))
                throw new DesktopTimeout("启动后未能确认新客户端窗口。请检查桌面版和登录状态，不要重复启动。");
            await Task.Delay(250, stop);
        }
    }
}
