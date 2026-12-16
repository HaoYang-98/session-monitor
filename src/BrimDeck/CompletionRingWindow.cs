using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// One session reminder owns one window per connected display. The queue advances only
// when the last copy closes; previews and shutdown can close the whole group together.
internal sealed class CompletionRingNotice
{
    private readonly List<CompletionRingWindow> _windows = [];
    public event EventHandler? Closed;

    public static CompletionRingNotice Show(IReadOnlyList<RemoteSessionNotice> sessions, bool animate, RemoteNoticeKind kind = RemoteNoticeKind.Completion)
    {
        var notice = new CompletionRingNotice();
        var screens = Native.Displays.Current().Select(d => Native.WindowsHost.MonitorScreen(d.Handle))
            .Where(s => s.HasValue).Select(s => s!.Value).DistinctBy(s => s.Bounds).ToList();
        if (screens.Count == 0) screens.Add(Native.WindowsHost.PrimaryScreen());
        foreach (var screen in screens)
        {
            var window = new CompletionRingWindow(sessions, animate, screen.Bounds, screen.Scale, kind);
            notice._windows.Add(window);
            window.Closed += (_, _) =>
            {
                notice._windows.Remove(window);
                if (notice._windows.Count == 0) notice.Closed?.Invoke(notice, EventArgs.Empty);
            };
        }
        foreach (var window in notice._windows.ToArray()) window.Show();
        return notice;
    }

    public void Close()
    {
        foreach (var window in _windows.ToArray()) window.Close();
    }
}

internal sealed class CompletionRingWindow : Window
{
    private readonly DispatcherTimer _close = new();
    private const double Diameter = 156, NoticeSeconds = 7;

