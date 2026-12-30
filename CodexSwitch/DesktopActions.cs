using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace CodexSwitch;

public partial class MainWindow
{
    private string? desktopExe;
    private IDesktop? desktop;
    private bool desktopRunning;
    private bool switching;
    private string switchStatus = "";

    private void LocateClients(IDesktop? testDesktop = null)
    {
        desktopExe = DesktopInstall.Locate(profiles.Desktop);
        desktop = testDesktop ?? (interactive && desktopExe != null ? new WindowsDesktop(desktopExe) : null);
        cli = CodexCli.Locate(profiles.Cli, desktopExe);
        InspectDesktop();
    }

    private IReadOnlyList<DesktopInstance> InspectDesktop()
    {
        var running = desktop?.Running() ?? Array.Empty<DesktopInstance>();
        desktopRunning = running.Count != 0;
        foreach (var row in Rows)
        {
            var onDesktop = profiles.LastLaunch?.Matches(row.Profile, running) == true;
            if (onDesktop == row.OnDesktop) continue;
            row.OnDesktop = onDesktop;
            row.Update();
        }
        return running;
    }

    private void OnReturn(object? sender, EventArgs e)
    {
        if (switching || !ready || closing.IsCancellationRequested) return;
        InspectDesktop();
        ControlsState();
        // The user may just have completed login in the official desktop window.
        var row = Rows.FirstOrDefault(r => r.OnDesktop) ?? Rows.First(r => r.Profile == profiles.Native);
        if (desktopRunning && !row.Busy && cli != null && (!row.Data.LoggedIn ||
            row.Data.At == null || DateTimeOffset.Now - row.Data.At > TimeSpan.FromSeconds(30))) _ = Refresh(row);
    }

    private void DesktopControls(AccountItem row, bool authBusy)
    {
        var found = desktopExe != null;
        DesktopDot.Fill = !found ? Brushes.DarkOrange : desktopRunning ? Brush("Teal") : Brush("Blue");
        DesktopIndicator.ToolTip = desktopExe ?? "点击设置选择桌面客户端";
        DesktopStatus.Text = !found ? "未找到桌面客户端" : desktopRunning ? "桌面版运行中" : "桌面版已就绪";
        var active = Rows.FirstOrDefault(r => r.OnDesktop);
        DesktopTitle.Text = switching ? "正在切换" : !found ? "未配置桌面版" :
            !desktopRunning ? "桌面版未启动" : active == null ? "桌面版已运行" : "当前桌面账号";
        DesktopNote.Text = switching ? switchStatus :
            !found ? "请在设置中选择 Codex 桌面程序，而不是命令行工具。" :
            !desktopRunning ? $"启动后将使用「{row.Label}」的登录和会话。" :
            active == null ? "此实例未由本工具启动，账号请在客户端中核对。" :
            active.Label + "   ·   " + (active.Data.Email ?? active.Data.Status) +
                (row == active ? "" : $"     →     {row.Label}");
        DesktopNote.ToolTip = DesktopNote.Text;
        var reading = row.Loading && !row.Data.AccountRead;
        PrimaryAction.IsEnabled = !switching && !authBusy && !reading;
        ActionLabel.Text = switching ? "切换中…" : authBusy ? "等待登录" : reading ? "读取中…" :
            !found ? "设置桌面版" : desktopRunning ? (row.OnDesktop ? "重启桌面版" : "切换并重启") :
            row.Data.AccountRead && !row.Data.LoggedIn ? "打开桌面版登录" : "启动桌面版";
        ActionIcon.Text = !found ? "\uE713" : desktopRunning ? "\uE895" : "\uE7F4";
        ActionIcon.Visibility = Visible(!switching && !authBusy && !reading);
        PrimaryAction.ToolTip = !found ? "打开客户端设置" : $"使用「{row.Label}」的目录启动 Codex 桌面客户端";
    }

    private async Task<bool> SameLogin(Profile profile, Snapshot expected)
    {
        if (cli == null || !expected.AccountRead) return true;
        var exe = cli;
        var ct = closing.Token;
        var actual = await Task.Run(async () =>
        {
            await using var api = new AppServer(exe, profiles.Root, profile);
            await api.Initialize(profile, ct);
            return Parse.Account(new(), await api.Request("account/read", new { refreshToken = false }, ct));
        }, ct);
        return expected.SameLoginAs(actual);
    }

    private async void Start(object sender, RoutedEventArgs e)
    {
        if (switching || Current is not AccountItem row || Rows.Any(r => r.Signing)) return;
        if (desktopExe == null || desktop == null) { Configure(sender, e); return; }
        var host = desktop;
        var exe = desktopExe;
        var previous = InspectDesktop();
        ControlsState();
        var expected = row.Data;
        var identity = expected.Email ?? (expected.LoggedIn ? expected.PlanLabel :
            expected.AccountRead ? "尚未登录，请在桌面版登录" : "登录状态未知，请在桌面版核对");
        if (expected.Workspace != null) identity += "  ·  " + expected.Workspace;
        switching = true;
        if (previous.Count != 0 && !Confirm($"使用「{row.Label}」重启 Codex 桌面版？\n{identity}\n\n" +
            "当前客户端会关闭，正在运行的任务可能中断。请先保存工作。\n若客户端驻留托盘，请从托盘退出以完成切换。"))
        {
            switching = false;
            ControlsState();
            return;
        }
        View.IsEnabled = false;
        void StatusChanged(string text) { switchStatus = text; ControlsState(); }
        StatusChanged("正在核对登录和客户端路径…");
        try
        {
            var start = DesktopInstall.Prepare(exe, profiles, row.Profile);
            if (!await SameLogin(row.Profile, expected))
            {
                Alert("账号信息已变化，未关闭客户端。请核对刷新后的账号再切换。");
                return;
            }
            var id = await DesktopSwitch.Restart(host, start, previous, StatusChanged, closing.Token);
            profiles.LastLaunch = new(row.Profile.Id, row.Location, id);
            Save();
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Alert(ex switch
            {
                FileNotFoundException => "找不到桌面客户端。请在设置中重新选择或自动检测。",
                DirectoryNotFoundException => "找不到账号目录。请检查原目录是否仍可访问。",
                DesktopTimeout => ex.Message,
                RpcException or TimeoutException or InvalidDataException => "登录核对失败，未切换。请先刷新账号。",
                UnauthorizedAccessException or Win32Exception => "客户端或账号目录无法访问。请检查路径和访问权限。",
                _ => "切换未完成。请完全退出桌面版，检查客户端与目录后重试。"
            });
        }
        finally
        {
            switching = false;
            View.IsEnabled = true;
            if (!closing.IsCancellationRequested)
            {
                InspectDesktop();
                Display();
                if (!row.Busy) _ = Refresh(row);
            }
        }
    }
}
