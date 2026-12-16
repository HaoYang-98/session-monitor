using System.Windows;
using System.Windows.Media.Animation;

namespace BrimDeck;

internal sealed class RemoteRingMotion : IDisposable
{
    private readonly UIElement _stroke;
    private readonly string _state;
    private readonly long _since;
    private bool _active, _running;
    public RemoteRingMotion(UIElement stroke, string state, long since)
    {
        _stroke = stroke; _state = state; _since = since;
        _stroke.IsVisibleChanged += VisibleChanged;
    }
    private void VisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => Update();
    public void SetActive(bool active) { _active = active; Update(); }
    private void Update()
    {
        bool run = _active && _stroke.IsVisible && _state is "running" or "waiting_input" or "failed";
        if (run == _running) return;
        _running = run;
        _stroke.BeginAnimation(UIElement.OpacityProperty, null);
        if (!run) return;
        double elapsed = Math.Max(0, Environment.TickCount64 - _since) / 1000d;
        AnimationTimeline animation;
        if (_state == "running")
            animation = new DoubleAnimation(.38, 1, TimeSpan.FromSeconds(1.5)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromSeconds(-(elapsed % 3)), EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        else
        {
            if (_state == "failed" && elapsed >= 1.2) return;
            var frames = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(_state == "failed" ? 1.2 : 2),
                RepeatBehavior = _state == "failed" ? new RepeatBehavior(1) : RepeatBehavior.Forever,
                FillBehavior = FillBehavior.Stop, BeginTime = TimeSpan.FromSeconds(-(_state == "failed" ? elapsed : elapsed % 2)) };
            var points = _state == "failed" ? new[] { (0d, 1d), (.2, .3), (.4, 1), (.6, .3), (.8, 1), (1, .3), (1.2, 1) }
                : [(0d, .4d), (.08, 1), (.2, 1), (.28, .4), (.4, 1), (.52, 1), (.6, .4), (2, .4)];
            foreach (var (at, opacity) in points) frames.KeyFrames.Add(new LinearDoubleKeyFrame(opacity, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(at))));
            animation = frames;
        }
        Timeline.SetDesiredFrameRate(animation, 30);
        _stroke.BeginAnimation(UIElement.OpacityProperty, animation);
    }
    public void Dispose() { _stroke.IsVisibleChanged -= VisibleChanged; _stroke.BeginAnimation(UIElement.OpacityProperty, null); }
}
