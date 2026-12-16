using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BrimDeck.Core;

// A server's identity is independent of its editable display name and tunnel address.
public sealed class RemoteCodexServer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Linux";
    public string Address { get; set; } = "http://127.0.0.1:18234";
    public bool UseSsh { get; set; } = true;
    public string Host { get; set; } = "";
    public int SshPort { get; set; } = 22;
    public string Username { get; set; } = "";
    public int CollectorPort { get; set; } = 8765;
    public string PythonPath { get; set; } = "";
    public RemoteQuotaProxy? QuotaProxy { get; set; }
    public bool SessionsExpanded { get; set; } = true;
    public bool DashboardExpanded { get; set; } = true;
    public string HostKeyFingerprint { get; set; } = "";
    public bool RememberPassword { get; set; } = true;
    public Guid CredentialRevision { get; set; }
    [JsonIgnore] public string ConnectionKey => UseSsh ? JsonSerializer.Serialize(new { Host, SshPort, Username, CollectorPort, HostKeyFingerprint, CredentialRevision }) : Address;
    public bool Enabled { get; set; }
    public RemoteCodexServer Copy() => (RemoteCodexServer)MemberwiseClone();
    public static Uri Endpoint(string address)
    {
        if (!Uri.TryCreate(address.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            uri.Scheme == "http" && !uri.IsLoopback)
            throw new ArgumentException(Loc.T("请填写 SSH 转发的本机 HTTP 地址，或 HTTPS 地址。", "Use a local HTTP SSH tunnel address or an HTTPS address."));
        return uri;
    }
}

public sealed record RemoteQuotaProxy(string Address, int Port)
{
    public static RemoteQuotaProxy? Parse(string address, string port)
    {
        if (string.IsNullOrWhiteSpace(port)) return null;
        if (!int.TryParse(port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number is < 1 or > 65535)
            throw new ArgumentException(Loc.T("代理端口必须在 1–65535 之间。", "Enter a proxy port from 1 to 65535."));
        address = string.IsNullOrWhiteSpace(address) ? "127.0.0.1" : address.Trim();
        if (address.Contains('%') || !IPAddress.TryParse(address, out var ip))
            throw new ArgumentException(Loc.T("请填写 Linux 能访问的 IPv4 或 IPv6 代理地址。", "Enter an IPv4 or IPv6 proxy address reachable from Linux."));
        return new(ip.ToString(), number);
    }
}

public sealed record RemoteSessionChoice(Guid ServerId, string SessionId, string Title = "", string Cwd = "");
public sealed record RemoteSession
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Cwd { get; init; } = "";
    public string State { get; init; } = "unknown";
    public string Source { get; init; } = "";
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset? LastDiscussedAt { get; init; }
    public DateTimeOffset? RunStartedAt { get; init; }
    public bool Archived { get; init; }
}
public sealed record RemoteQuota
{
    public string Plan { get; init; } = "";
    public string Error { get; init; } = "";
    public DateTimeOffset? FetchedAt { get; init; }
    public List<RemoteQuotaWindow> Windows { get; init; } = [];
}
public sealed record RemoteQuotaWindow(string Label, double UsedPercent, DateTimeOffset? ResetAt);
public sealed record RemoteGpuGroup(string Model, int Count);
public sealed record RemoteGpuInventory
{
    public bool Available { get; init; }
    public List<RemoteGpuGroup> Devices { get; init; } = [];
    public string Error { get; init; } = "";
    public DateTimeOffset? FetchedAt { get; init; }
}
public sealed record RemoteCodexSnapshot
{
    public int ProtocolVersion { get; init; }
    public DateTimeOffset CollectedAt { get; init; }
    public List<RemoteSession> Sessions { get; init; } = [];
    public RemoteQuota? Quota { get; init; }
    public RemoteGpuInventory? Gpu { get; init; }
    public int? NextCursor { get; init; }
}
public sealed record RemoteServerReading(Guid ServerId, string Address, RemoteCodexSnapshot? Snapshot, string Error)
{
    public bool Online => Snapshot is not null && Error.Length == 0;
}
public sealed record RemoteSessionRow(RemoteCodexServer Server, RemoteSessionChoice Choice, RemoteSession? Session, bool Online)
{
    public string Title => Session?.Title is { Length: > 0 } title ? title : Choice.Title.Length > 0 ? Choice.Title : Choice.SessionId;
    public string State => !Online ? "offline" : Session?.State ?? "unknown";
}

