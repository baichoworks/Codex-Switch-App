using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexSwitch;

internal sealed record AccountCard(string Type, string? Email, string? Workspace, string? Plan)
{
    public static AccountCard? From(Snapshot snapshot) =>
        snapshot.AccountRead && snapshot.AccountType is string type
            ? new(type, snapshot.Email, snapshot.Workspace, snapshot.Plan) : null;

    public bool SameIdentity(AccountCard? other) => Email != null && Type == other?.Type &&
        string.Equals(Email, other.Email, StringComparison.OrdinalIgnoreCase) && Workspace == other.Workspace;

    public string Summary() => string.Join("  ·  ", new[] { Email, Workspace, Plan ?? Type }.Where(s => s != null));
}

// A local reference is a Windows-user-bound link, not a copy of the login.
// Untrusted JSON must never be able to supply a path to a Codex configuration.
internal static class LocalValue
{
    private static byte[] Purpose(string purpose) => Encoding.UTF8.GetBytes("CodexSwitch/v2/" + purpose);

    public static string Seal(string value, string purpose) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Purpose(purpose),
            DataProtectionScope.CurrentUser));

    public static string? Read(string value, string purpose)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value),
                Purpose(purpose), DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }
}

internal sealed record AccountEntry(string Name, AccountCard? Card, string? LocalHome);

internal static partial class Transfer
{
    private const string AccountFormat = "codex-switch/accounts-v2";
    public const int MaxBytes = 2 * 1024 * 1024;

    private static string LinkPurpose(string name, AccountCard? card) =>
        "link:" + name + ":" + JsonSerializer.Serialize(card);

    public static string Accounts(IEnumerable<(Profile profile, AccountCard? card)> rows)
    {
        var accounts = rows.Select(row =>
        {
            var (p, c) = row;
            return new
            {
                name = p.Name, type = c?.Type, email = c?.Email, workspace = c?.Workspace, plan = c?.Plan,
                localRef = Directory.Exists(p.Home) && p.Home.Length <= 2048
                    ? LocalValue.Seal(p.Home, LinkPurpose(p.Name, c)) : null
            };
        }).ToArray();
        var json = JsonSerializer.Serialize(new { format = AccountFormat, accounts }, Json);
        if (accounts.Length > 100 || Encoding.UTF8.GetByteCount(json) > MaxBytes) throw new InvalidDataException();
        return json;
    }

    public static List<AccountEntry> ReadAccounts(string input)
    {
        if (Encoding.UTF8.GetByteCount(input) > MaxBytes) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 4 });
        var root = doc.RootElement;
        if (root.Field("format").ValueKind != JsonValueKind.String) throw new InvalidDataException();
        if (root.Field("format").GetString() == Format)
            return ReadNames(input).Select(name => new AccountEntry(name, null, null)).ToList();
        var accounts = root.Field("accounts");
        if (root.EnumerateObject().Count() != 2 || root.Field("format").GetString() != AccountFormat ||
            accounts.ValueKind != JsonValueKind.Array || accounts.GetArrayLength() > 100)
            throw new InvalidDataException();

        var results = new List<AccountEntry>();
        foreach (var row in accounts.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 6)
                throw new InvalidDataException();
            string? Read(string key, int limit)
            {
                var field = row.Field(key);
                if (field.ValueKind == JsonValueKind.Null) return null;
                if (field.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                var value = field.GetString()!;
                if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Any(char.IsControl))
                    throw new InvalidDataException();
                return value;
            }
            var name = Read("name", 30);
            if (name == null || !Profiles.ValidName(name)) throw new InvalidDataException();
            var type = Read("type", 30);
            var email = Read("email", 160);
            var workspace = Read("workspace", 64);
            var plan = Read("plan", 50);
            if (type == null && (email != null || workspace != null || plan != null)) throw new InvalidDataException();
            var card = type == null ? null : new AccountCard(type, email, workspace, plan);
            var link = Read("localRef", 16384);
            var home = link == null ? null : LocalValue.Read(link, LinkPurpose(name, card));
            results.Add(new(name, card, Profiles.IsLocal(home) && Directory.Exists(home) ? home : null));
        }
        return results;
    }

    public static List<AccountEntry> Plan(Profiles profiles, IEnumerable<AccountEntry> entries)
    {
        var known = profiles.All.Select(p => new AccountEntry(p.Name, profiles.Card(p), p.Home)).ToList();
        var result = new List<AccountEntry>();
        foreach (var item in entries)
        {
            if (item.LocalHome != null && known.Any(k => k.LocalHome != null && Profiles.SamePath(item.LocalHome, k.LocalHome)))
                continue;
            if (item.LocalHome == null && known.Any(k => item.Card?.SameIdentity(k.Card) == true ||
                (item.Card == k.Card && string.Equals(k.Name, item.Name, StringComparison.OrdinalIgnoreCase)))) continue;
            var name = UniqueName(item.Name, known.Select(k => k.Name));
            if (name != item.Name && item.Card == null && item.LocalHome == null) continue; // v1 alias
            // An unrelated default account on the new computer must not swallow an import.
            var entry = item with { Name = name };
            result.Add(entry);
            known.Add(entry);
        }
        if (known.Count > 100) throw new InvalidDataException("最多可管理 100 个账号。");
        return result;
    }

    internal static string UniqueName(string requested, IEnumerable<string> names)
    {
        var used = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var name = requested;
        for (int i = 2; used.Contains(name); i++)
        {
            var suffix = " (" + i + ")";
            name = requested[..Math.Min(requested.Length, 30 - suffix.Length)].TrimEnd() + suffix;
        }
        return name;
    }

    public static Profile[] Import(Profiles profiles, IReadOnlyList<AccountEntry> plan)
    {
        var added = new List<Profile>();
        try
        {
            foreach (var item in plan)
            {
                var p = profiles.Add(item.Name, item.LocalHome);
                added.Add(p);
                profiles.Remember(p, item.Card);
            }
            profiles.Save();
            return added.ToArray();
        }
        catch
        {
            for (int i = 0; i < added.Count; i++)
            {
                var p = added[i];
                profiles.All.Remove(p);
                profiles.Remember(p, null);
                // Only remove a newly created, still-empty directory. Never remove a linked home.
                if (plan[i].LocalHome != null || p.Home != Path.Combine(profiles.Root, "homes", p.Id))
                    continue;
                try { Directory.Delete(p.Home, recursive: false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }
}
