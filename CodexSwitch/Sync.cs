using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CodexSwitch;

internal static class Sync
{
    private static readonly string[] AllSources = { "cli", "vscode", "exec", "appServer", "subAgent",
        "subAgentReview", "subAgentCompact", "subAgentThreadSpawn", "subAgentOther", "unknown" };

    internal static async Task<Snapshot> ReadIdentity(ICodex api, CancellationToken stop)
    {
        var account = Parse.Account(new(), await api.Request("account/read", new { refreshToken = false }, stop));
        return account with
        {
            At = DateTimeOffset.Now, IdentityOnly = true,
            Note = account.LoggedIn ? null : "未识别到本地登录，请在桌面版重新登录"
        };
    }

    public static async Task<Snapshot> Read(ICodex api, Profile profile, Action<Snapshot> publish, CancellationToken stop)
    {
        var state = new Snapshot();
        var issues = new List<string>();
        async Task Try(string label, Func<Task> read)
        {
            stop.ThrowIfCancellationRequested();
            try { await read(); }
            catch (Exception e) when (e is RpcException or TimeoutException or InvalidDataException or IOException)
            {
                issues.Add(label + (e switch
                {
                    TimeoutException => "超时", RpcException { Code: -32601 } => "不受支持", _ => "不可用"
                }));
            }
        }

        await Try("账号", async () => state = Parse.Account(state,
            await api.Request("account/read", new { refreshToken = false }, stop)));
        publish(state);

        var threads = new Dictionary<string, Conversation>(StringComparer.OrdinalIgnoreCase);
        foreach (var archived in new[] { false, true })
        {
            await Try(archived ? "归档" : "会话", async () =>
            {
                string? cursor = null;
                var seen = new HashSet<string>();
                var allSources = true;
                do
                {
                    stop.ThrowIfCancellationRequested();
                    System.Text.Json.JsonElement result;
                    try
                    {
                        result = await api.Request("thread/list", new
                        {
                            cursor, limit = 100, sortKey = "updated_at", archived,
                            modelProviders = Array.Empty<string>(),
                            sourceKinds = allSources ? AllSources : Array.Empty<string>(),
                            currentAccountOnly = true
                        }, stop);
                    }
                    catch (RpcException ex) when (allSources && cursor == null && ex.Code == -32602)
                    {
                        // Old servers may not recognize newer source kinds.
                        allSources = false;
                        issues.Add("旧版 CLI 仅列出交互会话");
                        continue;
                    }
                    foreach (var row in Parse.Page(profile, archived, result)) threads.TryAdd(row.Id, row);
                    cursor = result.Text("nextCursor", 65536);
                    if (cursor == null) break;
                    if (!seen.Add(cursor)) throw new InvalidDataException();
                } while (true);
                state = archived ? state with { ArchiveCount = threads.Values.Count(t => t.Archived) }
                    : state with { ActiveCount = threads.Count };
            });
            state = state with { Threads = threads.Values.ToArray() };
            publish(state);
        }
        if (state.IsChatGpt)
        {
            await Try("额度", async () => state = Parse.Limits(state,
                await api.Request("account/rateLimits/read", new { excludeResetCreditDetails = true }, stop)));
            publish(state);
            await Try("用量", async () => state = Parse.Usage(state,
                await api.Request("account/usage/read", new { }, stop)));
        }
        if (state.Note != null) issues.Insert(0, state.Note);
        return state with { At = DateTimeOffset.Now, Note = issues.Count > 0
            ? string.Join(" · ", issues.Distinct()) : null };
    }
}
