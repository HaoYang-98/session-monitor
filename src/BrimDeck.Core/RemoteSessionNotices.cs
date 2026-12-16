namespace BrimDeck.Core;

public enum RemoteNoticeKind { Completion, Waiting }

public sealed record RemoteSessionNotice(Guid ServerId, string ServerName, string SessionId, string Title);

public static class RemoteSessionNotices
{
    public static bool IsWaiting(string state) => state is "waiting_input" or "waiting_approval";

    public static bool Enabled(DeckSettings settings, RemoteNoticeKind kind) =>
        (settings.RemoteCodexPage || settings.RemoteCompactOnly) &&
        (kind == RemoteNoticeKind.Waiting ? settings.RemoteWaitingNotice : settings.RemoteCompletionNotice);

    // A queued question may already have been answered while another reminder was on screen.
    public static IReadOnlyList<RemoteSessionNotice> Eligible(RemoteNoticeKind kind, IReadOnlyList<RemoteSessionNotice> notices,
        DeckSettings settings, IReadOnlyList<RemoteServerReading> readings)
    {
        if (!Enabled(settings, kind)) return [];
        var rows = RemoteCodexLists.Selected(settings, readings).ToDictionary(r => (r.Server.Id, r.Choice.SessionId));
        return notices.Where(n => rows.TryGetValue((n.ServerId, n.SessionId), out var row) && row.Server.Enabled &&
            (kind != RemoteNoticeKind.Waiting || row.Online && IsWaiting(row.State))).ToArray();
    }
}

public sealed class RemoteWaitingTracker
{
    private readonly Dictionary<(Guid, string), (string Connection, bool Waiting)> _tracked = [];
    public void Clear() => _tracked.Clear();

    public IReadOnlyList<RemoteSessionNotice> Update(DeckSettings settings, IReadOnlyList<RemoteServerReading> readings)
    {
        var rows = RemoteCodexLists.Selected(settings, readings);
        var retained = rows.Where(r => r.Server.Enabled).Select(r => (r.Server.Id, r.Choice.SessionId)).ToHashSet();
        foreach (var key in _tracked.Keys.Where(k => !retained.Contains(k)).ToArray()) _tracked.Remove(key);
        var waiting = new List<RemoteSessionNotice>();
        foreach (var row in rows.Where(r => r.Server.Enabled))
        {
            var key = (row.Server.Id, row.Choice.SessionId);
            bool known = _tracked.TryGetValue(key, out var previous) && previous.Connection == row.Server.ConnectionKey;
            if (!known) _tracked.Remove(key);
            // Losing the connection or state evidence does not begin a second waiting episode.
            if (!row.Online || row.State is "unknown" or "inactive") continue;
            bool needsAnswer = RemoteSessionNotices.IsWaiting(row.State);
            if (known && needsAnswer && !previous.Waiting)
                waiting.Add(new(row.Server.Id, row.Server.Name, row.Choice.SessionId, row.Title));
            _tracked[key] = (row.Server.ConnectionKey, needsAnswer);
        }
        return waiting;
    }
}
