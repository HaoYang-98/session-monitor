using System.Net;
using System.Text.Json;
using BrimDeck.Core;

internal static class BarkPushTests
{
    private const string Key = "dummy_key_for_tests";
    private const string Address = "https://api.day.app/" + Key;
    private static HttpResponseMessage Response(string body = "{\"code\":200,\"message\":\"success\"}", HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body) };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct); }

    public static async Task Run(string root, Action<string, bool> check)
    {
        var target = BarkPushTarget.Parse(Address + "/示例标题/示例内容?group=example");
        check("Bark address: app example text and query are not treated as the device key", target.DeviceKey == Key && target.Address == Address && target.Endpoint.AbsoluteUri == "https://api.day.app/push");
        check("Bark address: a bare key uses the official service", BarkPushTarget.Parse(Key).Address == Address);
        check("Bark address: custom HTTPS hosts and ports are supported", BarkPushTarget.Parse("https://bark.example.test:8443/" + Key).Endpoint.AbsoluteUri == "https://bark.example.test:8443/push");
        foreach (string invalid in new[] { "", "https://api.day.app/", "http://example.test/" + Key, "https://user:pass@example.test/" + Key, "file:///" + Key, "https://api.day.app/push", "https://api.day.app/key%2Fother" })
        {
            bool rejected = false; try { BarkPushTarget.Parse(invalid); } catch (ArgumentException ex) { rejected = !ex.Message.Contains(Key); }
            check("Bark address: malformed or unsafe addresses are rejected without echoing a key", rejected);
        }
        var settings = new DeckSettings { RemoteBark = new(true, false, true), RemoteCompletionNotice = false, RemoteWaitingNotice = false };
        var store = new SettingsStore(Path.Combine(root, "bark-settings")); store.Save(settings);
        check("Bark settings: mobile options persist independently of desktop reminders", store.Load().RemoteBark == settings.RemoteBark && settings.RemoteBark.Allows(RemoteNoticeKind.Waiting) && !settings.RemoteBark.Allows(RemoteNoticeKind.Completion));
        var copy = settings.Copy(); copy.RemoteBark = copy.RemoteBark with { Completion = true };
        check("Bark settings: changing a draft leaves saved preferences intact", !settings.RemoteBark.Completion && copy.RemoteBark.Completion);
        var old = new DeckSettings { RemoteBark = null! }; old.Normalize();
        check("Bark settings: old or null options safely default to disabled", !old.RemoteBark.Enabled && old.RemoteBark.Completion && old.RemoteBark.Waiting);

        string url = "", json = "", method = "";
        using (var client = new BarkPushClient(new Handler(async (request, ct) =>
        {
            url = request.RequestUri!.AbsoluteUri; method = request.Method.Method; json = await request.Content!.ReadAsStringAsync(ct); return Response();
        })))
        {
            var result = await client.SendAsync(target, new("完成", "MapMind · 主任务", "codex · 234", "11-13 12:00"), CancellationToken.None);
            using var payload = JsonDocument.Parse(json);
            check("Bark request: POST JSON carries Unicode content and key outside the URL", result.Success && method == "POST" && !url.Contains(Key) && payload.RootElement.GetProperty("device_key").GetString() == Key && payload.RootElement.GetProperty("body").GetString() == "MapMind · 主任务");
            check("Bark request: grouping and normal notification priority are explicit", payload.RootElement.GetProperty("group").GetString() == "codex · 234" && payload.RootElement.GetProperty("level").GetString() == "active");
        }
        foreach (string body in new[] { "{\"code\":400,\"message\":\"" + Key + "\"}", "not JSON " + Key, "{\"code\":\"200\"}", "[]", "{\"code\":200}" + new string(' ', 9000) })
        {
            using var client = new BarkPushClient(new Handler((_, _) => Task.FromResult(Response(body))));
            var result = await client.SendAsync(target, new("x", "y", "z", ""), CancellationToken.None);
            check("Bark response: application errors, malformed or oversized bodies fail without leaking contents", !result.Success && !result.Message.Contains(Key));
        }
        using (var client = new BarkPushClient(new Handler((_, _) => Task.FromResult(Response(Key, HttpStatusCode.Redirect)))))
            check("Bark response: redirects are not reported as delivery", !(await client.SendAsync(target, new("x", "y", "z", ""), CancellationToken.None)).Success);
        using (var client = new BarkPushClient(new Handler((_, _) => throw new HttpRequestException(Key))))
        {
            var result = await client.SendAsync(target, new("x", "y", "z", ""), CancellationToken.None);
            check("Bark response: network errors are sanitized and returned without retries", !result.Success && !result.Message.Contains(Key));
        }
        using (var client = new BarkPushClient(new Handler((_, _) => throw new TaskCanceledException())))
            check("Bark response: a timeout becomes a nonfatal result", !(await client.SendAsync(target, new("x", "y", "z", ""), CancellationToken.None)).Success);
        using (var client = new BarkPushClient(new Handler(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Response(); })))
        {
            using var cancel = new CancellationTokenSource(); var sending = client.SendAsync(target, new("x", "y", "z", ""), cancel.Token); cancel.Cancel();
            bool stopped = false; try { await sending; } catch (OperationCanceledException) { stopped = true; }
            check("Bark request: shutdown cancellation stops a pending request", stopped);
        }
        await CheckTransitions(check);
        await CheckSingleLine(check);
        await CheckQueue(check);
        await CheckBacklog(check);
    }

    private static async Task CheckTransitions(Action<string, bool> check)
    {
        var server = new RemoteCodexServer { Name = "234", UseSsh = false, Enabled = true };
        var settings = new DeckSettings { RemoteServers = [server], RemoteSessions = [new(server.Id, "chosen", "MapMind")],
            RemoteBark = new(true), RemoteCompletionNotice = false, RemoteWaitingNotice = false };
        IReadOnlyList<RemoteServerReading> Read(string state) => [new(server.Id, server.ConnectionKey, new() { Sessions = [new() { Id = "chosen", State = state, Title = "MapMind · 主任务" }, new() { Id = "ignored", State = "waiting_input" }] }, "")];
        var readings = Read("completed"); int requests = 0;
        using var notifier = new RemoteBarkNotifier(() => (settings, readings), () => Address,
            new BarkPushClient(new Handler((_, _) => { requests++; return Task.FromResult(Response()); })));
        var completed = new RemoteCompletionTracker(); var waiting = new RemoteWaitingTracker();
        async Task Poll()
        {
            notifier.Enqueue(RemoteNoticeKind.Completion, completed.Update(settings, readings));
            notifier.Enqueue(RemoteNoticeKind.Waiting, waiting.Update(settings, readings));
            await notifier.PendingDelivery;
        }
        await Poll(); check("Bark events: startup does not push historical completion or unselected sessions", requests == 0);
        readings = Read("running"); await Poll(); readings = Read("waiting_input"); await Poll(); await Poll();
        check("Bark events: one new waiting episode sends once with desktop reminders disabled", requests == 1);
        readings = Read("waiting_approval"); await Poll();
        check("Bark events: switching waiting types does not duplicate a notification", requests == 1);
        readings = [readings[0] with { Error = "offline" }]; await Poll(); readings = Read("waiting_input"); await Poll();
        check("Bark events: reconnecting during the same wait does not repeat it", requests == 1);
        readings = Read("completed"); await Poll(); await Poll();
        check("Bark events: completion sends once after an observed active turn", requests == 2);
        settings.RemoteBark = new(false); readings = Read("running"); await Poll(); readings = Read("waiting_input"); await Poll();
        check("Bark events: disabling the phone channel leaves the event baseline intact", requests == 2);
        settings.RemoteBark = new(true); await Poll();
        check("Bark events: enabling does not replay an old waiting state", requests == 2);
        readings = Read("running"); await Poll(); readings = Read("waiting_input"); await Poll();
        check("Bark events: a later waiting episode can notify again", requests == 3);
        var message = RemoteBarkNotifier.Message(RemoteNoticeKind.Waiting,
            new(server.Id, "234", "secret-session-id", "MapMind\n· 主任务"), DateTimeOffset.UtcNow);
        check("Bark message: the single title contains the session label without extra rows or IDs", message.Title.Contains("234") && message.Title.Contains("MapMind") && !message.Title.Contains('\n') && !message.Title.Contains("secret-session-id") && message.Body.Length == 0 && message.Subtitle.Length == 0);
    }

    private static async Task CheckSingleLine(Action<string, bool> check)
    {
        var at = DateTimeOffset.Now;
        string time = at.ToLocalTime().ToString("HH:mm");
        var a = new RemoteSessionNotice(Guid.NewGuid(), "234", "first", "主任务");
        var b = new RemoteSessionNotice(a.ServerId, "234", "second", "实验检查");
        var complete = RemoteBarkNotifier.Message(RemoteNoticeKind.Completion, a, at);
        var waiting = RemoteBarkNotifier.Message(RemoteNoticeKind.Waiting, b, at);
        check("Bark single line: completed fields follow icon, server, session and time", complete.Title == $"✅ 234 · 主任务 · {time}" && complete.Body == "" && complete.Subtitle == "");
        check("Bark single line: waiting uses the yellow icon and the same field order", waiting.Title == $"🟡 234 · 实验检查 · {time}");
        check("Bark groups: waiting and completion share the same Codex group per server",
            waiting.Group == "codex · 234" && complete.Group == waiting.Group &&
            RemoteBarkNotifier.Message(RemoteNoticeKind.Waiting, b with { ServerName = "lab" }, at).Group == "codex · lab");
        var longName = RemoteBarkNotifier.Message(RemoteNoticeKind.Completion, a with { Title = new string('测', 30) }, at);
        check("Bark single line: long names are shortened while preserving the final time", longName.Title.Contains('…') && longName.Title.EndsWith(" · " + time) && longName.Title.Length < 40);
        var emoji = RemoteBarkNotifier.Message(RemoteNoticeKind.Completion, a with { Title = string.Concat(Enumerable.Repeat("👩‍💻", 20)) }, at);
        string clippedEmoji = emoji.Title.Split(" · ")[1];
        check("Bark single line: shortening preserves whole emoji sequences", clippedEmoji.Contains('…') && clippedEmoji.Replace("👩‍💻", "").Replace("…", "").Length == 0);
        var empty = RemoteBarkNotifier.Message(RemoteNoticeKind.Completion, a with { Title = "\n\t" }, at);
        check("Bark single line: an empty label uses a readable fallback", empty.Title.Contains(Loc.T("会话", "Session")) && !empty.Title.Contains('\n'));

        var server = new RemoteCodexServer { Id = a.ServerId, Name = "234", Enabled = true, UseSsh = false };
        var settings = new DeckSettings { RemoteServers = [server], RemoteBark = new(true), RemoteSessions = [new(a.ServerId, a.SessionId), new(b.ServerId, b.SessionId)] };
        IReadOnlyList<RemoteServerReading> readings = [new(server.Id, server.ConnectionKey, new()
            { Sessions = [new() { Id = "first", State = "completed" }, new() { Id = "second", State = "completed" }] }, "")];
        var titles = new List<string>();
        var groups = new List<string>();
        using var notifier = new RemoteBarkNotifier(() => (settings, readings), () => Address,
            new BarkPushClient(new Handler(async (request, ct) =>
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var payload = json.RootElement; titles.Add(payload.GetProperty("title").GetString()!);
                groups.Add(payload.GetProperty("group").GetString()!);
                check("Bark single line: the wire payload omits extra rows", !payload.TryGetProperty("body", out _) && !payload.TryGetProperty("subtitle", out _) && !request.RequestUri!.AbsoluteUri.Contains(Key));
                return Response();
            })), () => at);
        notifier.Enqueue(RemoteNoticeKind.Completion, [a, b]); await notifier.PendingDelivery;
        check("Bark single line: simultaneous sessions receive separate titles in the server group", titles.SequenceEqual(new[] { complete.Title, RemoteBarkNotifier.Message(RemoteNoticeKind.Completion, b, at).Title }));
        await notifier.TestAsync(Address, CancellationToken.None);
        check("Bark single line: the test button previews the same title-only layout", titles[^1] == $"✅ 234 · {Loc.T("测试通知", "Push test")} · {time}");
        check("Bark single line: notifications and test messages use the Codex server group", groups.Count == 3 && groups.All(group => group == "codex · 234"));
        settings.RemoteServers.Clear();
        await notifier.TestAsync(Address, CancellationToken.None);
        string local = Loc.T("本机", "Local");
        check("Bark single line: a test before adding a server identifies the local machine", titles[^1].StartsWith($"✅ {local} · ", StringComparison.Ordinal) && groups[^1] == "codex · " + local);
    }

    private static async Task CheckQueue(Action<string, bool> check)
    {
        var a = new RemoteCodexServer { Name = "234", UseSsh = false, Enabled = true };
        var b = new RemoteCodexServer { Name = "64", UseSsh = false, Enabled = true };
        var settings = new DeckSettings { RemoteServers = [a, b], RemoteSessions = [new(a.Id, "a"), new(b.Id, "b")], RemoteBark = new(true) };
        IReadOnlyList<RemoteServerReading> readings = [Reading(a, "a", "completed"), Reading(b, "b", "waiting_input")];
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int requests = 0;
        using var notifier = new RemoteBarkNotifier(() => (settings, readings), () => Address,
            new BarkPushClient(new Handler(async (_, ct) => { requests++; if (requests == 1) await gate.Task.WaitAsync(ct); return Response(); })));
        notifier.Enqueue(RemoteNoticeKind.Completion, [new(a.Id, a.Name, "a", "first")]);
        notifier.Enqueue(RemoteNoticeKind.Waiting, [new(b.Id, b.Name, "b", "question")]);
        check("Bark queue: slow delivery does not block enqueue or polling", requests == 1 && !notifier.PendingDelivery.IsCompleted);
        readings = [Reading(a, "a", "completed"), Reading(b, "b", "completed")]; gate.SetResult();
        await notifier.PendingDelivery.WaitAsync(TimeSpan.FromSeconds(2));
        check("Bark queue: a question answered while queued is skipped before sending", requests == 1);
        settings.RemoteBark = settings.RemoteBark with { Completion = false };
        notifier.Enqueue(RemoteNoticeKind.Completion, [new(a.Id, a.Name, "a", "ignored")]); await notifier.PendingDelivery;
        check("Bark queue: per-event switches suppress that notification type", requests == 1);

        static RemoteServerReading Reading(RemoteCodexServer server, string id, string state) => new(server.Id, server.ConnectionKey,
            new() { Sessions = [new() { Id = id, State = state }] }, "");
    }

    private static async Task CheckBacklog(Action<string, bool> check)
    {
        var server = new RemoteCodexServer { Name = "234", Enabled = true, UseSsh = false };
        var settings = new DeckSettings { RemoteServers = [server], RemoteBark = new(true),
            RemoteSessions = Enumerable.Range(0, 41).Select(i => new RemoteSessionChoice(server.Id, i.ToString())).ToList() };
        IReadOnlyList<RemoteServerReading> readings = [new(server.Id, server.ConnectionKey, new()
            { Sessions = settings.RemoteSessions.Select(c => new RemoteSession { Id = c.SessionId, State = "completed" }).ToList() }, "")];
        RemoteSessionNotice Notice(int i) => new(server.Id, server.Name, i.ToString(), "session" + i);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var titles = new List<string>();
        using (var notifier = new RemoteBarkNotifier(() => (settings, readings), () => Address,
            new BarkPushClient(new Handler(async (request, ct) =>
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); titles.Add(json.RootElement.GetProperty("title").GetString()!);
                if (titles.Count == 1) await gate.Task.WaitAsync(ct); return Response();
            }))))
        {
            notifier.Enqueue(RemoteNoticeKind.Completion, [Notice(0)]);
            for (int i = 1; i <= 40; i++) notifier.Enqueue(RemoteNoticeKind.Completion, [Notice(i)]);
            gate.SetResult(); await notifier.PendingDelivery.WaitAsync(TimeSpan.FromSeconds(2));
            check("Bark backlog: queued batches are bounded and retain the newest 32", titles.Count == 33 && titles[1].Contains(" · session9 · ") && titles[^1].Contains(" · session40 · "));
        }
        var now = DateTimeOffset.UtcNow; int requests = 0;
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var notifier = new RemoteBarkNotifier(() => (settings, readings), () => Address,
            new BarkPushClient(new Handler(async (_, ct) => { requests++; if (requests == 1) await gate.Task.WaitAsync(ct); return Response(); })), () => now))
        {
            notifier.Enqueue(RemoteNoticeKind.Completion, [Notice(0)]); notifier.Enqueue(RemoteNoticeKind.Completion, [Notice(1)]);
            now = now.AddMinutes(3); gate.SetResult(); await notifier.PendingDelivery.WaitAsync(TimeSpan.FromSeconds(2));
            check("Bark backlog: notifications older than two minutes are not replayed", requests == 1);
        }
        requests = 0;
        using (var notifier = new RemoteBarkNotifier(() => (settings, readings), () => Address,
            new BarkPushClient(new Handler(async (_, ct) => { requests++; if (requests == 1) await Task.Delay(Timeout.Infinite, ct); return Response(); }))))
        {
            notifier.Enqueue(RemoteNoticeKind.Completion, [Notice(0), Notice(1)]); notifier.Enqueue(RemoteNoticeKind.Completion, [Notice(2)]);
            notifier.ConfigurationChanged(); await notifier.PendingDelivery.WaitAsync(TimeSpan.FromSeconds(2));
            check("Bark configuration: changing the target cancels the request, remaining sessions and backlog", requests == 1);
            notifier.Enqueue(RemoteNoticeKind.Completion, [Notice(3)]); await notifier.PendingDelivery;
            check("Bark configuration: delivery resumes for new events after a change", requests == 2);
        }
        requests = 0;
        using (var notifier = new RemoteBarkNotifier(() => (settings, readings), () => Address,
            new BarkPushClient(new Handler(async (_, ct) => { requests++; await Task.Delay(Timeout.Infinite, ct); return Response(); }))))
        {
            notifier.Enqueue(RemoteNoticeKind.Completion, [Notice(0)]); notifier.Dispose();
            await notifier.PendingDelivery.WaitAsync(TimeSpan.FromSeconds(2));
            check("Bark shutdown: closing the application cancels delivery without leaving a worker running", requests == 1);
        }
    }
}
