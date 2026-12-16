using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

public partial class MainWindow
{
    private RemoteCodexClient _remoteClient = null!;
    private RemoteSshConnections _remoteSsh = null!;
    private Native.RemoteSshPasswords _remotePasswords = null!;
    private readonly DispatcherTimer _remoteTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private IReadOnlyList<RemoteServerReading> _remoteReadings = [];
    private bool _remoteBusy;
    private RemoteCodexWindow? _remoteManager;
    private string _remoteRingSignature = "";
    private readonly RemoteRingPhases _remoteRingPhases = new();
    private readonly List<RemoteRingMotion> _remoteMotions = [];
    private readonly RemoteCompletionTracker _completionTracker = new();
    private readonly RemoteWaitingTracker _waitingTracker = new();
    private RemoteBarkNotifier _remoteBark = null!;
    private sealed record RemoteNoticeBatch(RemoteNoticeKind Kind, IReadOnlyList<RemoteSessionNotice> Sessions);
    private readonly Queue<RemoteNoticeBatch> _remoteNoticeQueue = new();
    private CompletionRingNotice? _remoteNoticeWindow;
    private RemoteNoticeBatch? _activeRemoteNotice;
    private bool _remoteClosing;
    private string _executionTimeSignature = "";
    private RemoteDashboardView? _remoteDashboard;

    private string ExecutionTimeSignature() => string.Join("|", RemoteCodexLists.Selected(Settings, (_lead ?? this)._remoteReadings)
        .Where(r => r.State is "running" or "finishing" or "waiting_input" or "waiting_approval").Select(r => r.Choice.SessionId + ":" + RemoteExecutionTime.Format(r.Session?.RunStartedAt, DateTimeOffset.UtcNow)));

    private void ShowPendingRemoteNotice()
    {
        if (_remoteClosing || _app.Exiting) return;
        if (_remoteNoticeWindow is not null)
        {
            if (_activeRemoteNotice is { } active && RemoteSessionNotices.Eligible(active.Kind, active.Sessions, Settings, _remoteReadings).Count == 0)
                _remoteNoticeWindow.Close();
            return;
        }
        if (Native.DisplayPower.Off) return;
        while (_remoteNoticeQueue.TryDequeue(out var batch))
        {
            var pending = RemoteSessionNotices.Eligible(batch.Kind, batch.Sessions, Settings, _remoteReadings);
            if (pending.Count == 0) continue;
            _activeRemoteNotice = batch with { Sessions = pending };
            _remoteNoticeWindow = CompletionRingNotice.Show(pending, Settings.Animations && SystemParameters.ClientAreaAnimation, batch.Kind);
            _remoteNoticeWindow.Closed += (_, _) => { _remoteNoticeWindow = null; _activeRemoteNotice = null; ShowPendingRemoteNotice(); };
            break;
        }
    }

    private void QueueRemoteNotices(RemoteNoticeKind kind, IReadOnlyList<RemoteSessionNotice> notices)
    {
        if (!RemoteSessionNotices.Enabled(Settings, kind)) return;
        foreach (var group in notices.GroupBy(c => c.ServerId))
        {
            if (_remoteNoticeQueue.Count >= 8) _remoteNoticeQueue.Dequeue();
            _remoteNoticeQueue.Enqueue(new(kind, group.ToArray()));
        }
    }

    private static string RemoteRingSignature(IReadOnlyList<RemoteCompactRing> rings)
        => string.Join("|", rings.Select(r => $"{r.Key}:{r.Label}:{r.FillPercent}:{r.InnerFillPercent}:{r.Color}:{r.Tip}:{r.AttentionToken}"));

    private void RefreshRemoteRingVisuals()
    {
        if (!Settings.RemoteCompactOnly) return;
        var rings = RemoteCompactRings.Build(Settings, _remoteReadings);
        var signature = RemoteRingSignature(rings);
        foreach (var deck in _app.Decks)
            if (deck._remoteRingSignature != signature) deck.RenderCompact();
    }

