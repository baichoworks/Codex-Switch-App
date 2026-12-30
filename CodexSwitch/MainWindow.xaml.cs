using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodexSwitch;

internal sealed class AccountItem : INotifyPropertyChanged
{
    private static readonly string[] Fills = { "#D8E4FF", "#CCF2EB", "#EBE1FF", "#FFE7D4", "#FBE0F0" };
    private static readonly string[] Colors = { "#345EDD", "#087F74", "#7953BD", "#AD561C", "#AD4481" };

    private readonly int color;
    public Profile Profile { get; set; }
    public Snapshot Data { get; set; } = new();
    public AccountCard? Card { get; set; }
    public bool OnDesktop { get; set; }
    public bool Loading { get; set; }
    public bool Signing { get; set; }
    public bool Busy => Loading || Signing;
    public string Label => Profile.Name;
    public string Letter => Label[..1].ToUpperInvariant();
    public string Tint => Fills[color];
    public string Ink => Colors[color];
    public string Location => Profile.Home;
    public string Detail => Signing ? "等待终端完成…" : Data.Email ??
        (Loading && !Data.AccountRead ? "读取中…" : !Data.LoggedIn && Card?.Email != null ? "记录 · " + Card.Email : Data.PlanLabel);
    public Visibility Badge => OnDesktop ? Visibility.Visible : Visibility.Collapsed;

