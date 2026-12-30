using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace CodexSwitch;

internal sealed record Quota(long Percent, long? Minutes, DateTimeOffset? Reset)
{
    public string Period(string fallback) => Minutes switch
    {
        null or <= 0 => fallback,
        10080 => "每周额度",
        var m when m % 1440 == 0 => $"{m / 1440} 天额度",
        var m when m % 60 == 0 => $"{m / 60} 小时额度",
        _ => $"{Minutes} 分钟额度"
    };
}

internal sealed record Conversation(string Id, string Title, string? Folder, DateTimeOffset? Updated,
                                    bool Archived, Profile Owner)
{
    public string Project => string.IsNullOrEmpty(Folder) ? "—" :
        Path.GetFileName(Path.TrimEndingDirectorySeparator(Folder)) is { Length: > 0 } n ? n : Folder;
    public string Stamp => Updated?.ToLocalTime().ToString(
        Updated.Value.LocalDateTime.Date == DateTime.Today ? "今天 HH:mm" : "MM-dd HH:mm") ?? "—";
    public string Timestamp => Updated?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
    public bool CanResume => !Archived && Guid.TryParseExact(Id, "D", out _);
    public string ResumeHint => Archived ? "已归档，仅供查看" : CanResume ? "在原账号的 CLI 中继续，不切换桌面版" : "CLI 不支持此会话编号";
    public bool Matches(string s) => Title.Contains(s, StringComparison.OrdinalIgnoreCase)
        || Project.Contains(s, StringComparison.OrdinalIgnoreCase) || Id.Contains(s, StringComparison.OrdinalIgnoreCase)
        || Owner.Name.Contains(s, StringComparison.OrdinalIgnoreCase);
}

internal sealed record Snapshot
{
    public string? AccountType { get; init; }
    public string? Email { get; init; }
    public string? Workspace { get; init; }
    public string? Plan { get; init; }
    public bool AccountRead { get; init; }
    public bool IdentityOnly { get; init; }
    public bool LoggedIn => AccountType != null;
    public bool IsChatGpt => string.Equals(AccountType, "chatgpt", StringComparison.OrdinalIgnoreCase);
    public bool SameLoginAs(Snapshot other) => AccountRead && other.AccountRead && AccountType == other.AccountType &&
        string.Equals(Email, other.Email, StringComparison.OrdinalIgnoreCase) && Workspace == other.Workspace;
    public string Status => !AccountRead ? "未读取" : !LoggedIn ? "未登录" : "已登录";
    public string PlanLabel => !LoggedIn ? Status : !IsChatGpt ? AccountType switch
    {
        "apiKey" => "API Key", "amazonBedrock" => "Bedrock", "gcp" => "GCP", _ => "其他登录"
    } : Plan switch
    {
        null or "" or "unknown" => "ChatGPT",
        "prolite" => "Pro Lite", "promax" => "Pro Max",
        _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Plan.Replace('_', ' '))
    };

    public Quota? Primary { get; init; }
    public Quota? Secondary { get; init; }
    public long? Lifetime { get; init; }
    public long? Peak { get; init; }
    public long? Streak { get; init; }
    public IReadOnlyDictionary<DateTime, long> Days { get; init; } = new Dictionary<DateTime, long>();
    public IReadOnlyList<Conversation> Threads { get; init; } = Array.Empty<Conversation>();
    public int? ActiveCount { get; init; }
    public int? ArchiveCount { get; init; }
    public string? Note { get; init; }
    public DateTimeOffset? At { get; init; }
}

internal static class Parse
{
    public static JsonElement Field(this JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var val) ? val : default;

    public static string? Text(this JsonElement obj, string key, int max = 160)
    {
        var elem = obj.Field(key);
        if (elem.ValueKind != JsonValueKind.String) return null;
        var value = elem.GetString()!.Trim();
        if (value.Length == 0) return null;
        return new string(value.Take(max).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
    }

    private static long? Number(this JsonElement obj, string key)
    {
        var val = obj.Field(key);
        return val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var n) && n >= 0 ? n : null;
    }

    private static DateTimeOffset? Time(this JsonElement obj, string key) =>
        obj.Number(key) is long t and > 0 and < 253402214400 ? DateTimeOffset.FromUnixTimeSeconds(t) : null;

    public static Snapshot Account(Snapshot state, JsonElement result)
    {
        var account = result.Field("account");
        if (account.ValueKind == JsonValueKind.Undefined && result.Field("requiresOpenaiAuth").ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException();
        return state with { AccountRead = true, AccountType = account.Text("type", 30),
            Email = account.Text("email"), Workspace = account.Text("workspaceName", 64), Plan = account.Text("planType", 50) };
    }

    private static Quota? Window(JsonElement elem) =>
        elem.Number("usedPercent") is long percent
            ? new(percent, elem.Number("windowDurationMins"), elem.Time("resetsAt")) : null;

    public static Snapshot Limits(Snapshot state, JsonElement result)
    {
        var bucket = result.Field("rateLimitsByLimitId").Field("codex");
        if (bucket.ValueKind != JsonValueKind.Object) bucket = result.Field("rateLimits");
        if (bucket.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        return state with
        {
            Primary = Window(bucket.Field("primary")), Secondary = Window(bucket.Field("secondary")),
            Plan = bucket.Text("planType", 50) is string plan && plan != "unknown" ? plan : state.Plan,
            Note = result.Field("ordinaryUsageAllowed").ValueKind == JsonValueKind.False ? "当前常规额度受限" : state.Note
        };
    }

    public static Snapshot Usage(Snapshot state, JsonElement result)
    {
        var summary = result.Field("summary");
        var buckets = result.Field("dailyUsageBuckets");
        var days = new Dictionary<DateTime, long>();
        if (buckets.ValueKind == JsonValueKind.Array)
            foreach (var b in buckets.EnumerateArray())
                if (DateTime.TryParseExact(b.Text("startDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day) && b.Number("tokens") is long count) days[day] = count;
        if (summary.ValueKind != JsonValueKind.Object && days.Count == 0) throw new InvalidDataException();
        return state with { Lifetime = summary.Number("lifetimeTokens"), Peak = summary.Number("peakDailyTokens"),
            Streak = summary.Number("currentStreakDays"), Days = days };
    }

    public static IEnumerable<Conversation> Page(Profile owner, bool archived, JsonElement result)
    {
        var list = result.Field("data");
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
        foreach (var t in list.EnumerateArray())
        {
            if (t.Text("id") is not string id || t.Field("ephemeral").ValueKind == JsonValueKind.True) continue;
            var title = t.Text("name", 120) ?? t.Text("preview", 80) ?? "未命名会话";
            var cwd = t.Text("cwd", 32000);
            if (cwd?.StartsWith(@"\\?\", StringComparison.Ordinal) == true) cwd = cwd.Substring(4);
            yield return new(id, title, cwd, t.Time("updatedAt") ?? t.Time("createdAt"), archived, owner);
        }
    }
}