public static class RemoteCodexLists
{
    // Only explicit choices enter the dashboard. Completion, age and connectivity never add or remove a choice.
    public static List<RemoteSessionRow> Selected(DeckSettings settings, IReadOnlyList<RemoteServerReading> readings)
    {
        var result = new List<RemoteSessionRow>();
        foreach (var choice in settings.RemoteSessions)
        {
            if (settings.RemoteServers.FirstOrDefault(s => s.Id == choice.ServerId) is not { } server) continue;
            var reading = readings.FirstOrDefault(r => r.ServerId == server.Id && r.Address == server.ConnectionKey);
            var session = reading?.Snapshot?.Sessions.FirstOrDefault(s => s.Id == choice.SessionId);
            result.Add(new(server, choice, session, server.Enabled && reading?.Online == true));
        }
        return result;
    }
    public static string StateLabel(string state) => state switch
    {
        "running" => Loc.T("正在执行", "Running"), "waiting_approval" => Loc.T("等待审批", "Awaiting approval"),
        "waiting_input" => Loc.T("等待输入", "Awaiting input"), "completed" => Loc.T("本轮完成", "Turn completed"),
        "finishing" => Loc.T("正在收尾", "Finishing"), "interrupted" => Loc.T("已中断", "Interrupted"),
        "failed" => Loc.T("执行失败", "Failed"), "idle" => Loc.T("空闲", "Idle"),
        "closed" => Loc.T("已退出", "Closed"), "offline" => Loc.T("服务器离线或已停用", "Server offline or disabled"),
        "inactive" => Loc.T("未检测到会话进程", "Session process not detected"),
        _ => Loc.T("状态未知", "Unknown")
    };
}

