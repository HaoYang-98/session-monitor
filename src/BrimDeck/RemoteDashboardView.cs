using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck.Core;
using ShapePath = System.Windows.Shapes.Path;

namespace BrimDeck;

// The board groups selected sessions by server. Polling edits existing cards;
// only settings, theme, language or a responsive breakpoint rebuild the layout.
internal sealed class RemoteDashboardView : Border
{
    private readonly Action _refresh, _manage, _settings;
    private readonly Action<Guid, bool> _fold;
    private readonly Grid _layout = new();
    private readonly RemoteDashboardScrollViewer _scroll = new();
    private readonly Dictionary<Guid, ServerCard> _cards = [];
    private readonly Dictionary<(Guid, string), SessionTile> _tiles = [];
    private sealed record Build(DeckSettings Settings, int Theme, string Language, int Columns, double CardWidth, bool CompactHeader, bool HideSummary, bool Standalone);
    private Build? _built;
    private TextBlock _summary = null!;
    private Border _summaryPanel = null!;
    private Border _quotaResetPanel = null!;
    private TextBlock _quotaReset = null!;
    private RemoteDashboardStatusPanel _statusBar = null!;
    private StatBadge[] _stats = [];
    // Use the bundled Nunito for Latin/digits, then explicitly resolve Chinese
    // through Microsoft YaHei instead of WPF's implicit system fallback.
    private static readonly FontFamily DashboardFont = new(
        new Uri("pack://application:,,,/SessionMonitor;component/"), "./Assets/Fonts/#Nunito, Microsoft YaHei");

    // Scope the approved dark palette to this page. High contrast takes precedence.
    private static string Canvas => PanelTheme.HighContrast ? PanelTheme.Hex("surface") : "#11171E";
    private static string Module => PanelTheme.HighContrast ? PanelTheme.Hex("popup") : "#1A222C";
    private static string Tile => PanelTheme.HighContrast ? UI.Fill : "#252F3B";
    private static string Primary => PanelTheme.HighContrast ? UI.Primary : "#EDF1F6";
    private static string Secondary => PanelTheme.HighContrast ? UI.Secondary : "#B3BFCD";
    private static string Muted => PanelTheme.HighContrast ? UI.Tertiary : "#8492A4";
    private static string Outline => PanelTheme.HighContrast ? UI.Outline : "#384453";
    private static readonly Brush ModuleSurface = Gradient("#222C36", "#171F28");
    private static readonly Brush TileSurface = Gradient("#2B3643", "#222C37");
    private static readonly Brush WaitingSurface = Gradient("#39362C", "#2C2C28");
    private static Brush Gradient(string top, string bottom)
    {
        var brush = new LinearGradientBrush((Color)ColorConverter.ConvertFromString(top),
            (Color)ColorConverter.ConvertFromString(bottom), new Point(0, 0), new Point(1, 1));
        brush.Freeze(); return brush;
    }

    internal RemoteDashboardView(Action refresh, Action manage, Action settings, Action<Guid, bool> fold)
    {
        _refresh = refresh; _manage = manage; _settings = settings; _fold = fold;
        var tooltipStyle = new Style(typeof(ToolTip), Application.Current.TryFindResource("BrimDeckToolTip") as Style);
        tooltipStyle.Setters.Add(new Setter(Control.FontFamilyProperty, DashboardFont));
        Resources.Add(typeof(ToolTip), tooltipStyle);
        Child = _layout;
        _layout.Margin = new Thickness(RemoteDashboardLayout.Padding, 10, RemoteDashboardLayout.Padding, 8);
        _layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        _layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        UseLayoutRounding = true;
    }

