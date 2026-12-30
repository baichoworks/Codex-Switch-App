using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexSwitch;

internal enum ActionKind { Login, DeviceLogin, Logout, New, Resume, Server }

internal static class CodexCli
{
    public static string? Locate(string? chosen = null, string? desktop = null)
    {
        if (chosen != null) return IsCli(chosen) ? chosen : null;
        if (desktop != null && DesktopInstall.BundledCli(desktop) is string bundled) return bundled;
        foreach (var app in DesktopInstall.Folders())
        {
            var exe = Path.Combine(app, "resources", "codex.exe");
            if (IsCli(exe)) return exe;
        }

        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            var folder = entry.Trim().Trim('"');
            if (!Profiles.IsLocal(folder)) continue;
            var path = Path.Combine(folder, "codex.exe");
            if (IsCli(path) && !Profiles.SamePath(folder, Environment.CurrentDirectory)) return path;
            // npm installs a .cmd wrapper. Run the native executable instead of a shell.
            var module = Path.Combine(folder, "node_modules", "@openai", "codex");
            foreach (var baseDir in new[] { module, Path.Combine(module, "node_modules", "@openai", "codex-win32-x64") })
            {
                var native = Path.Combine(baseDir, "vendor", "x86_64-pc-windows-msvc", "codex", "codex.exe");
                if (IsCli(native) && !Profiles.SamePath(folder, Environment.CurrentDirectory)) return native;
            }
        }
        return null;
    }

    public static bool IsCli(string path) => Profiles.IsLocal(path) &&
        Path.GetFileName(path).Equals("codex.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
        && !DesktopInstall.IsDesktop(path);

    internal static void UseHome(ProcessStartInfo info, Profile profile)
    {
        info.Environment["CODEX_HOME"] = profile.Home;
        // Only Codex's own login for this home should select the account.
        foreach (var name in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN", "OPENAI_IDENTITY_TOKEN_FILE",
                     "CODEX_THREAD_ID", "CODEX_SESSION_ID", "CODEX_INTERNAL_ORIGINATOR_OVERRIDE",
                     "CODEX_ELECTRON_USER_DATA_PATH", "CODEX_CLI_PATH", "CODEX_ELECTRON_AGENT_RUN_ID" })
            info.Environment.Remove(name);
    }

    public static ProcessStartInfo Command(string exe, string workingDir, Profile profile, ActionKind kind,
                                          string? project = null, Conversation? thread = null)
    {
        if (!IsCli(exe)) throw new FileNotFoundException();
        var hidden = kind == ActionKind.Server;
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = hidden,
            RedirectStandardInput = hidden,
            RedirectStandardOutput = hidden,
            RedirectStandardError = hidden
        };
        UseHome(info, profile);

        var args = info.ArgumentList;
        switch (kind)
        {
            case ActionKind.Server:
                info.StandardInputEncoding = new UTF8Encoding(false);
                info.StandardOutputEncoding = Encoding.UTF8;
                args.Add("app-server"); // stdio transport, no network listener
                break;
            case ActionKind.Login:
            case ActionKind.DeviceLogin:
                args.Add("login");
                if (kind == ActionKind.DeviceLogin) args.Add("--device-auth");
                break;
            case ActionKind.Logout:
                args.Add("logout");
                break;
            case ActionKind.Resume:
            case ActionKind.New:
                if (!Profiles.IsLocal(project) || !Directory.Exists(project)) throw new DirectoryNotFoundException();
                if (kind == ActionKind.Resume)
                {
                    if (thread == null || thread.Owner.Id != profile.Id ||
                        !Profiles.SamePath(thread.Owner.Home, profile.Home) || !thread.CanResume)
                        throw new InvalidOperationException("会话与账号不匹配");
                    args.Add("resume");
                }
                args.Add("--no-daemon");
                args.Add("-C");
                args.Add(project!);
                if (kind == ActionKind.Resume) args.Add(thread!.Id);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
        return info;
    }

    public static Process Launch(string exe, string root, Profile profile, ActionKind kind,
                                 string? project = null, Conversation? thread = null)
    {
        if (!Directory.Exists(profile.Home)) throw new DirectoryNotFoundException();
        var start = Command(exe, root, profile, kind, project, thread);
        return Process.Start(start) ?? throw new InvalidOperationException();
    }
}

internal interface ICodex
{
    Task<JsonElement> Request(string method, object args, CancellationToken stop);
}

internal sealed class RpcException : Exception
{
    public int? Code { get; }
    public RpcException(int? code) : base("Codex RPC error") => Code = code;
}

// Private JSONL transport. No interactive login data is routed over this connection.
internal sealed class AppServer : ICodex, IAsyncDisposable
{
    private readonly Process process;
    private int serial;
    private Task<string?>? pending;

    public AppServer(string exe, string root, Profile profile)
    {
        process = CodexCli.Launch(exe, root, profile, ActionKind.Server);
        process.ErrorDataReceived += (_, _) => { }; // Drain without collecting potentially sensitive diagnostics.
        process.BeginErrorReadLine();
    }

    public async Task Initialize(Profile profile, CancellationToken stop)
    {
        var response = await Request("initialize", new
        {
            clientInfo = new { name = "codex_switch_local", title = "Codex Switch", version = "2.1.0" }
        }, stop);
        if (response.Text("codexHome", 32000) is string home && !Profiles.SamePath(home, profile.Home))
            throw new InvalidDataException("Codex 目录不匹配");
        await process.StandardInput.WriteLineAsync("{\"method\":\"initialized\",\"params\":{}}").WaitAsync(stop);
    }

    public async Task<JsonElement> Request(string method, object args, CancellationToken stop)
    {
        if (method is not ("initialize" or "account/read" or "thread/list" or "account/rateLimits/read" or "account/usage/read"))
            throw new ArgumentException(nameof(method));
        var id = ++serial;
        var request = JsonSerializer.Serialize(new { method, id, @params = args });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(method == "initialize" ? 20 : 12));
        try
        {
            await process.StandardInput.WriteLineAsync(request).WaitAsync(timeout.Token);
            while (true)
            {
                // A timed-out request may still deliver a response. Keep one outstanding read and match by id.
                pending ??= process.StandardOutput.ReadLineAsync();
                var line = await pending.WaitAsync(timeout.Token);
                pending = null;
                if (line == null) throw new EndOfStreamException();
                if (line.Length == 0) continue;
                using var doc = JsonDocument.Parse(line);
                var msg = doc.RootElement;
                var key = msg.Field("id");
                if (msg.Field("method").ValueKind != JsonValueKind.Undefined ||
                    key.ValueKind != JsonValueKind.Number || !key.TryGetInt32(out var number) || number != id) continue;
                var code = msg.Field("error").Field("code");
                if (msg.Field("error").ValueKind == JsonValueKind.Object)
                    throw new RpcException(code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var c) ? c : null);
                if (msg.Field("result").ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                return msg.Field("result").Clone();
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException(); }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { process.Dispose(); }
    }
}
