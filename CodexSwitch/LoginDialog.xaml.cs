using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace CodexSwitch;

internal enum LoginDialogMode { Import, ExportAuth, ExportBackup }

public partial class LoginDialog : Window
{
    private sealed class Choice
    {
        public string Title { get; init; } = "";
        public string Detail { get; init; } = "";
        public Profile? Profile { get; init; }
        public bool Selected { get; set; }
        public bool Enabled { get; init; } = true;
    }

    private readonly LoginDialogMode mode;
    private readonly Profiles profiles;
    private readonly ObservableCollection<Choice> items = new();
    private bool busy;
    private bool IsExport => mode != LoginDialogMode.Import;
    internal Profile[] Added { get; private set; } = Array.Empty<Profile>();

    internal LoginDialog(Window? owner, Profiles profiles, bool backup, IEnumerable<string>? initial = null)
        : this(owner, profiles, backup ? LoginDialogMode.ExportBackup : LoginDialogMode.Import, initial) { }

    internal LoginDialog(Window? owner, Profiles profiles, LoginDialogMode mode, IEnumerable<string>? initial = null)
    {
        InitializeComponent();
        if (owner != null) Owner = owner;
        this.profiles = profiles;
        this.mode = mode;
        Choices.ItemsSource = items;
        AllowDrop = !IsExport;
        Closing += (_, e) => e.Cancel = busy;
        Heading.Text = mode switch
        {
            LoginDialogMode.ExportAuth => "导出原始 auth.json",
            LoginDialogMode.ExportBackup => "导出加密登录备份",
            _ => "导入 auth.json"
        };
        Details.Text = mode switch
        {
            LoginDialogMode.ExportAuth => "勾选一个或多个账号，导出原始 auth.json 登录文件，可直接复制到其他电脑导入使用。单个导出为 .json 文件，多个将批量导出到新建目录。",
            LoginDialogMode.ExportBackup => "勾选要备份的账号。登录文件和别名将一起加密保存为 .cslogin，仅供本机当前 Windows 用户恢复。",
            _ => "选择自己的 Codex 登录文件或 .cslogin 备份。每个登录将复制到新的独立目录，不覆盖原账号，不导入来源目录中的其他设置。"
        };
        if (IsExport)
        {
            Pick.Visibility = Visibility.Collapsed;
            foreach (var p in profiles.All)
            {
                var exists = File.Exists(Path.Combine(p.Home, "auth.json"));
                items.Add(new Choice
                {
                    Title = p.Name, Profile = p, Enabled = exists,
                    Detail = exists ? profiles.Card(p)?.Summary() ?? "本地文件登录" : "无 auth.json，无法导出",
                    Selected = exists && p.Id == profiles.Selected
                });
            }
        }
        if (initial != null && !IsExport) AddFiles(initial);
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int selected = items.Count(i => i.Selected);
        int selectable = items.Count(i => i.Enabled);
        Empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = $"已选 {selected} / {items.Count} " + (IsExport ? "个账号" : "个文件");
        SelectAllBtn.IsEnabled = selectable > 0 && selected < selectable;
        Submit.IsEnabled = selected > 0;
        Submit.Content = mode switch
        {
            LoginDialogMode.ExportAuth => selected > 1 ? $"批量导出 ({selected})…" : "导出 auth.json…",
            LoginDialogMode.ExportBackup => "加密导出…",
            _ => "导入所选"
        };
        Hint.Foreground = (Brush)FindResource("Muted");
        Hint.Text = mode switch
        {
            LoginDialogMode.ExportAuth => "注意：原始 auth.json 为未加密明文凭据，等同于账号密码。请妥善保管，切勿发给他人或上传到公共位置。",
            LoginDialogMode.ExportBackup => "备份包含敏感登录数据，请妥善保管。不会导出聊天记录或明文令牌。",
            _ => "支持原名和改名后的 JSON，单个不超过 128 KiB。请像保管密码一样保管登录文件。"
        };
    }

    private void Message(string text)
    {
        Hint.Foreground = Brushes.DarkGoldenrod;
        Hint.Text = text;
    }

    private void CheckChanged(object sender, RoutedEventArgs e) => UpdateSummary();

