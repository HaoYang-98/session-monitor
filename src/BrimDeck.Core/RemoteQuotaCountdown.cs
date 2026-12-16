namespace BrimDeck.Core;

public sealed record RemoteQuotaReset(string Text, string Tip);

public static class RemoteQuotaCountdown
{
    public static string Format(DateTimeOffset reset, DateTimeOffset now)
    {
        var left = reset > now ? reset - now : TimeSpan.Zero;
        return left.TotalDays >= 1 ? $"{(int)left.TotalDays}d {left.Hours:00}h" : $"{left.Hours:00}h {left.Minutes:00}m";
    }

    public static RemoteQuotaReset Build(DeckSettings settings, IReadOnlyList<RemoteServerReading> readings, DateTimeOffset now)
    {
        var source = RemoteCompactRings.QuotaServer(settings);
        var reading = source is null ? null : readings.FirstOrDefault(r => r.ServerId == source.Id && r.Address == source.ConnectionKey);
        var quota = reading?.Snapshot?.Quota;
        var window = quota?.Windows.Where(w => w.ResetAt is not null).OrderBy(w => w.ResetAt).FirstOrDefault();
        if (source?.Enabled != true || reading?.Online != true || quota?.Error.Length != 0 || window?.ResetAt is not { } reset)
            return new("--", Loc.T("下次额度重置时间暂不可用", "Next quota reset time is unavailable"));
        return new(Format(reset, now), Loc.T("下次额度重置", "Next quota reset") + $" · {source.Name} · {window.Label}\n" + reset.ToLocalTime().ToString("MM-dd HH:mm"));
    }
}