    private void RenderRemoteCompactRings()
    {
        var shape = Collapsed; _compactRendered = shape;
        var rings = RemoteCompactRings.Build(Settings, (_lead ?? this)._remoteReadings);
        _remoteRingPhases.Retain(rings);
        var items = rings.Select(r => (r.FillPercent, r.InnerFillPercent, r.Color, r.Tip, r.Label)).ToArray();
        double scale = CompactMusicLayout.SafeScale(shape.Scale), dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var (size, stroke) = RemoteRingVisuals.CompactDimensions(scale);
        double gap = CompactMusicLayout.Gap(scale), room = SnapDown(CompactContentWidth(shape), dpi);
        Grid MakeRing(RemoteCompactRing item) => RemoteRingVisuals.Ring(item, size, stroke, scale,
            target => _remoteMotions.Add(new RemoteRingMotion(target, item.State, _remoteRingPhases.Since(item, Environment.TickCount64))));
        var devices = CompactDevices(scale);
        bool column = CompactColumnMode;
        double deviceWidth = devices?.PreferredWidth ?? 0;
        double deviceLength = devices is null ? 0 : gap + (column ? devices.Height : deviceWidth);
        double wanted = items.Length * size + (items.Length - 1) * gap + deviceLength;
        double required = column ? Math.Max(size, devices?.Height ?? 0) : size + (devices is null ? 0 : gap + devices.MinimumWidth);
        double columnWidth = CompactColumn.Width(scale, [size], [deviceWidth]);
        CurrentCompactLayout = CompactMusicLayout.Calculate(room, scale, false, items.Length, false,
            devices is null ? 0 : gap + deviceWidth, 0, ring: RemoteRingVisuals.CompactDiameter);
        if (double.IsNaN(_compactWanted) || Math.Abs(_compactWanted - wanted) > .5 || Math.Abs(_compactRequired - required) > .5 || column && (double.IsNaN(_compactColumn) || Math.Abs(_compactColumn - columnWidth) > .5))
        {
            _compactWanted = wanted; _compactRequired = required;
            if (column) _compactColumn = columnWidth;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, FitCompactToContent);
        }
        bool animate = Settings.Animations && SystemParameters.ClientAreaAnimation;
        double edge = Math.Min(gap, 4 * scale);
        FrameworkElement BatteryStrip(DeviceStrip strip, double width)
        {
            if (strip.PreferredWidth <= width + .5)
            {
                strip.Width = width;
                return strip;
            }
            var carousel = new ReadingsCarousel(strip, width, strip.PreferredWidth - width, edge, _stripElapsed, animate);
            _columnReadings.Add(carousel);
            // Keep the carousel's negative fade margins on the inner element.
            var host = new Grid { Width = width, Height = strip.Height };
            host.Children.Add(carousel);
            return host;
        }
        if (column)
        {
            double width = SnapDown(ColumnWidth(shape), dpi);
            var panel = new StackPanel { Width = width };
            if (devices is not null) panel.Children.Add(BatteryStrip(devices, width));
            foreach (var item in rings)
            {
                var ring = MakeRing(item);
                ring.ToolTip = item.Tip; ring.HorizontalAlignment = HorizontalAlignment.Center;
                ring.Margin = new Thickness(0, panel.Children.Count > 0 ? gap : 0, 0, 0);
                System.Windows.Automation.AutomationProperties.SetName(ring, item.Tip);
                panel.Children.Add(ring);
            }
            FrameworkElement content = panel;
            if (wanted > room) content = _columnCarousel = new ColumnCarousel(panel, width, room, wanted - room, edge, _columnElapsed, animate);
            else panel.VerticalAlignment = VerticalAlignment.Center;
            var host = new Grid { Width = width, Height = room }; host.Children.Add(content); CompactRings.Children.Add(host);
        }
        else
        {
            double batteryRoom = devices is null ? 0 : Math.Min(deviceWidth, Math.Max(0, room - size - gap));
            double ringRoom = batteryRoom > 0 ? room - batteryRoom - gap : room;
            int count = Math.Clamp((int)Math.Floor((ringRoom + gap) / (size + gap)), 1, items.Length);
            _quotaCarousel = new QuotaCarousel(items, size, stroke, scale, gap, count, edge, _quotaElapsed, animate,
                ringFactory: index => MakeRing(rings[index]));
            if (devices is not null && batteryRoom > 0)
            {
                var battery = BatteryStrip(devices, batteryRoom);
                battery.Margin = new Thickness(0, 0, gap, 0);
                battery.VerticalAlignment = VerticalAlignment.Center;
                CompactRings.Children.Add(battery);
            }
            CompactRings.Children.Add(_quotaCarousel);
        }
        _remoteRingSignature = RemoteRingSignature(rings);
        UpdateMusicTimer(); _stripShowing = false; UpdateMonitorDemand();
    }

    private void InitializeRemoteCodex()
    {
        _remotePasswords = _lead?._remotePasswords ?? new Native.RemoteSshPasswords(_app.Secrets);
        _remoteBark = _lead?._remoteBark ?? new RemoteBarkNotifier(() => (Settings, _remoteReadings),
            () => _remotePasswords.Read(RemoteBarkNotifier.SecretId));
        _remoteSsh = new(_remotePasswords.Read);
        _remoteClient = new(endpoint: _remoteSsh.ResolveAsync);
        if (_lead is null)
        {
            _remoteTimer.Tick += async (_, _) =>
            {
                RefreshRemoteRingVisuals(); ShowPendingRemoteNotice();
                var now = DateTimeOffset.UtcNow;
                foreach (var deck in _app.Decks)
                {
                    if (!deck._expanded || deck.CurrentPage != DeckPage.RemoteCodex) continue;
                    if (deck._executionTimeSignature != deck.ExecutionTimeSignature()) deck.RenderRemoteCodex();
                    else deck._remoteDashboard?.UpdateQuotaReset(Settings, _remoteReadings, now);
                }
                await RefreshRemoteCodexAsync();
            };
            Loaded += async (_, _) => { _remoteTimer.Start(); await RefreshRemoteCodexAsync(); };
        }
        Closed += (_, _) => { _remoteClosing = true; _remoteNoticeQueue.Clear(); _remoteNoticeWindow?.Close(); _remoteTimer.Stop(); _remoteManager?.Close(); if (_lead is null) _remoteBark.Dispose(); _remoteClient.Dispose(); _remoteSsh.Dispose(); foreach (var motion in _remoteMotions) motion.Dispose(); _remoteMotions.Clear(); };
    }

    private void RemoteCodexPage_Click(object sender, RoutedEventArgs e)
    {
        SelectPage(DeckPage.RemoteCodex);
        _ = (_lead ?? this).RefreshRemoteCodexAsync();
    }

    private async Task RefreshRemoteCodexAsync()
    {
        if (_remoteBusy || _app.Exiting) return;
        bool wanted = Settings.RemoteCodexPage || Settings.RemoteCompactOnly || Settings.RemoteBark.Enabled;
        _remoteSsh.Retain(wanted ? Settings.RemoteServers : []);
        if (!wanted) { _completionTracker.Clear(); _waitingTracker.Clear(); _remoteNoticeQueue.Clear(); _remoteBark.ConfigurationChanged(); ShowPendingRemoteNotice(); return; }
        if (!Settings.RemoteServers.Any(s => s.Enabled)) { _completionTracker.Update(Settings, []); _waitingTracker.Update(Settings, []); ShowPendingRemoteNotice(); return; }
        _remoteBusy = true;
        try
        {
            var readings = await _remoteClient.ReadAsync(Settings.Copy(), catalog: false, _app.Lifetime.Token);
            _remoteReadings = [.. readings.Select(reading => !reading.Online &&
                _remoteReadings.FirstOrDefault(old => old.ServerId == reading.ServerId && old.Address == reading.Address) is { } prior
                    ? reading with { Snapshot = prior.Snapshot } : reading)];
            var waiting = _waitingTracker.Update(Settings, _remoteReadings);
            var completed = _completionTracker.Update(Settings, _remoteReadings);
            QueueRemoteNotices(RemoteNoticeKind.Waiting, waiting);
            QueueRemoteNotices(RemoteNoticeKind.Completion, completed);
            _remoteBark.Enqueue(RemoteNoticeKind.Waiting, waiting);
            _remoteBark.Enqueue(RemoteNoticeKind.Completion, completed);
            ShowPendingRemoteNotice();
            foreach (var deck in _app.Decks)
            {
                if (deck._expanded && deck.CurrentPage == DeckPage.RemoteCodex) deck.RenderRemoteCodex();
            }
            RefreshRemoteRingVisuals();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (_app.Exiting) { }
        finally { _remoteBusy = false; }
    }

    private void ManageRemoteCodex()
    {
        if (_remoteManager is not null) { _remoteManager.Activate(); return; }
        _remoteManager = new RemoteCodexWindow(Settings, _remotePasswords, _remoteBark, (servers, choices, quotaServer, notify, waiting, bark, barkAddress) =>
        {
            var settings = Settings.Copy(); settings.RemoteServers = servers; settings.RemoteSessions = choices;
            settings.RemoteQuotaServerId = quotaServer;
            settings.RemoteCompletionNotice = notify;
            settings.RemoteWaitingNotice = waiting;
            bool barkChanged = settings.RemoteBark != bark || _remotePasswords.Read(RemoteBarkNotifier.SecretId) != barkAddress;
            if (barkChanged) _remotePasswords.Save(RemoteBarkNotifier.SecretId, barkAddress, true);
            settings.RemoteBark = bark;
            _app.UpdateSettings(settings);
            if (barkChanged) _remoteBark.ConfigurationChanged();
            _ = (_lead ?? this).RefreshRemoteCodexAsync();
        }, (serverId, expanded) =>
        {
            var settings = Settings.Copy();
            if (settings.RemoteServers.FirstOrDefault(s => s.Id == serverId) is not { } server) return;
            server.SessionsExpanded = expanded; _app.UpdateSettings(settings);
        }) { Owner = this };
        _remoteManager.Closed += (_, _) => { _remoteManager = null; if (CurrentPage == DeckPage.RemoteCodex) RenderRemoteCodex(); };
        _remoteManager.Show();
    }

    private void RenderRemoteCodex()
    {
        _executionTimeSignature = ExecutionTimeSignature();
        RefreshStatus();
        foreach (var content in new[] { UsageContent, MusicContent, MonitorContent, ShelfContent, DevicesContent }) content.Visibility = Visibility.Collapsed;
        RemoteCodexContent.Visibility = Visibility.Visible;
        ModelToolbar.Visibility = Visibility.Collapsed; ApplicationPages.Visibility = Visibility.Collapsed;
        bool standalone = DeckPages.Visible(Settings).Count == 1;
        Toolbar.Visibility = standalone ? Visibility.Collapsed : Visibility.Visible;
        ClockLabel.Visibility = standalone ? Visibility.Collapsed : Visibility.Visible;
        ApplyHeader(PanelHeader.For(standalone ? 0 : ToolbarFor(ContentCanvas.Height), 20));
        RemoteCodexContent.Margin = new Thickness(0);
        if (_remoteDashboard is null)
        {
            _remoteDashboard = new RemoteDashboardView(() => _ = (_lead ?? this).RefreshRemoteCodexAsync(), ManageRemoteCodex, _app.OpenSettings,
                (serverId, expanded) =>
                {
                    if (Settings.RemoteServers.FirstOrDefault(s => s.Id == serverId) is not { } server || server.DashboardExpanded == expanded) return;
                    // A card fold does not resize the window or change connections. Save it
                    // without replaying the whole panel layout and opening animation.
                    server.DashboardExpanded = expanded; _app.QueueSave();
                });
            RemoteCodexContent.Children.Clear(); RemoteCodexContent.Children.Add(_remoteDashboard);
        }
        _remoteDashboard.Update(Settings, (_lead ?? this)._remoteReadings, ContentCanvas.Width, standalone);
    }
}
