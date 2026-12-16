using System.Globalization;
using System.Text;

namespace BrimDeck.Core;

// Called from the lead window's dispatcher. All continuations retain that
// context; requests are asynchronous and never await inside the polling path.
public sealed class RemoteBarkNotifier : IDisposable
{
    public static readonly Guid SecretId = new("e82e2be7-1e69-4a5e-b49f-2b8e9b6c5d30");
    private sealed record Pending(RemoteNoticeKind Kind, RemoteSessionNotice[] Notices, DateTimeOffset At, int Revision);
    private readonly Func<(DeckSettings Settings, IReadOnlyList<RemoteServerReading> Readings)> _current;
    private readonly Func<string> _address;
    private readonly Func<DateTimeOffset> _clock;
    private readonly BarkPushClient _client;
    private readonly Queue<Pending> _queue = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _sending;
    private bool _pumping, _disposed;
    private int _revision;
    public string LastStatus { get; private set; } = Loc.T("尚未发送手机通知。", "No phone notifications sent yet.");
    public Task PendingDelivery { get; private set; } = Task.CompletedTask;
    public event Action? StatusChanged;

    public RemoteBarkNotifier(Func<(DeckSettings, IReadOnlyList<RemoteServerReading>)> current, Func<string> address,
        BarkPushClient? client = null, Func<DateTimeOffset>? clock = null)
    { _current = current; _address = address; _client = client ?? new(); _clock = clock ?? (() => DateTimeOffset.UtcNow); }

    public void Enqueue(RemoteNoticeKind kind, IReadOnlyList<RemoteSessionNotice> notices)
    {
        if (_disposed || !_current().Settings.RemoteBark.Allows(kind)) return;
        foreach (var group in notices.GroupBy(n => n.ServerId))
        {
            if (_queue.Count >= 32) _queue.Dequeue();
            _queue.Enqueue(new(kind, group.ToArray(), _clock(), _revision));
        }
        if (!_pumping && _queue.Count > 0) { _pumping = true; PendingDelivery = PumpAsync(); }
    }

    public void ConfigurationChanged()
    {
        _revision++; _queue.Clear(); _sending?.Cancel();
    }

    private async Task PumpAsync()
    {
        try
        {
            while (!_disposed && _queue.TryDequeue(out var item))
            {
                foreach (var notice in item.Notices)
                {
                    if (_disposed || item.Revision != _revision || _clock() - item.At > TimeSpan.FromMinutes(2)) break;
                    var state = _current();
                    if (!state.Settings.RemoteBark.Allows(item.Kind)) break;
                    var row = RemoteCodexLists.Selected(state.Settings, state.Readings)
                        .FirstOrDefault(r => r.Server.Id == notice.ServerId && r.Choice.SessionId == notice.SessionId);
                    if (row is null || !row.Server.Enabled || item.Kind == RemoteNoticeKind.Waiting && (!row.Online || !RemoteSessionNotices.IsWaiting(row.State))) continue;
                    using var sending = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _sending = sending;
                    try
                    {
                        var target = BarkPushTarget.Parse(_address());
                        var result = await _client.SendAsync(target, Message(item.Kind, notice, item.At), sending.Token);
                        if (!_disposed && item.Revision == _revision) SetStatus(result.Message);
                    }
                    catch (ArgumentException) { if (!_disposed) SetStatus(Loc.T("尚未配置有效的 Bark 推送地址。", "A valid Bark push URL has not been configured.")); }
                    catch (OperationCanceledException) { }
                    finally { _sending = null; }
                }
            }
        }
        finally { _pumping = false; }
    }

    private void SetStatus(string text)
    {
        LastStatus = _clock().ToLocalTime().ToString("HH:mm:ss") + " · " + text; StatusChanged?.Invoke();
    }

    public Task<BarkPushResult> TestAsync(string address, CancellationToken cancellation)
    {
        var server = _current().Settings.RemoteServers.FirstOrDefault(s => s.Enabled);
        var notice = new RemoteSessionNotice(server?.Id ?? Guid.Empty, server?.Name ?? Loc.T("本机", "Local"), "test", Loc.T("测试通知", "Push test"));
        return _client.SendAsync(BarkPushTarget.Parse(address), Message(RemoteNoticeKind.Completion, notice, _clock()), cancellation);
    }

    public static BarkPushMessage Message(RemoteNoticeKind kind, RemoteSessionNotice notice, DateTimeOffset at)
    {
        string server = CompactLabel(notice.ServerName, 8);
        string name = CompactLabel(notice.Title, Math.Min(16, 19 - Cells(server)));
        if (name.Length == 0) name = Loc.T("会话", "Session");
        string icon = kind == RemoteNoticeKind.Completion ? "✅" : "🟡";
        return new($"{icon} {server} · {name} · {at.ToLocalTime():HH:mm}", "", "SessionMonitor · " + notice.ServerName, "");
    }

    // A character budget keeps short names readable without splitting emoji or
    // CJK. iOS still chooses its own headline font and may wrap at larger sizes.
    private static int Cells(string value) => StringInfo.ParseCombiningCharacters(value).Select(start =>
        CellWidth(StringInfo.GetNextTextElement(value, start))).Sum();
    private static int CellWidth(string element) => element.EnumerateRunes().Any(r => r.Value >= 0x2E80) ? 2 : 1;
    private static string CompactLabel(string value, int max)
    {
        string clean = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        clean = new string(clean.Where(c => !char.IsControl(c)).ToArray());
        if (Cells(clean) <= max) return clean;
        var result = new StringBuilder(); int used = 0;
        var elements = StringInfo.GetTextElementEnumerator(clean);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement(); int width = CellWidth(element);
            if (used + width > max - 1) break;
            result.Append(element); used += width;
        }
        return result.Append('…').ToString();
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _queue.Clear(); _lifetime.Cancel(); _client.Dispose();
    }
}
