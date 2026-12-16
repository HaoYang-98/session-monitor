using System.Windows;
using System.Windows.Controls;

namespace BrimDeck;

// Status counts have their own content widths; server-column breakpoints must
// not force them onto extra rows. Distribute spare space only after fitting.
internal sealed class RemoteDashboardStatusPanel : Panel
{
    private UIElement[] _items = [];
    private readonly record struct Row(int Start, int Count, double Width, double Height);

    protected override Size MeasureOverride(Size availableSize)
    {
        _items = InternalChildren.Cast<UIElement>().Where(c => c.Visibility != Visibility.Collapsed).ToArray();
        foreach (var child in _items) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var rows = Rows(availableSize.Width);
        return rows.Count == 0 ? new Size() : new Size(Math.Min(availableSize.Width, rows.Max(r => r.Width)), rows.Sum(r => r.Height));
    }

    private List<Row> Rows(double width)
    {
        var rows = new List<Row>();
        int start = 0;
        double used = 0, height = 0;
        for (int i = 0; i < _items.Length; i++)
        {
            var size = _items[i].DesiredSize;
            if (i > start && used + size.Width > width)
            {
                rows.Add(new(start, i - start, used, height));
                start = i; used = height = 0;
            }
            used += size.Width; height = Math.Max(height, size.Height);
        }
        if (_items.Length > start) rows.Add(new(start, _items.Length - start, used, height));
        return rows;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        foreach (var row in Rows(finalSize.Width))
        {
            double x = 0, spare = Math.Max(0, finalSize.Width - row.Width) / row.Count;
            for (int i = row.Start; i < row.Start + row.Count; i++)
            {
                var child = _items[i];
                double width = child.DesiredSize.Width + spare;
                child.Arrange(new Rect(x, y, width, row.Height)); x += width;
            }
            y += row.Height;
        }
        return finalSize;
    }
}
