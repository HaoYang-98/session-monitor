using System.Net;
using System.Text.Json;
using BrimDeck.Core;

internal static class RemoteCodexTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        var a = new RemoteCodexServer { Name = "234", Enabled = true, UseSsh = false };
        var b = new RemoteCodexServer { Name = "12", Enabled = true, UseSsh = false, Address = "http://127.0.0.1:18012" };
        var settings = new DeckSettings { RemoteServers = [a, b], RemoteSessions = [new(a.Id, "same", "First"), new(b.Id, "same", "Second")] };
        var reading = new RemoteServerReading(a.Id, a.Address, new() { ProtocolVersion = 1, Sessions =
            [new() { Id = "same", Title = "Selected", State = "completed" }, new() { Id = "unselected", State = "running" }] }, "");
        var rows = RemoteCodexLists.Selected(settings, [reading]);
        check("Remote sessions: only manual choices appear and equal IDs on different servers stay separate",
            rows.Count == 2 && rows[0].Title == "Selected" && rows[0].State == "completed" && rows[1].Title == "Second" && rows[1].State == "offline");
        check("Remote board: summary ignores unselected tasks and keeps disconnected choices offline",
            RemoteDashboardSummary.From(rows) is { Running: 0, Completed: 1, Offline: 1, Total: 2 });
        var offline = reading with { Error = "Offline" };
        check("Remote sessions: retained data never reports a live state after disconnect",
            RemoteCodexLists.Selected(settings, [offline])[0] is { State: "offline", Title: "Selected" });
        a.Address = "http://127.0.0.1:19999";
        check("Remote sessions: changing a server address invalidates its previous reading", RemoteCodexLists.Selected(settings, [reading])[0].State == "offline");
        a.Address = reading.Address;
        var copy = settings.Copy(); copy.RemoteServers[0].Name = "Changed"; copy.RemoteSessions.Clear();
        check("Remote sessions: editing a draft does not change saved servers or choices", settings.RemoteServers[0].Name == "234" && settings.RemoteSessions.Count == 2);
        a.PythonPath = "/home/tester/conda/bin/python3";
        a.SessionsExpanded = false;
        a.DashboardExpanded = false;
        settings.RemoteWaitingNotice = false;
        var store = new SettingsStore(Path.Combine(root, "remote-settings")); store.Save(settings);
        var loaded = store.Load();
        check("Remote sessions: manual choices and stable server identity survive restart",
            loaded.RemoteSessions.SequenceEqual(settings.RemoteSessions) && loaded.RemoteServers[0].Id == a.Id);
        check("Remote settings: chosen virtual environment interpreter survives restart", loaded.RemoteServers[0].PythonPath == a.PythonPath);
        check("Remote groups: collapsed state survives restart", !loaded.RemoteServers[0].SessionsExpanded);
        check("Remote cards: dashboard fold state survives restart separately from the manager", !loaded.RemoteServers[0].DashboardExpanded && !a.Copy().DashboardExpanded);
        check("Waiting notice: its preference survives copying and restart", !loaded.RemoteWaitingNotice && !settings.Copy().RemoteWaitingNotice && loaded.RemoteCompletionNotice);
        a.SessionsExpanded = true;
        settings.RemoteSessions.Add(settings.RemoteSessions[0]); settings.Normalize();
        check("Remote sessions: normalization removes duplicates without selecting other chats", settings.RemoteSessions.Count == 2);
        check("Remote page: existing saved page numbers remain unchanged and new page has its own size",
            (int)DeckPage.Devices == 4 && (int)DeckPage.RemoteCodex == 5 && DeckPages.Opening(DefaultDeckPage.RemoteCodex) == DeckPage.RemoteCodex);
        DeckPages.SetSize(settings, DeckPage.RemoteCodex, 900, 380);
        check("Remote page: resizing does not resize the usage page", settings.RemoteCodexWidth == 900 && settings.Width == new DeckSettings().Width);
        check("Remote connection: loopback HTTP and HTTPS are accepted", RemoteCodexServer.Endpoint("http://127.0.0.1:18234").IsLoopback && RemoteCodexServer.Endpoint("https://example.test/collector").Scheme == "https");
        foreach (var address in new[] { "http://example.test", "file:///tmp", "http://user:password@localhost", "https://example.test/?token=x" })
        {
            bool rejected = false; try { RemoteCodexServer.Endpoint(address); } catch (ArgumentException) { rejected = true; }
            check("Remote connection: rejects unsupported endpoint " + address.Split('?')[0], rejected);
        }
        int requests = 0;
        using var client = new RemoteCodexClient(new Handler(request =>
        {
            requests++;
            bool second = request.RequestUri!.Query.Contains("cursor=1");
            var snapshot = new RemoteCodexSnapshot { ProtocolVersion = 1, Sessions = [new() { Id = second ? "two" : "one", State = "completed" }], NextCursor = second ? null : 1 };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web))) };
        }));
        var catalog = await client.ReadAsync(new DeckSettings { RemoteServers = [a] }, true, CancellationToken.None);
        check("Remote catalog: all pages are fetched and merged", requests == 2 && catalog[0].Online && catalog[0].Snapshot!.Sessions.Count == 2);
        using var broken = new RemoteCodexClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent("{invalid") }));
        var failure = await broken.ReadAsync(new DeckSettings { RemoteServers = [a] }, false, CancellationToken.None);
        check("Remote connection: malformed responses become an offline result", !failure[0].Online && failure[0].Error.Length > 0);
        using var loop = new RemoteCodexClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent("{\"protocolVersion\":1,\"sessions\":[],\"nextCursor\":1}") }));
        check("Remote catalog: repeated cursors fail instead of looping", !(await loop.ReadAsync(new DeckSettings { RemoteServers = [a] }, true, CancellationToken.None))[0].Online);
        var queries = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var routing = new RemoteCodexClient(new Handler(request =>
        {
            queries.Add(request.RequestUri!.Query);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"protocolVersion\":1,\"sessions\":[]}") };
        }));
        await routing.ReadAsync(settings, false, CancellationToken.None);
        check("Remote quota: no collector fetches quota before a source is selected", queries.Count == 2 && queries.All(q => q.Contains("quota=0")));
        queries.Clear();
        settings.RemoteQuotaServerId = a.Id;
        await routing.ReadAsync(settings, false, CancellationToken.None);
        check("Remote quota: only the selected source fetches account quota", queries.Count(q => q.Contains("quota=1")) == 1 && queries.Count(q => q.Contains("quota=0")) == 1);
        foreach (var body in new[] { "{\"service\":\"brimdeck-codex\",\"protocolVersion\":1}", "{\"protocolVersion\":1,\"collectedAt\":\"2026-11-09T00:00:00Z\"}" })
        {
            using var health = new RemoteCodexClient(new Handler(_ => new(body.StartsWith('<') ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body) }));
            await health.VerifyCollectorAsync(new Uri("http://127.0.0.1:18765/"), 18765, CancellationToken.None);
            check("Collector health: current and legacy collector identities are accepted", true);
        }
        foreach (var body in new[] { "<html>File not found</html>", "{\"protocolVersion\":1}", "{\"protocolVersion\":\"1\",\"service\":99}", "{\"protocolVersion\":1,\"service\":\"another-app\",\"collectedAt\":\"2026-11-09T00:00:00Z\"}" })
        {
            using var health = new RemoteCodexClient(new Handler(_ => new(body.StartsWith('<') ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body) }));
            bool rejected = false;
            try { await health.VerifyCollectorAsync(new Uri("http://127.0.0.1:18765/"), 18765, CancellationToken.None); }
            catch (IOException error) { rejected = error.Message.Contains("18765"); }
            check("Collector health: unrelated HTTP responses cannot count as installation success", rejected);
        }
        int attempts = 0;
        using (var starting = new RemoteCodexClient(new Handler(_ => ++attempts == 1 ? throw new HttpRequestException("starting")
            : new(HttpStatusCode.OK) { Content = new StringContent("{\"protocolVersion\":1,\"service\":\"brimdeck-codex\"}") })))
        {
            await starting.VerifyCollectorAsync(new Uri("http://127.0.0.1:18765/"), 18765, CancellationToken.None);
            check("Collector health: short startup delays are retried", attempts == 2);
        }
        CheckRings(a, b, check);
        CheckPresentation(a, check);
        CheckExecutionAndNotices(check);
        CheckDashboard(check);
    }

    private static void CheckDashboard(Action<string, bool> check)
    {
        var inventory = new RemoteGpuInventory { Available = true, Devices = [new("NVIDIA GeForce RTX 4090", 4), new("NVIDIA RTX A6000", 6)] };
        var groups = RemoteGpuPresentation.Groups(inventory);
        check("GPU inventory: mixed models are labeled compactly without dropping counts", groups.Sum(g => g.Count) == 10 && groups.Any(g => g.Model == "4090" && g.Count == 4) && groups.Any(g => g.Model == "A6000" && g.Count == 6));
        check("GPU header: mixed model counts share one compact line", RemoteGpuPresentation.InlineSummary(inventory) == "4090 ×4 · A6000 ×6");
        check("GPU inventory: A6000 and 6000 Ada remain distinct", RemoteGpuPresentation.ShortModel("NVIDIA RTX 6000 Ada Generation") == "6000 Ada" && RemoteGpuPresentation.ShortModel("NVIDIA RTX A6000") == "A6000");
        check("GPU inventory: unknown and unavailable inventory never becomes zero GPUs", RemoteGpuPresentation.Groups(null).Count == 0 && RemoteGpuPresentation.Groups(inventory with { Available = false }).Count == 0);
        var combined = RemoteGpuPresentation.Groups(inventory with { Devices = [new("NVIDIA RTX A6000", 1), new("RTX A6000", 2)] });
        check("GPU inventory: aliases of one model combine", combined.Count == 1 && combined[0].Count == 3);
        check("GPU header: unavailable hardware cannot invent a model summary", RemoteGpuPresentation.InlineSummary(null) == "" && RemoteGpuPresentation.InlineSummary(inventory with { Available = false }) == "");
        var settings = new DeckSettings { RemoteCodexWidth = 760, RemoteCodexHeight = 340 };
        check("Remote board: legacy default page size migrates to the compact viewport", settings.ApplyRemotePanelLayoutPreset() && settings.RemoteCodexWidth == 850 && settings.RemoteCodexHeight == 540);
        settings.RemoteCodexHeight = 500;
        check("Remote cards: later user resizing is preserved", !settings.ApplyRemotePanelLayoutPreset() && settings.RemoteCodexHeight == 500);
        DeckPages.SetSize(settings, DeckPage.RemoteCodex, 850, 700);
        settings.Normalize();
        check("Remote cards: tall card layout survives normalization without increasing other page limits", settings.RemoteCodexHeight == 700 && DeckPages.Limits(settings, DeckPage.Usage).MaxHeight == 400);
        var previous = new DeckSettings { RemoteCodexWidth = 850, RemoteCodexHeight = 620, RemotePanelLayoutVersion = 1 };
        check("Remote board: V14 default migrates once to the compact board viewport", previous.ApplyRemotePanelLayoutPreset() && previous.RemoteCodexWidth == 850 && previous.RemoteCodexHeight == 540 && previous.RemotePanelLayoutVersion == 5);
        var custom = new DeckSettings { RemoteCodexWidth = 940, RemoteCodexHeight = 580, RemotePanelLayoutVersion = 1 };
        check("Remote modules: custom dimensions survive the upgrade", custom.ApplyRemotePanelLayoutPreset() && custom.RemoteCodexWidth == 940 && custom.RemoteCodexHeight == 580);
        var v16 = new DeckSettings { RemoteCodexWidth = 880, RemoteCodexHeight = 520, RemotePanelLayoutVersion = 2 };
        check("Remote board: V16 default migrates once and later resizes stay intact", v16.ApplyRemotePanelLayoutPreset() && v16.RemoteCodexWidth == 850 && v16.RemoteCodexHeight == 540 && !v16.ApplyRemotePanelLayoutPreset());
        var v17 = new DeckSettings { RemoteCodexWidth = 1120, RemoteCodexHeight = 640, RemotePanelLayoutVersion = 3 };
        check("Remote board: V17 default gets the compact proportions once", v17.ApplyRemotePanelLayoutPreset() && v17.RemoteCodexWidth == 850 && v17.RemoteCodexHeight == 540 && !v17.ApplyRemotePanelLayoutPreset());
        var v24 = new DeckSettings { RemoteCodexWidth = 1000, RemoteCodexHeight = 660, RemotePanelLayoutVersion = 4 };
        check("Remote board: V24 default adopts the approved smaller three-column viewport once", v24.ApplyRemotePanelLayoutPreset() && v24.RemoteCodexWidth == 850 && v24.RemoteCodexHeight == 540 && !v24.ApplyRemotePanelLayoutPreset());
        var v24Custom = new DeckSettings { RemoteCodexWidth = 1000, RemoteCodexHeight = 580, RemotePanelLayoutVersion = 4 };
        check("Remote board: a custom V24 viewport remains intact", v24Custom.ApplyRemotePanelLayoutPreset() && v24Custom.RemoteCodexWidth == 1000 && v24Custom.RemoteCodexHeight == 580);
        var v17Custom = new DeckSettings { RemoteCodexWidth = 1120, RemoteCodexHeight = 580, RemotePanelLayoutVersion = 3 };
        check("Remote board: a custom V17 viewport is preserved", v17Custom.ApplyRemotePanelLayoutPreset() && v17Custom.RemoteCodexWidth == 1120 && v17Custom.RemoteCodexHeight == 580);
        var partialDefault = new DeckSettings { RemoteCodexWidth = 880, RemoteCodexHeight = 580, RemotePanelLayoutVersion = 2 };
        check("Remote board: a custom viewport sharing just one old default dimension is preserved", partialDefault.ApplyRemotePanelLayoutPreset() && partialDefault.RemoteCodexWidth == 880 && partialDefault.RemoteCodexHeight == 580);
        var legacyCustom = new DeckSettings { RemoteCodexWidth = 850, RemoteCodexHeight = 580, RemotePanelLayoutVersion = 1 };
        check("Remote board: older partial defaults do not overwrite custom dimensions", legacyCustom.ApplyRemotePanelLayoutPreset() && legacyCustom.RemoteCodexWidth == 850 && legacyCustom.RemoteCodexHeight == 580);
        check("Remote board: the compact default has three columns and wide viewports have four", RemoteDashboardLayout.Columns(RemoteDashboardLayout.DefaultWidth) == 3 && RemoteDashboardLayout.Columns(1000) == 4 && RemoteDashboardLayout.Columns(1200) == 4);
        check("Remote board: narrowing the viewport reduces columns without scaling text", RemoteDashboardLayout.Columns(440) == 1 && RemoteDashboardLayout.Columns(700) == 2 && RemoteDashboardLayout.Columns(880) == 3);
        double boundary = 2 * RemoteDashboardLayout.Padding + RemoteDashboardLayout.Gap + RemoteDashboardLayout.ScrollbarRoom + 2 * RemoteDashboardLayout.MinimumCardWidth;
        check("Remote modules: switching columns reserves room for the gap and scrollbar", RemoteDashboardLayout.Columns(boundary) == 2 && RemoteDashboardLayout.Columns(boundary - 1) == 1);
        check("Remote modules: unavailable layout sizes safely use one column", RemoteDashboardLayout.Columns(double.NaN) == 1 && RemoteDashboardLayout.Columns(double.PositiveInfinity) == 1);
        check("Remote board: all supported widths fit their bounded cards without stretching", Enumerable.Range(440, 761).All(width =>
        {
            int columns = RemoteDashboardLayout.Columns(width);
            double card = RemoteDashboardLayout.CardWidth(width, columns);
            return card >= RemoteDashboardLayout.MinimumCardWidth && card <= 230 && columns * card + (columns - 1) * RemoteDashboardLayout.Gap <= width - 2 * RemoteDashboardLayout.Padding - RemoteDashboardLayout.ScrollbarRoom;
        }));
        check("Remote board: one or two servers cannot stretch across a wide viewport", RemoteDashboardLayout.CardWidth(1120, 1) == 230 && RemoteDashboardLayout.CardWidth(1120, 2) == 230);
        check("Remote board: card width is stable when widening an already full row", RemoteDashboardLayout.CardWidth(1000, 4) == RemoteDashboardLayout.CardWidth(1200, 4));
        check("Remote board: unavailable card dimensions stay finite and bounded", double.IsFinite(RemoteDashboardLayout.CardWidth(double.NaN, 2)) && RemoteDashboardLayout.CardWidth(double.PositiveInfinity, 1) == 230);
        var server = new RemoteCodexServer();
        string[] states = ["running", "finishing", "waiting_input", "waiting_approval", "completed", "failed", "interrupted", "unknown", "idle", "closed", "inactive"];
        var summaryRows = states.Select((state, index) => new RemoteSessionRow(server, new(server.Id, index.ToString()), new() { State = state }, true)).ToList();
        summaryRows.Add(new(server, new(server.Id, "missing"), null, true));
        summaryRows.Add(new(server, new(server.Id, "stale"), new() { State = "running" }, false));
        check("Remote board: state families count accurately without inventing completion", RemoteDashboardSummary.From(summaryRows) is
            { Running: 2, Waiting: 2, Completed: 1, Interrupted: 2, Offline: 1, Other: 5, Total: 13 });
    }

    private static void CheckPresentation(RemoteCodexServer server, Action<string, bool> check)
    {
        var now = DateTimeOffset.Parse("2026-11-09T12:00:00Z");
        var sessions = new[] {
            new RemoteSession { Id = "renamed", UpdatedAt = now, LastDiscussedAt = now.AddDays(-3) },
            new RemoteSession { Id = "recent", UpdatedAt = now.AddHours(-1), LastDiscussedAt = now.AddMinutes(-10) },
            new RemoteSession { Id = "legacy", UpdatedAt = now.AddDays(-1) }, new RemoteSession { Id = "unknown" } };
        check("Remote catalog: actual discussion time beats rename/update time and missing times sort last",
            RemoteSessionPresentation.RecentFirst(sessions).Select(s => s.Id).SequenceEqual(new[] { "recent", "legacy", "renamed", "unknown" }));
        check("Reset countdown: days are unpadded and hours use two digits", RemoteQuotaCountdown.Format(now.AddDays(5).AddHours(1), now) == "5d 01h");
        check("Reset countdown: last day switches to hours and minutes", RemoteQuotaCountdown.Format(now.AddHours(22).AddMinutes(13), now) == "22h 13m");
        check("Reset countdown: one day and one hour boundaries", RemoteQuotaCountdown.Format(now.AddDays(1), now) == "1d 00h" && RemoteQuotaCountdown.Format(now.AddHours(1).AddMinutes(5), now) == "01h 05m");
        check("Reset countdown: expired reset never becomes negative", RemoteQuotaCountdown.Format(now.AddSeconds(-1), now) == "00h 00m");
        var settings = new DeckSettings { RemoteServers = [server], RemoteQuotaServerId = server.Id };
        var reading = new RemoteServerReading(server.Id, server.ConnectionKey, new() { Quota = new() { Windows = [new("7d", 5, now.AddDays(5)), new("5h", 5, now.AddHours(1))] } }, "");
        check("Reset countdown: earliest quota period is selected", RemoteQuotaCountdown.Build(settings, [reading], now).Text == "01h 00m");
        check("Reset countdown: offline snapshots cannot show stale countdown", RemoteQuotaCountdown.Build(settings, [reading with { Error = "offline" }], now).Text == "--");
        var phases = new RemoteRingPhases();
        var ring = new RemoteCompactRing("server:test", "234", 100, null, RemoteCompactRings.Blue, "Running", "running");
        check("Remote motion: polling and tooltip changes preserve the breathing phase", phases.Since(ring, 100) == 100 && phases.Since(ring with { Tip = "new poll" }, 500) == 100);
        var red = ring with { State = "failed", AttentionToken = "error-one" };
        check("Remote motion: an error blinks once and only a new error restarts it", phases.Since(red, 600) == 600 && phases.Since(red, 900) == 600 && phases.Since(red with { AttentionToken = "error-two" }, 1200) == 1200);
        var draft = settings.Copy(); draft.RemoteServers[0].SessionsExpanded = false;
        check("Remote groups: collapse preferences copy independently and do not change manual selections", server.SessionsExpanded && !draft.RemoteServers[0].SessionsExpanded && draft.RemoteSessions.SequenceEqual(settings.RemoteSessions));
    }

    private static void CheckRings(RemoteCodexServer a, RemoteCodexServer b, Action<string, bool> check)
    {
        var settings = new DeckSettings { RemoteServers = [a, b], RemoteSessions = [new(a.Id, "one"), new(a.Id, "two")] };
        RemoteServerReading Reading(params string[] states) => new(a.Id, a.ConnectionKey, new() { ProtocolVersion = 1,
            Sessions = states.Select((state, i) => new RemoteSession { Id = i == 0 ? "one" : "two", State = state }).Append(new() { Id = "ignored", State = "waiting_approval" }).ToList(),
            Quota = new() { Windows = [new("5h", 2, null), new("7d", 48, null)] } }, "");
        RemoteCompactRing Server(params string[] states) => RemoteCompactRings.Build(settings, [Reading(states)])[1];
        check("Remote rings: one quota plus one ring per enabled server, not per session", RemoteCompactRings.Build(settings, []).Select(r => r.Label).SequenceEqual(new[] { "Codex", "234", "12" }));
        check("Remote rings: only selected sessions determine completion", Server("completed", "completed") is { State: "completed", Color: RemoteCompactRings.Green });
        check("Remote rings: mixed completed and running sessions report running", Server("completed", "running") is { State: "running", Color: RemoteCompactRings.Blue });
        check("Remote rings: attention takes priority over running", Server("running", "waiting_approval") is { State: "waiting_input", Color: RemoteCompactRings.Yellow });
        check("Remote rings: missing selected session prevents false completion", Server("completed").State == "unknown");
        check("Remote rings: interrupted turns remain visible", Server("completed", "interrupted").Color == RemoteCompactRings.Red);
        var offline = Reading("running", "running") with { Error = "Disconnected" };
        check("Remote rings: retained snapshot turns gray on disconnect", RemoteCompactRings.Build(settings, [offline])[1] is { State: "offline", Color: RemoteCompactRings.Gray });
        check("Remote rings: enabled server without selections stays gray", RemoteCompactRings.Build(settings, [Reading("completed", "completed")])[2].Color == RemoteCompactRings.Gray);
        check("Remote rings: fresh settings contain no configured servers", new DeckSettings().RemoteServers.Count == 0);
        check("Remote rings: session status can load without a quota source", RemoteCompactRings.QuotaServer(settings) is null);
        settings.RemoteQuotaServerId = a.Id;
        var quota = RemoteCompactRings.Build(settings, [Reading("completed", "completed")])[0];
        check("Remote rings: healthy quota uses green while both arcs show remaining shares", quota is { FillPercent: 98, InnerFillPercent: 52, State: "quota", Color: RemoteCompactRings.Green });
        var extremes = Reading("completed", "completed") with { Snapshot = new() { ProtocolVersion = 1, Quota = new()
            { Windows = [new("5h", 0, null), new("7d", 100, null)] } } };
        var extremeRing = RemoteCompactRings.Build(settings, [extremes])[0];
        check("Remote rings: unused quota is full and exhausted quota is empty", extremeRing is { FillPercent: 100, InnerFillPercent: 0, Color: RemoteCompactRings.Red });
        check("Remote rings: tooltip names remaining quota", extremeRing.Tip.Contains("100%") && extremeRing.Tip.Contains("0%") && !extremeRing.Tip.Contains("已用") && !extremeRing.Tip.Contains("used"));
        var failedQuota = extremes with { Snapshot = extremes.Snapshot! with { Quota = extremes.Snapshot!.Quota! with { Error = "unavailable" } } };
        check("Remote rings: unavailable quota never implies a full remaining allowance", RemoteCompactRings.Build(settings, [failedQuota])[0] is { FillPercent: 0, InnerFillPercent: null, State: "unknown", Color: RemoteCompactRings.Gray });
        settings.RemoteQuotaServerId = b.Id;
        check("Remote rings: explicit source never falls back to another server", RemoteCompactRings.Build(settings, [Reading("completed", "completed")])[0] is { State: "unknown", Color: RemoteCompactRings.Gray });
        b.Enabled = false;
        check("Remote rings: disabled server ring disappears", RemoteCompactRings.Build(settings, []).Count == 2);
        var identity = a.Id; var choices = settings.RemoteSessions.ToArray(); a.HostKeyFingerprint = "saved-pin";
        check("Remote rings: preset opens capsule and keeps saved connection identities and choices", settings.ApplyRemoteCompactPreset() && settings.RemoteCompactOnly && settings.Style != CompactStyle.Line && settings.RemoteServers[0].Id == identity && a.HostKeyFingerprint == "saved-pin" && settings.RemoteSessions.SequenceEqual(choices));
        settings.RemoteCompactPresetVersion = 1;
        settings.MusicPage = settings.UsagePage = settings.MonitorPage = settings.ClipboardPage = settings.DevicesPage = true;
        settings.NotchDevices = settings.CapsuleDevices = false;
        settings.RemoteCodexWidth = 940;
        check("Remote preset: upgrading v1 enables the battery display and shows only the Codex board",
            settings.ApplyRemoteCompactPreset() && settings.ShowsDevices(CompactStyle.Notch) && settings.ShowsDevices(CompactStyle.Capsule)
            && !settings.ShowsDevices(CompactStyle.Line) && DeckPages.Visible(settings).SequenceEqual([DeckPage.RemoteCodex])
            && settings.RemoteCodexWidth == 940 && settings.RemoteSessions.SequenceEqual(choices));
        settings.CapsuleDevices = false;
        var reopened = JsonSerializer.Deserialize<DeckSettings>(JsonSerializer.Serialize(settings))!;
        check("Remote preset: a battery switch turned off after the upgrade stays off when reopened",
            !reopened.ApplyRemoteCompactPreset() && !reopened.ShowsDevices(CompactStyle.Capsule) && reopened.ShowsDevices(CompactStyle.Notch));
    }
    private static void CheckExecutionAndNotices(Action<string, bool> check)
    {
        var now = DateTimeOffset.Parse("2026-11-09T12:00:00Z");
        string language = Loc.Language; Loc.Use(Loc.Chinese);
        try
        {
            check("Execution time: days, hours and minutes use compact units", RemoteExecutionTime.Format(now.AddDays(-2).AddHours(-3).AddMinutes(-15), now) == "2d 3h 15m");
            check("Execution time: zero days and hours are omitted", RemoteExecutionTime.Format(now.AddMinutes(-15), now) == "15m" && RemoteExecutionTime.Format(now.AddHours(-3).AddMinutes(-15), now) == "3h 15m");
            check("Execution time: sub-minute and missing start are explicit", RemoteExecutionTime.Format(now.AddSeconds(-30), now) == "<1m" && RemoteExecutionTime.Format(null, now) == "用时未知");
            check("Execution time: exact days and hours omit zero lower units", RemoteExecutionTime.Format(now.AddDays(-1), now) == "1d" && RemoteExecutionTime.Format(now.AddHours(-1), now) == "1h");
            check("Execution time: minute boundary and future timestamps remain nonnegative", RemoteExecutionTime.Format(now.AddSeconds(-59), now) == "<1m" && RemoteExecutionTime.Format(now.AddMinutes(-1), now) == "1m" && RemoteExecutionTime.Format(now.AddMinutes(1), now) == "<1m");
        }
        finally { Loc.Use(language); }
        var server = new RemoteCodexServer { Name = "64", Enabled = true, UseSsh = false };
        var settings = new DeckSettings { RemoteServers = [server], RemoteSessions = [new(server.Id, "watched")] };
        RemoteServerReading Read(string state) => new(server.Id, server.ConnectionKey, new() { Sessions = [new() { Id = "watched", Title = "MapMind", State = state }, new() { Id = "ignored", State = "completed" }] }, "");
        var tracker = new RemoteCompletionTracker();
        check("Completion notice: initial completed history never triggers", tracker.Update(settings, [Read("completed")]).Count == 0);
        tracker.Update(settings, [Read("running")]); tracker.Update(settings, [Read("waiting_input")]);
        var completed = tracker.Update(settings, [Read("completed")]);
        check("Completion notice: watched execution followed by completion triggers once", completed.Count == 1 && completed[0].Title == "MapMind" && tracker.Update(settings, [Read("completed")]).Count == 0);
        tracker.Update(settings, [Read("running")]); tracker.Update(settings, [Read("interrupted")]);
        check("Completion notice: interrupted work cannot masquerade as a fresh completion", tracker.Update(settings, [Read("completed")]).Count == 0);
        tracker.Update(settings, [Read("running")]); server.Enabled = false; tracker.Update(settings, []); server.Enabled = true;
        check("Completion notice: disabling a server clears its armed reminder", tracker.Update(settings, [Read("completed")]).Count == 0);
        tracker.Update(settings, [Read("running")]); tracker.Update(settings, [Read("running") with { Error = "offline" }]);
        check("Completion notice: a watched task can complete during temporary disconnect", tracker.Update(settings, [Read("completed")]).Count == 1);
        tracker.Update(settings, [Read("running")]); settings.RemoteSessions.Clear(); tracker.Update(settings, []); settings.RemoteSessions.Add(new(server.Id, "watched"));
        check("Completion notice: unselected history does not re-trigger", tracker.Update(settings, [Read("completed")]).Count == 0);

        var waiting = new RemoteWaitingTracker();
        check("Waiting notice: existing waiting history is a baseline, not a new prompt", waiting.Update(settings, [Read("waiting_input")]).Count == 0);
        waiting.Update(settings, [Read("running")]);
        var question = waiting.Update(settings, [Read("waiting_input")]);
        check("Waiting notice: entering waiting after execution emits the selected session once", question.Count == 1 && question[0].Title == "MapMind" && waiting.Update(settings, [Read("waiting_input")]).Count == 0);
        check("Waiting notice: switching between input and approval is still the same wait", waiting.Update(settings, [Read("waiting_approval")]).Count == 0);
        waiting.Update(settings, [Read("waiting_input") with { Error = "offline" }]); waiting.Update(settings, [Read("unknown")]);
        check("Waiting notice: reconnecting or recovering state cannot replay a pending question", waiting.Update(settings, [Read("waiting_input")]).Count == 0);
        waiting.Update(settings, [Read("running")]);
        check("Waiting notice: a later question after the reply can emit again", waiting.Update(settings, [Read("waiting_approval")]).Count == 1);
        waiting.Update(settings, [Read("completed")]);
        check("Waiting notice: a prompt in the next turn is a new wait", waiting.Update(settings, [Read("waiting_input")]).Count == 1);
        check("Waiting notice: answered queued prompts are discarded", RemoteSessionNotices.Eligible(RemoteNoticeKind.Waiting, question, settings, [Read("running")]).Count == 0);
        check("Waiting notice: offline state cannot show retained waiting data", RemoteSessionNotices.Eligible(RemoteNoticeKind.Waiting, question, settings, [Read("waiting_input") with { Error = "offline" }]).Count == 0);
        check("Waiting notice: current waiting sessions remain eligible", RemoteSessionNotices.Eligible(RemoteNoticeKind.Waiting, question, settings, [Read("waiting_input")]).Count == 1);
        settings.RemoteWaitingNotice = false;
        check("Waiting notice: its switch is independent of completion reminders", RemoteSessionNotices.Eligible(RemoteNoticeKind.Waiting, question, settings, [Read("waiting_input")]).Count == 0 && RemoteSessionNotices.Eligible(RemoteNoticeKind.Completion, question, settings, [Read("completed")]).Count == 1);
        settings.RemoteWaitingNotice = true;
        var originalConnection = server.Address; server.Address = "http://127.0.0.1:19001";
        check("Waiting notice: changing the connection starts a fresh baseline", waiting.Update(settings, [Read("waiting_input")]).Count == 0);
        server.Address = originalConnection; waiting.Update(settings, [Read("running")]);
        server.Enabled = false; waiting.Update(settings, []); server.Enabled = true;
        check("Waiting notice: re-enabling a server cannot replay old waiting history", waiting.Update(settings, [Read("waiting_input")]).Count == 0);
        waiting.Update(settings, [Read("running")]); settings.RemoteSessions.Clear(); waiting.Update(settings, []); settings.RemoteSessions.Add(new(server.Id, "watched"));
        check("Waiting notice: removing and reselecting a session drops previous transitions", waiting.Update(settings, [Read("waiting_input")]).Count == 0);
        settings.RemoteSessions.Clear();
        check("Waiting notice: a removed selection is filtered out before displaying", RemoteSessionNotices.Eligible(RemoteNoticeKind.Waiting, question, settings, [Read("waiting_input")]).Count == 0);
        settings.RemoteSessions.Add(new(server.Id, "watched")); waiting.Clear();
        waiting.Update(settings, [Read("running")]); waiting.Update(settings, [Read("running") with { Error = "offline" }]);
        check("Waiting notice: a new question during a temporary disconnect emits on reconnect", waiting.Update(settings, [Read("waiting_input")]).Count == 1);
        settings.RemoteCodexPage = settings.RemoteCompactOnly = false;
        check("Waiting notice: disabling monitoring suppresses both kinds", RemoteSessionNotices.Eligible(RemoteNoticeKind.Waiting, question, settings, [Read("waiting_input")]).Count == 0 && RemoteSessionNotices.Eligible(RemoteNoticeKind.Completion, question, settings, [Read("completed")]).Count == 0);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
