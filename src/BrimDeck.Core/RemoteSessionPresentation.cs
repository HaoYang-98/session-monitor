namespace BrimDeck.Core;

public static class RemoteSessionPresentation
{
    public static DateTimeOffset? DiscussedAt(RemoteSession session) => session.LastDiscussedAt ?? session.UpdatedAt;
    public static IEnumerable<RemoteSession> RecentFirst(IEnumerable<RemoteSession> sessions)
        => sessions.OrderByDescending(s => DiscussedAt(s) ?? DateTimeOffset.MinValue).ThenBy(s => s.Id, StringComparer.Ordinal);
    public static string RelativeTime(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is null) return Loc.T("时间未知", "Time unknown");
        var age = now - at.Value;
        if (age.TotalMinutes < 1) return Loc.T("刚刚", "Just now");
        if (age.TotalHours < 1) return Loc.T($"{(int)age.TotalMinutes} 分钟前", $"{(int)age.TotalMinutes} min ago");
        if (age.TotalDays < 1) return Loc.T($"{(int)age.TotalHours} 小时前", $"{(int)age.TotalHours} hr ago");
        if (age.TotalDays < 7) return Loc.T($"{(int)age.TotalDays} 天前", $"{(int)age.TotalDays} days ago");
        return at.Value.ToLocalTime().ToString("MM-dd HH:mm");
    }
}
