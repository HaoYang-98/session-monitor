using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using BrimDeck;

internal static class SettingsNavigationTests
{
    internal static void Run(Action<string, bool> check)
    {
        var opened = new List<int>();
        bool inputFinished = true, openedDuringInput = false;
        var navigation = new SettingsNavigation(Dispatcher.CurrentDispatcher, page =>
        {
            openedDuringInput |= !inputFinished; opened.Add(page);
        });
        var collapsed = new Button { Content = "Collapsed" }; var theme = new Button { Content = "Theme" };
        navigation.Attach(collapsed, 1); navigation.Attach(theme, 8);
        check("settings navigation: both affected pages activate on press", collapsed.ClickMode == ClickMode.Press && theme.ClickMode == ClickMode.Press);
        inputFinished = false;
        collapsed.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        check("settings navigation: content is not rebuilt inside the input event", opened.Count == 0);
        inputFinished = true; Pump();
        check("settings navigation: collapsed page opens after focus/input handling", !openedDuringInput && opened.SequenceEqual(new[] { 1 }));
        collapsed.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        theme.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Pump();
        check("settings navigation: rapid page requests keep the last requested page", opened.SequenceEqual(new[] { 1, 8 }));
        navigation.Request(1); navigation.Cancel(); Pump();
        check("settings navigation: closing cancels a pending page switch", opened.SequenceEqual(new[] { 1, 8 }));
        navigation.Request(1); Pump();
        check("settings navigation: a cancelled request does not disable later navigation", opened.SequenceEqual(new[] { 1, 8, 1 }));
        var host = new StackPanel(); host.Children.Add(collapsed); host.Children.Add(theme);
        var window = new Window { Content = host, Width = 240, Height = 160, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var peer = new ButtonAutomationPeer(theme);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
            check("settings navigation: automation and keyboard-compatible Click activation still opens the theme page", opened.Last() == 8);
        }
        finally { navigation.Cancel(); window.Close(); }
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
