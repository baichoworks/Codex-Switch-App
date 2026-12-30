using CodexSwitch;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static int checks;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--test-window")) return TestWindow();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "codex-switch-test-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        try
        {
            var store = CheckProfiles(root);
            CheckProfileRemoval(root);
            var snapshot = CheckSync(store.All[0]).GetAwaiter().GetResult();
            CheckReport(store, snapshot);
            CheckAccountTransfer(root, snapshot);
            var imported = CheckLoginFiles(root);
            CheckDesktop(store).GetAwaiter().GetResult();
            if (args.Contains("--desktop")) CheckDesktopProcesses(imported).GetAwaiter().GetResult();
            var exe = CodexCli.Locate();
            if (exe != null) CheckCommands(exe, store, snapshot);
            if (args.Contains("--cli"))
            {
                if (exe == null) throw new Exception("CLI not found");
                CheckLocalCli(exe, store).GetAwaiter().GetResult();
            }
            var render = Array.IndexOf(args, "--preview");
            var preview = render >= 0 ? args[render + 1] : null;
            CheckUi(store, preview);
            CheckLoginDialog(imported, preview);
            Console.WriteLine($"PASS: {checks} checks");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Failed: " + label);
        checks++;
    }

    private static void Reject<T>(Action attempt, string label) where T : Exception
    {
        try { attempt(); }
        catch (T) { checks++; return; }
        throw new Exception("Failed to reject: " + label);
    }

    private static Profiles CheckProfiles(string root)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "default")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "linked")).FullName;
        var store = new Profiles(root, home, home + "\\");
        Check(store.All.Count == 1, "deduplicate environment");
        var custom = new Profiles(root, home, other);
        Check(custom.All.Count == 2 && custom.Native.Home == other && custom.Selected == "environment", "custom environment");
        var managed = store.Add("项目组");
        Check(Directory.Exists(managed.Home) && !Profiles.SamePath(home, managed.Home), "separate home");
        var linked = store.Add("个人实验室", other);
        Check(linked.Home == other, "manual link");
        Reject<InvalidDataException>(() => store.Add("项目组"), "duplicate name");
        Reject<InvalidDataException>(() => store.Add("别名", other), "duplicate home");
        Reject<InvalidDataException>(() => store.Add("bad\nname"), "newline");
        Reject<InvalidDataException>(() => store.Add("=formula"), "CSV formula");
        store.Selected = managed.Id;
        store.Save();
        var reloaded = new Profiles(root, home, null);
        Check(reloaded.Selected == managed.Id && reloaded.All.SequenceEqual(store.All), "roundtrip");
        var names = Transfer.Names(store.All);
        Check(!names.Contains(root) && !names.Contains(managed.Id) && !names.Contains("Home"), "names only");
        Check(Transfer.ReadNames(names).SequenceEqual(store.All.Select(p => p.Name)), "names import");
        Reject<InvalidDataException>(() => Transfer.ReadNames(names.Insert(1, "\"path\":\"C:\", ")), "path field");
        Reject<InvalidDataException>(() => Transfer.ReadNames(names.Insert(1, "\"token\":\"dummy\", ")), "unknown field");
        Reject<InvalidDataException>(() => Transfer.ReadNames(names.Replace("项目组", "../escape")), "path as name");
        Reject<InvalidDataException>(() => Transfer.ReadNames(new string('x', 65537)), "too large");
        Console.WriteLine("PASS: local profiles and strict import");
        return store;
    }

    private static void CheckProfileRemoval(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "removal")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(dir, "native")).FullName;
        var manager = new Profiles(Path.Combine(dir, "manager"), home, null);

        // 1. Remove without deleting files keeps both home and desktop data
        var keep = manager.Add("保留文件");
        File.WriteAllText(Path.Combine(keep.Home, "auth.json"), "{\"OPENAI_API_KEY\":\"synthetic\"}");
        var keepDesktop = Directory.CreateDirectory(manager.DesktopData(keep)).FullName;
        File.WriteAllText(Path.Combine(keepDesktop, "state.dat"), "data");
        manager.Remove(keep, deleteFiles: false);
        Check(!manager.All.Contains(keep) && Directory.Exists(keep.Home) && Directory.Exists(keepDesktop),
            "remove without delete preserves directories");

        // 2. Remove with deleteFiles=true deletes managed home (including nested + read-only files) and desktop data
        var purge = manager.Add("彻底删除");
        var nested = Directory.CreateDirectory(Path.Combine(purge.Home, "sessions", "sub")).FullName;
        var roFile = Path.Combine(nested, "readonly.json");
        File.WriteAllText(roFile, "{}");
        File.SetAttributes(roFile, FileAttributes.ReadOnly);
        var purgeDesktop = Directory.CreateDirectory(manager.DesktopData(purge)).FullName;
        File.WriteAllText(Path.Combine(purgeDesktop, "cache.bin"), "cache");
        manager.Remember(purge, new("chatgpt", "purge@example.invalid", null, "plus"));
        manager.LastLaunch = new(purge.Id, purge.Home, new(99, 100));
        manager.Selected = purge.Id;
        manager.Remove(purge, deleteFiles: true);
        Check(!manager.All.Contains(purge) && !Directory.Exists(purge.Home) && !Directory.Exists(purgeDesktop) &&
              manager.Card(purge) == null && manager.LastLaunch == null && manager.Selected == manager.Native.Id,
            "remove with deleteFiles wipes managed home, read-only files and desktop data");

        // 3. Remove with deleteFiles=true on linked external home deletes it without affecting native or manager root
        var extDir = Directory.CreateDirectory(Path.Combine(dir, "external-linked")).FullName;
        File.WriteAllText(Path.Combine(extDir, "auth.json"), "{\"OPENAI_API_KEY\":\"synthetic\"}");
        var linked = manager.Add("外部目录", extDir);
        var linkedDesktop = Directory.CreateDirectory(manager.DesktopData(linked)).FullName;
        File.WriteAllText(Path.Combine(linkedDesktop, "ui.dat"), "ui");
        Check(!manager.IsManagedHome(linked) && manager.CanDeleteFiles(linked), "external dir flagged as linked and deletable");
        manager.Remove(linked, deleteFiles: true);
        Check(!Directory.Exists(extDir) && !Directory.Exists(linkedDesktop) && Directory.Exists(home) && Directory.Exists(manager.Root),
            "linked external removal leaves native home and manager root intact");

        // 4. Safety guards: never delete built-in, protected folders, manager root, or ancestor of another profile
        Reject<InvalidOperationException>(() => manager.Remove(manager.Native, deleteFiles: true), "never remove built-in");
        var parentHolder = Directory.CreateDirectory(Path.Combine(dir, "shared-parent")).FullName;
        var childHome = Directory.CreateDirectory(Path.Combine(parentHolder, "child-account")).FullName;
        var parentProfile = manager.Add("父目录", parentHolder);
        var childProfile = manager.Add("子目录", childHome);
        Check(!manager.CanDeleteFiles(parentProfile), "block deleting directory containing another profile");
        Reject<InvalidOperationException>(() => manager.Remove(parentProfile, deleteFiles: true), "reject deleting ancestor of another profile");
        Check(Directory.Exists(parentHolder) && Directory.Exists(childHome), "blocked deletion keeps directories");
        var userProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Check(!manager.IsSafeToDelete(Path.GetPathRoot(root)!, childProfile) &&
              !manager.IsSafeToDelete(userProfilePath, childProfile) &&
              !manager.IsSafeToDelete(manager.Root, childProfile),
            "protect drive root, user profile, and manager root");
        Console.WriteLine("PASS: profile removal with optional full file deletion and safety guards");
    }

    private static JsonElement Json(string s) => JsonSerializer.Deserialize<JsonElement>(s);
    private static JsonElement Element(object data) => JsonSerializer.SerializeToElement(data);

    private sealed class Fake : ICodex
    {
        public bool NoAccount;
        public bool Broken;
        public bool Old;
        public int Pages;
        public int AccountCalls;

        public Task<JsonElement> Request(string method, object args, CancellationToken stop)
        {
            var param = Element(args);
            JsonElement Answer()
            {
                switch (method)
                {
                    case "account/read":
                        Check(!param.GetProperty("refreshToken").GetBoolean(), "no forced credential refresh");
                        if (NoAccount) return Json("{\"account\":null,\"requiresOpenaiAuth\":true}");
                        return Element(new { account = new { type = "chatgpt", planType = "plus", email = "private@example.invalid",
                            workspaceName = "private workspace", extra = "do-not-include" } });
                    case "account/rateLimits/read":
                        AccountCalls++;
                        if (Broken) throw new TimeoutException();
                        return Element(new { rateLimits = new { primary = new { usedPercent = 99 } },
                            rateLimitsByLimitId = new { codex = new { primary = new { usedPercent = 27, windowDurationMins = 300,
                                resetsAt = 1800000000 }, secondary = new { usedPercent = 0, windowDurationMins = 10080 } } } });
                    case "account/usage/read":
                        AccountCalls++;
                        if (Broken) throw new RpcException(-32601);
                        return Element(new { summary = new { lifetimeTokens = 4200000000L, currentStreakDays = 3 },
                            dailyUsageBuckets = new[] { new { startDate = "2026-06-01", tokens = 1500 },
                                new { startDate = "bad-date", tokens = 8 } } });
                    case "thread/list":
                        Pages++;
                        Check(param.GetProperty("currentAccountOnly").GetBoolean(), "no cross-account history query");
                        Check(param.GetProperty("modelProviders").GetArrayLength() == 0, "all providers");
                        if (Old && param.GetProperty("sourceKinds").GetArrayLength() > 0) throw new RpcException(-32602);
                        if (param.GetProperty("archived").GetBoolean())
                            return Element(new { data = new[] { new { id = Guid.NewGuid(), name = "archived" } } });
                        var first = new { id = "adb53677-7009-4eeb-ba51-ad4ac593d090", name = "private title",
                            preview = "do-not-include", cwd = @"D:\privateProject", updatedAt = 1800000000 };
                        if (param.GetProperty("cursor").ValueKind == JsonValueKind.Null)
                            return Element(new { data = new[] { first }, nextCursor = "2" });
                        return Element(new { data = new object[] { first, new { id = Guid.NewGuid(), preview = "test\npreview" } },
                            nextCursor = Broken ? "2" : null });
                    default: throw new Exception("Unexpected call: " + method);
                }
            }
            return Task.FromResult(Answer());
        }
    }

    private static async Task<Snapshot> CheckSync(Profile owner)
    {
        Task<Snapshot> Run(Fake api) => Sync.Read(api, owner, _ => { }, CancellationToken.None);
        var fake = new Fake();
        var data = await Run(fake);
        var justIdentity = new Fake();
        var local = await Sync.ReadIdentity(justIdentity, CancellationToken.None);
        Check(local.Email == data.Email && local.Workspace == data.Workspace && local.Plan == data.Plan &&
            justIdentity.Pages == 0 && justIdentity.AccountCalls == 0, "import only asks for local identity");
        Check(!(await Sync.ReadIdentity(new Fake { NoAccount = true }, CancellationToken.None)).LoggedIn,
            "no session inferred from import");
        Check(data.PlanLabel == "Plus" && data.IsChatGpt && data.Note == null, "account");
        Check(data.SameLoginAs(data with { Plan = "pro" }) && !data.SameLoginAs(data with { Email = "changed@example.invalid" }),
            "preflight ignores plan changes but rejects changed account");
        Check(!data.SameLoginAs(data with { Workspace = "other workspace" }) && !data.SameLoginAs(new Snapshot()),
            "preflight rejects changed workspace and unread data");
        Check(data.Lifetime == 4200000000 && data.Peak == null && data.Days.Count == 1, "token counts and missing fields");
        Check(fake.Pages == 3 && data.ActiveCount == 2 && data.ArchiveCount == 1, "paginated list + archive, deduplicated");
        Check(data.Primary?.Percent == 27 && data.Primary.Period("") == "5 小时额度" && data.Secondary?.Percent == 0, "canonical rate bucket");
        Check(data.Secondary?.Reset is null && data.Primary?.Reset?.ToUnixTimeSeconds() == 1800000000, "reset seconds");
        Check(data.Threads.Any(t => t.Matches("privateproject")) && data.Threads.Any(t => t.Title == "test preview"), "search, clean preview");
        Check(data.Threads.All(t => t.CanResume != t.Archived), "archives read only");
        var offline = new Fake { NoAccount = true };
        var empty = await Run(offline);
        Check(offline.AccountCalls == 0 && !empty.LoggedIn && empty.AccountRead && empty.ActiveCount == 2, "offline sessions without billing");
        var partial = await Run(new Fake { Broken = true });
        Check(partial.Threads.Count == 3 && partial.ActiveCount == null && partial.ArchiveCount == 1, "partial pagination, break cursor loop");
        Check(partial.Note!.Contains("不受支持") && partial.Note.Contains("超时") && partial.Lifetime is null, "unknown, not fake zero");
        var old = await Run(new Fake { Old = true });
        Check(old.ActiveCount == 2 && old.Note!.Contains("旧版"), "older source filter fallback");
        Check(Parse.Account(new(), Json("{\"account\":{\"type\":\"apiKey\"}}")).PlanLabel == "API Key", "API account");
        Console.WriteLine("PASS: account, usage, quota, pagination, archive and degraded RPC");
        return data;
    }

    private static void CheckReport(Profiles profiles, Snapshot data)
    {
        var report = Transfer.Report(profiles.All.Select(p => (p, data)));
        Check(!report.Contains("private") && !report.Contains(profiles.Root) && !report.Contains("do-not-include")
            && !report.Contains(data.Threads.First().Id) && !report.Contains("@"), "no private data in report");
        Check(report.Contains("4200000000") && report.Contains("Plus") && report.Contains("27"), "report statistics");
        Check(report.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == profiles.All.Count + 1, "row count");
        Check(!File.ReadAllText(Path.Combine(profiles.Root, "profiles.json")).Contains("private"), "no cached results");
        Console.WriteLine("PASS: export allowlist");
    }

    private static void CheckCommands(string cli, Profiles profiles, Snapshot data)
    {
        var a = profiles.All[0];
        var b = profiles.All[1];
        var before = Environment.GetEnvironmentVariable("CODEX_HOME");
        var project = Directory.CreateDirectory(Path.Combine(profiles.Root, "项目 & 空 格")).FullName;
        var thread = data.Threads.First(t => !t.Archived);
        var resume = CodexCli.Command(cli, profiles.Root, a, ActionKind.Resume, project, thread);
        Check(resume.Environment["CODEX_HOME"] == a.Home && resume.ArgumentList.SequenceEqual(
            new[] { "resume", "--no-daemon", "-C", project, thread.Id }), "argument isolation");
        Reject<InvalidOperationException>(() => CodexCli.Command(cli, profiles.Root, b, ActionKind.Resume, project, thread), "foreign thread");
        Reject<InvalidOperationException>(() => CodexCli.Command(cli, profiles.Root, a, ActionKind.Resume, project,
            thread with { Id = "--help" }), "invalid thread id");
        var login = CodexCli.Command(cli, profiles.Root, b, ActionKind.DeviceLogin);
        Check(login.Environment["CODEX_HOME"] == b.Home && !login.RedirectStandardOutput && !login.UseShellExecute &&
            login.ArgumentList.SequenceEqual(new[] { "login", "--device-auth" }), "interactive official login only");
        Check(Environment.GetEnvironmentVariable("CODEX_HOME") == before, "parent environment untouched");
        Console.WriteLine("PASS: command and home isolation");
    }

    private static async Task CheckLocalCli(string exe, Profiles store)
    {
        // Use only the empty, freshly created directory in this test's temporary folder.
        var owner = store.All[1];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var cli = new AppServer(exe, store.Root, owner);
        await cli.Initialize(owner, stop.Token);
        var info = await Sync.Read(cli, owner, _ => { }, stop.Token);
        Check(info.AccountRead && !info.LoggedIn, "blank profile should not be signed in");
        Check(info.ActiveCount == 0 && info.ArchiveCount == 0, "empty thread/list: " + info.Note);
        Console.WriteLine("PASS: native Codex stdio handshake, account/read and thread/list, isolated empty home");
    }

    private static void CheckUi(Profiles store, string? preview)
    {
        var app = new App();
        app.InitializeComponent();
        store.Selected = "default";
        var host = new FakeDesktop();
        store.LastLaunch = new(store.All[1].Id, store.All[1].Home, host.Initial);
        var ui = new MainWindow(store, false, host);
        foreach (var row in ui.Rows)
        {
            var n = ui.Rows.IndexOf(row);
            long[] values = { 24430, 89380, 62730, 113200, 85420, 18730, 47300, 76450, 54230, 98300, 142900, 91500, 63550, 121000 };
            var threads = new[] { "排查增量构建耗时", "统一组件库主题色", "添加 SQLite 迁移检查", "优化中文搜索结果排序",
                "整理发版检查清单", "修复会话列表筛选", "自动化测试覆盖率", "补充容器部署文档" };
            string[] projects = { "build-tool", "dashboard", "catalog", "search-api" };
            row.Data = new Snapshot
            {
                AccountRead = true, AccountType = "chatgpt",
                Email = new[] { "demo@example.com", "team@example.com", "lab@example.com" }[n], Workspace = "演示数据",
                Plan = new[] { "plus", "business", "pro" }[n],
                Primary = new Quota(32 + n * 19, 300, DateTimeOffset.Now.AddMinutes(173)),
                Secondary = new Quota(58, 10080, DateTimeOffset.Now.AddDays(4)),
                At = DateTimeOffset.Now, Streak = 6, Lifetime = 3258910,
                Days = values.Select((count, i) => (DateTime.UtcNow.Date.AddDays(i - 13), count)).ToDictionary(x => x.Item1, x => x.count),
                Threads = threads.Select((name, i) => new Conversation(Guid.NewGuid().ToString(), name,
                    "D:\\Code\\" + projects[i % projects.Length], DateTimeOffset.Now.AddHours(-i), i == 7, row.Profile)).ToArray()
            };
            row.Update();
        }
        ui.Display();
        Check(ui.Rows[0].Detail == "demo@example.com", "live desktop account in sidebar");
        Check(ui.Rows[1].OnDesktop && !ui.Rows[0].OnDesktop && ui.DesktopTitle.Text == "当前桌面账号",
            "selected and running desktop are distinct");
        Check(ui.ActionLabel.Text == "切换并重启", "desktop primary action");
        Check(ui.Threads.Items.Count == 7 && ui.Chart.Children.Count == 14, "dashboard counts");
        ui.Combined.IsChecked = true;
        Check(ui.Threads.Items.Count == 21, "all profiles");
        ui.Query.Text = "SQLite";
        Check(ui.Threads.Items.Count == 3, "filter");
        ui.Accounts.SelectedIndex = 1;
        Check(ui.ActionLabel.Text == "重启桌面版" && !ui.RemoveLink.IsEnabled, "cannot unlink active account");
        Check(ui.PlanTag.Text == "Business" && ui.Threads.Items.Count == 7 && ui.Query.Text == "", "profile selection");
        ui.ArchivedTab.IsChecked = true;
        Check(ui.Threads.Items.Count == 1, "archive filter");
        ui.Accounts.SelectedIndex = 0;
        if (preview != null) Render(ui, preview, 1160, 740);
        foreach (var row in ui.Rows)
        {
            row.Data = new() { AccountRead = true, ActiveCount = 0, ArchiveCount = 0 };
            row.Update();
        }
        ui.Display();
        Check(ui.EmptyList.Visibility == Visibility.Visible && ui.Chart.Children.Count == 0 && ui.ActionLabel.Text == "切换并重启", "empty data cleared");
        if (preview != null) Render(ui, Path.ChangeExtension(preview, "empty.png"), 955, 600);
        ui.Rows[0].Card = new("chatgpt", "offline@example.invalid", "Demo Team", "plus");
        ui.Display();
        Check(ui.Identity.Text.Contains("offline@example.invalid") && ui.Identity.Text.Contains("Demo Team") &&
              ui.PlanTag.Text == "未登录" && !ui.NewCli.IsEnabled, "imported metadata does not imply login");
        Console.WriteLine("PASS: WPF selection, charts, search, archive, empty state");
    }

    private static void Render(Window window, string file, int width, int height)
    {
        var visual = (FrameworkElement)window.Content;
        visual.Measure(new Size(width, height));
        visual.Arrange(new Rect(0, 0, width, height));
        visual.UpdateLayout();
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(file);
        png.Save(stream);
    }
}
