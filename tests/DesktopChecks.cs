using CodexSwitch;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

internal static partial class Program
{
    private sealed class FakeDesktop : IDesktop
    {
        public readonly DesktopId Initial = new(500, 10);
        public bool RefuseClose, RefuseWindow;
        public int Starts, Closes;
        private bool closed;
        private DesktopId? launched;

        public IReadOnlyList<DesktopInstance> Running()
        {
            if (launched != null) return new DesktopInstance[] { new(launched, !RefuseWindow) };
            if (closed) return Array.Empty<DesktopInstance>();
            return new DesktopInstance[] { new(Initial, true), new(new(501, 12), false) };
        }

        public void RequestClose(DesktopId id)
        {
            Check(id == Initial, "only close confirmed window");
            Closes++;
            closed = !RefuseClose;
        }

        public DesktopId Launch(ProcessStartInfo start)
        {
            Check(closed, "no overlapping desktop clients");
            Starts++;
            return launched = new(600, 200);
        }
    }

    private static async Task CheckDesktop(Profiles store)
    {
        var package = Path.Combine(store.Root, "安装包 & desktop");
        var folder = Path.Combine(package, "app");
        Directory.CreateDirectory(Path.Combine(folder, "resources"));
        var exe = Path.Combine(folder, "ChatGPT.exe");
        var old = Path.Combine(folder, "Codex.exe");
        var cli = Path.Combine(folder, "resources", "codex.exe");
        foreach (var file in new[] { old, cli }) File.WriteAllText(file, "");
        Check(DesktopInstall.EntryPoint(folder) == old && !CodexCli.IsCli(old), "legacy desktop, not CLI");
        File.WriteAllText(exe, "");
        File.WriteAllText(Path.Combine(package, "AppxManifest.xml"),
            "<Package xmlns='urn:example'><Applications><Application Id='App' Executable='app/ChatGPT.exe'/></Applications></Package>");
        Check(DesktopInstall.EntryPoint(folder) == exe && DesktopInstall.Locate(exe) == exe, "packaged app entry");
        Check(DesktopInstall.Locate(cli) == null && DesktopInstall.BundledCli(exe) == cli, "no CLI as desktop");
        store.Desktop = exe;
        var native = DesktopInstall.Prepare(exe, store, store.Native);
        var before = Environment.GetEnvironmentVariable("CODEX_HOME");
        var work = DesktopInstall.Prepare(exe, store, store.All[1]);
        Check(work.FileName == exe && !work.UseShellExecute && work.WorkingDirectory == folder, "native desktop entry point");
        Check(native.Environment["CODEX_HOME"] == store.Native.Home && native.ArgumentList.Count == 0 &&
            !native.Environment.ContainsKey("CODEX_ELECTRON_USER_DATA_PATH"), "normal UI state retained for native");
        Check(work.Environment["CODEX_HOME"] == store.All[1].Home && work.ArgumentList.Single() ==
            "--user-data-dir=" + work.Environment["CODEX_ELECTRON_USER_DATA_PATH"], "separate GUI and account directory");
        Check(Environment.GetEnvironmentVariable("CODEX_HOME") == before && !work.Environment.ContainsKey("CODEX_ACCESS_TOKEN") &&
            !work.Environment.ContainsKey("OPENAI_API_KEY"), "no shell login, no global changes");
        Reject<InvalidOperationException>(() => DesktopInstall.Prepare(exe, store, store.All[1] with { Home = folder }),
            "arbitrary unregistered directory");
        Reject<FileNotFoundException>(() => DesktopInstall.Prepare(cli, store, store.Native), "CLI launch refused");

        var fake = new FakeDesktop();
        var result = await DesktopSwitch.Restart(fake, work, fake.Running(), _ => { }, CancellationToken.None);
        Check(result == fake.Running().Single().Id && fake.Closes == 1 && fake.Starts == 1, "restart GUI and wait for window");
        var session = new DesktopSession(store.All[1].Id, store.All[1].Home, result);
        Check(session.Matches(store.All[1], fake.Running()) && !session.Matches(store.Native, fake.Running()),
            "identify running account by process and home");
        Check(!session.Matches(store.All[1], new DesktopInstance[] { new(result with { StartedUtcTicks = 222 }, true) }),
            "reject reused process id");
        var tray = new FakeDesktop { RefuseClose = true };
        Reject<TimeoutException>(() => DesktopSwitch.Restart(tray, work, tray.Running(), _ => { }, CancellationToken.None, 0)
            .GetAwaiter().GetResult(), "tray timeout");
        Check(tray.Starts == 0, "do not launch over existing instance");
        var invisible = new FakeDesktop { RefuseWindow = true };
        Reject<TimeoutException>(() => DesktopSwitch.Restart(invisible, work, invisible.Running(), _ => { }, CancellationToken.None, 0)
            .GetAwaiter().GetResult(), "no GUI window");
        var changed = new FakeDesktop();
        Reject<InvalidOperationException>(() => DesktopSwitch.Restart(changed, work, Array.Empty<DesktopInstance>(),
            _ => { }, CancellationToken.None).GetAwaiter().GetResult(), "another client opened after confirmation");
        Reject<OperationCanceledException>(() => DesktopSwitch.Restart(changed, work, changed.Running(),
            _ => { }, new CancellationToken(true)).GetAwaiter().GetResult(), "cancel before close");
        Check(changed.Closes == 0 && changed.Starts == 0, "cancelled, no process changes");
        Console.WriteLine("PASS: desktop discovery, separate environments, close / start ordering, tray and cancellation");
    }

