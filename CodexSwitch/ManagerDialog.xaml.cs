using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace CodexSwitch;

internal enum DialogMode { Add, Rename, Settings, Transfer, Remove }

public partial class ManagerDialog : Window
{
    private readonly Profiles profiles;
    private readonly DialogMode mode;
    private readonly Profile? editing;
    private string? folder;
    internal string? LinkedHome => Existing.IsChecked == true ? folder : null;
    internal string Label => Alias.Text.Trim();
    internal string? Choice { get; private set; }
    internal bool DeleteAllFiles => DeleteFiles.IsChecked == true;

    internal ManagerDialog(Window? owner, Profiles profiles, DialogMode mode, Profile? editing = null)
    {
        InitializeComponent();
        if (owner != null) Owner = owner;
        this.profiles = profiles;
        this.mode = mode;
        this.editing = editing;
        switch (mode)
        {
            case DialogMode.Add:
            case DialogMode.Rename:
                Heading.Text = editing == null ? "添加账号" : "重命名账号";
                Details.Text = editing == null ? "默认创建独立目录。添加后，点击主界面右上角按钮，在 Codex 桌面版中登录新账号。"
                    : "仅更改管理器里的显示名称，不改变 Codex 登录。";
                Link.Visibility = editing == null ? Visibility.Visible : Visibility.Collapsed;
                ProfileForm.Visibility = Accept.Visibility = Visibility.Visible;
                Alias.Text = editing?.Name ?? "";
                Accept.Content = editing == null ? "添加" : "保存";
                Loaded += (_, _) => { Alias.Focus(); Alias.SelectAll(); };
                break;
            case DialogMode.Transfer:
                Heading.Text = "导入与导出";
                Details.Text = "原始 auth.json 与登录备份均包含敏感凭据，请妥善保管。普通账号资料 JSON 只用于迁移资料，不含登录凭据。";
                Files.Visibility = Visibility.Visible;
                break;
            case DialogMode.Remove:
                if (editing == null) throw new ArgumentNullException(nameof(editing));
                Heading.Text = $"移除「{editing.Name}」";
                Details.Text = "默认仅从列表移除，不删除本地目录，也不会退出登录。需要注销时请先选择「退出登录」。";
                RemoveForm.Visibility = Accept.Visibility = Visibility.Visible;
                Accept.IsDefault = false;
                bool managed = profiles.IsManagedHome(editing);
                RemoveHomeTag.Text = managed ? "账号独立目录" : "已关联的外部目录";
                RemoveHomePath.Text = editing.Home;
                var desktopDir = profiles.DesktopData(editing);
                if (Directory.Exists(desktopDir))
                {
                    RemoveDesktopTag.Visibility = RemoveDesktopPath.Visibility = Visibility.Visible;
                    RemoveDesktopPath.Text = desktopDir;
                }
                if (!profiles.CanDeleteFiles(editing))
                {
                    DeleteFiles.IsEnabled = false;
                    DeleteBlockedNote.Text = "该目录为受保护的系统、管理器或共享路径，不支持自动删除文件，仅可从列表移除。";
                    DeleteBlockedNote.Visibility = Visibility.Visible;
                }
                DeleteWarningText.Text = managed
                    ? "将永久删除以上目录中的全部文件（包括 auth.json、本地会话、配置与桌面数据），不经过回收站且无法恢复。"
                    : "警告：该账号关联了外部目录！确认后将永久删除该外部目录及桌面数据目录中的全部文件，不经过回收站且无法恢复，请确认其中无其他重要文件。";
                UpdateRemoveAction();
                break;
            case DialogMode.Settings:
                Heading.Text = "客户端设置";
                Details.Text = "优先检测 Windows 应用包和配套 CLI。手动配置时，请只选择可信的官方程序。";
                Setup.Visibility = Visibility.Visible;
                var desktop = DesktopInstall.Locate(profiles.Desktop);
                DesktopPath.Text = desktop ?? "未检测到 Windows 版 Codex，请安装或手动选择。";
                Executable.Text = CodexCli.Locate(profiles.Cli, desktop) ?? "未找到 CLI，仍可使用桌面客户端。";
                break;
        }
    }

    private void Choose(object sender, RoutedEventArgs e)
    {
        Choice = (string)((Button)sender).Tag;
        DialogResult = true;
    }

    private void ToggleLink(object sender, RoutedEventArgs e) =>
        Picker.Visibility = Existing.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    private void ToggleDelete(object sender, RoutedEventArgs e) => UpdateRemoveAction();

    private void UpdateRemoveAction()
    {
        bool del = DeleteAllFiles;
        DeleteWarning.Visibility = del ? Visibility.Visible : Visibility.Collapsed;
        Accept.Content = del ? "移除并删除文件" : "仅从列表移除";
        Accept.Background = del ? new SolidColorBrush(Color.FromRgb(0xC9, 0x3B, 0x2B)) : (Brush)FindResource("Blue");
    }

    private void PickHome(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "选择已有的 Codex 本地目录（CODEX_HOME）", UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
        folder = dialog.SelectedPath;
        HomeLabel.Text = folder;
    }

    private void Submit(object sender, RoutedEventArgs e)
    {
        if (mode == DialogMode.Remove)
        {
            DialogResult = true;
            return;
        }
        if (!Profiles.ValidName(Label)) Validation.Text = "用字母、汉字或数字开头，可包含空格、点、括号、短横线和下划线。";
        else if (profiles.HasName(Label, editing?.Id)) Validation.Text = "该别名已存在。";
        else if (Existing.IsChecked == true && (!Profiles.IsLocal(folder) || !Directory.Exists(folder)))
            Validation.Text = "请选择已有的本地目录。";
        else if (LinkedHome != null && profiles.All.Any(p => Profiles.SamePath(p.Home, LinkedHome)))
            Validation.Text = "此目录已关联，直接在左栏切换即可。";
        else DialogResult = true;
    }
}
