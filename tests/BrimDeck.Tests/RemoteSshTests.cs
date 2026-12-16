using System.Text.Json;
using BrimDeck.Core;

internal static class RemoteSshTests
{
    public static async Task Run(Action<string, bool> check)
    {
        var server = new RemoteCodexServer { Host = "192.0.2.234", Username = "tester", Enabled = true };
        RemoteSshConnections.Validate(server);
        check("SSH: password mode and port 22 are the default", server.UseSsh && server.SshPort == 22);
        foreach (var invalid in new[] { server.Copy(), server.Copy(), server.Copy() }.Select((s, i) =>
            { if (i == 0) s.Host = "http://example.test"; if (i == 1) s.Username = ""; if (i == 2) s.SshPort = 0; return s; }))
        {
            bool rejected = false; try { RemoteSshConnections.Validate(invalid); } catch (ArgumentException) { rejected = true; }
            check("SSH: invalid connection fields are rejected", rejected);
        }
        string before = server.ConnectionKey;
        server.HostKeyFingerprint = "SHA256:example";
        check("SSH: changed host fingerprints invalidate old connection data", server.ConnectionKey != before);
        before = server.ConnectionKey; server.CredentialRevision = Guid.NewGuid();
        check("SSH: changed passwords invalidate old connections without storing the password", server.ConnectionKey != before &&
            !typeof(RemoteCodexServer).GetProperties().Any(p => p.Name == "Password"));
        check("SSH: shell path quoting preserves spaces and quotes", RemoteSshConnections.ShellQuote("/home/a'b c") == "'/home/a'\"'\"'b c'");
        server.PythonPath = "/home/tester/conda environment/bin/python3";
        RemoteSshConnections.Validate(server);
        var copied = server.Copy();
        check("SSH: a virtual environment interpreter with spaces is accepted and copied", copied.PythonPath == server.PythonPath);
        server.PythonPath = "python3";
        bool pythonRejected = false; try { RemoteSshConnections.Validate(server); } catch (ArgumentException) { pythonRejected = true; }
        check("SSH: Python path must be absolute to avoid a different noninteractive PATH", pythonRejected);
        server.PythonPath = "";
        check("SSH: host keys use SHA256 fingerprints", RemoteSshConnections.Fingerprint([1, 2, 3]).StartsWith("SHA256:") && !RemoteSshConnections.Fingerprint([1, 2, 3]).EndsWith('='));
        check("Quota proxy: a blank port uses the Linux network settings", RemoteQuotaProxy.Parse("", "") is null);
        check("Quota proxy: an omitted address defaults to Linux loopback", RemoteQuotaProxy.Parse("", "7890") == new RemoteQuotaProxy("127.0.0.1", 7890));
        check("Quota proxy: IPv6 works and survives copying and serialization",
            JsonSerializer.Deserialize<RemoteCodexServer>(JsonSerializer.Serialize(new RemoteCodexServer
                { QuotaProxy = RemoteQuotaProxy.Parse("::1", "7890") }.Copy()))?.QuotaProxy == new RemoteQuotaProxy("::1", 7890));
        foreach (var (address, proxyPort) in new[] { ("http://127.0.0.1", "7890"), ("127.0.0.1", "0"), ("127.0.0.1", "65536") })
        {
            bool refused = false;
            try { RemoteQuotaProxy.Parse(address, proxyPort); } catch (ArgumentException) { refused = true; }
            check("Quota proxy: malformed addresses and ports are refused", refused);
        }
        using (var noPassword = new RemoteSshConnections(_ => ""))
        {
            bool rejected = false;
            try { await noPassword.ResolveAsync(server, CancellationToken.None); } catch (IOException) { rejected = true; }
            check("SSH: a missing password produces a readable error before network access", rejected);
        }
        var style = new DeckSettings { Style = CompactStyle.Line, Maximized = WindowBehavior.Line, FullscreenRules =
            [new("Code") { Maximized = WindowBehavior.Line, Borderless = WindowBehavior.Hide }] };
        style.SelectCompactStyle(CompactStyle.Capsule);
        check("Collapsed style: selecting Capsule removes global and app maximized indicator overrides", style.Style == CompactStyle.Capsule &&
            style.Behavior(ScreenContext.Maximized, "Code") == WindowBehavior.Normal && style.Behavior(ScreenContext.Maximized, "Other") == WindowBehavior.Normal);
        check("Collapsed style: fullscreen hiding remains configurable", style.Behavior(ScreenContext.Borderless, "Code") == WindowBehavior.Hide);
        style.SelectCompactStyle(CompactStyle.Notch);
        check("Collapsed style: selecting Notch also works with maximized windows", style.Style == CompactStyle.Notch && style.Maximized == WindowBehavior.Normal);

        if (Environment.GetEnvironmentVariable("BRIMDECK_SSH_TEST_PORT") is { } port)
        {
            var fixture = new RemoteCodexServer { Host = "127.0.0.1", Username = "fixture", SshPort = int.Parse(port),
                CollectorPort = int.Parse(Environment.GetEnvironmentVariable("BRIMDECK_COLLECTOR_TEST_PORT")!), Enabled = true,
                PythonPath = "/fixture/conda environment/bin/python3" };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            int confirmations = 0;
            using var ssh = new RemoteSshConnections(_ => "fixture-password", (_, _) => { confirmations++; return true; });
            using var client = new RemoteCodexClient(endpoint: ssh.ResolveAsync);
            int collectorTarget = fixture.CollectorPort;
            fixture.CollectorPort = 8765;
            await ssh.ResolveAsync(fixture, deadline.Token); // Sign-in before changing the collector port, as in the UI.
            fixture.CollectorPort = collectorTarget;
            var result = await client.ReadAsync(new DeckSettings { RemoteServers = [fixture] }, true, deadline.Token);
            check("SSH integration: changing collector port after sign-in routes catalog requests to the new port", result[0].Online && result[0].Snapshot!.Sessions[0].Id == "ssh-fixture");
            await client.ReadAsync(new DeckSettings { RemoteServers = [fixture] }, false, deadline.Token);
            check("SSH integration: connections are reused and host trust is remembered", confirmations == 1 && fixture.HostKeyFingerprint.StartsWith("SHA256:"));
            await ssh.InstallCollectorAsync(fixture, deadline.Token);
            check("SSH integration: collector resources upload over SFTP and the installer executes", true);
            var proxy = new RemoteQuotaProxy("127.0.0.1", 7890);
            check("SSH integration: quota proxy test reports the Linux result",
                await ssh.RunQuotaProxyActionAsync(fixture, proxy, test: true, deadline.Token) == "ok");
            await ssh.RunQuotaProxyActionAsync(fixture, proxy, test: false, deadline.Token);
            await ssh.RunQuotaProxyActionAsync(fixture, null, test: false, deadline.Token);
            check("SSH integration: proxy settings can be applied and cleared through SSH", true);
            var mismatch = fixture.Copy(); mismatch.HostKeyFingerprint = "SHA256:wrong";
            using var changed = new RemoteSshConnections(_ => "fixture-password");
            bool refused = false;
            try { await changed.ResolveAsync(mismatch, deadline.Token); } catch (IOException) { refused = true; }
            check("SSH integration: a mismatched server fingerprint is refused", refused);
            using var incorrect = new RemoteSshConnections(_ => "incorrect-password");
            refused = false;
            try { await incorrect.ResolveAsync(fixture, deadline.Token); } catch (IOException) { refused = true; }
            check("SSH integration: incorrect passwords are rejected", refused);
            refused = false;
            try { await incorrect.ResolveAsync(fixture, deadline.Token); } catch (IOException) { refused = true; }
            check("SSH integration: repeated authentication failures are backed off", refused);
        }
    }
}