// HTTP is only permitted over loopback, e.g. ssh -L 18234:127.0.0.1:8765 server234.
// Linux returns sanitized state and quota figures; Codex credentials never cross this connection.
public sealed class RemoteCodexClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Func<RemoteCodexServer, CancellationToken, Task<Uri>>? _endpoint;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { NumberHandling = JsonNumberHandling.Strict };
    public RemoteCodexClient(HttpMessageHandler? handler = null, Func<RemoteCodexServer, CancellationToken, Task<Uri>>? endpoint = null)
    {
        _http = handler is null ? new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) : new(handler);
        _endpoint = endpoint;
    }

    public async Task<IReadOnlyList<RemoteServerReading>> ReadAsync(DeckSettings settings, bool catalog, CancellationToken ct)
        => await Task.WhenAll(settings.RemoteServers.Where(s => s.Enabled).Select(server => ReadServerAsync(server,
            settings.RemoteSessions.Where(c => c.ServerId == server.Id).Select(c => c.SessionId).ToArray(), catalog,
            RemoteCompactRings.QuotaServer(settings)?.Id == server.Id, ct)));

    public async Task VerifyCollectorAsync(Uri endpoint, int port, CancellationToken ct, bool requireQuotaProxy = false)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
        do
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                using var response = await _http.GetAsync(new Uri(endpoint, "health"), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode) throw WrongCollector(port);
                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                var bytes = new byte[8193];
                int size = 0, read;
                while (size < bytes.Length && (read = await body.ReadAsync(bytes.AsMemory(size), timeout.Token)) > 0) size += read;
                if (size > 8192) throw WrongCollector(port);
                try
                {
                    using var json = JsonDocument.Parse(bytes.AsMemory(0, size));
                    var root = json.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw WrongCollector(port);
                    bool identity = root.TryGetProperty("service", out var service)
                        ? service.ValueKind == JsonValueKind.String && service.GetString() == "brimdeck-codex"
                        : root.TryGetProperty("collectedAt", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out _);
                    if (!identity || !root.TryGetProperty("protocolVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
                        !version.TryGetInt32(out int protocol) || protocol != 1) throw WrongCollector(port);
                    if (requireQuotaProxy && (!root.TryGetProperty("quotaProxy", out var proxy) || proxy.ValueKind != JsonValueKind.True))
                        throw new IOException(Loc.T("请先在「服务器连接」中点击「安装/启动采集端」，更新所选服务器上的采集端。", "First update the collector on the selected server using Install/start collector in Server connections."));
                    return;
                }
                catch (JsonException) { throw WrongCollector(port); }
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(200, ct);
        } while (DateTimeOffset.UtcNow < deadline);
        throw new IOException(Loc.T($"采集端没有响应（端口 {port}）。安装未确认成功，请检查采集端启动日志、Python 路径或 SSH 转发权限。", $"Collector did not respond on port {port}. Installation is unconfirmed. Check collector logs, the Python path or SSH forwarding permissions."));
    }

    private static IOException WrongCollector(int port) => new(Loc.T(
        $"端口 {port} 上响应的不是 BrimDeck 采集端。请把“采集端端口”改为其他空闲端口（例如 18765），然后重新安装/启动。SSH 登录端口无需改动。",
        $"Port {port} is not serving the BrimDeck collector. Set Collector port to an unused port (for example 18765), then install/start again. Keep the SSH sign-in port unchanged."));

    private async Task<RemoteServerReading> ReadServerAsync(RemoteCodexServer server, string[] ids, bool catalog, bool includeQuota, CancellationToken ct)
    {
        try
        {
            var root = _endpoint is null ? RemoteCodexServer.Endpoint(server.Address) : await _endpoint(server, ct);
            RemoteCodexSnapshot? snapshot = null;
            var sessions = new List<RemoteSession>();
            var seen = new HashSet<int>();
            int? cursor = 0;
            do
            {
                ct.ThrowIfCancellationRequested();
                string path = catalog ? $"v1/sessions?cursor={cursor}&limit=200" : "v1/snapshot?ids=" + Uri.EscapeDataString(string.Join(",", ids)) + (includeQuota ? "&quota=1" : "&quota=0");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var response = await _http.GetAsync(new Uri(root, path), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var buffer = new MemoryStream();
                var chunk = new byte[8192];
                int count;
                while ((count = await body.ReadAsync(chunk, timeout.Token)) > 0)
                {
                    if (buffer.Length + count > 2_000_000) throw new InvalidDataException("Response exceeds 2 MB.");
                    buffer.Write(chunk, 0, count);
                }
                snapshot = JsonSerializer.Deserialize<RemoteCodexSnapshot>(buffer.ToArray(), Json) ?? throw new InvalidDataException("Empty response.");
                if (snapshot.ProtocolVersion != 1 || snapshot.Sessions is null || snapshot.Sessions.Any(s => s is null || string.IsNullOrWhiteSpace(s.Id)))
                    throw new InvalidDataException("Unsupported collector response.");
                sessions.AddRange(snapshot.Sessions.Select(s => s with { Title = s.Title ?? "", Cwd = s.Cwd ?? "", State = s.State ?? "unknown" }));
                if (snapshot.Quota is { } quota) snapshot = snapshot with { Quota = quota with
                    { Plan = quota.Plan ?? "", Error = quota.Error ?? "", Windows = [.. (quota.Windows ?? []).Where(w => w is not null && double.IsFinite(w.UsedPercent))] } };
                if (snapshot.Gpu is { } gpu) snapshot = snapshot with { Gpu = gpu with
                    { Error = gpu.Error ?? "", Devices = [.. (gpu.Devices ?? []).Where(d => d is not null && d.Count is > 0 and <= 512 &&
                        !string.IsNullOrWhiteSpace(d.Model) && d.Model.Length <= 200 && !d.Model.Any(char.IsControl)).Take(64)] } };
                if (sessions.Count > 100_000) throw new InvalidDataException("Session catalog exceeds 100,000 entries.");
                cursor = catalog ? snapshot.NextCursor : null;
                if (cursor is { } next && (next <= 0 || !seen.Add(next))) throw new InvalidDataException("Invalid catalog cursor.");
            } while (cursor is not null);
            return new(server.Id, server.ConnectionKey, snapshot! with { Sessions = [.. sessions.DistinctBy(s => s.Id)] }, "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(server.Id, server.ConnectionKey, null, Loc.T("连接超时，请检查服务器地址与 SSH 登录。", "Connection timed out. Check the server address and SSH sign-in.")); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or ArgumentException or IOException)
        { return new(server.Id, server.ConnectionKey, null, ex is HttpRequestException ? Loc.T("无法读取采集服务；SSH 用户请先点击“安装/启动采集端”。", "Cannot read the collector. For SSH, use Install/start collector first.") : ex.Message); }
    }
    public void Dispose() => _http.Dispose();
}
