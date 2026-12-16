using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace BrimDeck.Core;

// One authenticated connection and an OS-assigned loopback port per server.
// Passwords are supplied by the Windows secret store or the uncommitted dialog.
public sealed class RemoteSshConnections(Func<Guid, string> password, Func<RemoteCodexServer, string, bool>? trustHost = null) : IDisposable
{
    private sealed class Entry : IDisposable
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public string Key = "";
        public string Failure = "";
        public DateTimeOffset RetryAt;
        public SshClient? Client;
        public ForwardedPortLocal? Forward;
        public void Disconnect() { Forward?.Dispose(); Forward = null; Client?.Dispose(); Client = null; }
        public void Dispose() => Disconnect();
    }
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private bool _disposed;

    public static void Validate(RemoteCodexServer server)
    {
        if (string.IsNullOrWhiteSpace(server.Host) || server.Host.Any(char.IsWhiteSpace) || server.Host.Contains('/') || server.Host.Contains('\\'))
            throw new ArgumentException(Loc.T("请填写服务器 IP 或主机名。", "Enter the server IP address or hostname."));
        if (string.IsNullOrWhiteSpace(server.Username) || server.Username.Any(c => char.IsControl(c)))
            throw new ArgumentException(Loc.T("请填写 SSH 用户名（与 VS Code 连接服务器时相同）。", "Enter the SSH username used in VS Code."));
        if (server.SshPort is < 1 or > 65535 || server.CollectorPort is < 1 or > 65535)
            throw new ArgumentException(Loc.T("端口号必须在 1–65535 之间。", "Port numbers must be between 1 and 65535."));
        if (server.PythonPath.Length > 0 && (!server.PythonPath.StartsWith('/') || server.PythonPath.Any(char.IsControl)))
            throw new ArgumentException(Loc.T("Python 路径请填写 Linux 上解释器的完整绝对路径，或留空自动查找。", "Enter an absolute Linux Python executable path, or leave blank for automatic discovery."));
    }
    public static string Fingerprint(byte[] hostKey) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(hostKey)).TrimEnd('=');
    public static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private ConnectionInfo Connection(RemoteCodexServer server)
    {
        Validate(server);
        string secret = password(server.Id);
        if (secret.Length == 0) throw new IOException(Loc.T("请在“管理会话”中填写 SSH 密码。", "Enter the SSH password in Manage sessions."));
        var keyboard = new KeyboardInteractiveAuthenticationMethod(server.Username);
        keyboard.AuthenticationPrompt += (_, args) =>
        {
            foreach (var prompt in args.Prompts)
                if (prompt.Request.Contains("password", StringComparison.OrdinalIgnoreCase) || prompt.Request.Contains("密码")) prompt.Response = secret;
        };
        return new(server.Host, server.SshPort, server.Username, new PasswordAuthenticationMethod(server.Username, secret), keyboard)
            { Timeout = TimeSpan.FromSeconds(12) };
    }

    private void Verify(BaseClient client, RemoteCodexServer server, Action<string> error)
    {
        client.HostKeyReceived += (_, args) =>
        {
            string received = Fingerprint(args.HostKey);
            if (server.HostKeyFingerprint.Length > 0)
            {
                args.CanTrust = string.Equals(server.HostKeyFingerprint, received, StringComparison.Ordinal);
                if (!args.CanTrust) error(Loc.T("服务器指纹已变化，连接已停止。请先核对服务器，再清除旧指纹重连。", "The server fingerprint changed. Verify the server, then clear the old fingerprint before reconnecting."));
            }
            else if (trustHost?.Invoke(server, received) == true)
            { server.HostKeyFingerprint = received; args.CanTrust = true; }
            else
            {
                args.CanTrust = false;
                error(Loc.T("请先在“管理会话”中连接并确认服务器指纹。", "Connect from Manage sessions first to confirm the server fingerprint."));
            }
        };
    }

    public async Task<Uri> ResolveAsync(RemoteCodexServer server, CancellationToken ct)
    {
        if (!server.UseSsh) return RemoteCodexServer.Endpoint(server.Address);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var entry = _entries.GetOrAdd(server.Id, _ => new());
        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (entry.Key == server.ConnectionKey && entry.RetryAt > DateTimeOffset.UtcNow) throw new IOException(entry.Failure);
            if (entry.Key == server.ConnectionKey && entry.Client?.IsConnected == true && entry.Forward?.IsStarted == true)
                return new($"http://127.0.0.1:{entry.Forward.BoundPort}/");
            entry.Disconnect();
            var client = new SshClient(Connection(server)) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
            string verification = "";
            Verify(client, server, message => verification = message);
            try
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var forward = new ForwardedPortLocal("127.0.0.1", 0, "127.0.0.1", (uint)server.CollectorPort);
                client.AddForwardedPort(forward);
                try { forward.Start(); }
                catch { forward.Dispose(); throw; }
                if (_disposed) { forward.Dispose(); throw new OperationCanceledException(ct); }
                entry.Client = client; entry.Forward = forward; entry.Key = server.ConnectionKey; entry.Failure = ""; entry.RetryAt = default;
                return new($"http://127.0.0.1:{forward.BoundPort}/");
            }
            catch (Exception ex) when (ex is SshException or SocketException or TimeoutException)
            {
                client.Dispose();
                entry.Failure = verification.Length > 0 ? verification : ex is SshAuthenticationException
                    ? Loc.T("SSH 登录失败，请检查用户名和密码。", "SSH authentication failed. Check the username and password.")
                    : Loc.T("SSH 连接失败，请检查 IP、端口和网络。", "SSH connection failed. Check the IP address, port and network.");
                entry.Key = server.ConnectionKey;
                entry.RetryAt = DateTimeOffset.UtcNow.AddSeconds(ex is SshAuthenticationException ? 60 : 20);
                throw new IOException(entry.Failure);
            }
            catch { client.Dispose(); throw; }
        }
        finally { entry.Gate.Release(); }
    }

    // This is called only by the explicit Install/start collector button.
    public async Task InstallCollectorAsync(RemoteCodexServer server, CancellationToken ct)
    {
        var endpoint = await ResolveAsync(server, ct).ConfigureAwait(false);
        var entry = _entries[server.Id];
        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        string? staging = null;
        try
        {
            string verification = "";
            using var sftp = new SftpClient(Connection(server));
            Verify(sftp, server, message => verification = message);
            try { await sftp.ConnectAsync(ct).ConfigureAwait(false); }
            catch (SshException) { throw new IOException(verification.Length > 0 ? verification : Loc.T("无法建立 SFTP 上传连接。", "Cannot establish the SFTP upload connection.")); }
            staging = sftp.WorkingDirectory.TrimEnd('/') + "/.brimdeck-install-" + Guid.NewGuid().ToString("N");
            sftp.CreateDirectory(staging);
            foreach (string filename in new[] { "agent.py", "install.sh" })
            {
                ct.ThrowIfCancellationRequested();
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BrimDeck.RemoteCodex." + filename)
                    ?? throw new IOException("Collector resource missing.");
                sftp.UploadFile(stream, staging + "/" + filename, true);
            }
            using var command = entry.Client!.CreateCommand("BRIMDECK_AUTOSTART=1 BRIMDECK_COLLECTOR_PORT=" + server.CollectorPort +
                " BRIMDECK_PYTHON=" + ShellQuote(server.PythonPath) + " bash " + ShellQuote(staging + "/install.sh"));
            command.CommandTimeout = TimeSpan.FromSeconds(45);
            await command.ExecuteAsync(ct).ConfigureAwait(false);
            if (command.ExitStatus is 20 or 21) throw new IOException(Loc.T("未找到可用的 Python 3.10+。请在“Python 路径”填写 Conda / 虚拟环境中 Python 的完整路径；不需要更改系统 Python。", "No usable Python 3.10+ found. Set Python path to your Conda or virtual environment executable; the system Python need not change."));
            if (command.ExitStatus == 22) throw new IOException(Loc.T("采集端未能启动。请检查端口是否已被占用，并查看 Linux 采集端目录中的 collector.log。", "Collector startup failed. Check whether the port is in use and review collector.log in the Linux collector directory."));
            if (command.ExitStatus != 0) throw new IOException(Loc.T("采集端安装失败，请检查指定 Python、bash 和用户目录写入权限。", "Collector installation failed. Check the selected Python, bash and home directory write access."));
            foreach (string filename in new[] { "agent.py", "install.sh" }) sftp.DeleteFile(staging + "/" + filename);
            sftp.DeleteDirectory(staging); staging = null;
            using var health = new RemoteCodexClient();
            await health.VerifyCollectorAsync(endpoint, server.CollectorPort, ct, requireQuotaProxy: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SshException or SocketException or TimeoutException)
        { throw new IOException(Loc.T("SSH 安装采集端失败，请检查连接和服务器环境。", "Collector installation over SSH failed. Check the connection and server environment.")); }
        finally { entry.Gate.Release(); }
    }

    public async Task<string> RunQuotaProxyActionAsync(RemoteCodexServer server, RemoteQuotaProxy? proxy, bool test, CancellationToken ct)
    {
        if (!server.UseSsh)
            throw new ArgumentException(Loc.T("通过 SSH 连接后才能从这里配置或测试代理。", "Use an SSH connection to configure or test the proxy here."));
        var endpoint = await ResolveAsync(server, ct).ConfigureAwait(false);
        var entry = _entries[server.Id];
        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var health = new RemoteCodexClient();
            await health.VerifyCollectorAsync(endpoint, server.CollectorPort, ct, requireQuotaProxy: true).ConfigureAwait(false);
            const string setup = "dir=\"${XDG_DATA_HOME:-$HOME/.local/share}/brimdeck-codex\"; " +
                "IFS= read -r python < \"$dir/python-path\" || exit 21; ";
            string action = test ? "test-quota" : "set-quota-proxy";
            string arguments = proxy is null ? "" : " --proxy-ip " + ShellQuote(proxy.Address) +
                " --proxy-port " + proxy.Port.ToString(CultureInfo.InvariantCulture);
            using var command = entry.Client!.CreateCommand(setup + "\"$python\" \"$dir/agent.py\" " + action + arguments);
            command.CommandTimeout = TimeSpan.FromSeconds(12);
            await command.ExecuteAsync(ct).ConfigureAwait(false);
            if (command.ExitStatus is 2 or 21 or 126 or 127)
                throw new IOException(Loc.T("请先在「服务器连接」中点击「安装/启动采集端」，更新所选服务器上的采集端。", "First update the collector on the selected server using Install/start collector in Server connections."));
            if (command.ExitStatus != 0)
                throw new IOException(Loc.T("无法在 Linux 上配置或测试额度代理，请检查采集端和用户目录权限。", "Could not configure or test quota on Linux. Check the collector and home directory permissions."));
            return command.Result.Trim();
        }
        catch (Exception ex) when (ex is SshException or SocketException or TimeoutException)
        { throw new IOException(Loc.T("Linux 额度代理操作超时或 SSH 连接中断。", "The Linux quota proxy operation timed out or the SSH connection was interrupted.")); }
        finally { entry.Gate.Release(); }
    }

    public void Retain(IEnumerable<RemoteCodexServer> servers)
    {
        var valid = servers.Where(s => s.Enabled && s.UseSsh).ToDictionary(s => s.Id, s => s.ConnectionKey);
        foreach (var (id, entry) in _entries)
            if ((!valid.TryGetValue(id, out var key) || entry.Key != key) && entry.Gate.Wait(0))
                try { entry.Disconnect(); entry.Key = ""; entry.Failure = ""; entry.RetryAt = default; } finally { entry.Gate.Release(); }
    }
    public void Dispose()
    {
        _disposed = true;
        foreach (var entry in _entries.Values) entry.Dispose();
    }
}
