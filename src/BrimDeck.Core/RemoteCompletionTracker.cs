namespace BrimDeck.Core;

public sealed class RemoteCompletionTracker
{
    private readonly Dictionary<(Guid, string), (string Connection, bool Active)> _tracked = [];
    public void Clear() => _tracked.Clear();
    public IReadOnlyList<RemoteSessionNotice> Update(DeckSettings settings, IReadOnlyList<RemoteServerReading> readings)
    {
        var rows = RemoteCodexLists.Selected(settings, readings);
        var retained = rows.Select(r => (r.Server.Id, r.Choice.SessionId)).ToHashSet();
        foreach (var key in _tracked.Keys.Where(k => !retained.Contains(k)).ToArray()) _tracked.Remove(key);
        var completed = new List<RemoteSessionNotice>();
        foreach (var row in rows)
        {
            var key = (row.Server.Id, row.Choice.SessionId);
            bool active = _tracked.TryGetValue(key, out var previous) && previous.Connection == row.Server.ConnectionKey && previous.Active;
            if (!row.Server.Enabled) active = false;
            else if (row.State is "running" or "finishing" or "waiting_input" or "waiting_approval") active = true;
            else if (row.State == "completed")
            {
                if (active && row.Online) completed.Add(new(row.Server.Id, row.Server.Name, row.Choice.SessionId, row.Title));
                active = false;
            }
            else if (row.State is "failed" or "interrupted" or "closed" or "idle") active = false;
            _tracked[key] = (row.Server.ConnectionKey, active);
        }
        return completed;
    }
}
