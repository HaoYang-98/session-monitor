// Modified by the SessionMonitor contributors.
using System.Windows;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// The collapsed battery display. The remote island shares a ring between a mouse and keyboard, with one arc per device.
// Single devices use a whole ring. The strip can repaint when the number of rings stays the same.
internal sealed class DeviceStrip : FrameworkElement
{
    private StripDevices _devices;
    private readonly double _scale, _font, _diameter, _stroke, _gap;
    public DeviceStrip(StripDevices devices, double scale)
    {
        _devices = devices;
        _scale = CompactMusicLayout.SafeScale(scale);
        _font = Math.Max(1, CompactMusicLayout.Half(11.5 * _scale));
        (_diameter, _stroke) = devices.RemoteIsland ? RemoteRingVisuals.CompactDimensions(_scale)
            : (Math.Max(4, CompactMusicLayout.Whole(20 * _scale)), Math.Max(1, 1.75 * _scale));
        _gap = devices.RemoteIsland ? CompactMusicLayout.Gap(_scale) : Math.Round((devices.Figures ? 8 : 6) * _scale);
        Height = devices.RemoteIsland ? _diameter : Math.Max(1, CompactMusicLayout.Whole(24 * _scale));
        IsHitTestVisible = false;
    }
    // Each device keeps the room of the widest figure ("100%"), so the part never moves with the readings.
    private double Slot => _diameter + (_devices.Figures ? Math.Round(4 * _scale) + Math.Ceiling(MonitorDraw.Text("100%", _font, UI.Primary, 1).WidthIncludingTrailingWhitespace) : 0);
    public double MinimumWidth => _devices.Rings.Count == 0 ? 0 : Slot;
    public double PreferredWidth => _devices.Rings.Count == 0 ? 0 : _devices.Rings.Count * Slot + (_devices.Rings.Count - 1) * _gap;

    public bool Holds(StripDevices devices) => devices.Rings.Count == _devices.Rings.Count &&
        devices.Figures == _devices.Figures && devices.RemoteIsland == _devices.RemoteIsland;
    public void SetDevices(StripDevices devices)
    {
        if (_devices.Same(devices)) return;
        _devices = devices;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        double ppd = MonitorDraw.PixelsPerDip(this), center = Height / 2, icon = Math.Round(11 * _scale);
        double x = Math.Max(0, Math.Round((ActualWidth - PreferredWidth) / 2));
        foreach (var (deviceIndex, keyboardIndex) in _devices.Rings)
        {
            var middle = new Point(x + _diameter / 2, center);
            var device = _devices.Devices[deviceIndex];
            if (keyboardIndex is { } keyboard)
                DrawPair(drawing, middle, device, _devices.Devices[keyboard]);
            else
            {
                DrawSingle(drawing, middle, device, icon);
                if (_devices.Figures)
                {
                    var figure = MonitorDraw.Text(Devices.Figure(device.Percent), _font, device.Percent is null ? UI.Tertiary : device.Figure, ppd);
                    MonitorDraw.Baseline(drawing, figure, x + _diameter + Math.Round(4 * _scale), Math.Round(center + _font * .36));
                }
            }
            x += Slot + _gap;
        }
    }

    private void DrawSingle(DrawingContext drawing, Point center, StripDevice device, double icon)
    {
        DevicesView.Ring(drawing, center, _diameter, _stroke, device.Percent is { } p ? Devices.Clamp(p) / 100.0 : null, device.Ring);
        if (device.Percent is null) drawing.PushOpacity(.5);
        DeviceGlyphs.Draw(drawing, device.Kind, new Rect(center.X - icon / 2, center.Y - icon / 2, icon, icon), UI.Primary);
        if (device.Percent is null) drawing.Pop();
        if (device.Charging)
        {
            double radius = (_diameter - (_devices.RemoteIsland ? 2 : 1) * _stroke) / 2;
            double badgeSize = Math.Round((_devices.RemoteIsland ? 7 : 9) * _scale);
            DevicesView.Badge(drawing, center, radius, badgeSize, device.Ring);
        }
    }

