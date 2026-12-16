namespace BrimDeck.Core;

// State changes start a new effect; ordinary polling and layout rebuilds keep its phase.
public sealed class RemoteRingPhases
{
    private readonly Dictionary<string, (string Token, long Since)> _phases = [];
    public long Since(RemoteCompactRing ring, long now)
    {
        string token = ring.State + ":" + ring.AttentionToken;
        if (!_phases.TryGetValue(ring.Key, out var phase) || phase.Token != token)
            _phases[ring.Key] = phase = (token, now);
        return phase.Since;
    }
    public void Retain(IEnumerable<RemoteCompactRing> rings)
    {
        var keys = rings.Select(r => r.Key).ToHashSet();
        foreach (var key in _phases.Keys.Where(k => !keys.Contains(k)).ToArray()) _phases.Remove(key);
    }
}
