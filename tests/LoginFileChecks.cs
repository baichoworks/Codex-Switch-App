using CodexSwitch;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;

internal static partial class Program
{
    // All files are artificial, local fixtures; none of these directories are
    // passed to the installed Codex application or its app-server.
    private static Profiles CheckLoginFiles(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "file transfer")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(dir, "native")).FullName;
        var suite = new Profiles(Path.Combine(dir, "manager"), home, null);
        var inputs = Directory.CreateDirectory(Path.Combine(dir, "inputs")).FullName;
        var fileA = Path.Combine(inputs, "auth.json");
        var fileB = Path.Combine(inputs, "other.json");
        var bad = Path.Combine(inputs, "bad.json");
        var large = Path.Combine(inputs, "large.json");
        var names = Path.Combine(inputs, "list.json");
        const string jsonA = "{\"tokens\":{\"access_token\":\"synthetic-not-a-session\"},\"extension\":true}";
        const string jsonB = "{\"OPENAI_API_KEY\":\"synthetic-not-a-key\"}";
        File.WriteAllText(fileA, jsonA, new UTF8Encoding(true));
        File.WriteAllText(fileB, jsonB);
        File.WriteAllText(bad, "{\"tokens\":");
        File.WriteAllText(large, new string('a', 128 * 1024 + 1));
        File.WriteAllText(names, Transfer.Names(suite.All));
        File.WriteAllText(Path.Combine(inputs, "config.toml"), "untrusted test input");

        using (var single = LoginFiles.Load(new[] { fileA }, suite.All))
        {
            Check(single.Count == 1 && suite.All.Count == 1, "single selection staged without writes");
            Check(!Directory.Exists(Path.Combine(suite.Root, "homes")), "cancel leaves no login directory");
        }
        using (var invalid = LoginFiles.Load(new[] { bad, names, large, @"\\server\share\auth.json",
            Path.Combine(inputs, "missing.json") }, suite.All))
        {
            Check(invalid.Count == 0 && invalid.Issues.Count == 5, "malformed, manifest, oversized, remote and missing");
            Check(!invalid.Issues.Any(i => i.Contains(root) || i.Contains("synthetic")), "no sensitive diagnostics");
        }
        Reject<InvalidDataException>(() => LoginFiles.Load(Enumerable.Repeat(fileA, 101).ToArray(), suite.All), "file count cap");
        using var batch = LoginFiles.Load(new[] { fileA, fileB, bad, fileA }, suite.All);
        Check(batch.Count == 2 && batch.Duplicates == 1 && batch.Issues.Count == 1, "mixed file import");
        var added = batch.Commit(suite);
        string Login(Profile p) => Path.Combine(p.Home, "auth.json");
        Check(added[0].Name != added[1].Name && added[0].Home != added[1].Home && added[0].Home != inputs,
            "import aliases and independent managed directories");
        Check(File.ReadAllBytes(Login(added[0])).SequenceEqual(Encoding.UTF8.GetBytes(jsonA)) &&
              File.ReadAllText(Login(added[1])) == jsonB, "copy only login content and remove UTF-8 BOM");
        Check(added.All(p => Directory.EnumerateFiles(p.Home).Count() == 1 &&
              new DirectoryInfo(p.Home).GetAccessControl().AreAccessRulesProtected), "private ACL, no adjacent config");
        Check(File.ReadAllText(fileA) == jsonA && File.ReadAllText(fileB) == jsonB && !File.Exists(Login(suite.Native)),
            "source and native home untouched");
        Check(!File.ReadAllText(Path.Combine(suite.Root, "profiles.json")).Contains("synthetic") &&
              !Transfer.Accounts(suite.All.Select(p => (p, suite.Card(p)))).Contains("synthetic"),
            "no credentials in preferences or account manifest");
        var reopened = new Profiles(suite.Root, home, null);
        using (var again = LoginFiles.Load(new[] { fileA, Login(added[1]) }, reopened.All))
            Check(again.Count == 0 && again.Duplicates == 2, "already imported, even after reload");
        File.SetLastWriteTimeUtc(Login(added[1]), DateTime.UtcNow.AddDays(-1));
        using (var updated = LoginFiles.Load(new[] { fileB }, reopened.All))
            Check(updated.Count == 1, "a replaced login no longer uses its old import receipt");

        var backup = Path.Combine(dir, "both.cslogin");
        LoginFiles.Backup(suite.All, added, backup);
        var cipher = File.ReadAllBytes(backup);
        Check(!Encoding.UTF8.GetString(cipher).Contains("synthetic") && !Encoding.UTF8.GetString(cipher).Contains("导入账号"),
            "backup is not plaintext");
        Reject<IOException>(() => LoginFiles.Backup(suite.All, added, backup), "no backup overwrite");
        Reject<InvalidDataException>(() => LoginFiles.Backup(suite.All, added, Path.Combine(dir, "plain.json")), "wrong extension");
        Reject<InvalidDataException>(() => LoginFiles.Backup(suite.All, new[] { added[0] with { Home = inputs } },
            Path.Combine(dir, "unknown.cslogin")), "unregistered profile");
        var one = Path.Combine(dir, "one.cslogin");
        LoginFiles.Backup(suite.All, new[] { added[1] }, one);
        using (var restore = LoginFiles.Load(new[] { one }, Array.Empty<Profile>()))
            Check(restore.Count == 1, "single account encrypted backup");
        var destination = new Profiles(Path.Combine(dir, "restored"), home, null);
        using (var restore = LoginFiles.Load(new[] { backup, one }, destination.All))
        {
            Check(restore.Count == 2 && restore.Duplicates == 1, "deduplicate combined backups");
            var result = restore.Commit(destination);
            Check(result.Select(p => p.Name).SequenceEqual(added.Select(p => p.Name)) &&
                  File.ReadAllText(Login(result[0])) == jsonA && File.ReadAllText(Login(result[1])) == jsonB,
                "encrypted restore retains aliases and exact contents");
        }
        cipher[cipher.Length / 2] ^= 1;
        var broken = Path.Combine(dir, "broken.cslogin");
        File.WriteAllBytes(broken, cipher);
        using (var damaged = LoginFiles.Load(new[] { broken }, Array.Empty<Profile>()))
            Check(damaged.Count == 0 && damaged.Issues.Count == 1, "reject tampered backup");
        var locked = new Profiles(Path.Combine(dir, "locked"), home, null);
        locked.Save();
        using (var hold = File.Open(Path.Combine(locked.Root, "profiles.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        using (var restore = LoginFiles.Load(new[] { backup }, locked.All))
        {
            try { restore.Commit(locked); throw new Exception("Expected a locked configuration to reject save"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { checks++; }
        }
        Check(locked.All.Count == 1 && !Directory.EnumerateFileSystemEntries(Path.Combine(locked.Root, "homes")).Any(),
            "no orphaned login files after failed save");

        // Raw auth.json single and batch export (cross-machine portable)
        var rawSingle = Path.Combine(dir, "团队-auth.json");
        LoginFiles.ExportRawFile(suite.All, added[0], rawSingle);
        Check(File.ReadAllBytes(rawSingle).SequenceEqual(Encoding.UTF8.GetBytes(jsonA)), "raw single auth.json export");
        Reject<IOException>(() => LoginFiles.ExportRawFile(suite.All, added[0], rawSingle), "no raw single overwrite");
        Reject<InvalidDataException>(() => LoginFiles.ExportRawFile(suite.All, added[0], Path.Combine(dir, "bad.cslogin")), "raw single wrong ext");
        Reject<InvalidDataException>(() => LoginFiles.ExportRawFile(suite.All, added[0] with { Home = inputs }, Path.Combine(dir, "u.json")), "raw single unregistered");
        var otherMachine = new Profiles(Path.Combine(dir, "other-machine"), home, null);
        using (var singleImport = LoginFiles.Load(new[] { rawSingle }, otherMachine.All))
        {
            Check(singleImport.Count == 1, "raw single import on another machine");
            var importedSingle = singleImport.Commit(otherMachine);
            Check(importedSingle[0].Name == "团队" && File.ReadAllText(Login(importedSingle[0])) == jsonA,
                "raw single import preserves alias and exact auth.json content");
        }

        var batchParent = Directory.CreateDirectory(Path.Combine(dir, "batch-export")).FullName;
        var batchDir1 = LoginFiles.ExportRawBatch(suite.All, added, batchParent);
        var batchDir2 = LoginFiles.ExportRawBatch(suite.All, added, batchParent);
        Check(Directory.Exists(batchDir1) && Directory.Exists(batchDir2) && !Profiles.SamePath(batchDir1, batchDir2),
            "batch export creates unique folders without overwriting");
        var exportedFiles = Directory.GetFiles(batchDir1, "*.json");
        Check(exportedFiles.Length == 2, "batch export writes one json per account");
        Reject<InvalidDataException>(() => LoginFiles.ExportRawBatch(suite.All, Array.Empty<Profile>(), batchParent), "empty batch");
        Reject<InvalidDataException>(() => LoginFiles.ExportRawBatch(suite.All, new[] { added[0], added[0] }, batchParent), "duplicate batch");
        var beforeFailedBatch = Directory.GetDirectories(batchParent).Length;
        Reject<IOException>(() => LoginFiles.ExportRawBatch(suite.All, new[] { added[0], suite.Native }, batchParent), "missing auth.json in batch");
        Check(Directory.GetDirectories(batchParent).Length == beforeFailedBatch, "failed batch creates no partial folder");
        var freshMachine = new Profiles(Path.Combine(dir, "fresh-machine"), home, null);
        using (var batchImport = LoginFiles.Load(exportedFiles, freshMachine.All))
        {
            Check(batchImport.Count == 2 && batchImport.Duplicates == 0 && batchImport.Issues.Count == 0,
                "batch raw auth.json import on another machine");
            var importedBatch = batchImport.Commit(freshMachine);
            var contents = importedBatch.Select(p => File.ReadAllText(Login(p))).OrderBy(s => s).ToArray();
            var expectedContents = new[] { jsonA, jsonB }.OrderBy(s => s).ToArray();
            Check(contents.SequenceEqual(expectedContents) &&
                  importedBatch.Select(p => p.Name).OrderBy(s => s).SequenceEqual(added.Select(p => p.Name).OrderBy(s => s)),
                "batch raw roundtrip preserves aliases and exact auth.json contents");
        }

        suite.Remember(added[0], new("chatgpt", "demo@example.com", "演示数据", "plus"));
        suite.Remember(added[1], new("apiKey", null, null, null));
        suite.Selected = added[0].Id;
        Console.WriteLine("PASS: synthetic login import, raw single/batch export, duplicate detection, ACL, DPAPI backup/restore and rollback");
        return suite;
    }

    private static void CheckLoginDialog(Profiles profiles, string? preview)
    {
        var import = new LoginDialog(null, profiles, LoginDialogMode.Import);
        Check(!import.Submit.IsEnabled && import.AllowDrop, "empty login picker");
        import.AddFiles(new[] { @"D:\示例\个人\auth.json", @"D:\示例\团队\auth.json", @"D:\示例\资料.csv" });
        import.AddFiles(new[] { @"D:\示例\个人\auth.json" });
        import.AddFiles(new[] { @"D:\示例\账号备份.cslogin" });
        Check(import.Submit.IsEnabled && import.Choices.Items.Count == 3, "queue dedup and multi-directory picker");
        var export = new LoginDialog(null, profiles, LoginDialogMode.ExportBackup);
        Check(!export.AllowDrop && export.Choices.Items.Count == 3 && export.CountText.Text.Contains("1 / 3"),
            "backup initially selects only the current account");
        var rawExport = new LoginDialog(null, profiles, LoginDialogMode.ExportAuth);
        Check(!rawExport.AllowDrop && rawExport.Choices.Items.Count == 3 && rawExport.CountText.Text.Contains("1 / 3") &&
              rawExport.Submit.Content.ToString()!.Contains("auth.json"),
            "raw export initially selects only the current account");
        rawExport.SelectAllBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(rawExport.CountText.Text.Contains("2 / 3") && rawExport.Submit.Content.ToString()!.Contains("批量导出 (2)"),
            "select all enables batch raw export for accounts with auth.json");
        var removeDialog = new ManagerDialog(null, profiles, DialogMode.Remove, profiles.All[1]);
        Check(!removeDialog.DeleteAllFiles && removeDialog.DeleteWarning.Visibility == Visibility.Collapsed &&
              removeDialog.Accept.Content.ToString() == "仅从列表移除",
            "remove dialog defaults to keeping files");
        removeDialog.DeleteFiles.IsChecked = true;
        removeDialog.DeleteFiles.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(removeDialog.DeleteAllFiles && removeDialog.DeleteWarning.Visibility == Visibility.Visible &&
              removeDialog.Accept.Content.ToString() == "移除并删除文件",
            "remove dialog toggles full file deletion warning");
        if (preview != null)
        {
            Render(import, Path.ChangeExtension(preview, "import.png"), 560, 470);
            Render(export, Path.ChangeExtension(preview, "backup.png"), 560, 470);
            Render(rawExport, Path.ChangeExtension(preview, "raw-export.png"), 560, 470);
            Render(removeDialog, Path.ChangeExtension(preview, "remove.png"), 458, 390);
        }
        Console.WriteLine("PASS: login picker, raw export, backup and remove dialog UI");
    }
}