    private void SelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var item in items)
            if (item.Enabled) item.Selected = true;
        Choices.Items.Refresh();
        UpdateSummary();
    }

    private void Clear(object sender, RoutedEventArgs e)
    {
        if (IsExport)
        {
            foreach (var item in items) item.Selected = false;
            Choices.Items.Refresh();
        }
        else items.Clear();
        UpdateSummary();
    }

    private void ChooseFiles(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "选择 Codex 登录文件或加密备份", Multiselect = true, CheckFileExists = true,
            Filter = "Codex 登录或备份|*.json;*.cslogin|登录文件|*.json|加密登录备份|*.cslogin"
        };
        if (picker.ShowDialog(this) == true) AddFiles(picker.FileNames);
    }

    private void DragFiles(object sender, DragEventArgs e)
    {
        e.Effects = !busy && !IsExport && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropFiles(object sender, DragEventArgs e)
    {
        if (!busy && !IsExport && e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddFiles(paths);
        e.Handled = true;
    }

    internal void AddFiles(IEnumerable<string> paths)
    {
        if (IsExport || busy) return;
        bool skipped = false;
        foreach (var path in paths)
        {
            if (items.Count == 100) { skipped = true; break; }
            if (!Profiles.IsLocal(path) || !(path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(LoginFiles.Extension, StringComparison.OrdinalIgnoreCase)) ||
                items.Any(i => string.Equals(i.Detail, path, StringComparison.OrdinalIgnoreCase)))
            { skipped = true; continue; }
            items.Add(new Choice { Title = Path.GetFileName(path), Detail = path, Selected = true });
        }
        UpdateSummary();
        if (skipped) Message("已跳过重复、非本地、不支持或超出 100 个上限的文件。");
    }

    private async void Apply(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var chosen = items.Where(i => i.Selected && i.Enabled).ToArray();
        if (chosen.Length == 0) return;
        var known = profiles.All.ToArray();
        busy = true;
        Panel.IsEnabled = false;
        try
        {
            if (mode == LoginDialogMode.ExportAuth)
            {
                var selected = chosen.Select(i => i.Profile!).ToArray();
                if (selected.Length == 1)
                {
                    var save = new SaveFileDialog
                    {
                        Title = "导出原始 auth.json", Filter = "Codex 登录文件|*.json", AddExtension = true,
                        OverwritePrompt = false, FileName = LoginFiles.SuggestedFileName(selected[0].Name)
                    };
                    if (save.ShowDialog(this) != true) return;
                    var target = save.FileName;
                    if (!target.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || File.Exists(target))
                    { Message("请使用 .json 扩展名和新的文件名，避免覆盖已有文件。"); return; }
                    Hint.Text = "正在验证并导出 auth.json…";
                    await Task.Run(() => LoginFiles.ExportRawFile(known, selected[0], target));
                    MessageBox.Show(this, $"已导出「{selected[0].Name}」的原始 auth.json。\n{target}\n\n换电脑后可直接导入使用，请妥善保管此明文登录文件。", "Codex Switch");
                }
                else
                {
                    using var folderDialog = new Forms.FolderBrowserDialog
                    {
                        Description = $"选择保存位置（将新建子目录批量导出 {selected.Length} 个 auth.json）",
                        UseDescriptionForTitle = true, ShowNewFolderButton = true
                    };
                    if (folderDialog.ShowDialog() != Forms.DialogResult.OK) return;
                    var folder = folderDialog.SelectedPath;
                    if (!Profiles.IsLocal(folder) || !Directory.Exists(folder))
                    { Message("请选择本地或可移动磁盘目录。"); return; }
                    Hint.Text = $"正在批量导出 {selected.Length} 个 auth.json…";
                    var exportDir = await Task.Run(() => LoginFiles.ExportRawBatch(known, selected, folder));
                    MessageBox.Show(this, $"已批量导出 {selected.Length} 个账号的原始 auth.json：\n{exportDir}\n\n换电脑后可直接拖入或批量选择这些 .json 文件导入，请妥善保管。", "Codex Switch");
                }
            }
            else if (mode == LoginDialogMode.ExportBackup)
            {
                var save = new SaveFileDialog
                {
                    Title = "保存本机加密登录备份", Filter = "加密登录备份|*.cslogin", AddExtension = true,
                    OverwritePrompt = false, FileName = $"CodexSwitch-{DateTime.Now:yyyyMMdd-HHmmss}.cslogin"
                };
                if (save.ShowDialog(this) != true) return;
                var target = save.FileName;
                if (!target.EndsWith(LoginFiles.Extension, StringComparison.OrdinalIgnoreCase) || File.Exists(target))
                { Message("请使用 .cslogin 扩展名和新的文件名。"); return; }
                var selected = chosen.Select(i => i.Profile!).ToArray();
                Hint.Text = "正在使用 Windows 当前用户加密…";
                await Task.Run(() => LoginFiles.Backup(known, selected, target));
                MessageBox.Show(this, $"已加密备份 {selected.Length} 个账号。\n{target}", "Codex Switch");
            }
            else
            {
                var files = chosen.Select(i => i.Detail).ToArray();
                Hint.Text = "正在检查文件并去重…";
                using var batch = await Task.Run(() => LoginFiles.Load(files, known));
                var summary = $"可导入 {batch.Count} 个，重复 {batch.Duplicates} 个，读取失败 {batch.Issues.Count} 个。";
                if (batch.Count + known.Length > 100) { Message("导入后将超过 100 个账号，请减少选择。"); return; }
                if (batch.Issues.Count != 0 || batch.Duplicates != 0)
                {
                    string details = string.Join("\n", batch.Issues.Take(6));
                    if (batch.Issues.Count > 6) details += "\n…";
                    if (batch.Count == 0)
                    {
                        MessageBox.Show(this, summary + "\n" + details, "Codex Switch");
                        Message("没有可新增的登录，请检查文件或已有账号。");
                        return;
                    }
                    if (MessageBox.Show(this, summary + "\n" + details + "\n继续导入其余登录？", "Codex Switch",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    { UpdateSummary(); return; }
                }
                Hint.Text = "正在创建独立账号目录…";
                Added = batch.Commit(profiles);
            }
            busy = false;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            CryptographicException or JsonException or ArgumentException or System.Security.SecurityException)
        {
            Message(mode switch
            {
                LoginDialogMode.ExportAuth => "未导出。请确认所选账号有可用的 auth.json，并选择本机或可移动磁盘中的新文件名或目录。",
                LoginDialogMode.ExportBackup => "未导出。请确认所选账号有可用的登录文件，并使用本机新文件名。",
                _ => "未完成导入。请检查登录文件、本机加密权限和管理器目录。"
            });
        }
        finally { busy = false; Panel.IsEnabled = true; }
    }
}