    public CompletionRingWindow(IReadOnlyList<RemoteSessionNotice> sessions, bool animate, Rect bounds, double scale, RemoteNoticeKind kind)
    {
        Width = 560; Height = 360; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true; Background = Brushes.Transparent; ShowInTaskbar = false;
        ShowActivated = false; Focusable = false; Topmost = true;
        bool waiting = kind == RemoteNoticeKind.Waiting;
        string color = waiting ? RemoteCompactRings.Yellow : RemoteCompactRings.Green;
        Title = waiting ? Loc.T("Codex 等待回复", "Codex awaiting your response") : Loc.T("Codex 本轮完成", "Codex turn completed");
        Opacity = 0;
        Left = bounds.Left / scale + (bounds.Width / scale - Width) / 2;
        Top = bounds.Top / scale + (bounds.Height / scale - Height) / 2;
        string server = sessions[0].ServerName;
        var content = new Canvas();
        var ring = RemoteRingVisuals.Ring(new("notice", server, 100, null, color, Title, waiting ? "waiting_input" : "completed"), Diameter, 11, Diameter / 26, pixelsPerDip: scale);
        ring.HorizontalAlignment = HorizontalAlignment.Center;
        ring.Effect = new DropShadowEffect { Color = (Color)ColorConverter.ConvertFromString(color), BlurRadius = 26, ShadowDepth = 0, Opacity = .45 };
        Canvas.SetLeft(ring, (Width - Diameter) / 2); Canvas.SetTop(ring, (Height - Diameter) / 2); content.Children.Add(ring);
        string message = waiting
            ? sessions.Count == 1 ? Loc.T(" · 等待你的回复", " · Awaiting your response") : Loc.T($" · {sessions.Count} 个会话等待回复", $" · {sessions.Count} sessions awaiting your response")
            : sessions.Count == 1 ? Loc.T(" · 本轮已完成", " · Turn completed") : Loc.T($" · {sessions.Count} 个会话本轮完成", $" · {sessions.Count} turns completed");
        var caption = UI.Centered(server + message, 18, color, FontWeights.Bold);
        caption.Width = Width; caption.TextAlignment = TextAlignment.Center;
        Canvas.SetTop(caption, Height / 2 + Diameter / 2 + 14); content.Children.Add(caption);
        var title = UI.Centered(string.Join(Loc.T("、", ", "), sessions.Take(2).Select(c => c.Title)), 20, UI.Primary, FontWeights.ExtraBold, RemoteRingVisuals.CompactFont);
        title.Width = 530; title.TextTrimming = TextTrimming.CharacterEllipsis; title.TextAlignment = TextAlignment.Center;
        Canvas.SetLeft(title, (Width - title.Width) / 2); Canvas.SetTop(title, Height / 2 + Diameter / 2 + 44);
        title.Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 5, ShadowDepth = 0, Opacity = .8 }; content.Children.Add(title);
        Content = content;
        void CenterOnDisplay()
        {
            // Monitor origins are physical pixels and may be negative. Move onto the target
            // before setting DIP coordinates so mixed 100% / 150% displays keep their own center.
            int x = (int)Math.Round(bounds.Left + (bounds.Width - Width * scale) / 2);
            int y = (int)Math.Round(bounds.Top + (bounds.Height - Height * scale) / 2);
            Native.WindowsHost.MoveTo(this, x, y);
            double currentScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            Left = x / currentScale; Top = y / currentScale;
        }
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            long style = GetWindowLongPtr(handle, -20).ToInt64();
            SetWindowLongPtr(handle, -20, new IntPtr(style | 0x20L | 0x80L | 0x08000000L));
            HwndSource.FromHwnd(handle)?.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message == 0x21) { handled = true; return new IntPtr(3); }
                if (message == 0x84) { handled = true; return new IntPtr(-1); }
                return IntPtr.Zero;
            });
            CenterOnDisplay();
        };
        Loaded += (_, _) =>
        {
            CenterOnDisplay();
            if (animate && waiting)
            {
                // Seven slow flashes, one per second. Only the colored ring changes brightness;
                // the server label and captions stay readable. The dim phase remains visible.
                var blink = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(1), RepeatBehavior = new RepeatBehavior(7) };
                blink.KeyFrames.Add(new LinearDoubleKeyFrame(.25, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                blink.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(.15)), new SineEase { EasingMode = EasingMode.EaseInOut }));
                blink.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(.5))));
                blink.KeyFrames.Add(new EasingDoubleKeyFrame(.25, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(.65)), new SineEase { EasingMode = EasingMode.EaseInOut }));
                blink.KeyFrames.Add(new LinearDoubleKeyFrame(.25, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1))));
                Timeline.SetDesiredFrameRate(blink, 30);
                // Leave the center identifier steady, as on the compact status rings.
                ring.Children[1].BeginAnimation(OpacityProperty, blink);
                var envelope = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(7) };
                envelope.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                envelope.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(.15)), new SineEase { EasingMode = EasingMode.EaseOut }));
                envelope.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(6.75))));
                envelope.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(7)), new SineEase { EasingMode = EasingMode.EaseIn }));
                Timeline.SetDesiredFrameRate(envelope, 30); BeginAnimation(OpacityProperty, envelope);
            }
            else if (animate)
            {
                // One gentle appearance, five readable seconds at full opacity,
                // then one disappearance. Do not pulse the session title away.
                var fade = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(NoticeSeconds) };
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1)), new SineEase { EasingMode = EasingMode.EaseInOut }));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(6))));
                fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(NoticeSeconds)), new SineEase { EasingMode = EasingMode.EaseInOut }));
                Timeline.SetDesiredFrameRate(fade, 30); BeginAnimation(OpacityProperty, fade);
            }
            else Opacity = 1;
            _close.Interval = TimeSpan.FromSeconds(animate ? NoticeSeconds + .05 : NoticeSeconds); _close.Start();
        };
        _close.Tick += (_, _) => Close();
        Closed += (_, _) => { _close.Stop(); BeginAnimation(OpacityProperty, null); ring.Children[1].BeginAnimation(OpacityProperty, null); };
    }
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}