    public AccountItem(Profile profile, int index)
    {
        Profile = profile;
        color = index % Fills.Length;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public void Update() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

public partial class MainWindow : Window
{
    private readonly Profiles profiles;
    private readonly SemaphoreSlim workers = new(3);
    private readonly CancellationTokenSource closing = new();
    private readonly bool interactive;
    private string? cli;
    private bool ready;
    private AccountItem? Current => Accounts.SelectedItem as AccountItem;
    internal ObservableCollection<AccountItem> Rows { get; } = new();

    internal MainWindow(Profiles profiles, bool interactive = true, IDesktop? testDesktop = null)
    {
        this.profiles = profiles;
        this.interactive = interactive;
        InitializeComponent();
        foreach (var p in profiles.All) Rows.Add(new AccountItem(p, Rows.Count) { Card = profiles.Card(p) });
        LocateClients(testDesktop);
        Accounts.ItemsSource = Rows;
        Accounts.SelectedItem = Rows.First(r => r.Profile.Id == profiles.Selected);
        ready = true;
        Display();
        if (interactive)
        {
            Width = Math.Min(Width, SystemParameters.WorkArea.Width);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height);
            Loaded += (_, _) =>
            {
                RefreshProfiles(startup: true);
                Activated += OnReturn;
            };
            Closed += (_, _) => closing.Cancel();
        }
    }

    private void Save()
    {
        if (!interactive) return;
        try { profiles.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Alert("无法保存本地设置。请检查管理器目录的写入权限。\n" + profiles.Root);
        }
    }

    private void SelectProfile(object sender, SelectionChangedEventArgs args)
    {
        if (!ready || Current == null) return;
        profiles.Selected = Current.Profile.Id;
        Query.Clear();
        Combined.IsChecked = false;
        ActiveTab.IsChecked = true;
        Display();
        Save();
    }

    private void RefreshAll(object? sender, RoutedEventArgs args) => RefreshProfiles(startup: false);

    private void RefreshProfiles(bool startup)
    {
        if (switching || Rows.Any(r => r.Busy)) return;
        if (!startup) LocateClients();
        foreach (var row in Rows.ToArray())
            _ = Refresh(row, identityOnly: startup && row.Profile.ImportStamp != null && !row.OnDesktop);
    }

    private async Task Refresh(AccountItem row, bool identityOnly = false)
    {
        if (row.Busy) return;
        row.Loading = true;
        row.Data = new();
        row.Update();
        var path = cli;
        var target = row.Profile;
        var ct = closing.Token;
        var progress = new Progress<Snapshot>(partial =>
        {
            if (row.Loading && !ct.IsCancellationRequested) Show(row, partial);
        });
        Display();
        try
        {
            if (path == null)
            {
                row.Data = new() { Note = "未找到配套 CLI，账号与用量暂不可读" };
                return;
            }
            if (!Directory.Exists(target.Home))
            {
                row.Data = target.Id == "default"
                    ? new() { AccountRead = true, ActiveCount = 0, ArchiveCount = 0 }
                    : new() { Note = "关联目录不存在，请检查目录位置" };
                return;
            }
            await workers.WaitAsync(ct);
            try
            {
                row.Data = await Task.Run(async () =>
                {
                    await using var api = new AppServer(path, profiles.Root, target);
                    await api.Initialize(target, ct);
                    if (identityOnly) return await Sync.ReadIdentity(api, ct);
                    return await Sync.Read(api, target, ((IProgress<Snapshot>)progress).Report, ct);
                }, ct);
            }
            finally { workers.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            row.Data = row.Data with { Note = error switch
            {
                TimeoutException => "CLI 响应超时，请按 F5 重试",
                InvalidDataException => "CLI 返回的目录或数据格式不匹配",
                UnauthorizedAccessException or Win32Exception => "CLI 或目录无法访问，请检查权限",
                _ => "Codex 读取失败，请检查 CLI 版本和目录配置"
            }};
        }
        finally
        {
            row.Loading = false;
            if (!ct.IsCancellationRequested) Show(row, row.Data);
        }
    }

    private void Show(AccountItem row, Snapshot data)
    {
        // account/read arrives before the potentially long history and usage queries.
        if (AccountCard.From(data) is AccountCard card && row.Card != card)
        {
            try
            {
                profiles.Remember(row.Profile, card);
                row.Card = card;
                Save();
            }
            catch (CryptographicException)
            {
                data = data with { Note = "已读取账号，但无法加密保存账号资料" };
            }
        }
        row.Data = data;
        row.Update();
        if (row == Current || Combined.IsChecked == true) Display();
        else ControlsState();
    }

    private void ControlsState()
    {
        var row = Current;
        if (row == null) return;
        bool busy = Rows.Any(r => r.Busy);
        bool found = cli != null;
        RefreshBtn.IsEnabled = !busy;
        bool authBusy = Rows.Any(r => r.Signing);
        WebLogin.IsEnabled = Device.IsEnabled = found && !row.Loading && !authBusy && row.Data.AccountRead && !row.Data.LoggedIn;
        SignOut.IsEnabled = found && !row.Loading && !authBusy && row.Data.LoggedIn;
        NewCli.IsEnabled = found && !authBusy && row.Data.LoggedIn;
        RemoveLink.IsEnabled = !row.Busy && !row.Profile.BuiltIn && !row.OnDesktop;
        ExportAuth.IsEnabled = !row.Busy && !switching;
        Edit.IsEnabled = !row.Busy;
        DesktopControls(row, authBusy);
        var note = row.Data.Note;
        var status = row.Signing ? "请在 Codex 终端或浏览器中完成操作" :
            row.Loading ? "正在读取账号、会话和用量…" :
            note ?? (row.Data.IdentityOnly ? "已识别本地登录 · 按 F5 读取用量和会话" :
                row.Data.At.HasValue ? "上次刷新  " + row.Data.At.Value.ToString("HH:mm:ss") : "等待登录");
        if (busy && !row.Busy) status += $"   ·   另有 {Rows.Count(r => r.Busy)} 个账号处理中";
        Status.Text = status;
        Status.ToolTip = status;
        Status.Foreground = note == null ? Brush("Muted") : Brushes.DarkGoldenrod;
    }

    private Brush Brush(string key) => (Brush)FindResource(key);
    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    internal void Display()
    {
        if (Current is not AccountItem row) return;
        row.Update();
        ProfileCount.Text = Rows.Count.ToString();
        var info = row.Data;
        Heading.Text = row.Label;
        Heading.ToolTip = row.Location;
        PlanTag.Text = !info.AccountRead && row.Loading ? "读取中" : info.PlanLabel;
        PlanTag.ToolTip = info.PlanLabel;
        TagBox.Background = info.LoggedIn ? Brush("Ice") : Brush("Rule");
        PlanTag.Foreground = Brush(info.LoggedIn ? "Blue" : "Mid");
        var identity = string.Join("  ·  ", new[] { info.Email, info.Workspace }.Where(s => s != null));
        Identity.Text = identity.Length > 0 ? identity : info.LoggedIn ? info.PlanLabel + "  ·  本地配置" :
            row.Card is AccountCard card ? "账号记录：" + card.Summary() + (info.AccountRead ? "  ·  需登录" : "  ·  待核对") :
            !info.AccountRead ? (row.Loading ? "正在连接本地 Codex…" : info.Note ?? "未连接到 Codex") :
            "在桌面版完成登录，返回这里自动读取账号";
        Identity.ToolTip = Identity.Text;
        ControlsState();

        var hasQuota = info.Primary != null || info.Secondary != null;
        Meters.Visibility = Visible(hasQuota);
        EmptyQuota.Visibility = Visible(!hasQuota);
        var waiting = row.Loading && (!info.AccountRead || info.IsChatGpt);
        QuotaMessage.Text = waiting ? "正在读取额度…" : !info.AccountRead ? "未获取账号信息" :
            !info.LoggedIn ? "登录后查看额度及重置时间" : !info.IsChatGpt ? "此登录方式不提供订阅额度" :
            info.IdentityOnly ? "按 F5 读取订阅额度" : "服务暂未返回额度";
        SetMeter(info.Primary, "主窗口", FirstPeriod, FirstPercent, FirstBar, FirstReset, Brush("Blue"));
        SetMeter(info.Secondary, "次窗口", SecondPeriod, SecondPercent, SecondBar, SecondReset, Brush("Teal"));
        DrawActivity(info, waiting);
        UpdateThreads();
    }

    private static void SetMeter(Quota? q, string name, TextBlock title, TextBlock percent,
                                ProgressBar bar, TextBlock reset, Brush color)
    {
        title.Text = q?.Period(name) ?? name;
        percent.Text = q != null ? $"{q.Percent}%" : "—";
        bar.Value = Math.Min(q?.Percent ?? 0, 100);
        bar.Foreground = q?.Percent >= 90 ? Brushes.DarkOrange : color;
        reset.Text = q?.Reset?.ToLocalTime().ToString("MM-dd HH:mm  重置") ?? "暂无重置时间";
    }

    private void DrawActivity(Snapshot info, bool waiting)
    {
        LifetimeLabel.Text = info.Lifetime?.ToString("N0") ?? "—";
        LifetimeLabel.FontSize = LifetimeLabel.Text.Length > 14 ? 17 : 23;
        LifetimeLabel.ToolTip = info.Peak.HasValue ? $"单日峰值  {info.Peak:N0} Token" : "服务返回的累计 Token";
        StreakLabel.Text = info.Streak.HasValue ? $"连续使用 {info.Streak} 天" : "";
        var today = DateTime.UtcNow.Date;
        var start = today.AddDays(-13);
        var values = info.Days.Where(p => p.Key >= start && p.Key <= today).ToArray();
        Plot.Visibility = Axis.Visibility = Visible(values.Length != 0);
        NoDaily.Visibility = Visible(values.Length == 0);
        NoDaily.Text = waiting ? "正在读取用量…" : info.IdentityOnly && info.IsChatGpt ? "按 F5 读取用量" : "暂无每日用量";
        Chart.Children.Clear();
        if (values.Length == 0) return;
        LeftDate.Text = start.ToString("MM/dd");
        MidDate.Text = start.AddDays(7).ToString("MM/dd");
        RightDate.Text = today.ToString("MM/dd");
        double max = Math.Max(1, values.Max(p => p.Value));
        for (var i = 0; i < 14; i++)
        {
            var day = start.AddDays(i);
            var exists = info.Days.TryGetValue(day, out var count);
            var container = new Grid
            {
                Background = Brushes.Transparent,
                ToolTip = day.ToString("yyyy-MM-dd") + "   " + (exists ? $"{count:N0} Token" : "暂无数据")
            };
            container.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                CornerRadius = new CornerRadius(4, 4, 1, 1),
                Background = exists ? i == 13 ? Brush("Blue") : new SolidColorBrush(Color.FromRgb(128, 157, 250))
                                    : Brush("Rule"),
                Height = exists ? Math.Max(2, count / max * 72) : 2,
                Margin = new Thickness(4, 0, 4, 0)
            });
            Chart.Children.Add(container);
        }
    }

