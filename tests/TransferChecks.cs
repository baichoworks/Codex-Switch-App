using CodexSwitch;
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

internal static partial class Program
{
    private static void CheckAccountTransfer(string root, Snapshot snapshot)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "transfer")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(directory, "native")).FullName;
        var profiles = new Profiles(directory, home, null);
        var work = profiles.Add("团队");
        var card = AccountCard.From(snapshot)!;
        profiles.Remember(work, card);
        profiles.LastLaunch = new(work.Id, work.Home, new(123, 1000));
        profiles.Save();
        var prefs = File.ReadAllText(Path.Combine(directory, "profiles.json"));
        var read = new Profiles(directory, home, null);
        Check(!prefs.Contains("private") && read.Card(work) == card, "DPAPI card cache");
        Check(read.LastLaunch == profiles.LastLaunch, "last launch not lost on restart");
        Check(AccountCard.From(new Snapshot { AccountRead = true }) == null, "no login inferred from a card");
        var file = Transfer.Accounts(profiles.All.Select(p => (p, profiles.Card(p))));
        Check(file.Contains("private@example.invalid") && file.Contains("private workspace") && file.Contains("plus"),
            "export real account metadata");
        Check(!file.Contains("do-not-include") && !file.Contains("private title") && !file.Contains("\"Home\"") &&
              !file.Contains(work.Id) && !file.Contains("resources"), "no arbitrary RPC data, paths or internal ids");
        var entries = Transfer.ReadAccounts(file);
        Check(entries.Count == 2 && entries[1] == new AccountEntry("团队", card, work.Home), "local reference roundtrip");
        Check(Transfer.Plan(read, entries).Count == 0, "same homes not duplicated");
        read.All.Remove(work);
        read.Remember(work, null);
        var added = Transfer.Import(read, Transfer.Plan(read, entries));
        Check(added.Length == 1 && added[0].Home == work.Home && read.Card(added[0]) == card,
            "reconnect a logged-in local directory without copying it");
        Check(Transfer.ReadAccounts(Transfer.Names(read.All)).All(e => e.Card == null && e.LocalHome == null),
            "legacy name list still importable");
        var node = JsonNode.Parse(file)!;
        var rows = node["accounts"]!.AsArray();
        rows.RemoveAt(0);
        var first = rows[0]!.AsObject();
        first["localRef"] = "foreign-ref";
        var portable = Transfer.ReadAccounts(node.ToJsonString());
        Check(portable.Single().Card == card && portable[0].LocalHome == null, "foreign binding degrades to metadata");
        Check(Transfer.Plan(read, portable).Count == 0, "skip already known imported identity");
        var anon = new AccountEntry("无邮件地址", new("apiKey", null, null, null), null);
        Check(Transfer.Plan(read, new[] { anon, anon }).Count == 1, "dedupe anonymous cards with matching aliases");
        var target = new Profiles(Path.Combine(directory, "different-machine"), home, null);
        target.Add("团队");
        var plan = Transfer.Plan(target, portable.Concat(portable));
        Check(plan.Count == 1 && plan.Single().Name == "团队 (2)", "alias collision does not discard a new identity");
        var clean = Transfer.Import(target, plan).Single();
        Check(Directory.Exists(clean.Home) && !Directory.EnumerateFileSystemEntries(clean.Home).Any() &&
              clean.Home != work.Home && target.Card(clean) == card, "portable profile starts empty");
        first["localRef"] = null;
        first["Home"] = home;
        Reject<InvalidDataException>(() => Transfer.ReadAccounts(node.ToJsonString()), "plain home path field");
        first.Remove("Home");
        first["token"] = "not allowed";
        Reject<InvalidDataException>(() => Transfer.ReadAccounts(node.ToJsonString()), "credential fields");
        first.Remove("token");
        first["email"] = "invalid\nvalue";
        Reject<InvalidDataException>(() => Transfer.ReadAccounts(node.ToJsonString()), "control characters");
        Reject<InvalidDataException>(() => Transfer.ReadAccounts(new string('a', Transfer.MaxBytes + 1)), "oversized file");
        var oldCount = target.All.Count;
        var homeCount = Directory.EnumerateDirectories(Path.Combine(target.Root, "homes")).Count();
        Reject<InvalidDataException>(() => Transfer.Import(target, new AccountEntry[]
        {
            new("新记录", card, null), new("重复", null, home)
        }), "failed batch");
        Check(target.All.Count == oldCount && !target.HasName("新记录"), "failed batch rollback");
        Check(Directory.EnumerateDirectories(Path.Combine(target.Root, "homes")).Count() == homeCount &&
            Directory.Exists(home), "rollback removes only new empty homes");
        Console.WriteLine("PASS: account metadata, protected local links, portable import and rollback");
    }
}
