using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

public sealed partial class SettingsWindow
{
    private readonly SettingsNavigation _navigationRequests;
    private readonly Dictionary<int, (Button Button, Path Icon, TextBlock Label)> _navigationButtons = [];

    private string SettingsPageName(int page) => S.RemoteCompactOnly && page == DevicesSettingsPage
        ? Loc.T("键鼠电量", "Keyboard and mouse") : _pages[page];

    private void BuildNavigation()
    {
        foreach (int page in NavigationPages)
        {
            if (page is 0 or 7 || !S.RemoteCompactOnly && (page is 3 or 5 or MonitorSettingsPage or ClipboardSettingsPage or DevicesSettingsPage))
            {
                var group = TextLine(page switch
                {
                    0 => Loc.T("基础设置", "Basics"), 3 => Loc.T("AI 用量", "AI usage"),
                    MonitorSettingsPage => Loc.T("系统监控", "System monitor"), ClipboardSettingsPage => Loc.T("中转站", "Shelf"),
                    DevicesSettingsPage => Loc.T("设备电量", "Device batteries"), 5 => Loc.T("音乐", "Music"), _ => Loc.T("关于", "About")
                }, 10.5, TextTertiary);
                group.Margin = new Thickness(12, page == 0 ? 0 : 24, 0, 8); _navigation.Children.Add(group);
            }
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = NavigationIcon(page, TextSecondary); icon.Margin = new Thickness(0, 0, 10, 0); row.Children.Add(icon);
            var label = TextLine(page == 7 ? "SessionMonitor" : SettingsPageName(page), 12.5, TextSecondary); row.Children.Add(label);
            if (page == 7 && !S.RemoteCompactOnly) { _updateBadge = UpdateBadge(); row.Children.Add(_updateBadge); }
            var button = new Button { Style = (Style)FindResource("SettingsNav"), Content = row, Margin = new Thickness(0, 0, 0, 4) };
            _navigationRequests.Attach(button, page);
            button.AddHandler(PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler((_, _) => TraceNavigation("pressed", page)), true);
            button.Click += (_, _) => TraceNavigation("requested", page);
            AutomationProperties.SetName(button, SettingsPageName(page));
            AutomationProperties.SetAutomationId(button, "settings-page-" + page);
            _navigationButtons[page] = (button, icon, label); _navigation.Children.Add(button);
        }
    }

    private void SelectNavigation(int page)
    {
        if (_navigationButtons.Count == 0) BuildNavigation();
        foreach (var (id, entry) in _navigationButtons)
        {
            bool selected = id == page;
            entry.Button.Tag = selected ? "Selected" : null;
            entry.Icon.Stroke = UI.Brush(selected ? TextPrimary : TextSecondary);
            entry.Label.Foreground = UI.Brush(selected ? TextPrimary : TextSecondary);
            entry.Label.FontWeight = selected ? FontWeights.Medium : FontWeights.Normal;
        }
        if (_navigationButtons.TryGetValue(page, out var active))
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_page == page && active.Button.IsLoaded) active.Button.BringIntoView();
            });
    }

    private void OpenRequestedPage(int page)
    {
        if (!IsLoaded || !IsVisible || _app.Exiting) return;
        TraceNavigation("opening", page);
        try { ShowPage(page); TraceNavigation("opened", page); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            TraceNavigation("failed", page, error);
            SaveStatus(Loc.T("无法打开设置页“", "Could not open settings page “") + _pages[page] + "”：" + error.GetBaseException().Message
                + Loc.T("。详情已记录到 settings-navigation.log。", ". See settings-navigation.log for details."), true);
            // The app's existing handler also records the exception in crash.log.
            throw;
        }
    }

    // Bounded diagnostic history for this reported failure; page names and error
    // stacks only. Keep navigation working even if the data folder is unwritable.
    private static void TraceNavigation(string phase, int page, Exception? error = null)
    {
        string entry = $"[{DateTimeOffset.Now:O}] {phase} page={page} {_pages.ElementAtOrDefault(page)}"
            + (phase == "window-open" ? "\nExecutable: " + Environment.ProcessPath : "") + (error is null ? "" : "\n" + error) + "\n";
        foreach (string folder in new[]
        {
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SessionMonitor"), AppContext.BaseDirectory
        })
        {
            try
            {
                System.IO.Directory.CreateDirectory(folder);
                string file = System.IO.Path.Combine(folder, "settings-navigation.log");
                if (System.IO.File.Exists(file) && new System.IO.FileInfo(file).Length > 65_536) System.IO.File.WriteAllText(file, "");
                System.IO.File.AppendAllText(file, entry); return;
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }
}
