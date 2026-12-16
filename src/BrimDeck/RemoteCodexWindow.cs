using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.IO;
using System.Security.Cryptography;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// The secondary panel is a draft: Apply commits both server edits and explicit
// choices, Cancel leaves them intact. Refreshing or searching never changes them.
internal sealed partial class RemoteCodexWindow : Window
{
    private readonly List<RemoteCodexServer> _servers;
    private readonly Dictionary<(Guid, string), RemoteSessionChoice> _choices;
    private readonly RemoteCodexClient _client;
    private readonly RemoteSshConnections _ssh;
    private readonly RemoteSshPasswords _passwordStore;
    private readonly Dictionary<Guid, string> _passwords;
    private readonly HashSet<Guid> _originalServers;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly StackPanel _serverList = new();
    private readonly ListBox _sessions = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent,
        HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _search = new();
    private readonly TextBlock _sessionCount = new();
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
        MaxHeight = 44, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly SettingsPalette _palette;
    private IReadOnlyList<RemoteServerReading> _catalog = [];
    private bool _busy;
    private readonly Button _refresh;
    private readonly Button _apply;
    private readonly ComboBox _quotaSource = new() { Width = 150, DisplayMemberPath = nameof(RemoteCodexServer.Name), SelectedValuePath = nameof(RemoteCodexServer.Id) };
    private readonly StackPanel _quotaProxyPanel = new();
    private readonly TextBox _quotaProxyIp = new() { MaxLength = 45 };
    private readonly TextBox _quotaProxyPort = new() { MaxLength = 5 };
    private readonly TextBlock _quotaProxyStatus = new() { TextWrapping = TextWrapping.Wrap };
    private Guid? _displayedProxySource;
    private Guid? _quotaServer;
    private bool _notify;
    private bool _waitingNotify;
    private CompletionRingNotice? _completionPreview;
    private readonly Action<Guid, bool> _rememberExpanded;

