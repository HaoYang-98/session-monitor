namespace BrimDeck.Core;

public static class RemoteExecutionTime
{
    public static string Format(DateTimeOffset? start, DateTimeOffset now)
    {
        if (start is null) return Loc.T("用时未知", "Duration unavailable");
        var span = now > start.Value ? now - start.Value : TimeSpan.Zero;
        if (span.TotalMinutes < 1) return "<1m";
        var parts = new List<string>();
        if (span.Days > 0) parts.Add($"{span.Days}d");
        if (span.Hours > 0) parts.Add($"{span.Hours}h");
        if (span.Minutes > 0) parts.Add($"{span.Minutes}m");
        return string.Join(" ", parts);
    }
}
