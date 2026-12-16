using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrimDeck.Core;

public sealed record RemoteBarkOptions(bool Enabled = false, bool Completion = true, bool Waiting = true)
{
    public bool Allows(RemoteNoticeKind kind) => Enabled && (kind == RemoteNoticeKind.Completion ? Completion : Waiting);
}

public sealed class BarkPushTarget
{
    public Uri Endpoint { get; }
    public string DeviceKey { get; }
    public string Address { get; }
    private BarkPushTarget(Uri endpoint, string key, string address) { Endpoint = endpoint; DeviceKey = key; Address = address; }

    public static BarkPushTarget Parse(string address)
    {
        string value = address.Trim();
        // A bare device key uses Bark's official service. App example URLs may
        // contain sample title/body segments; these are not part of the key.
        if (!value.Contains("://") && ValidKey(value)) value = "https://api.day.app/" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.Scheme == "http" && !uri.IsLoopback || uri.UserInfo.Length > 0)
            throw InvalidAddress();
        string key = Uri.UnescapeDataString(uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "");
        if (!ValidKey(key) || key == "push") throw InvalidAddress();
        string origin = uri.GetLeftPart(UriPartial.Authority);
        return new(new Uri(origin + "/push"), key, origin + "/" + Uri.EscapeDataString(key));
    }
    private static bool ValidKey(string key) => key.Length is > 0 and <= 512 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static ArgumentException InvalidAddress() => new(Loc.T("请填写 Bark App 中复制的 HTTPS 推送地址，或仅填写设备 Key。", "Enter the HTTPS push URL copied from Bark, or a device key."));
}

public sealed record BarkPushMessage(string Title, string Body, string Group, string Subtitle);
public sealed record BarkPushResult(bool Success, string Message);

public sealed class BarkPushClient : IDisposable
{
    private readonly HttpClient _http;
    public BarkPushClient(HttpMessageHandler? handler = null)
    {
        _http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false });
        _http.Timeout = Timeout.InfiniteTimeSpan;
    }
    public async Task<BarkPushResult> SendAsync(BarkPushTarget target, BarkPushMessage message, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            // The key stays in the POST body, never in the request URL or logs.
            var payload = new Dictionary<string, string>
            {
                ["device_key"] = target.DeviceKey, ["title"] = message.Title,
                ["group"] = message.Group, ["level"] = "active"
            };
            if (message.Body.Length > 0) payload["body"] = message.Body;
            if (message.Subtitle.Length > 0) payload["subtitle"] = message.Subtitle;
            using var request = new HttpRequestMessage(HttpMethod.Post, target.Endpoint)
            {
                Content = JsonContent.Create(payload)
            };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return new(false, Loc.T($"Bark 请求失败（HTTP {(int)response.StatusCode}）。", $"Bark request failed (HTTP {(int)response.StatusCode})."));
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[8193]; int length = 0, read;
            while (length < bytes.Length && (read = await stream.ReadAsync(bytes.AsMemory(length), timeout.Token).ConfigureAwait(false)) > 0) length += read;
            if (length > 8192) return new(false, Loc.T("Bark 返回内容过长，未确认成功。", "Bark response was too large; success is unconfirmed."));
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length));
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out int status) || status != 200)
                return new(false, Loc.T("Bark 未确认接收，请检查推送地址和 Key。", "Bark did not confirm acceptance; check the URL and key."));
            return new(true, Loc.T("Bark 已接受推送，请查看手机通知。", "Bark accepted the push; check your phone."));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return new(false, Loc.T("Bark 请求超时，未自动重发。", "Bark request timed out; it was not retried automatically.")); }
        catch (HttpRequestException) { return new(false, Loc.T("无法连接 Bark，请检查网络或推送服务。", "Cannot reach Bark; check the network or push service.")); }
        catch (IOException) { return new(false, Loc.T("读取 Bark 响应失败，未确认成功。", "Could not read the Bark response; success is unconfirmed.")); }
        catch (JsonException) { return new(false, Loc.T("Bark 返回格式无效，未确认成功。", "Bark returned an invalid response; success is unconfirmed.")); }
    }
    public void Dispose() => _http.Dispose();
}
