namespace BrimDeck.Core;

public sealed record RemoteCompactRing(string Key, string Label, double FillPercent, double? InnerFillPercent, string Color, string Tip, string State, string AttentionToken = "");

public static class RemoteCompactRings
{
    public const string Gray = "#8C929C", Blue = "#5CA9F8", Green = "#5CF28F", Yellow = "#F2C45B", Red = "#ED8278";

    // A missing explicit source stays missing; never silently read a different account.
    public static RemoteCodexServer? QuotaServer(DeckSettings settings) => settings.RemoteQuotaServerId is { } id
        ? settings.RemoteServers.FirstOrDefault(s => s.Id == id)
        : null;

    public static IReadOnlyList<RemoteCompactRing> Build(DeckSettings settings, IReadOnlyList<RemoteServerReading> readings)
    {
        var rings = new List<RemoteCompactRing>();
        var source = QuotaServer(settings);
        var reading = source is null ? null : Read(source, readings);
        var quota = reading?.Snapshot?.Quota;
        var windows = quota?.Windows.Where(w => double.IsFinite(w.UsedPercent)).ToArray() ?? [];
        bool available = source?.Enabled == true && reading?.Online == true && quota?.Error.Length == 0 && windows.Length > 0;
        string caption = "Codex · " + (source?.Name ?? Loc.T("请选择额度服务器", "Choose a quota server"));
        if (available)
        {
            double remaining = 100 - Math.Clamp(windows[0].UsedPercent, 0, 100);
            double? inner = windows.Length > 1 ? 100 - Math.Clamp(windows[1].UsedPercent, 0, 100) : null;
            double lowest = Math.Min(remaining, inner ?? 100);
            string detail = string.Join("\n", windows.Select(w => w.Label + Loc.T($" 剩余 {100 - Math.Clamp(w.UsedPercent, 0, 100):0.#}%", $" {100 - Math.Clamp(w.UsedPercent, 0, 100):0.#}% remaining") +
                (w.ResetAt is { } at ? Loc.T(" · 重置 ", " · resets ") + at.ToLocalTime().ToString("MM-dd HH:mm") : "")));
            rings.Add(new("quota", "Codex", remaining, inner, lowest <= 10 ? Red : lowest <= 30 ? Yellow : Green,
                caption + "\n" + detail + (quota?.FetchedAt is { } fetched ? "\n" + Loc.T("读取于 ", "Read at ") + fetched.ToLocalTime().ToString("HH:mm:ss") : ""), "quota"));
        }
        else
        {
            string reason = source is null ? Loc.T("在管理会话中选择额度来源。", "Choose the quota source in Manage sessions.")
                : !source.Enabled || reading?.Online != true ? Loc.T("服务器未连接", "Server disconnected")
                : quota?.Error is { Length: > 0 } error ? error : Loc.T("等待额度数据", "Waiting for quota data");
            rings.Add(new("quota", "Codex", 0, null, Gray, caption + "\n" + reason, "unknown"));
        }

        var rows = RemoteCodexLists.Selected(settings, readings);
        foreach (var server in settings.RemoteServers.Where(s => s.Enabled))
        {
            var selected = rows.Where(r => r.Server.Id == server.Id).ToArray();
            bool online = Read(server, readings)?.Online == true;
            string state = !online ? "offline" : selected.Length == 0 ? "unknown"
                : selected.Any(r => r.State is "waiting_approval" or "waiting_input") ? "waiting_input"
                : selected.Any(r => r.State is "failed" or "interrupted") ? "failed"
                : selected.Any(r => r.State is "running" or "finishing") ? "running"
                : selected.All(r => r.State == "completed") ? "completed"
                : selected.Any(r => r.State == "unknown") ? "unknown"
                : selected.Any(r => r.State == "inactive") ? "inactive"
                : selected.All(r => r.State == "closed") ? "closed" : "idle";
            string color = state switch { "waiting_input" => Yellow, "failed" => Red, "running" => Blue, "completed" => Green, _ => Gray };
            string detail = selected.Length == 0 ? Loc.T("尚未勾选会话", "No sessions selected")
                : string.Join("\n", selected.GroupBy(r => r.State).Select(g => RemoteCodexLists.StateLabel(g.Key) + $" × {g.Count()}"));
            string attention = state == "failed" ? string.Join("|", selected.Where(r => r.State is "failed" or "interrupted")
                .OrderBy(r => r.Choice.SessionId, StringComparer.Ordinal).Select(r => $"{r.Choice.SessionId}:{r.State}:{r.Session?.UpdatedAt:O}")) : "";
            rings.Add(new("server:" + server.Id, server.Name, 100, null, color,
                server.Name + " · " + RemoteCodexLists.StateLabel(state) + "\n" + detail, state, attention));
        }
        return rings;
    }

    private static RemoteServerReading? Read(RemoteCodexServer server, IReadOnlyList<RemoteServerReading> readings)
        => readings.FirstOrDefault(r => r.ServerId == server.Id && r.Address == server.ConnectionKey);
}