    // The only programs started here are copies of this test executable in the
    // current test's private directory. Discovery of the real install is read-only.
    private static async Task CheckDesktopProcesses(Profiles store)
    {
        if (DesktopInstall.Locate() is string install)
        {
            var observed = new WindowsDesktop(install).Running();
            Check(!CodexCli.IsCli(install), "local GUI is not the CLI");
            Console.WriteLine($"INFO: local GUI {Path.GetFileName(install)}, {observed.Count(p => p.HasWindow)} window process(es), read only");
        }

        var dir = Directory.CreateDirectory(Path.Combine(store.Root, "test desktop")).FullName;
        Directory.CreateDirectory(Path.Combine(dir, "resources"));
        File.WriteAllText(Path.Combine(dir, "resources", "app.asar"), "");
        var exe = Path.Combine(dir, "Codex.exe");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Checks.exe"), exe);
        foreach (var file in new[] { "Checks.dll", "Checks.deps.json", "Checks.runtimeconfig.json", "CodexSwitch.dll" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(dir, file));
        var host = new WindowsDesktop(exe);
        Check(host.Running().Count == 0, "ignore identical process names from other directories");
        try
        {
            DesktopId? previous = null;
            foreach (var target in store.All.Where(p => p.ImportStamp != null).Take(2))
            {
                var start = DesktopInstall.Prepare(exe, store, target);
                start.ArgumentList.Add("--test-window");
                var id = await DesktopSwitch.Restart(host, start, host.Running(), _ => { }, CancellationToken.None, 7000);
                var evidence = File.ReadAllLines(Path.Combine(target.Home, "window.txt"));
                Check(previous != id && host.Running().Single().Id == id, "real Windows desktop window restart");
                Check(evidence[0] == target.Home && evidence[1] == (start.Environment.TryGetValue(
                    "CODEX_ELECTRON_USER_DATA_PATH", out var path) ? path : "<native>"), "child received correct GUI environment");
                Check(evidence[2] == "True", "test window sees login in the selected imported home");
                previous = id;
            }
            Check(previous != null, "test used the imported homes");
        }
        finally
        {
            foreach (var window in host.Running()) host.RequestClose(window.Id);
        }
        for (int i = 0; i < 20 && host.Running().Count > 0; i++) await Task.Delay(100);
        Check(host.Running().Count == 0, "sample client exited normally");
        Console.WriteLine("PASS: two real off-screen WPF processes, window detection, graceful restart, per-account homes");
    }

    private static int TestWindow()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME")!;
        if (!home.Contains("codex-switch-test-")) return 2;
        File.WriteAllLines(Path.Combine(home, "window.txt"), new[] { home,
            Environment.GetEnvironmentVariable("CODEX_ELECTRON_USER_DATA_PATH") ?? "<native>",
            File.Exists(Path.Combine(home, "auth.json")).ToString() });
        var sample = new Window
        {
            ShowActivated = false, Title = "Codex Switch window test", Left = -25000, Top = -25000,
            Width = 2, Height = 2, Opacity = 0, WindowStyle = WindowStyle.None
        };
        var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        guard.Tick += (_, _) => sample.Close();
        guard.Start();
        return new Application().Run(sample);
    }
}
