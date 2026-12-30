using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace CodexSwitch;

// Separate from the portable account manifest. No login content is returned to
// the view, stored in preferences, printed in errors, or passed as arguments.
internal sealed class LoginFiles : IDisposable
{
    public const string Extension = ".cslogin";
    private const int MaxLogin = 128 * 1024;
    private const int MaxBackup = 20 * 1024 * 1024;
    private const int Limit = 100;
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("CodexSwitch/login-backup/v1");
    private sealed record Member(string Name, byte[] Content);
    private readonly List<Member> members = new();
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    public int Count => members.Count;
    public int Duplicates { get; private set; }
    public List<string> Issues { get; } = new();

    public static string SuggestedFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch) ? '_' : ch);
        var safe = sb.ToString().Trim(' ', '.');
        if (safe.Length == 0) safe = "account";
        return safe + "-auth.json";
    }

    private static string AliasFromFileName(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (stem.EndsWith("-auth", StringComparison.OrdinalIgnoreCase) && stem.Length > 5)
        {
            var candidate = stem[..^5].Trim();
            if (Profiles.ValidName(candidate)) return candidate;
        }
        return "导入账号";
    }

    private static string LocalPath(string path)
    {
        if (!Profiles.IsLocal(path) || path.IndexOf(':', 2) >= 0) throw new InvalidDataException();
        path = Path.GetFullPath(path);
        if (new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException();
        return path;
    }

    private static byte[] ReadFile(string path, int max)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length <= 0 || input.Length > max) throw new InvalidDataException();
        var data = new byte[(int)input.Length];
        try
        {
            int offset = 0;
            while (offset < data.Length)
            {
                int n = input.Read(data, offset, data.Length - offset);
                if (n == 0) throw new EndOfStreamException();
                offset += n;
            }
            return data;
        }
        catch { CryptographicOperations.ZeroMemory(data); throw; }
    }

    private static int Preamble(byte[] data) => data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;

    private static void Check(Member member)
    {
        if (member == null || !Profiles.ValidName(member.Name) ||
            member.Content is not { Length: > 0 and <= MaxLogin }) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(member.Content.AsMemory(Preamble(member.Content)),
            new JsonDocumentOptions { MaxDepth = 16 });
        var root = doc.RootElement;
        // Only distinguish a login cache from other JSON. Do not decode its tokens
        // or infer an identity/expiry; account/read is authoritative for display.
        static bool Present(JsonElement value) => value.ValueKind == JsonValueKind.String && !value.ValueEquals("");
        if (!Present(root.Field("tokens").Field("access_token")) && !Present(root.Field("OPENAI_API_KEY")))
            throw new InvalidDataException();
    }

    private static string Stamp(Member item) => Convert.ToHexString(
        SHA256.HashData(item.Content.AsSpan(Preamble(item.Content))));

    // A later sign-in or token rotation can replace the original cache. Do not
    // mistake an old import receipt for proof that its file is still present.
    private static string ReceiptPurpose(Profile profile) => "import:" + profile.Id + ":" +
        File.GetLastWriteTimeUtc(Path.Combine(profile.Home, "auth.json")).Ticks;

    private static Member[] Unpack(string path)
    {
        var input = ProtectedData.Unprotect(ReadFile(path, MaxBackup), Purpose, DataProtectionScope.CurrentUser);
        try
        {
            using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 3 });
            if (json.RootElement.ValueKind != JsonValueKind.Array ||
                json.RootElement.GetArrayLength() is < 1 or > Limit) throw new InvalidDataException();
            return JsonSerializer.Deserialize<Member[]>(input) ?? throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    private static void Clear(IEnumerable<Member> entries)
    {
        foreach (var entry in entries)
            if (entry?.Content != null) CryptographicOperations.ZeroMemory(entry.Content);
    }

    // Only explicit file selections. Never enumerate directories, import config.toml,
    // or turn the directory containing a downloaded file into a trusted CODEX_HOME.
    public static LoginFiles Load(IReadOnlyList<string> paths, IReadOnlyList<Profile> known)
    {
        if (paths.Count is < 1 or > Limit) throw new InvalidDataException();
        var batch = new LoginFiles();
        try
        {
            foreach (var p in known)
                if (p.ImportStamp != null && File.Exists(Path.Combine(p.Home, "auth.json")) &&
                    LocalValue.Read(p.ImportStamp, ReceiptPurpose(p)) is string stamp) batch.seen.Add(stamp);

            for (int index = 0; index < paths.Count; index++)
            {
                var file = "第 " + (index + 1) + " 个文件：";
                Member[]? read = null;
                try
                {
                    var path = LocalPath(paths[index]);
                    var ext = Path.GetExtension(path);
                    if (ext.Equals(Extension, StringComparison.OrdinalIgnoreCase)) read = Unpack(path);
                    else if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (Path.GetFileName(path).Equals("auth.json", StringComparison.OrdinalIgnoreCase) &&
                            known.Any(p => Profiles.SamePath(p.Home, Path.GetDirectoryName(path)!)))
                        {
                            batch.Duplicates++;
                            continue;
                        }
                        read = new[] { new Member(AliasFromFileName(path), ReadFile(path, MaxLogin)) };
                    }
                    else throw new InvalidDataException();
                    foreach (var item in read) Check(item);
                    if (batch.Count + read.Length > Limit) throw new InvalidDataException();
                    foreach (var item in read)
                    {
                        if (batch.seen.Add(Stamp(item))) batch.members.Add(item);
                        else { batch.Duplicates++; CryptographicOperations.ZeroMemory(item.Content); }
                    }
                    read = null; // ownership moved to batch
                }
                catch (CryptographicException) { batch.Issues.Add(file + "备份损坏或不属于当前 Windows 用户"); }
                catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException)
                { batch.Issues.Add(file + "格式或大小不符，请选择 Codex 登录文件或本机加密备份"); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { batch.Issues.Add(file + "文件无法读取，请检查权限和占用"); }
                finally { if (read != null) Clear(read); }
            }
            return batch;
        }
        catch { batch.Dispose(); throw; }
    }

    private static void Restrict(string directory)
    {
        var folder = new DirectoryInfo(directory);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (folder.Parent!.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
        using var identity = WindowsIdentity.GetCurrent();
        var rules = new DirectorySecurity();
        rules.SetAccessRuleProtection(true, false);
        rules.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        folder.SetAccessControl(rules);
    }

    // Create only brand-new managed homes. No existing login is replaced, even
    // when restoring an old backup with the same alias.
    public Profile[] Commit(Profiles profiles)
    {
        if (Count == 0 || profiles.All.Count + Count > Limit) throw new InvalidDataException();
        var start = profiles.All.Count;
        var written = new List<string>();
        try
        {
            foreach (var item in members)
            {
                var name = Transfer.UniqueName(item.Name, profiles.All.Select(p => p.Name));
                var p = profiles.Add(name);
                Restrict(p.Home);
                var path = Path.Combine(p.Home, "auth.json");
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    written.Add(path);
                    stream.Write(item.Content.AsSpan(Preamble(item.Content)));
                    stream.Flush(true);
                }
                profiles.All[^1] = p with { ImportStamp = LocalValue.Seal(Stamp(item), ReceiptPurpose(p)) };
            }
            profiles.Save();
            return profiles.All.Skip(start).ToArray();
        }
        catch
        {
            var added = profiles.All.Skip(start).ToArray();
            profiles.All.RemoveRange(start, added.Length);
            foreach (var p in added)
            {
                if (p.Home != Path.Combine(profiles.Root, "homes", p.Id)) continue;
                var path = Path.Combine(p.Home, "auth.json");
                try
                {
                    if (written.Contains(path)) File.Delete(path);
                    Directory.Delete(p.Home, recursive: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    // Only the profiles checked by the user in the backup dialog are opened.
    // Encrypt the whole bundle, including its aliases, before any disk write.
    public static void Backup(IReadOnlyList<Profile> known, IReadOnlyList<Profile> selected, string destination)
    {
        destination = LocalPath(destination);
        if (!Path.GetExtension(destination).Equals(Extension, StringComparison.OrdinalIgnoreCase) ||
            selected.Count is < 1 or > Limit || selected.Any(p => !known.Contains(p)) ||
            selected.Distinct().Count() != selected.Count) throw new InvalidDataException();
        if (File.Exists(destination)) throw new IOException();
        using var batch = new LoginFiles();
        foreach (var p in selected)
        {
            var path = LocalPath(Path.Combine(p.Home, "auth.json"));
            var member = new Member(p.Name, ReadFile(path, MaxLogin));
            batch.members.Add(member);
            Check(member);
        }
        var plain = JsonSerializer.SerializeToUtf8Bytes(batch.members);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, Purpose, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(encrypted);
            File.Move(temp, destination, overwrite: false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Export a single account's validated raw auth.json so it can be imported on another computer.
    public static void ExportRawFile(IReadOnlyList<Profile> known, Profile selected, string destination)
    {
        destination = LocalPath(destination);
        if (!Path.GetExtension(destination).Equals(".json", StringComparison.OrdinalIgnoreCase) ||
            !known.Contains(selected)) throw new InvalidDataException();
        if (File.Exists(destination)) throw new IOException();
        using var batch = new LoginFiles();
        var source = LocalPath(Path.Combine(selected.Home, "auth.json"));
        var member = new Member(selected.Name, ReadFile(source, MaxLogin));
        batch.members.Add(member);
        Check(member);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(member.Content.AsSpan(Preamble(member.Content)));
                output.Flush(true);
            }
            File.Move(temp, destination, overwrite: false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Export one or more accounts' validated raw auth.json files into a new subfolder for cross-device import.
    public static string ExportRawBatch(IReadOnlyList<Profile> known, IReadOnlyList<Profile> selected, string parentDirectory)
    {
        parentDirectory = LocalPath(parentDirectory);
        if (!Directory.Exists(parentDirectory) ||
            (File.GetAttributes(parentDirectory) & FileAttributes.ReparsePoint) != 0 ||
            selected.Count is < 1 or > Limit || selected.Any(p => !known.Contains(p)) ||
            selected.Distinct().Count() != selected.Count) throw new InvalidDataException();

        using var batch = new LoginFiles();
        foreach (var p in selected)
        {
            var source = LocalPath(Path.Combine(p.Home, "auth.json"));
            var member = new Member(p.Name, ReadFile(source, MaxLogin));
            batch.members.Add(member);
            Check(member);
        }

        var baseName = $"CodexSwitch-auth-{DateTime.Now:yyyyMMdd-HHmmss}";
        var exportDir = Path.Combine(parentDirectory, baseName);
        for (int suffix = 2; Directory.Exists(exportDir) || File.Exists(exportDir); suffix++)
            exportDir = Path.Combine(parentDirectory, $"{baseName}-{suffix}");

        Directory.CreateDirectory(exportDir);
        var written = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var member in batch.members)
            {
                var fileName = SuggestedFileName(member.Name);
                var stem = fileName[..^"-auth.json".Length];
                for (int i = 2; !used.Add(fileName); i++)
                    fileName = $"{stem}-{i}-auth.json";
                var target = Path.Combine(exportDir, fileName);
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                written.Add(target);
                output.Write(member.Content.AsSpan(Preamble(member.Content)));
                output.Flush(true);
            }
            return exportDir;
        }
        catch
        {
            foreach (var file in written)
                try { if (File.Exists(file)) File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { if (Directory.Exists(exportDir)) Directory.Delete(exportDir, recursive: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public void Dispose()
    {
        Clear(members);
        members.Clear();
        seen.Clear();
    }
}
