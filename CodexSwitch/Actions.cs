using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Forms = System.Windows.Forms;

namespace CodexSwitch;

public partial class MainWindow
{
    private void Alert(string text) =>
        MessageBox.Show(this, text, "Codex Switch", MessageBoxButton.OK, MessageBoxImage.Information);

    private bool Confirm(string text) => MessageBox.Show(this, text, "Codex Switch",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void MenuOpen(object sender, RoutedEventArgs e)
    {
        if (Current is AccountItem row)
            ExportAuth.IsEnabled = !row.Busy && !switching && File.Exists(Path.Combine(row.Profile.Home, "auth.json"));
        MoreBtn.ContextMenu.PlacementTarget = MoreBtn;
        MoreBtn.ContextMenu.Placement = PlacementMode.Bottom;
        MoreBtn.ContextMenu.IsOpen = true;
    }

    private void StartCli(object sender, RoutedEventArgs e)
    {
        if (Current is AccountItem row) OpenSession(row, null);
    }

    private void Login(object sender, RoutedEventArgs e) => Authenticate(ActionKind.Login);
    private void DeviceLogin(object sender, RoutedEventArgs e) => Authenticate(ActionKind.DeviceLogin);
    private void Logout(object sender, RoutedEventArgs e)
    {
        if (Current != null && Confirm($"要退出「{Current.Label}」的登录吗？\n\n会调用官方 codex logout，使用同一目录的其他客户端可能也需要重新登录。"))
            Authenticate(ActionKind.Logout);
    }

    private async void Authenticate(ActionKind kind)
    {
        if (Current is not AccountItem row || cli == null || row.Busy || Rows.Any(r => r.Signing)) return;
        if (!row.Data.AccountRead || row.Data.LoggedIn != (kind == ActionKind.Logout)) return;
        row.Signing = true;
        Display();
        try
        {
            if (row.Profile.Id == "default") Directory.CreateDirectory(row.Location);
            // Official CLI runs in its own interactive terminal. Do not capture OAuth links, codes or results.
            using var process = CodexCli.Launch(cli, profiles.Root, row.Profile, kind);
            await process.WaitForExitAsync(closing.Token);
            if (process.ExitCode != 0) Alert($"「{row.Label}」的操作未完成（退出码 {process.ExitCode}）。请检查网络，或使用「… → 设备码登录」。");
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            Alert("无法启动 Codex，请检查 CLI 路径与账号目录。");
        }
        finally
        {
            row.Signing = false;
            if (!closing.IsCancellationRequested) await Refresh(row);
        }
    }

    private void Resume(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Conversation thread }) ResumeThread(thread);
    }

    private void ResumeThread(Conversation thread)
    {
        if (!thread.CanResume) return;
        var row = Rows.FirstOrDefault(r => r.Profile.Id == thread.Owner.Id);
        if (row == null) return;
        if (!row.Data.LoggedIn || row.Signing)
        {
            Alert($"请先完成「{row.Label}」的登录。");
            return;
        }
        if (row != Current && !Confirm($"使用「{row.Label}」在 CLI 继续该会话？桌面账号不变。")) return;
        Accounts.SelectedItem = row;
        OpenSession(row, thread);
    }

    private async void OpenSession(AccountItem row, Conversation? thread)
    {
        if (cli == null || row.Signing || !row.Data.LoggedIn) return;
        var folder = thread?.Folder;
        if (!Profiles.IsLocal(folder) || !Directory.Exists(folder))
        {
            using var dialog = new Forms.FolderBrowserDialog
            {
                Description = thread == null ? $"为「{row.Label}」选择项目目录" : "原目录不可用，请选择会话工作目录",
                UseDescriptionForTitle = true, SelectedPath = profiles.LastFolder ?? ""
            };
            if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
            folder = dialog.SelectedPath;
            if (!Profiles.IsLocal(folder)) { Alert("请选择本地项目目录。"); return; }
            profiles.LastFolder = folder;
            Save();
        }
        try
        {
            using var process = CodexCli.Launch(cli, profiles.Root, row.Profile,
                thread == null ? ActionKind.New : ActionKind.Resume, folder, thread);
            // Closing the manager stops only the wait, not the user's interactive terminal.
            await process.WaitForExitAsync(closing.Token);
            if (process.ExitCode != 0 && process.ExitCode != unchecked((int)0xC000013A))
                Alert($"Codex 终端已退出（退出码 {process.ExitCode}）。请确认本机 CLI 支持 --no-daemon，并检查项目目录。");
            if (!closing.IsCancellationRequested && Rows.Contains(row)) await Refresh(row);
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or Win32Exception)
        {
            Alert("启动失败。请检查账号目录、项目目录和 CLI 路径。");
        }
    }

    private void Add(object sender, RoutedEventArgs e)
    {
        if (Rows.Count >= 100) { Alert("最多可管理 100 个本地账号。"); return; }
        var form = new ManagerDialog(this, profiles, DialogMode.Add);
        if (form.ShowDialog() != true) return;
        try
        {
            var p = profiles.Add(form.Label, form.LinkedHome);
            var row = new AccountItem(p, Rows.Count);
            Rows.Add(row);
            Accounts.SelectedItem = row;
            Accounts.ScrollIntoView(row);
            _ = Refresh(row);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Alert("无法添加，请检查目录是否重复或不可写。");
        }
    }

    private void Rename(object sender, RoutedEventArgs e)
    {
        if (Current is not AccountItem row || row.Busy) return;
        var form = new ManagerDialog(this, profiles, DialogMode.Rename, row.Profile);
        if (form.ShowDialog() != true) return;
        var changed = row.Profile with { Name = form.Label };
        profiles.All[profiles.All.IndexOf(row.Profile)] = changed;
        row.Profile = changed;
        row.Data = row.Data with { Threads = row.Data.Threads.Select(t => t with { Owner = changed }).ToArray() };
        Save();
        Display();
    }

    private async void ExportCurrentAuth(object sender, RoutedEventArgs e)
    {
        if (Current is not AccountItem row || row.Busy || switching || Rows.Any(r => r.Signing)) return;
        if (!File.Exists(Path.Combine(row.Profile.Home, "auth.json")))
        {
            Alert($"「{row.Label}」目录下没有可导出的 auth.json 文件。");
            return;
        }
        var save = new SaveFileDialog
        {
            Title = $"导出「{row.Label}」的原始 auth.json",
            Filter = "Codex 登录文件|*.json",
            AddExtension = true, OverwritePrompt = false,
            FileName = LoginFiles.SuggestedFileName(row.Label)
        };
        if (save.ShowDialog(this) != true) return;
        var target = save.FileName;
        if (!target.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || File.Exists(target))
        {
            Alert("请使用 .json 扩展名和新的文件名，避免覆盖已有文件。");
            return;
        }
        var known = profiles.All.ToArray();
        var profile = row.Profile;
        View.IsEnabled = false;
        try
        {
            await Task.Run(() => LoginFiles.ExportRawFile(known, profile, target));
            Alert($"已导出「{row.Label}」的原始 auth.json。\n{target}\n\n换电脑后可直接导入使用，请妥善保管此明文登录文件。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Alert("导出失败。请确认该账号的 auth.json 有效，并选择本机或可移动磁盘中的新文件名。");
        }
        finally { View.IsEnabled = true; }
    }

    private async void Remove(object sender, RoutedEventArgs e)
    {
        InspectDesktop();
        ControlsState();
        if (Current is not AccountItem row || row.Profile.BuiltIn || row.Busy || row.OnDesktop || switching || Rows.Any(r => r.Signing)) return;
        var form = new ManagerDialog(this, profiles, DialogMode.Remove, row.Profile);
        if (form.ShowDialog() != true) return;
        if (form.DeleteAllFiles)
        {
            InspectDesktop();
            if (row.OnDesktop || row.Busy || switching)
            {
                Alert("该账号正在使用或读取中，已取消删除。请先切出桌面版后再试。");
                return;
            }
            string[] dirs;
            try { dirs = profiles.ValidateDeletion(row.Profile); }
            catch (InvalidOperationException ex)
            {
                Alert(ex.Message);
                return;
            }
            View.IsEnabled = false;
            try
            {
                await Task.Run(() => Profiles.DeleteDirectories(dirs));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Alert("未能删除全部文件，可能有 Codex 终端或桌面进程正在占用，或目录权限不足。已保留列表项，请关闭相关程序后重试。");
                return;
            }
            finally { View.IsEnabled = true; }
        }
        profiles.All.Remove(row.Profile);
        profiles.Remember(row.Profile, null);
        if (profiles.LastLaunch?.ProfileId == row.Profile.Id) profiles.LastLaunch = null;
        Rows.Remove(row);
        Accounts.SelectedIndex = 0;
        Save();
        Display();
    }

    private void Configure(object sender, RoutedEventArgs e)
    {
        if (Rows.Any(r => r.Signing)) { Alert("请等待当前登录完成。"); return; }
        var form = new ManagerDialog(this, profiles, DialogMode.Settings);
        if (form.ShowDialog() != true) return;
        if (form.Choice == "desktop")
        {
            var dialog = new OpenFileDialog { Title = "选择 Codex 桌面客户端", Filter = "Codex 桌面版|Codex.exe;ChatGPT.exe" };
            if (dialog.ShowDialog(this) != true) return;
            if (!DesktopInstall.IsDesktop(dialog.FileName))
            {
                Alert("请选择安装目录中带 resources 的桌面程序，不要选择 resources 下的 codex.exe。");
                return;
            }
            var entry = DesktopInstall.EntryPoint(Path.GetDirectoryName(dialog.FileName)!) ?? dialog.FileName;
            if (!Confirm("检测到以下桌面入口，确认它是可信的 Codex 桌面客户端？\n" + entry)) return;
            profiles.Desktop = entry;
        }
        else if (form.Choice == "manual")
        {
            var dialog = new OpenFileDialog { Title = "选择官方 codex.exe", Filter = "Codex CLI|codex.exe" };
            if (dialog.ShowDialog(this) != true) return;
            if (!CodexCli.IsCli(dialog.FileName)) { Alert("请选择本地 codex.exe 文件。"); return; }
            if (!Confirm("所有账号都将使用此程序。确认它是受信任的官方 Codex CLI？\n" + dialog.FileName)) return;
            profiles.Cli = dialog.FileName;
        }
        else if (form.Choice == "auto") profiles.Desktop = profiles.Cli = null;
        Save();
        if (Rows.Any(r => r.Busy))
        {
            LocateClients();
            Display();
            Alert("客户端设置已更新。正在读取的账号仍使用旧设置，完成后可按 F5 重新读取。");
        }
        else RefreshAll(this, e);
    }

    private void TransferData(object sender, RoutedEventArgs e)
    {
        var form = new ManagerDialog(this, profiles, DialogMode.Transfer);
        if (form.ShowDialog() != true) return;
        if (form.Choice is "login-import" or "login-export" or "login-backup")
        {
            var mode = form.Choice switch
            {
                "login-export" => LoginDialogMode.ExportAuth,
                "login-backup" => LoginDialogMode.ExportBackup,
                _ => LoginDialogMode.Import
            };
            TransferLogins(mode);
            return;
        }
        try
        {
            if (form.Choice == "import") { Import(); return; }
            bool csv = form.Choice == "csv";
            if (Rows.Any(r => r.Busy) && !Confirm("部分账号尚未完成读取。继续导出当前快照？缺少的资料可能使用上次记录或留空。")) return;
            var save = new SaveFileDialog
            {
                Filter = csv ? "用量报表|*.csv" : "Codex Switch 账号资料|*.json",
                FileName = csv ? $"codex-usage-{DateTime.Now:yyyyMMdd-HHmmss}.csv" : $"codex-accounts-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                AddExtension = true, OverwritePrompt = false
            };
            if (save.ShowDialog(this) != true) return;
            if (!Path.GetExtension(save.FileName).Equals(csv ? ".csv" : ".json", StringComparison.OrdinalIgnoreCase)
                || File.Exists(save.FileName))
            {
                Alert("请使用正确的扩展名和新的文件名，避免覆盖已有文件。");
                return;
            }
            var data = csv ? Transfer.Report(Rows.Select(r => (r.Profile, r.Data)))
                : Transfer.Accounts(Rows.Select(r => (r.Profile, AccountCard.From(r.Data) ?? r.Card)));
            using (var stream = new FileStream(save.FileName, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(csv))) writer.Write(data);
            Alert($"已导出 {Rows.Count} 个账号的{(csv ? "用量报表" : "账号资料")}。\n{save.FileName}");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            Alert("账号资料格式无效或数量超限。若是登录文件，请选择「导入 auth.json」，而非「导入账号资料」。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Alert("文件读写或本地加密失败，请检查目录权限和 Windows 用户配置。");
        }
    }

    private void Import()
    {
        var dialog = new OpenFileDialog { Title = "导入账号资料", Filter = "Codex Switch 账号资料|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        if (new FileInfo(dialog.FileName).Length > Transfer.MaxBytes) throw new InvalidDataException();
        var entries = Transfer.ReadAccounts(File.ReadAllText(dialog.FileName));
        var plan = Transfer.Plan(profiles, entries);
        if (plan.Count == 0) { Alert("没有新账号，重复记录已跳过。"); return; }
        var linked = plan.Where(p => p.LocalHome != null).ToArray();
        var details = string.Join("\n", linked.Take(5).Select(p => $"{p.Name}：{p.LocalHome}"));
        if (linked.Length > 5) details += "\n…";
        if (!Confirm($"导入 {plan.Count} 个账号，跳过 {entries.Count - plan.Count} 条重复记录。\n" +
            $"关联 {linked.Length} 个已有目录，另有 {plan.Count - linked.Length} 个需登录。\n\n" +
            details + "\n仅导入自己信任的文件和目录。继续吗？")) return;
        ShowAdded(Transfer.Import(profiles, plan), false);
    }

    private void LoginDrag(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = switching ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void LoginDrop(object sender, DragEventArgs e)
    {
        if (switching || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        Dispatcher.InvokeAsync(() =>
        {
            if (!closing.IsCancellationRequested) TransferLogins(LoginDialogMode.Import, paths);
        });
    }

    private void TransferLogins(LoginDialogMode mode, IEnumerable<string>? paths = null)
    {
        if (switching || Rows.Any(r => r.Signing)) { Alert("请先等待登录或切换完成。"); return; }
        var form = new LoginDialog(this, profiles, mode, paths);
        if (form.ShowDialog() == true && form.Added.Length != 0) ShowAdded(form.Added, true);
    }

    private void ShowAdded(IEnumerable<Profile> entries, bool identityOnly)
    {
        var added = entries
            .Select((p, i) => new AccountItem(p, Rows.Count + i) { Card = profiles.Card(p) }).ToArray();
        foreach (var row in added) Rows.Add(row);
        Accounts.SelectedItem = added[0];
        Accounts.ScrollIntoView(added[0]);
        foreach (var row in added) _ = Refresh(row, identityOnly);
        Display();
    }
}
