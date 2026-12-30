using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace CodexSwitch;

// Never persist RPC payloads or threads. Only the small display card is cached, under DPAPI.
internal sealed record Profile(string Id, string Name, string Home, bool BuiltIn = false,
    string? ImportStamp = null);

internal sealed class Profiles
{
    private sealed record Preferences(List<Profile> Entries, string Selected, string? Cli, string? LastFolder,
        string? Desktop = null, DesktopSession? LastLaunch = null, Dictionary<string, string>? Cards = null);
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;
    private readonly string file;
    public string Root { get; }
    public List<Profile> All { get; } = new();
    public Profile Native => All.FirstOrDefault(p => p.Id == "environment") ?? All[0];
    public string Selected { get; set; } = "default";
    public string? Cli { get; set; }
    public string? Desktop { get; set; }
    public DesktopSession? LastLaunch { get; set; }
    public string? LastFolder { get; set; }
    private readonly Dictionary<string, string> cards = new();

    public static Profiles Open() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexSwitch"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"),
        Environment.GetEnvironmentVariable("CODEX_HOME"));

    internal Profiles(string root, string defaultHome, string? environmentHome)
    {
        Root = Path.GetFullPath(root);
        file = Path.Combine(Root, "profiles.json");
        Directory.CreateDirectory(Root);
        var saved = File.Exists(file)
            ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(file)) ?? throw new InvalidDataException()
            : new Preferences(new(), "", null, null);
        if (saved.Entries is null || saved.Entries.Any(p => p is null || !ValidName(p.Name)))
            throw new InvalidDataException();

        void BuiltIn(string id, string label, string path)
        {
            var name = saved.Entries.FirstOrDefault(p => p.Id == id)?.Name ?? label;
            All.Add(new(id, name, Normalize(path), true));
        }
        BuiltIn("default", "本机默认", defaultHome);
        if (IsLocal(environmentHome) && !SamePath(defaultHome, environmentHome!))
            BuiltIn("environment", "环境目录", environmentHome!);

        var locations = new HashSet<string>(All.Select(p => FinalPath(p.Home) ?? p.Home), IgnoreCase);
        foreach (var p in saved.Entries.Where(p => !p.BuiltIn))
        {
            if (!Guid.TryParseExact(p.Id, "N", out _) || !IsLocal(p.Home) ||
                All.Any(a => a.Id == p.Id)) throw new InvalidDataException();
            if (locations.Add(FinalPath(p.Home) ?? Normalize(p.Home))) All.Add(p);
        }
        Selected = All.Any(a => a.Id == saved.Selected) ? saved.Selected : Native.Id;
        Cli = saved.Cli;
        Desktop = saved.Desktop;
        LastLaunch = saved.LastLaunch;
        LastFolder = saved.LastFolder;
        foreach (var p in All)
            if (saved.Cards?.TryGetValue(p.Id, out var value) == true && value is { Length: <= 16384 })
                cards[p.Id] = value;
    }

    public static bool IsLocal(string? path) => !string.IsNullOrWhiteSpace(path)
        && Regex.IsMatch(path, @"^[a-zA-Z]:[\\/]") && Path.IsPathFullyQualified(path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Substring(4) : path);
        return Path.TrimEndingDirectorySeparator(full);
    }

    private static string? FinalPath(string full)
    {
        // A zero-access directory handle resolves 8.3 names and junctions even when
        // the account cannot enumerate a parent directory. Never open a file inside it.
        if (!IsLocal(full) || !Directory.Exists(full)) return null;
        using var handle = CreateFile(full, 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buf = new StringBuilder(512);
        uint n = GetFinalPathNameByHandle(handle, buf, (uint)buf.Capacity, 0);
        if (n >= buf.Capacity && n <= 32768)
        {
            buf = new StringBuilder((int)n);
            n = GetFinalPathNameByHandle(handle, buf, (uint)buf.Capacity, 0);
        }
        return n > 0 && n < buf.Capacity ? buf.ToString() : null;
    }

    public static bool SamePath(string x, string y)
    {
        var a = Normalize(x);
        var b = Normalize(y);
        return IgnoreCase.Equals(a, b) || FinalPath(a) is string real && IgnoreCase.Equals(real, FinalPath(b));
    }

    public static bool ValidName(string? name) => name is not null && Regex.IsMatch(name,
        @"\A[\p{L}\p{Nd}][\p{L}\p{Nd} ._()（）·-]{0,29}\z") && name == name.Trim();

    public bool HasName(string name, string? except = null) =>
        All.Any(p => p.Id != except && IgnoreCase.Equals(p.Name, name));

    public Profile Add(string name, string? existingHome = null)
    {
        if (All.Count >= 100 || !ValidName(name) || HasName(name)) throw new InvalidDataException("数量超限或名称不可用");
        var id = Guid.NewGuid().ToString("N");
        var home = existingHome ?? Path.Combine(Root, "homes", id);
        if (!IsLocal(home) || (existingHome is not null &&
            (!Directory.Exists(home) || All.Any(p => SamePath(home, p.Home)))))
            throw new InvalidDataException("请选择尚未关联的本地 Codex 目录");
        if (existingHome is null) Directory.CreateDirectory(home);
        var p = new Profile(id, name, Normalize(home));
        All.Add(p);
        return p;
    }

    public AccountCard? Card(Profile p)
    {
        if (!cards.TryGetValue(p.Id, out var encrypted)) return null;
        var json = LocalValue.Read(encrypted, "card:" + p.Home);
        return json == null ? null : JsonSerializer.Deserialize<AccountCard>(json);
    }

    public void Remember(Profile p, AccountCard? card)
    {
        if (card == null) cards.Remove(p.Id);
        else cards[p.Id] = LocalValue.Seal(JsonSerializer.Serialize(card), "card:" + p.Home);
    }

    public string ManagedHome(Profile p) => Normalize(Path.Combine(Root, "homes", p.Id));
    public string DesktopData(Profile p) => Normalize(Path.Combine(Root, "desktop", p.Id));
    public bool IsManagedHome(Profile p) => !p.BuiltIn && SamePath(p.Home, ManagedHome(p));

    private static string Canonical(string path) => Normalize(FinalPath(path) ?? path);

    private static bool IsSameOrAncestor(string candidate, string target)
    {
        var a = Canonical(candidate);
        var b = Canonical(target);
        return IgnoreCase.Equals(a, b) ||
            (b.Length > a.Length && b.StartsWith(a, StringComparison.OrdinalIgnoreCase) &&
             (b[a.Length] == Path.DirectorySeparatorChar || b[a.Length] == Path.AltDirectorySeparatorChar));
    }

    private static bool IsProtectedFolder(string path)
    {
        var full = Canonical(path);
        if (Directory.GetParent(full) == null) return true;
        Environment.SpecialFolder[] protectedFolders =
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData
        };
        foreach (var special in protectedFolders)
        {
            var folder = Environment.GetFolderPath(special);
            if (!string.IsNullOrEmpty(folder) && IsSameOrAncestor(full, folder)) return true;
        }
        return false;
    }

    internal bool IsSafeToDelete(string path, Profile target)
    {
        if (target.BuiltIn || !IsLocal(path)) return false;
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        if (IsProtectedFolder(path)) return false;
        if (IsSameOrAncestor(path, Root) ||
            IsSameOrAncestor(path, Path.Combine(Root, "homes")) ||
            IsSameOrAncestor(path, Path.Combine(Root, "desktop"))) return false;
        foreach (var other in All)
            if (other.Id != target.Id && IsSameOrAncestor(path, other.Home)) return false;
        return true;
    }

    public bool CanDeleteFiles(Profile profile)
    {
        if (profile.BuiltIn || !All.Contains(profile)) return false;
        var home = Normalize(profile.Home);
        if (Directory.Exists(home) && !IsSafeToDelete(home, profile)) return false;
        var desktop = DesktopData(profile);
        if (Directory.Exists(desktop) && !IsSafeToDelete(desktop, profile)) return false;
        return true;
    }

    public string[] ValidateDeletion(Profile profile)
    {
        if (profile.BuiltIn || !All.Contains(profile)) throw new InvalidOperationException();
        var dirs = new List<string>();
        var home = Normalize(profile.Home);
        if (Directory.Exists(home))
        {
            if (!IsSafeToDelete(home, profile))
                throw new InvalidOperationException("为安全起见，不支持删除受保护的系统、管理器或共享目录。");
            dirs.Add(home);
        }
        var desktop = DesktopData(profile);
        if (Directory.Exists(desktop) && !dirs.Any(d => SamePath(d, desktop)))
        {
            if (!IsSafeToDelete(desktop, profile))
                throw new InvalidOperationException("桌面数据目录路径异常，已取消删除。");
            dirs.Add(desktop);
        }
        return dirs.ToArray();
    }

    public static void DeleteDirectories(IEnumerable<string> directories)
    {
        foreach (var dir in directories) DeleteDirectorySafe(dir);
    }

    private static void DeleteDirectorySafe(string root)
    {
        if (!Directory.Exists(root)) return;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("目录是符号链接或联接点，已拒绝递归删除。");
        var stack = new Stack<(string dir, bool visited)>();
        stack.Push((root, false));
        while (stack.Count > 0)
        {
            var (dir, visited) = stack.Pop();
            if (visited)
            {
                var attrs = File.GetAttributes(dir);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
                Directory.Delete(dir, recursive: false);
                continue;
            }
            stack.Push((dir, true));
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReparsePoint) == 0 && (attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                File.Delete(file);
            }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(sub, recursive: false);
                else
                    stack.Push((sub, false));
            }
        }
    }

    public void Remove(Profile profile, bool deleteFiles = false)
    {
        if (profile.BuiltIn || !All.Contains(profile)) throw new InvalidOperationException();
        if (deleteFiles) DeleteDirectories(ValidateDeletion(profile));
        All.Remove(profile);
        Remember(profile, null);
        if (LastLaunch?.ProfileId == profile.Id) LastLaunch = null;
        if (Selected == profile.Id) Selected = Native.Id;
        Save();
    }

    public void Save()
    {
        var state = new Preferences(All, Selected, Cli, LastFolder, Desktop, LastLaunch, cards);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state, Transfer.Json));
            File.Move(temp, file, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

internal static partial class Transfer
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };
    private const string Format = "codex-switch/names-v1";

    // Never serialize profiles or the JSON-RPC response as the transfer format.
    public static string Names(IEnumerable<Profile> profiles) =>
        JsonSerializer.Serialize(new { format = Format, names = profiles.Select(p => p.Name) }, Json);

    public static List<string> ReadNames(string input)
    {
        if (input.Length > 65536) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 3 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
            !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String ||
            format.GetString() != Format || !root.TryGetProperty("names", out var list) ||
            list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 100)
            throw new InvalidDataException();
        var names = new List<string>();
        foreach (var value in list.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || !Profiles.ValidName(value.GetString()))
                throw new InvalidDataException();
            names.Add(value.GetString()!);
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string Report(IEnumerable<(Profile profile, Snapshot snapshot)> rows)
    {
        var csv = new StringBuilder("账号别名,订阅或类型,累计Token,单日峰值Token,连续使用天数,主窗口分钟,主窗口已用%,主窗口重置时间,次窗口分钟,次窗口已用%,次窗口重置时间,本地会话,已归档,读取时间,状态\r\n");
        foreach (var (p, info) in rows)
        {
            var a = info.Primary;
            var b = info.Secondary;
            object?[] values = {p.Name, info.PlanLabel, info.Lifetime, info.Peak, info.Streak,
                a?.Minutes, a?.Percent, a?.Reset?.ToString("O"), b?.Minutes, b?.Percent,
                b?.Reset?.ToString("O"), info.ActiveCount, info.ArchiveCount, info.At?.ToString("O"),
                info.Note ?? info.Status};
            csv.AppendLine(string.Join(",", values.Select(CsvField)));
        }
        return csv.ToString();
    }

    private static string CsvField(object? value)
    {
        var s = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        if (s.TrimStart().Length > 0 && "=+-@".Contains(s.TrimStart()[0])) s = "'" + s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}
