namespace BrimDeck.Core;

public sealed record RemoteDashboardSummary(int Running, int Waiting, int Completed, int Interrupted, int Offline, int Other)
{
    public int Total => Running + Waiting + Completed + Interrupted + Offline + Other;

    // Count only the already selected rows. Their effective state handles stale
    // offline snapshots; unconfirmed/closed sessions must never become completed.
    public static RemoteDashboardSummary From(IEnumerable<RemoteSessionRow> rows)
    {
        int running = 0, waiting = 0, completed = 0, interrupted = 0, offline = 0, other = 0;
        foreach (var row in rows)
            switch (row.State)
            {
                case "running": case "finishing": running++; break;
                case "waiting_input": case "waiting_approval": waiting++; break;
                case "completed": completed++; break;
                case "failed": case "interrupted": interrupted++; break;
                case "offline": offline++; break;
                default: other++; break;
            }
        return new(running, waiting, completed, interrupted, offline, other);
    }
}
