using System.Windows;
using System.Windows.Controls;
using BrimDeck.Core;

namespace BrimDeck;

// Bounded, centred columns with independent vertical stacks. Pick a column on
// first measure, then retain it so folding and polling cannot shuffle servers.
internal sealed class RemoteDashboardPanel : Panel
{
    private readonly int _columns;
    private readonly double _cardWidth;
    private int[] _tracks = [];

    internal RemoteDashboardPanel(int columns, double cardWidth)
    {
        _columns = Math.Clamp(columns, 1, 4);
        _cardWidth = double.IsFinite(cardWidth)
            ? Math.Clamp(cardWidth, RemoteDashboardLayout.MinimumCardWidth, RemoteDashboardLayout.MaximumCardWidth)
            : RemoteDashboardLayout.MaximumCardWidth;
        HorizontalAlignment = HorizontalAlignment.Center; VerticalAlignment = VerticalAlignment.Top;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        bool assign = _tracks.Length != InternalChildren.Count;
        if (assign) _tracks = new int[InternalChildren.Count];
        var heights = new double[_columns];
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            child.Measure(new Size(_cardWidth, double.PositiveInfinity));
            if (assign) _tracks[i] = Array.IndexOf(heights, heights.Min());
            heights[_tracks[i]] += child.DesiredSize.Height;
        }
        int usedColumns = Math.Min(_columns, InternalChildren.Count);
        return new Size(usedColumns * _cardWidth + Math.Max(0, usedColumns - 1) * RemoteDashboardLayout.Gap, heights.Max());
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var heights = new double[_columns];
        int usedColumns = Math.Min(_columns, InternalChildren.Count);
        double width = usedColumns * _cardWidth + Math.Max(0, usedColumns - 1) * RemoteDashboardLayout.Gap;
        double left = Math.Max(0, (finalSize.Width - width) / 2);
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int column = _tracks[i];
            var child = InternalChildren[i];
            child.Arrange(new Rect(left + column * (_cardWidth + RemoteDashboardLayout.Gap), heights[column], _cardWidth, child.DesiredSize.Height));
            heights[column] += child.DesiredSize.Height;
        }
        return finalSize;
    }
}