    private static readonly ControlTemplate ButtonTemplate = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
          <Border x:Name="Chrome" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="8" Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Chrome" Property="Opacity" Value="0.8"/></Trigger>
            <Trigger Property="IsPressed" Value="True"><Setter TargetName="Chrome" Property="Opacity" Value="0.55"/></Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="Chrome" Property="BorderBrush" Value="{DynamicResource PanelAccent}"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);
    private static readonly Geometry UpChevron = MakeChevron();
    private static Geometry MakeChevron()
    {
        var geometry = Geometry.Parse("M 1,5 L 5,1 L 9,5"); geometry.Freeze(); return geometry;
    }
    private static bool Animate(DeckSettings settings) => settings.Animations && SystemParameters.ClientAreaAnimation;
    private static Button ActionButton(string text, Action action, string? tip = null)
    {
        var button = new Button
        {
            Content = text, FontFamily = DashboardFont, FontSize = 10.5, FontWeight = FontWeights.SemiBold,
            Foreground = UI.Brush(Primary), Background = PanelTheme.HighContrast ? UI.Brush(Tile) : TileSurface, BorderBrush = UI.Brush(Outline),
            BorderThickness = new Thickness(1), Template = ButtonTemplate, Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(6, 0, 0, 0), ToolTip = tip, HorizontalContentAlignment = HorizontalAlignment.Center
        };
        if (tip is not null) System.Windows.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => action(); return button;
    }
    private static TextBlock Text(string value, double size, string color, FontWeight? weight = null)
    {
        var text = UI.Line(value, size, color, weight);
        text.FontFamily = DashboardFont; text.VerticalAlignment = VerticalAlignment.Center; return text;
    }
    private static void SetText(TextBlock block, string value)
    {
        if (block.Text != value) block.Text = value;
        block.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed class StatBadge
    {
        public readonly StackPanel Panel = new()
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(4, 1, 4, 1),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        public readonly TextBlock Count;
        public StatBadge(string label, string color)
        {
            Panel.Children.Add(new Ellipse
            {
                Width = 6, Height = 6, Fill = UI.Brush(color),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0)
            });
            Panel.Children.Add(Text(label, 10.5, Secondary, FontWeights.SemiBold));
            Count = Text("0", 13, color, FontWeights.ExtraBold);
            Count.MinWidth = 15; Count.Margin = new Thickness(5, 0, 0, 0); Panel.Children.Add(Count);
        }
    }

    private sealed class ServerCard
    {
        public readonly Border Panel;
        public readonly Ellipse Connection = new()
        {
            Width = 5, Height = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0)
        };
        public readonly TextBlock Status = Text("", 9, Secondary);
        public readonly TextBlock Hardware = Text("", 9.5, Secondary, FontWeights.SemiBold);
        public readonly StackPanel Body = new();
        public readonly TextBlock Error = Text("", 9.5, Muted);
        private readonly Button _foldButton;
        private readonly RotateTransform _turn = new();
        private readonly bool _animations;
        public string HardwareKey = "";
        public bool Expanded { get; private set; }

        public ServerCard(RemoteCodexServer server, int count, bool animations, Action<bool> fold)
        {
            Expanded = server.DashboardExpanded; _animations = animations;
            var stack = new StackPanel();
            Panel = new Border
            {
                Background = PanelTheme.HighContrast ? UI.Brush(Module) : ModuleSurface, BorderBrush = UI.Brush(Outline), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, RemoteDashboardLayout.Gap),
                Padding = new Thickness(8, 6, 8, 7), Child = stack, MaxWidth = RemoteDashboardLayout.MaximumCardWidth,
                VerticalAlignment = VerticalAlignment.Top
            };
            var header = new Grid();
            header.RowDefinitions.Add(new() { Height = new GridLength(19) });
            header.RowDefinitions.Add(new() { Height = new GridLength(14) });
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new());
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var name = Text(server.Name, 14, Primary, FontWeights.ExtraBold);
            name.MaxWidth = 62; name.ToolTip = server.Name;
            name.Margin = new Thickness(0, 0, 6, 0); header.Children.Add(name);
            // The inventory stays visible when the session body is folded.
            Hardware.Margin = new Thickness(0, 0, 5, 0); Grid.SetColumn(Hardware, 1); header.Children.Add(Hardware);
            var arrow = new ShapePath
            {
                Data = UpChevron, Width = 10, Height = 6, Stretch = Stretch.None, Stroke = UI.Brush(Secondary),
                StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, RenderTransform = _turn,
                RenderTransformOrigin = new Point(.5, .5), IsHitTestVisible = false
            };
            _foldButton = ActionButton("", () => Toggle(fold)); _foldButton.Content = arrow;
            _foldButton.Width = 22; _foldButton.Height = 19; _foldButton.Padding = new Thickness(0); _foldButton.Margin = new Thickness(0);
            Grid.SetColumn(_foldButton, 2); header.Children.Add(_foldButton);
            var metadata = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(Connection, Dock.Left); metadata.Children.Add(Connection);
            DockPanel.SetDock(Status, Dock.Left); metadata.Children.Add(Status);
            var total = Text(Loc.T($"· 已选 {count} 个会话", $"· {count} watched sessions"), 9, Secondary);
            total.Margin = new Thickness(6, 0, 0, 0); metadata.Children.Add(total);
            Grid.SetRow(metadata, 1); Grid.SetColumnSpan(metadata, 3); header.Children.Add(metadata);
            header.Background = Brushes.Transparent;
            header.MouseLeftButtonUp += (_, e) => { if (_foldButton.IsMouseOver) return; Toggle(fold); e.Handled = true; };
            stack.Children.Add(header);
            Error.Margin = new Thickness(0, 5, 0, 0); Body.Children.Add(Error);
            stack.Children.Add(Body); ApplyFold(false);
        }
        private void Toggle(Action<bool> fold) { SetExpanded(!Expanded, true); fold(Expanded); }
        public void SetExpanded(bool value, bool animate)
        {
            if (Expanded == value) return;
            Expanded = value; ApplyFold(animate);
        }
        private void ApplyFold(bool animate)
        {
            Body.Visibility = Expanded ? Visibility.Visible : Visibility.Collapsed;
            _foldButton.ToolTip = Expanded ? Loc.T("折叠此服务器", "Collapse server") : Loc.T("展开此服务器", "Expand server");
            System.Windows.Automation.AutomationProperties.SetName(_foldButton, _foldButton.ToolTip.ToString());
            double from = _turn.Angle, target = Expanded ? 0 : 180;
            _turn.BeginAnimation(RotateTransform.AngleProperty, null); _turn.Angle = target;
            Body.BeginAnimation(OpacityProperty, null); Body.Opacity = 1;
            if (animate && _animations)
            {
                _turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(140))
                    { EasingFunction = Soft.Out, FillBehavior = FillBehavior.Stop });
                if (Expanded) Body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120))
                    { EasingFunction = Soft.Out, FillBehavior = FillBehavior.Stop });
            }
        }
    }

    private sealed class SessionTile
    {
        public readonly Border Panel, Accent, Pill, ElapsedPill;
        public readonly TextBlock Project = Text("", 9.5, Secondary, FontWeights.SemiBold);
        public readonly TextBlock Title = Text("", 11.5, Primary, FontWeights.ExtraBold);
        public readonly Grid Symbol = new()
        {
            Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
            LayoutTransform = new ScaleTransform(9d / 11, 9d / 11)
        };
        public readonly TextBlock State = Text("", 9.5, Secondary, FontWeights.SemiBold);
        public readonly TextBlock Elapsed = Text("", 10.5, Primary, FontWeights.ExtraBold);
        public string NameKey = "", ColorKey = "";

        public SessionTile()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(3) }); grid.ColumnDefinitions.Add(new());
            Accent = new Border { CornerRadius = new CornerRadius(6, 0, 0, 6) }; grid.Children.Add(Accent);
            var content = new Grid { Margin = new Thickness(7, 3, 7, 3) };
            content.RowDefinitions.Add(new() { Height = new GridLength(16) });
            content.RowDefinitions.Add(new() { Height = new GridLength(16) });
            var names = new DockPanel { LastChildFill = true };
            Project.MaxWidth = 74;
            Project.Margin = new Thickness(0, 0, 3, 0); DockPanel.SetDock(Project, Dock.Left); names.Children.Add(Project);
            names.Children.Add(Title); content.Children.Add(names);
            var details = new Grid(); details.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); details.ColumnDefinitions.Add(new());
            var badge = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(Symbol, Dock.Left); badge.Children.Add(Symbol);
            State.MaxWidth = 82; badge.Children.Add(State);
            System.Windows.Documents.Typography.SetNumeralAlignment(Elapsed, FontNumeralAlignment.Tabular);
            Pill = new Border
            {
                Child = badge, Padding = new Thickness(5, 0, 5, 0), CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
            };
            details.Children.Add(Pill);
            ElapsedPill = new Border
            {
                Child = Elapsed, Padding = new Thickness(5, 0, 5, 0), CornerRadius = new CornerRadius(6),
                Margin = new Thickness(5, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
            };
            Grid.SetColumn(ElapsedPill, 1); details.Children.Add(ElapsedPill);
            Grid.SetRow(details, 1); content.Children.Add(details); Grid.SetColumn(content, 1); grid.Children.Add(content);
            Panel = new Border
            {
                Child = grid, Background = PanelTheme.HighContrast ? UI.Brush(Tile) : TileSurface, BorderBrush = UI.Brush(Outline),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 4, 0, 0)
            };
        }
    }

    public void Update(DeckSettings settings, IReadOnlyList<RemoteServerReading> readings, double pageWidth, bool standalone)
    {
        var rows = RemoteCodexLists.Selected(settings, readings);
        var servers = settings.RemoteServers.Where(s => s.Enabled || rows.Any(r => r.Server.Id == s.Id)).ToArray();
        int columns = Math.Min(RemoteDashboardLayout.Columns(pageWidth), Math.Max(1, servers.Length));
        var build = new Build(settings, PanelTheme.Generation, Loc.Language, columns,
            RemoteDashboardLayout.CardWidth(pageWidth, columns), pageWidth < 650, pageWidth < 760, standalone);
        if (_built != build)
        {
            double offset = _scroll.VerticalOffset;
            _layout.Children.Clear(); _cards.Clear(); _tiles.Clear();
            // IslandBorder paints its themed rim before its child content. Keep
            // this opaque canvas inside that rim, including the rounded corners.
            double rimInset = Math.Max(2, Math.Ceiling(PanelTheme.Current.Effects.RimWidth + 1));
            Margin = new Thickness(rimInset);
            _layout.Margin = new Thickness(Math.Max(0, RemoteDashboardLayout.Padding - rimInset), Math.Max(0, 10 - rimInset),
                Math.Max(0, RemoteDashboardLayout.Padding - rimInset), Math.Max(0, 8 - rimInset));
            Background = UI.Brush(Canvas);
            CornerRadius = new CornerRadius(PanelTheme.Corner(Math.Max(0, PanelHeader.PanelRadius - rimInset)));
            BuildHeader(build);
            _statusBar = new RemoteDashboardStatusPanel();
            _stats =
            [
                new(Loc.T("执行", "Running"), RemoteCompactRings.Blue),
                new(Loc.T("待回复", "Waiting"), RemoteCompactRings.Yellow),
                new(Loc.T("完成", "Completed"), RemoteCompactRings.Green),
                new(Loc.T("中断", "Interrupted"), RemoteCompactRings.Red),
                new(Loc.T("离线", "Offline"), RemoteCompactRings.Gray),
                new(Loc.T("其他", "Other"), RemoteCompactRings.Gray)
            ];
            foreach (var stat in _stats) _statusBar.Children.Add(stat.Panel);
            var summaryBar = new Border
            {
                Child = _statusBar, Background = PanelTheme.HighContrast ? UI.Brush(Module) : ModuleSurface, BorderBrush = UI.Brush(Outline), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(3, 2, 3, 2), Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(summaryBar, 1); _layout.Children.Add(summaryBar);
            var modules = new RemoteDashboardPanel(build.Columns, build.CardWidth);
            // Follow the occupied card area, excluding the scroll viewport's
            // spare width and scrollbar. Keep both borders on the same edges.
            summaryBar.HorizontalAlignment = HorizontalAlignment.Center;
            summaryBar.SetBinding(WidthProperty, new Binding(nameof(ActualWidth)) { Source = modules });
            if (servers.Length == 0)
            {
                var empty = UI.Text(Loc.T("在“管理会话”中连接服务器，选择需要关注的会话。",
                    "Connect a server and choose sessions in Manage sessions."), 12, Secondary);
                empty.FontFamily = DashboardFont; modules.Children.Add(empty);
            }
            for (int i = 0; i < servers.Length; i++)
            {
                var server = servers[i]; var ownRows = rows.Where(r => r.Server.Id == server.Id).ToArray();
                var card = new ServerCard(server, ownRows.Length, Animate(settings), expanded => _fold(server.Id, expanded));
                _cards[server.Id] = card;
                modules.Children.Add(card.Panel);
                if (ownRows.Length == 0) card.Body.Children.Add(new Border
                {
                    Padding = new Thickness(0, 9, 0, 4), Child = Text(Loc.T("尚未选择会话", "No sessions selected"), 11, Secondary)
                });
                foreach (var row in ownRows)
                {
                    var view = new SessionTile(); _tiles[(server.Id, row.Choice.SessionId)] = view; card.Body.Children.Add(view.Panel);
                }
            }
            _scroll.Content = modules; Grid.SetRow(_scroll, 2); _layout.Children.Add(_scroll);
            BuildFooter();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _scroll.ScrollToVerticalOffset(offset)); _built = build;
        }
        UpdateQuotaReset(settings, readings, DateTimeOffset.UtcNow);
        SetText(_summary, Loc.T($"{servers.Length} 台服务器 · 已选 {rows.Count} 个会话", $"{servers.Length} servers · {rows.Count} watched sessions"));
        _summaryPanel.Visibility = build.HideSummary ? Visibility.Collapsed : Visibility.Visible;
        var counts = RemoteDashboardSummary.From(rows);
        int[] totals = [counts.Running, counts.Waiting, counts.Completed, counts.Interrupted, counts.Offline, counts.Other];
        for (int i = 0; i < totals.Length; i++) SetText(_stats[i].Count, totals[i].ToString());
        _stats[5].Panel.Visibility = counts.Other > 0 ? Visibility.Visible : Visibility.Collapsed;
        _stats[5].Panel.ToolTip = Loc.T("未知、未运行、空闲或已退出的会话；尚未确认完成。",
            "Unknown, inactive, idle or closed sessions; completion is unconfirmed.");
        foreach (var server in servers)
        {
            var card = _cards[server.Id];
            var reading = readings.FirstOrDefault(r => r.ServerId == server.Id && r.Address == server.ConnectionKey);
            bool online = server.Enabled && reading?.Online == true;
            card.SetExpanded(server.DashboardExpanded, false);
            card.Connection.Fill = UI.Brush(online ? RemoteCompactRings.Green : RemoteCompactRings.Gray);
            SetText(card.Status, online ? Loc.T("已连接", "Connected") : server.Enabled ? Loc.T("离线", "Offline") : Loc.T("已停用", "Disabled"));
            card.Status.ToolTip = reading?.Error;
            UpdateHardware(card, reading?.Snapshot?.Gpu, online);
            SetText(card.Error, reading?.Error is { Length: > 0 }
                ? Loc.T("连接暂不可用，悬停查看原因", "Connection unavailable; hover for details") : "");
            card.Error.ToolTip = reading?.Error;
            foreach (var row in rows.Where(r => r.Server.Id == server.Id)) UpdateTile(_tiles[(server.Id, row.Choice.SessionId)], row);
        }
    }

    internal void UpdateQuotaReset(DeckSettings settings, IReadOnlyList<RemoteServerReading> readings, DateTimeOffset now)
    {
        var reset = RemoteQuotaCountdown.Build(settings, readings, now);
        SetText(_quotaReset, reset.Text);
        if (!Equals(_quotaResetPanel.ToolTip, reset.Tip)) _quotaResetPanel.ToolTip = reset.Tip;
    }

    private void BuildFooter()
    {
        var footer = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
        string label = Loc.T("额度重置", "Quota reset");
        var quota = new StackPanel { Orientation = Orientation.Horizontal };
        quota.Children.Add(Text(label, 10.5, Secondary));
        _quotaReset = Text("", 12, Primary, FontWeights.Bold);
        _quotaReset.Margin = new Thickness(7, 0, 0, 0);
        System.Windows.Documents.Typography.SetNumeralAlignment(_quotaReset, FontNumeralAlignment.Tabular);
        quota.Children.Add(_quotaReset);
        _quotaResetPanel = new Border
        {
            Child = quota, Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(7),
            Background = PanelTheme.HighContrast ? UI.Brush(Tile) : TileSurface,
            BorderBrush = UI.Brush(Outline), BorderThickness = new Thickness(1)
        };
        AutomationProperties.SetName(_quotaResetPanel, label);
        DockPanel.SetDock(_quotaResetPanel, Dock.Right);
        footer.Children.Add(_quotaResetPanel);
        var hint = Text(Loc.T("自动刷新 · 仅显示已选会话", "Auto refresh · Watched sessions only"), 9.5, Secondary);
        hint.Margin = new Thickness(0, 0, 8, 0);
        footer.Children.Add(hint);
        Grid.SetRow(footer, 3);
        _layout.Children.Add(footer);
    }

    private void BuildHeader(Build build)
    {
        var toolbar = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        toolbar.ColumnDefinitions.Add(new());
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var heading = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };
        var icon = new Border
        {
            Child = RemoteRingVisuals.GptIcon(20, RemoteCompactRings.Green), Width = 31, Height = 31,
            Background = PanelTheme.HighContrast ? UI.Brush(Tile) : TileSurface, BorderBrush = UI.Brush(Outline),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 8, 0)
        };
        DockPanel.SetDock(icon, Dock.Left); heading.Children.Add(icon);
        var labels = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var title = Text(Loc.T("远程会话", "Remote sessions"), 16, Primary, FontWeights.Bold);
        title.MaxWidth = build.CompactHeader ? 100 : 180; labels.Children.Add(title);
        _summary = Text("", 10, Secondary, FontWeights.SemiBold);
        _summaryPanel = new Border
        {
            Child = _summary, Padding = new Thickness(7, 4, 7, 4), Margin = new Thickness(9, 0, 0, 0), MaxWidth = 195,
            Background = PanelTheme.HighContrast ? UI.Brush(Tile) : TileSurface, BorderBrush = UI.Brush(Outline),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), VerticalAlignment = VerticalAlignment.Center
        };
        labels.Children.Add(_summaryPanel);
        heading.Children.Add(labels); toolbar.Children.Add(heading);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var refresh = ActionButton(Loc.T("刷新", "Refresh"), _refresh, Loc.T("刷新会话", "Refresh sessions"));
        var refreshLabel = new StackPanel { Orientation = Orientation.Horizontal };
        refreshLabel.Children.Add(new TextBlock { Text = "\uE72C", FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 12, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        refreshLabel.Children.Add(Text(Loc.T("刷新", "Refresh"), 10.5, Primary, FontWeights.SemiBold));
        refresh.Content = refreshLabel; buttons.Children.Add(refresh);
        buttons.Children.Add(ActionButton(Loc.T("管理会话", "Manage sessions"), _manage));
        if (build.Standalone)
        {
            var gear = ActionButton("\uE713", _settings, Loc.T("设置", "Settings"));
            gear.FontFamily = new FontFamily("Segoe MDL2 Assets"); buttons.Children.Add(gear);
        }
        Grid.SetColumn(buttons, 1); toolbar.Children.Add(buttons); _layout.Children.Add(toolbar);
    }

    private static void UpdateHardware(ServerCard card, RemoteGpuInventory? inventory, bool online)
    {
        var groups = RemoteGpuPresentation.Groups(inventory);
        string key = $"{inventory?.Available}:{inventory?.Error}:" + string.Join("|", groups.Select(g => $"{g.Model}:{g.Count}"));
        if (card.HardwareKey != key)
        {
            card.HardwareKey = key;
            card.Hardware.Text = inventory?.Available == true
                ? groups.Count > 0 ? RemoteGpuPresentation.InlineSummary(inventory) : Loc.T("无 NVIDIA 显卡", "No NVIDIA GPUs")
                : inventory?.Error == "loading" ? Loc.T("显卡读取中…", "Reading GPUs…") : Loc.T("显卡待同步", "GPUs pending");
        }
        card.Hardware.Opacity = online ? 1 : .6;
        card.Hardware.ToolTip = inventory is null
            ? Loc.T("请在“管理会话”中安装/启动新版采集端，以读取显卡配置。", "Install/start the updated collector in Manage sessions to read GPU inventory.")
            : Loc.T("显卡总配置，非空闲数量。", "Installed GPU inventory, not availability.") + "\n"
                + string.Join("\n", inventory.Devices.Select(g => $"{g.Model} ×{g.Count}"))
                + (inventory.FetchedAt is { } at ? "\n" + Loc.T("读取于 ", "Read at ") + at.ToLocalTime().ToString("MM-dd HH:mm") : "")
                + (!online ? "\n" + Loc.T("服务器未连接，显示上次读取的信息。", "Disconnected; showing last known inventory.") : "");
        if (inventory?.Error == "not_found") card.Hardware.ToolTip += "\n" + Loc.T("未找到 nvidia-smi，请检查服务器驱动工具是否可用。", "nvidia-smi was not found; check the server's driver tools.");
        else if (inventory?.Error == "query_failed") card.Hardware.ToolTip += "\n" + Loc.T("显卡查询失败或超时；稍后会自动重试。", "GPU query failed or timed out; it will retry automatically.");
    }

    private static void SetSymbol(Grid host, string state, string color)
    {
        host.Children.Clear();
        if (state is "running" or "finishing")
        {
            host.Children.Add(new ShapePath { Data = Geometry.Parse("M 2,1 L 10,5.5 L 2,10 Z"), Fill = UI.Brush(color) });
            return;
        }
        if (state is "waiting_input" or "waiting_approval")
        {
            host.Children.Add(new ShapePath { Data = Geometry.Parse("M 2,1 H 9 A 1,1 0 0 1 10,2 V 7 A 1,1 0 0 1 9,8 H 5 L 2,10 V 8 A 1,1 0 0 1 1,7 V 2 A 1,1 0 0 1 2,1 Z"),
                Stroke = UI.Brush(color), StrokeThickness = 1.15, StrokeLineJoin = PenLineJoin.Round });
            foreach (double x in new[] { 3d, 5.5, 8d }) host.Children.Add(new Ellipse { Width = 1.1, Height = 1.1,
                Fill = UI.Brush(color), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(x - .55, 4, 0, 0) });
            return;
        }
        host.Children.Add(new Ellipse { Fill = UI.Brush(color), Width = state is "completed" or "failed" or "interrupted" ? 11 : 7,
            Height = state is "completed" or "failed" or "interrupted" ? 11 : 7, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center });
        if (state is "completed" or "failed" or "interrupted") host.Children.Add(new ShapePath
        {
            Data = Geometry.Parse(state == "completed" ? "M 2.8,5.5 L 4.6,7.3 L 8.2,3.7" : "M 3.5,3.5 L 7.5,7.5 M 7.5,3.5 L 3.5,7.5"),
            Stroke = UI.Brush(Canvas), StrokeThickness = 1.3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        });
    }

    private static void UpdateTile(SessionTile view, RemoteSessionRow row)
    {
        string color = row.State switch
        {
            "running" or "finishing" => RemoteCompactRings.Blue, "completed" => RemoteCompactRings.Green,
            "waiting_input" or "waiting_approval" => RemoteCompactRings.Yellow,
            "failed" or "interrupted" => RemoteCompactRings.Red, _ => RemoteCompactRings.Gray
        };
        string cwd = row.Session?.Cwd ?? row.Choice.Cwd;
        string project = cwd.TrimEnd('/', '\\').Split('/', '\\').LastOrDefault() ?? "";
        if (project.Length == 0) project = Guid.TryParse(row.Title, out _) ? Loc.T("Codex 会话", "Codex session") : row.Title;
        string title = row.Title == project || Guid.TryParse(row.Title, out _) ? project : row.Title;
        string nameKey = project + "\0" + title;
        if (view.NameKey != nameKey)
        {
            view.NameKey = nameKey; SetText(view.Project, title == project ? "" : project + " ·"); SetText(view.Title, title);
        }
        if (view.ColorKey != color)
        {
            view.ColorKey = color; view.Accent.Background = UI.Brush(color); SetSymbol(view.Symbol, row.State, color);
            view.Pill.Background = view.ElapsedPill.Background = UI.Brush("#25" + color.TrimStart('#'));
            view.State.Foreground = view.Elapsed.Foreground = UI.Brush(color);
            view.Panel.Background = PanelTheme.HighContrast ? UI.Brush(Tile) : color == RemoteCompactRings.Yellow ? WaitingSurface : TileSurface;
        }
        SetText(view.State, row.State switch
        {
            "running" => Loc.T("执行中", "Running"), "completed" => Loc.T("已完成", "Completed"),
            "waiting_input" => Loc.T("待回复", "Awaiting reply"), "offline" => Loc.T("离线", "Offline"),
            "inactive" => Loc.T("未运行", "Inactive"), "unknown" => Loc.T("未知", "Unknown"), _ => RemoteCodexLists.StateLabel(row.State)
        });
        bool active = row.State is "running" or "finishing" or "waiting_input" or "waiting_approval";
        SetText(view.Elapsed, active && row.Session?.RunStartedAt is { } start ? RemoteExecutionTime.Format(start, DateTimeOffset.UtcNow) : "");
        view.ElapsedPill.Visibility = view.Elapsed.Visibility;
        view.Pill.ToolTip = RemoteCodexLists.StateLabel(row.State)
            + (active && row.Session?.RunStartedAt is { } began ? "\n" + Loc.T("本轮开始：", "Turn started: ") + began.ToLocalTime().ToString("MM-dd HH:mm:ss")
                + "\n" + Loc.T("经过时间包含等待回复期间。", "Elapsed time includes waiting for replies.") : "");
        view.ElapsedPill.ToolTip = view.Pill.ToolTip;
        view.Panel.ToolTip = row.Title + "\n" + cwd + "\n" + row.Choice.SessionId
            + (row.Session?.UpdatedAt is { } updated ? "\n" + updated.ToLocalTime().ToString("MM-dd HH:mm:ss") : "")
            + (row.Session?.Source == "process-unavailable" ? "\n" + Loc.T("未检测到对应进程，尚未确认完成。", "Process not detected; completion is unconfirmed.") : "");
    }
}