    private void DrawPair(DrawingContext drawing, Point center, StripDevice mouse, StripDevice keyboard)
    {
        double radius = (_diameter - _stroke) / 2;
        // Allow room for the rounded ends, so the two tracks have visible gaps at 3 and 9 o'clock.
        double inset = Math.Asin(Math.Min(1, (_stroke / 2 + .65 * _scale) / radius)) / Math.Tau;
        double length = .5 - 2 * inset;
        double icon = _diameter * .34;
        string track = PanelTheme.Hex("ringTrack");

        DrawHalf(mouse, SweepDirection.Clockwise, center.Y - icon * .51);
        DrawHalf(keyboard, SweepDirection.Counterclockwise, center.Y + icon * .51);

        void DrawHalf(StripDevice device, SweepDirection sweep, double y)
        {
            // Both tracks start on the left and fill toward the right.
            double start = .75 + (sweep == SweepDirection.Clockwise ? inset : -inset);
            DevicesView.Arc(drawing, center, radius, _stroke, start, length, track, sweep);
            if (device.Percent is > 0 and var percent)
                DevicesView.Arc(drawing, center, radius, _stroke, start, length * Devices.Clamp(percent) / 100, device.Ring, sweep);
            DeviceGlyphs.Draw(drawing, device.Kind, new Rect(center.X - icon / 2, y - icon / 2, icon, icon), UI.Primary);
            if (device.Charging)
            {
                double bolt = icon * .46;
                DeviceGlyphs.Bolt(drawing, new Rect(center.X + icon * .46, y - bolt / 2, bolt, bolt), device.Ring);
            }
        }
    }

    // For screen readers: each device, its charge and its state.
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new SpokenPeer(this, () => string.Join(Loc.T("；", "; "),
        _devices.Devices.Select(device => device.Name + " " + Devices.Figure(device.Percent) + (device.Charging ? Loc.T("，充电中", ", charging")
            : device.Level == MemoryLevel.Critical ? Loc.T("，低电量", ", low") : device.Level == MemoryLevel.Elevated ? Loc.T("，电量偏低", ", getting low") : ""))));
}

// A device as the collapsed row shows it: its name (spoken only), its kind for the icon, its lowest charge, whether it charges (only
// with a charge), its level, and its ring's and figure's colors (DeviceInks).
internal readonly record struct StripDevice(string Name, DeviceKind Kind, int? Percent, bool Charging, MemoryLevel Level, string Ring, string Figure)
{
    public static StripDevice Of(DeviceBattery device, DeviceInks inks, string? chargingColor)
        => new(device.Name, device.Kind, device.Lowest, device.Charging && device.Lowest is not null, inks.Level(device),
            inks.Ring(device, chargingColor), inks.Figure(device));
}
// The devices the collapsed row shows, and whether each shows its figure after its ring.
internal sealed record StripDevices(IReadOnlyList<StripDevice> Devices, bool Figures, bool RemoteIsland = false)
{
    public static readonly StripDevices None = new([], true);
    public IReadOnlyList<(int Device, int? Keyboard)> Rings { get; } =
        DeviceLists.BatteryRings(Devices.Select(device => device.Kind).ToArray(), RemoteIsland);

    public static StripDevices For(IReadOnlyList<DeviceBattery> all, DeckSettings settings, DeviceInks inks)
    {
        string? chargingColor = settings.RemoteCompactOnly ? RemoteCompactRings.Green : null;
        var devices = DeviceLists.Collapsed(all, settings.DeviceChoices, settings.RemoteCompactOnly);
        return new([.. devices.Select(device => StripDevice.Of(device, inks, chargingColor))], settings.ShowsDeviceFigures, settings.RemoteCompactOnly);
    }

    public bool Same(StripDevices other) => Figures == other.Figures && RemoteIsland == other.RemoteIsland && Devices.SequenceEqual(other.Devices);
}