    private void Filter(object sender, RoutedEventArgs args)
    {
        if (ready) UpdateThreads();
    }

    private void UpdateThreads()
    {
        var row = Current;
        if (row == null) return;
        bool archived = ArchivedTab.IsChecked == true;
        string query = Query.Text.Trim();
        Hint.Visibility = Visible(Query.Text.Length == 0);
        bool all = Combined.IsChecked == true;
        var source = all ? Rows.SelectMany(r => r.Data.Threads) : row.Data.Threads;
        var conversations = source.Where(t => t.Archived == archived && t.Matches(query))
            .OrderByDescending(t => t.Updated).ToArray();
        bool unread = !all && (archived ? row.Data.ArchiveCount : row.Data.ActiveCount) is null;
        CountLabel.Text = unread && conversations.Length == 0 ? "—" : conversations.Length.ToString();
        Threads.ItemsSource = conversations;
        EmptyList.Visibility = Visible(conversations.Length == 0);
        EmptyMessage.Text = (all ? Rows.Any(r => r.Loading) : row.Loading) ? "正在读取本地会话…"
            : query.Length != 0 ? "没有匹配的会话或项目"
            : !all && row.Data.IdentityOnly ? "按 F5 读取本地会话"
            : unread ? "暂时无法读取会话"
            : archived ? "没有已归档会话" : "暂无会话，可在桌面版中新建";
    }

    private void OnShortcut(object sender, KeyEventArgs e)
    {
        if (switching) return;
        if (e.Key == Key.F5) RefreshAll(this, e);
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Query.Focus();
            Query.SelectAll();
            e.Handled = true;
        }
    }

    private void ThreadKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.OriginalSource is not Button && Threads.SelectedItem is Conversation t && t.CanResume)
        {
            e.Handled = true;
            ResumeThread(t);
        }
    }
}