    public RemoteCodexWindow(DeckSettings settings, RemoteSshPasswords passwords, RemoteBarkNotifier bark,
        Action<List<RemoteCodexServer>, List<RemoteSessionChoice>, Guid?, bool, bool, RemoteBarkOptions, string> apply, Action<Guid, bool> rememberExpanded)
    {
        _rememberExpanded = rememberExpanded;
        _servers = settings.RemoteServers.Select(s => s.Copy()).ToList();
        _quotaServer = RemoteCompactRings.QuotaServer(settings)?.Id;
        _notify = settings.RemoteCompletionNotice;
        _waitingNotify = settings.RemoteWaitingNotice;
        _choices = settings.RemoteSessions.ToDictionary(c => (c.ServerId, c.SessionId));
        _passwordStore = passwords;
        _originalServers = settings.RemoteServers.Select(s => s.Id).ToHashSet();
        _passwords = _servers.ToDictionary(s => s.Id, s => passwords.Read(s.Id));
        _ssh = new(id => _passwords.GetValueOrDefault(id, ""), ConfirmHost);
        _client = new(endpoint: _ssh.ResolveAsync);
        _palette = new SettingsPalette(SettingsPalette.IsDark(settings.Theme));
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/SessionMonitor;component/SettingsResources.xaml", UriKind.Relative) });
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/SessionMonitor;component/NeteaseControlResources.xaml", UriKind.Relative) });
        _palette.Apply(Resources); Style = (Style)FindResource(typeof(Window));
        _sessions.Foreground = UI.Brush(_palette.Primary);
        _sessions.ItemTemplate = (DataTemplate)XamlReader.Parse("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <CheckBox IsChecked="{Binding Selected, Mode=TwoWay}" Margin="8,5" VerticalContentAlignment="Center"
                        Foreground="{Binding Foreground, RelativeSource={RelativeSource AncestorType=ListBox}}">
                <StackPanel>
                  <TextBlock Text="{Binding Title}" FontSize="13" TextTrimming="CharacterEllipsis"/>
                  <TextBlock Text="{Binding Detail}" FontSize="10" Opacity="0.65" TextTrimming="CharacterEllipsis"/>
                </StackPanel>
              </CheckBox>
            </DataTemplate>
            """);
        _sessions.GroupStyle.Add(new GroupStyle { ContainerStyle = (Style)XamlReader.Parse("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="{x:Type GroupItem}">
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="{x:Type GroupItem}">
                    <Expander IsExpanded="{Binding Name.Expanded, Mode=TwoWay}" Margin="0,6,0,4"
                              Foreground="{Binding Foreground, RelativeSource={RelativeSource AncestorType=ListBox}}">
                      <Expander.Header>
                        <TextBlock Text="{Binding Name.Header}" FontWeight="SemiBold" Margin="4,4"/>
                      </Expander.Header>
                      <ItemsPresenter/>
                    </Expander>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
            </Style>
            """) });
        VirtualizingPanel.SetIsVirtualizing(_sessions, true);
        VirtualizingPanel.SetIsVirtualizingWhenGrouping(_sessions, true);
        VirtualizingPanel.SetVirtualizationMode(_sessions, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(_sessions, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(_sessions, ScrollBarVisibility.Disabled);
        Title = Loc.T("管理远程 Codex 会话", "Manage remote Codex sessions");
        Width = Math.Min(920, SystemParameters.WorkArea.Width - 32);
        Height = Math.Min(720, SystemParameters.WorkArea.Height - 32);
        MinWidth = Math.Min(660, Width); MinHeight = Math.Min(440, Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = UI.PanelFont; Background = UI.Brush(_palette.Surface); Foreground = UI.Brush(_palette.Primary);
        Native.SettingsChrome.Apply(this);
        SourceInitialized += (_, _) => Native.SettingsChrome.SetTheme(this, _palette.Dark);
        UseLayoutRounding = true;
        var root = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        KeyboardNavigation.SetTabNavigation(root, KeyboardNavigationMode.Cycle);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        _refresh = Button(Loc.T("连接并刷新会话", "Connect and refresh sessions"), () => _ = RefreshAsync());
        _refresh.Margin = new Thickness(0);
        DockPanel.SetDock(_refresh, Dock.Right);
        header.Children.Add(_refresh);
        header.Children.Add(UI.Centered("Remote Codex", 22, _palette.Primary, FontWeights.SemiBold, UI.PanelFont));
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var bottom = new DockPanel();
        var bottomFrame = new Border { Child = bottom, BorderBrush = UI.Brush(_palette.Divider), BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 12, 0, 0), Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(bottomFrame, Dock.Bottom);
        root.Children.Add(bottomFrame);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(actions, Dock.Right);
        bottom.Children.Add(actions);
        actions.Children.Add(Button(Loc.T("取消", "Cancel"), Close));
        _apply = Button(Loc.T("应用选择", "Apply selection"), async () =>
        {
            if (_busy) return;
            try
            {
                ValidateServers();
                string barkAddress = string.IsNullOrWhiteSpace(_barkAddress.Password) ? "" : BarkPushTarget.Parse(_barkAddress.Password).Address;
                if (_barkOptions.Enabled && barkAddress.Length == 0)
                    throw new ArgumentException(Loc.T("启用手机推送前请填写 Bark 推送地址。", "Enter a Bark push URL before enabling phone notifications."));
                if (_choices.Count > 512) throw new ArgumentException(Loc.T("最多监控 512 个会话。", "Select at most 512 sessions."));
                if (_servers.FirstOrDefault(s => s.Id == _quotaServer && s.UseSsh) is { } source)
                {
                    var proxy = RemoteQuotaProxy.Parse(_quotaProxyIp.Text, _quotaProxyPort.Text);
                    if (proxy != source.QuotaProxy)
                    {
                        SetQuotaBusy(true);
                        _message.Text = Loc.T("正在应用 Linux 额度代理…", "Applying the Linux quota proxy…");
                        _ssh.Retain(_servers);
                        await _ssh.RunQuotaProxyActionAsync(source, proxy, test: false, _lifetime.Token);
                        _lifetime.Token.ThrowIfCancellationRequested();
                        source.QuotaProxy = proxy;
                    }
                }
                foreach (var server in _servers.Where(s => s.UseSsh))
                {
                    string secret = _passwords.GetValueOrDefault(server.Id, "");
                    if (_passwordStore.Read(server.Id) != secret) server.CredentialRevision = Guid.NewGuid();
                    _passwordStore.Save(server.Id, secret, server.RememberPassword);
                }
                foreach (var id in _originalServers.Except(_servers.Select(s => s.Id))) _passwordStore.Forget(id);
                apply(_servers.Select(s => s.Copy()).ToList(), _choices.Values.ToList(), _quotaServer, _notify, _waitingNotify, _barkOptions, barkAddress); Close();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or CryptographicException or UnauthorizedAccessException) { _message.Text = ex.Message; }
            catch (OperationCanceledException) { }
            finally { if (!_lifetime.IsCancellationRequested) SetQuotaBusy(false); }
        });
        _apply.Style = (Style)FindResource("ControlDialogPrimaryButton");
        _apply.Margin = new Thickness(0);
        actions.Children.Add(_apply);
        _message.Margin = new Thickness(0, 0, 14, 0);
        _message.Foreground = UI.Brush(_palette.Secondary);
        _message.SetBinding(ToolTipProperty, new Binding(nameof(TextBlock.Text)) { Source = _message });
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
        bottom.Children.Add(_message);

        var pages = new DockPanel();
        var navigation = new StackPanel();
        var sidebar = new Border
        {
            Width = 158, Margin = new Thickness(0, 0, 16, 0), Padding = new Thickness(6),
            Background = UI.Brush(_palette.Sidebar), CornerRadius = new CornerRadius(9), Child = navigation
        };
        DockPanel.SetDock(sidebar, Dock.Left);
        pages.Children.Add(sidebar);
        var views = new Grid();
        var sections = new List<(Button Button, FrameworkElement View)>();
        AddSection(Loc.T("会话列表", "Sessions"), BuildSessionsPage());
        AddSection(Loc.T("服务器连接", "Server connections"), BuildConnectionsPage());
        AddSection(Loc.T("显示与通知", "Display & notifications"), BuildDisplayPage(settings, bark));
        SelectSection(_servers.Any(s => s.Enabled) ? sections[0].View : sections[1].View);
        pages.Children.Add(views);
        root.Children.Add(pages);
        Content = root;
        DrawServers();
        DrawSessions(reportStatus: true);

        void AddSection(string label, FrameworkElement view)
        {
            var tab = new Button { Content = label, Style = (Style)FindResource("SettingsNav"), Margin = new Thickness(0, 0, 0, 4) };
            tab.Click += (_, _) => SelectSection(view);
            navigation.Children.Add(tab);
            views.Children.Add(view);
            sections.Add((tab, view));
        }
        void SelectSection(FrameworkElement selected)
        {
            foreach (var (tab, view) in sections)
            {
                bool active = view == selected;
                view.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                tab.Tag = active ? "Selected" : null;
                tab.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                tab.Foreground = UI.Brush(active ? _palette.Primary : _palette.Secondary);
                AutomationProperties.SetItemStatus(tab, active ? Loc.T("当前页面", "Current page") : "");
            }
        }
        Loaded += async (_, _) => { if (_servers.Any(s => s.Enabled)) await RefreshAsync(); };
        Closed += (_, _) => { bark.StatusChanged -= UpdateBarkStatus; _completionPreview?.Close(); _lifetime.Cancel(); _client.Dispose(); _ssh.Dispose(); _passwords.Clear(); _barkAddress.Clear(); };
    }

    private FrameworkElement BuildSessionsPage()
    {
        var page = new DockPanel();
        var searchBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(searchBar, Dock.Top);
        page.Children.Add(searchBar);
        _sessionCount.FontSize = 12;
        _sessionCount.VerticalAlignment = VerticalAlignment.Center;
        _sessionCount.Foreground = UI.Brush(_palette.Secondary);
        _sessionCount.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(_sessionCount, Dock.Right);
        searchBar.Children.Add(_sessionCount);
        string searchLabel = Loc.T("搜索会话", "Search sessions");
        var label = UI.Centered(searchLabel, 12, _palette.Secondary, font: UI.PanelFont);
        label.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(label, Dock.Left);
        searchBar.Children.Add(label);
        StyleInput(_search);
        _search.ToolTip = Loc.T("搜索服务器、会话名称、目录或 ID", "Search server, session name, directory or ID");
        AutomationProperties.SetName(_search, searchLabel);
        _search.TextChanged += (_, _) => DrawSessions();
        searchBar.Children.Add(_search);
        var list = Card(_sessions);
        list.Padding = new Thickness(8, 4, 4, 4);
        page.Children.Add(list);
        return page;
    }

    private FrameworkElement BuildConnectionsPage()
    {
        var page = new DockPanel();
        var scroll = Scroll(_serverList);
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var add = Button(Loc.T("添加服务器", "Add server"), () =>
        {
            if (_servers.Count >= 32) return;
            _servers.Add(new());
            DrawServers();
            scroll.ScrollToBottom();
        });
        add.Margin = new Thickness(0);
        add.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = _serverList });
        DockPanel.SetDock(add, Dock.Right);
        toolbar.Children.Add(add);
        toolbar.Children.Add(UI.Centered(Loc.T("服务器连接", "Server connections"), 15, _palette.Primary, FontWeights.SemiBold, UI.PanelFont));
        DockPanel.SetDock(toolbar, Dock.Top);
        page.Children.Add(toolbar);
        page.Children.Add(scroll);
        return page;
    }

    private FrameworkElement BuildDisplayPage(DeckSettings settings, RemoteBarkNotifier bark)
    {
        var pane = new StackPanel();
        var display = new StackPanel();
        display.Children.Add(UI.Text(Loc.T("灵动岛显示", "Island display"), 15, _palette.Primary, FontWeights.SemiBold));
        var quota = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        string quotaLabel = Loc.T("Codex 额度来源", "Codex quota source");
        var label = UI.Centered(quotaLabel, 12, _palette.Secondary, font: UI.PanelFont);
        label.Margin = new Thickness(0, 0, 10, 0);
        quota.Children.Add(label);
        AutomationProperties.SetName(_quotaSource, quotaLabel);
        _quotaSource.SelectionChanged += (_, _) =>
        {
            if (_quotaSource.SelectedValue is not Guid id) return;
            _quotaServer = id;
            DrawQuotaProxy();
        };
        _quotaSource.DropDownOpened += (_, _) => DrawQuotaSources();
        quota.Children.Add(_quotaSource);
        display.Children.Add(quota);
        var quotaHint = UI.Text(Loc.T("所选 Linux 上的 Codex 须通过 ChatGPT 登录，且采集器须能访问 chatgpt.com。",
            "The selected Linux server needs a Codex ChatGPT sign-in and a network route to chatgpt.com."), 12, _palette.Secondary);
        quotaHint.TextWrapping = TextWrapping.Wrap;
        quotaHint.Margin = new Thickness(0, 8, 0, 0);
        display.Children.Add(quotaHint);
        StyleInput(_quotaProxyIp);
        StyleInput(_quotaProxyPort);
        _quotaProxyPanel.Children.Add(FieldRow(
            (Field(Loc.T("额度代理 IP", "Quota proxy IP"), _quotaProxyIp), 2),
            (Field(Loc.T("HTTP 代理端口", "HTTP proxy port"), _quotaProxyPort, Loc.T("留空沿用服务器配置", "Blank uses server settings")), 2)));
        var proxyHint = UI.Text(Loc.T("IP 相对于所选 Linux。代理已运行时，填写其 HTTP 或混合端口。",
            "The IP is relative to the selected Linux server. Enter the running proxy's HTTP or mixed port."), 11.5, _palette.Secondary);
        proxyHint.TextWrapping = TextWrapping.Wrap;
        proxyHint.Margin = new Thickness(0, 6, 0, 0);
        _quotaProxyPanel.Children.Add(proxyHint);
        var proxyTest = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var testButton = Button(Loc.T("测试额度读取", "Test quota"), () => _ = TestQuotaAsync());
        DockPanel.SetDock(testButton, Dock.Left);
        proxyTest.Children.Add(testButton);
        _quotaProxyStatus.FontSize = 12;
        _quotaProxyStatus.VerticalAlignment = VerticalAlignment.Center;
        _quotaProxyStatus.Foreground = UI.Brush(_palette.Secondary);
        AutomationProperties.SetLiveSetting(_quotaProxyStatus, AutomationLiveSetting.Polite);
        proxyTest.Children.Add(_quotaProxyStatus);
        _quotaProxyPanel.Children.Add(proxyTest);
        display.Children.Add(_quotaProxyPanel);
        _quotaProxyIp.TextChanged += (_, _) => _quotaProxyStatus.Text = "";
        _quotaProxyPort.TextChanged += (_, _) => _quotaProxyStatus.Text = "";
        pane.Children.Add(Card(display));

        var desktop = new StackPanel();
        desktop.Children.Add(UI.Text(Loc.T("桌面通知", "Desktop notices"), 15, _palette.Primary, FontWeights.SemiBold));
        desktop.Children.Add(NoticeRow(Loc.T("会话完成时在所有屏幕提示", "Notify on all displays when a turn completes"),
            Loc.T("预览完成提示", "Preview completion"), _notify, value => _notify = value, RemoteNoticeKind.Completion));
        desktop.Children.Add(NoticeRow(Loc.T("等待回复时在所有屏幕提示", "Notify on all displays when a reply is needed"),
            Loc.T("预览等待提示", "Preview waiting"), _waitingNotify, value => _waitingNotify = value, RemoteNoticeKind.Waiting));
        pane.Children.Add(Card(desktop));
        pane.Children.Add(BuildBarkOptions(settings, bark));
        return Scroll(pane);

        FrameworkElement NoticeRow(string label, string preview, bool value, Action<bool> change, RemoteNoticeKind kind)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            var option = new CheckBox { Content = label, IsChecked = value, Foreground = Foreground,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            option.Checked += (_, _) => change(true);
            option.Unchecked += (_, _) => change(false);
            row.Children.Add(option);
            row.Children.Add(Button(preview, () =>
            {
                _completionPreview?.Close();
                _completionPreview = CompletionRingNotice.Show([new(Guid.Empty, _servers.FirstOrDefault(s => s.Enabled)?.Name ?? "234", "preview", preview)],
                    settings.Animations && SystemParameters.ClientAreaAnimation, kind);
                _completionPreview.Closed += (_, _) => _completionPreview = null;
            }));
            return row;
        }
    }

    private static ScrollViewer Scroll(FrameworkElement content) => new()
    {
        Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Padding = new Thickness(0, 0, 5, 0)
    };

    private Border Card(FrameworkElement content) => new()
    {
        Child = content, Padding = new Thickness(14, 12, 14, 12), CornerRadius = new CornerRadius(9),
        Background = UI.Brush(_palette.Input), BorderBrush = UI.Brush(_palette.Divider), BorderThickness = new Thickness(1),
        Margin = new Thickness(0, 0, 0, 8)
    };

    private void StyleInput(Control input)
    {
        input.Foreground = UI.Brush(_palette.Primary);
        input.Background = UI.Brush(_palette.Surface);
        input.BorderBrush = UI.Brush(_palette.InputBorder);
        input.Padding = new Thickness(7, 4, 7, 4);
        input.MinHeight = 30;
        input.VerticalContentAlignment = VerticalAlignment.Center;
    }

    private Button Button(string title, Action action)
    {
        var button = new Button { Content = title, MinWidth = 0, Height = 32, Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)FindResource("ControlDialogButton") };
        button.Click += (_, _) => action(); return button;
    }

    private void DrawServers()
    {
        DrawQuotaSources();
        _serverList.Children.Clear();
        foreach (var server in _servers)
        {
            var body = new StackPanel();
            var heading = new DockPanel();
            var enabled = new CheckBox { Content = Loc.T("启用", "Enabled"), IsChecked = server.Enabled, VerticalAlignment = VerticalAlignment.Bottom,
                Foreground = UI.Brush(_palette.Primary), Margin = new Thickness(0, 0, 12, 8) };
            enabled.Checked += (_, _) => server.Enabled = true;
            enabled.Unchecked += (_, _) => server.Enabled = false;
            var name = Input(server.Name, value => server.Name = value);
            var mode = new ComboBox { ItemsSource = new[] { Loc.T("SSH 密码登录", "SSH password sign-in"), Loc.T("已有 HTTP 隧道", "Existing HTTP tunnel") },
                SelectedIndex = server.UseSsh ? 0 : 1, Width = 162 };
            mode.Style = (Style)FindResource("SettingsCombo");
            mode.MinHeight = 30;
            mode.VerticalContentAlignment = VerticalAlignment.Center;
            mode.SelectionChanged += (_, _) => { server.UseSsh = mode.SelectedIndex == 0; DrawServers(); };
            var remove = Button(Loc.T("移除", "Remove"), () =>
            {
                if (_choices.Keys.Any(k => k.Item1 == server.Id) && MessageBox.Show(this,
                    Loc.T("移除此服务器及其会话选择？", "Remove this server and its selected sessions?"), Title, MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
                _servers.Remove(server);
                foreach (var key in _choices.Keys.Where(k => k.Item1 == server.Id).ToArray()) _choices.Remove(key);
                DrawServers(); DrawSessions();
            });
            remove.Margin = new Thickness(0);
            remove.VerticalAlignment = VerticalAlignment.Bottom;
            DockPanel.SetDock(remove, Dock.Right);
            heading.Children.Add(remove);
            DockPanel.SetDock(enabled, Dock.Right);
            heading.Children.Add(enabled);
            var modeField = Field(Loc.T("连接方式", "Connection type"), mode);
            modeField.Margin = new Thickness(0, 0, 12, 0);
            DockPanel.SetDock(modeField, Dock.Right);
            heading.Children.Add(modeField);
            var nameField = Field(Loc.T("服务器名称", "Server name"), name);
            nameField.Margin = new Thickness(0, 0, 10, 0);
            heading.Children.Add(nameField);
            body.Children.Add(heading);

            if (server.UseSsh)
            {
                var password = new PasswordBox { Password = _passwords.GetValueOrDefault(server.Id, "") };
                StyleInput(password);
                password.PasswordChanged += (_, _) =>
                {
                    _passwords[server.Id] = password.Password;
                    server.CredentialRevision = Guid.NewGuid();
                };
                body.Children.Add(FieldRow(
                    (Field(Loc.T("主机名 / IP", "Hostname / IP"), Input(server.Host, value => server.Host = value.Trim())), 2),
                    (Field(Loc.T("SSH 端口", "SSH port"), Input(server.SshPort.ToString(), value => server.SshPort = int.TryParse(value, out var port) ? port : 0)), 1),
                    (Field(Loc.T("用户名", "Username"), Input(server.Username, value => server.Username = value.Trim())), 1.4),
                    (Field(Loc.T("密码", "Password"), password), 2)));
                var python = Input(server.PythonPath, value => server.PythonPath = value.Trim());
                const string checkPython = """python3 -c 'import sys; print(sys.executable) if sys.version_info >= (3, 10) else sys.exit("Python 3.10+ required")'""";
                string pythonHelp = Loc.T(
                    $"留空时自动查找 Python 3.10+。\n在服务器上激活所需的 Conda 或虚拟环境，再运行下面的命令。\n{checkPython}\n版本符合要求时才会输出完整路径，请将它填入此框。",
                    $"Leave blank to find Python 3.10+ automatically.\nOn the server, activate the desired Conda or virtual environment, then run this command.\n{checkPython}\nPaste the full path if the version check succeeds.");
                python.ToolTip = pythonHelp;
                AutomationProperties.SetHelpText(python, pythonHelp);
                var portInput = Input(server.CollectorPort.ToString(), value => server.CollectorPort = int.TryParse(value, out var port) ? port : 0);
                portInput.ToolTip = Loc.T("默认 8765。端口被占用时可选 18765。", "Defaults to 8765. If occupied, try 18765.");
                body.Children.Add(FieldRow(
                    (Field(Loc.T("Python 路径（可选）", "Python path (optional)"), python,
                        Loc.T("留空自动查找 Python 3.10+ · 悬停查看命令", "Auto-detect Python 3.10+ · Hover for the command")), 3),
                    (Field(Loc.T("采集端端口", "Collector port"), portInput), 1)));

                var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
                var remember = new CheckBox { Content = Loc.T("加密保存密码", "Remember password (encrypted)"), IsChecked = server.RememberPassword,
                    Foreground = UI.Brush(_palette.Primary), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                remember.Checked += (_, _) => server.RememberPassword = true;
                remember.Unchecked += (_, _) => server.RememberPassword = false;
                actions.Children.Add(remember);
                actions.Children.Add(Button(Loc.T("测试 SSH", "Test SSH"), () => _ = ConnectServerAsync(server, false)));
                actions.Children.Add(Button(Loc.T("安装/启动采集端", "Install/start collector"), () => _ = ConnectServerAsync(server, true)));
                actions.Children.Add(Button(Loc.T("清除服务器指纹", "Clear server fingerprint"), () =>
                {
                    server.HostKeyFingerprint = ""; server.CredentialRevision = Guid.NewGuid();
                    _message.Text = Loc.T("已清除草稿中的指纹，下次连接将重新确认。", "Draft fingerprint cleared. Confirm the server again on the next connection.");
                }));
                body.Children.Add(actions);
            }
            else
            {
                var address = Field(Loc.T("HTTP 隧道地址", "HTTP tunnel URL"), Input(server.Address, value => server.Address = value.Trim().TrimEnd('/')));
                address.Margin = new Thickness(0, 9, 0, 0);
                body.Children.Add(address);
            }
            _serverList.Children.Add(Card(body));
        }
    }

    private TextBox Input(string value, Action<string> changed)
    {
        var field = new TextBox { Text = value };
        StyleInput(field);
        field.TextChanged += (_, _) => changed(field.Text);
        return field;
    }

    private StackPanel Field(string label, Control input, string? placeholder = null)
    {
        var field = new StackPanel();
        var caption = UI.Text(label, 11.5, _palette.Secondary);
        caption.Margin = new Thickness(0, 0, 0, 4);
        AutomationProperties.SetLabeledBy(input, caption);
        field.Children.Add(caption);
        if (placeholder is not null && input is TextBox textBox)
        {
            var hint = UI.Centered(placeholder, textBox.FontSize, _palette.Secondary);
            hint.Margin = new Thickness(textBox.Padding.Left + textBox.BorderThickness.Left, 0,
                textBox.Padding.Right + textBox.BorderThickness.Right, 0);
            hint.IsHitTestVisible = false;
            void UpdateHint() => hint.Visibility = textBox.Text.Length == 0 && !textBox.IsKeyboardFocused
                ? Visibility.Visible : Visibility.Collapsed;
            textBox.TextChanged += (_, _) => UpdateHint();
            textBox.IsKeyboardFocusedChanged += (_, _) => UpdateHint();
            UpdateHint();
            var content = new Grid();
            content.Children.Add(textBox);
            content.Children.Add(hint);
            field.Children.Add(content);
        }
        else field.Children.Add(input);
        return field;
    }

    private static Grid FieldRow(params (FrameworkElement Field, double Width)[] fields)
    {
        var row = new Grid { Margin = new Thickness(0, 9, 0, 0) };
        for (int i = 0; i < fields.Length; i++)
        {
            var (field, width) = fields[i];
            row.ColumnDefinitions.Add(new() { Width = new GridLength(width, GridUnitType.Star) });
            field.Margin = new Thickness(0, 0, i == fields.Length - 1 ? 0 : 8, 0);
            Grid.SetColumn(field, i);
            row.Children.Add(field);
        }
        return row;
    }

    private void DrawQuotaSources()
    {
        _quotaSource.ItemsSource = _servers.ToArray();
        _quotaSource.SelectedValue = _quotaServer;
        DrawQuotaProxy();
    }

    private void DrawQuotaProxy()
    {
        var server = _servers.FirstOrDefault(s => s.Id == _quotaServer && s.UseSsh);
        _quotaProxyPanel.Visibility = server is null ? Visibility.Collapsed : Visibility.Visible;
        if (_displayedProxySource == server?.Id) return;
        _displayedProxySource = server?.Id;
        _quotaProxyIp.Text = server?.QuotaProxy?.Address ?? "127.0.0.1";
        _quotaProxyPort.Text = server?.QuotaProxy?.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        _quotaProxyStatus.Text = "";
    }

    private void SetQuotaBusy(bool busy)
    {
        _busy = busy;
        _quotaSource.IsEnabled = _quotaProxyPanel.IsEnabled = _serverList.IsEnabled = _refresh.IsEnabled = _apply.IsEnabled = !busy;
    }

    private async Task TestQuotaAsync()
    {
        if (_busy || _servers.FirstOrDefault(s => s.Id == _quotaServer && s.UseSsh) is not { } server) return;
        SetQuotaBusy(true);
        try
        {
            var proxy = RemoteQuotaProxy.Parse(_quotaProxyIp.Text, _quotaProxyPort.Text);
            _quotaProxyStatus.Text = Loc.T("正在从 Linux 读取额度…", "Reading quota from Linux…");
            _ssh.Retain(_servers);
            string result = await _ssh.RunQuotaProxyActionAsync(server, proxy, test: true, _lifetime.Token);
            _quotaProxyStatus.Text = result switch
            {
                "ok" => Loc.T("已读取到额度。点击「应用选择」保存。", "Quota read successfully. Use Apply selection to save."),
                "sign-in" or "http-401" => Loc.T("请在该 Linux 用户下重新用 ChatGPT 登录 Codex。", "Sign in to Codex with ChatGPT as this Linux user."),
                "proxy" => Loc.T("无法通过该 HTTP 代理访问 chatgpt.com，请检查代理地址、端口和运行状态。", "Could not reach chatgpt.com through this HTTP proxy. Check the address, port and proxy status."),
                "http-403" => Loc.T("额度接口拒绝访问（403），请检查 Linux 出口和 Codex 登录。", "Quota access was denied (403). Check the Linux network route and Codex sign-in."),
                "http-429" => Loc.T("额度接口请求过多（429），请稍后重试。", "Quota requests are rate limited (429). Try again later."),
                _ => Loc.T("未能读取额度，请检查 Linux 网络和 Codex 登录。", "Could not read quota. Check the Linux network and Codex sign-in.")
            };
        }
        catch (Exception ex) when (ex is ArgumentException or IOException) { _quotaProxyStatus.Text = ex.Message; }
        catch (OperationCanceledException) { }
        finally { if (!_lifetime.IsCancellationRequested) SetQuotaBusy(false); }
    }

    private bool ConfirmHost(RemoteCodexServer server, string fingerprint)
        => !_lifetime.IsCancellationRequested && Dispatcher.Invoke(() =>
        {
            if (_lifetime.IsCancellationRequested) return false;
            bool accepted = MessageBox.Show(this,
                Loc.T($"首次连接 {server.Username}@{server.Host}:{server.SshPort}\n服务器指纹：\n{fingerprint}\n\n确认这是你的服务器后继续？", $"First connection to {server.Username}@{server.Host}:{server.SshPort}\nServer fingerprint:\n{fingerprint}\n\nContinue if this is your server?"),
                Loc.T("确认 SSH 服务器", "Confirm SSH server"), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
            if (accepted && _servers.FirstOrDefault(s => s.Id == server.Id) is { } draft) draft.HostKeyFingerprint = fingerprint;
            return accepted;
        });

    private async Task ConnectServerAsync(RemoteCodexServer server, bool install)
    {
        if (_busy) return;
        _busy = true; _refresh.IsEnabled = false; _serverList.IsEnabled = false; _apply.IsEnabled = false;
        try
        {
            _message.Text = install ? Loc.T("正在通过 SSH 安装并启动采集端…", "Installing and starting the collector over SSH…") : Loc.T("正在连接 SSH…", "Connecting SSH…");
            _ssh.Retain(_servers);
            if (install) await _ssh.InstallCollectorAsync(server, _lifetime.Token); else await _ssh.ResolveAsync(server, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            _message.Text = install ? Loc.T("采集端已安装/启动。请在服务器的 Codex 中输入 /hooks 信任状态采集，然后点击“连接并刷新会话”。", "Collector installed/started. In Codex on the server, use /hooks to trust state collection, then Connect and refresh sessions.")
                : Loc.T("SSH 连接成功。首次使用请安装/启动采集端，然后刷新会话列表。", "SSH connected. Install/start the collector before refreshing sessions on first use.");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException) { _message.Text = ex.Message; }
        catch (OperationCanceledException) { }
        finally { _busy = false; _refresh.IsEnabled = true; _serverList.IsEnabled = true; _apply.IsEnabled = true; }
    }

    private void ValidateServers()
    {
        foreach (var server in _servers.Where(s => s.Enabled))
        {
            if (string.IsNullOrWhiteSpace(server.Name)) throw new ArgumentException(Loc.T("请填写服务器名称。", "Enter a server name."));
            if (server.UseSsh) RemoteSshConnections.Validate(server); else RemoteCodexServer.Endpoint(server.Address);
        }
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true; _refresh.IsEnabled = false; _serverList.IsEnabled = false; _apply.IsEnabled = false;
        try
        {
            ValidateServers(); _message.Text = Loc.T("正在读取会话列表…", "Reading session catalogs…");
            _catalog = await _client.ReadAsync(new DeckSettings { RemoteServers = _servers.Select(s => s.Copy()).ToList(), RemoteSessions = [.. _choices.Values] }, true, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            DrawSessions(reportStatus: true);
        }
        catch (ArgumentException ex) { _message.Text = ex.Message; }
        catch (OperationCanceledException) { }
        finally { _busy = false; _refresh.IsEnabled = true; _serverList.IsEnabled = true; _apply.IsEnabled = true; }
    }

    private void DrawSessions(bool reportStatus = false)
    {
        var picks = new List<SessionPick>();
        var query = _search.Text.Trim(); int shown = 0;
        var errors = new List<string>();
        foreach (var server in _servers)
        {
            var reading = _catalog.FirstOrDefault(r => r.ServerId == server.Id && r.Address == server.ConnectionKey);
            var catalog = (reading?.Snapshot?.Sessions ?? []).Concat(_choices.Values.Where(c => c.ServerId == server.Id)
                .Select(c => new RemoteSession { Id = c.SessionId, Title = c.Title, Cwd = c.Cwd })).DistinctBy(s => s.Id).ToList();
            var all = RemoteSessionPresentation.RecentFirst(catalog.Where(s => string.Join(" ", server.Name, s.Title, s.Cwd, s.Id)
                .Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
            if (reading is { Error.Length: > 0 }) errors.Add(server.Name + ": " + reading.Error);
            if (all.Count == 0) continue;
            var group = new SessionGroup(server.Name, catalog.Count, () => _choices.Keys.Count(k => k.Item1 == server.Id),
                query.Length > 0 || server.SessionsExpanded, expanded =>
                {
                    if (query.Length > 0) return;
                    server.SessionsExpanded = expanded; _rememberExpanded(server.Id, expanded);
                });
            foreach (var session in all)
            {
                shown++;
                var key = (server.Id, session.Id);
                picks.Add(new SessionPick(group, session.Title.Length > 0 ? session.Title : session.Id,
                    RemoteSessionPresentation.RelativeTime(RemoteSessionPresentation.DiscussedAt(session), DateTimeOffset.UtcNow) + "  ·  " +
                    session.Cwd + "  ·  " + session.Id + (session.Archived ? "  ·  " + Loc.T("已归档", "Archived") : ""),
                    _choices.ContainsKey(key), selected =>
                    {
                        if (selected) _choices[key] = new(server.Id, session.Id, session.Title, session.Cwd);
                        else _choices.Remove(key);
                        group.Refresh(); Count();
                    }));
            }
        }
        var view = new ListCollectionView(picks); view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SessionPick.Group)));
        _sessions.ItemsSource = view;
        Count();
        if (reportStatus)
            _message.Text = errors.Count > 0 ? string.Join("\n", errors) : shown == 0
                ? Loc.T("请启用服务器连接并刷新列表。", "Enable a server connection and refresh the catalog.") : "";
        void Count() => _sessionCount.Text = Loc.T($"已选 {_choices.Count} 个 · 列出 {shown} 个", $"{_choices.Count} selected · {shown} listed");
    }

    private sealed class SessionGroup(string name, int total, Func<int> selected, bool expanded, Action<bool> changed) : INotifyPropertyChanged
    {
        private bool _expanded = expanded;
        public string Header => Loc.T($"{name} · 已选 {selected()} / 共 {total}", $"{name} · {selected()} selected / {total} total");
        public bool Expanded { get => _expanded; set { if (_expanded == value) return; _expanded = value; changed(value); PropertyChanged?.Invoke(this, new(nameof(Expanded))); } }
        public void Refresh() => PropertyChanged?.Invoke(this, new(nameof(Header)));
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class SessionPick(SessionGroup group, string title, string detail, bool selected, Action<bool> changed) : INotifyPropertyChanged
    {
        public SessionGroup Group { get; } = group;
        public string Title { get; } = title;
        public string Detail { get; } = detail;
        private bool _selected = selected;
        public bool Selected
        {
            get => _selected;
            set { if (_selected == value) return; _selected = value; changed(value); PropertyChanged?.Invoke(this, new(nameof(Selected))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
