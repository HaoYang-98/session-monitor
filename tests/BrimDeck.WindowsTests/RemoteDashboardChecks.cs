using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using BrimDeck;
using BrimDeck.Core;

internal static class RemoteDashboardChecks
{
    internal static void Run(Action<string, bool> check)
    {
        // Exercise the production WPF panel: arithmetic alone did not catch star
        // columns stretching the user's two cards across the previous viewport.
        foreach (double width in new[] { 440d, 700, 880, 1000, 1120, 1200 })
        foreach (int count in new[] { 1, 2, 3, 5 })
        {
            int columns = Math.Min(count, RemoteDashboardLayout.Columns(width));
            double cardWidth = RemoteDashboardLayout.CardWidth(width, columns);
            var panel = new RemoteDashboardPanel(columns, cardWidth);
            var cards = Enumerable.Range(0, count).Select(i => new Border
            {
                Padding = new Thickness(10), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 10),
                Child = new Border { Padding = new Thickness(6), Child = new TextBlock
                    { Text = new string('W', 160), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 15 } }
            }).ToArray();
            foreach (var card in cards) panel.Children.Add(card);
            var host = new Grid { Width = width, Height = 660 }; host.Children.Add(panel);
            host.Measure(new Size(width, 660)); host.Arrange(new Rect(0, 0, width, 660)); host.UpdateLayout();
            check($"remote native layout: {count} cards stay compact in a {width:0} DIP viewport",
                cards.All(c => Math.Abs(c.ActualWidth - cardWidth) < .1 && c.ActualWidth <= 230
                    && c.Child.RenderSize.Width <= 208.1));
            check($"remote native layout: the {count}-server column group is centred at {width:0}",
                CentredTracks(cards, host));
            cards[0].Child.Visibility = Visibility.Collapsed;
            cards[0].VerticalAlignment = VerticalAlignment.Top;
            host.UpdateLayout();
            check($"remote native layout: folding does not widen a server at {width:0}/{count}",
                cards.All(c => Math.Abs(c.ActualWidth - cardWidth) < .1) && CentredTracks(cards, host));
        }
        CheckScrolling(check);
        CheckIndependentStacks(check);
        CheckStatusRows(check);
        var bounded = new RemoteDashboardPanel(1, 1120);
        var child = new Border { Height = 40 }; bounded.Children.Add(child);
        bounded.Measure(new Size(1120, 660)); bounded.Arrange(new Rect(0, 0, 1120, 660)); bounded.UpdateLayout();
        check("remote native layout: an oversized requested track cannot stretch a single card", child.ActualWidth == 230);
    }

    private static bool CentredTracks(Border[] cards, FrameworkElement host)
    {
        double left = cards.Min(c => c.TranslatePoint(new Point(), host).X);
        double right = cards.Max(c => c.TranslatePoint(new Point(), host).X + c.ActualWidth);
        return Math.Abs((left + right) / 2 - host.ActualWidth / 2) < .75 &&
            cards.All(c => Math.Abs((c.TranslatePoint(new Point(), host).X - left) % (c.ActualWidth + RemoteDashboardLayout.Gap)) < .75);
    }

    private static void CheckStatusRows(Action<string, bool> check)
    {
        var panel = new RemoteDashboardStatusPanel { VerticalAlignment = VerticalAlignment.Top };
        var badges = new[] { 55d, 90, 65, 70, 60, 78 }.Select(width => new Border
            { Width = width, Height = 20, HorizontalAlignment = HorizontalAlignment.Center }).ToArray();
        foreach (var badge in badges) panel.Children.Add(badge);
        badges[^1].Visibility = Visibility.Collapsed;
        var host = new Border { Width = 470, Height = 120, Child = panel };
        void Layout()
        {
            host.Measure(new Size(host.Width, host.Height)); host.Arrange(new Rect(0, 0, host.Width, host.Height)); host.UpdateLayout();
        }
        bool OneRow() => badges.Where(b => b.Visibility == Visibility.Visible)
            .All(b => Math.Abs(b.TranslatePoint(new Point(), panel).Y) < .1) && Math.Abs(panel.ActualHeight - 20) < .1;
        bool Fits()
        {
            var rects = badges.Where(b => b.Visibility == Visibility.Visible).Select(b =>
                new Rect(b.TranslatePoint(new Point(), panel), b.RenderSize)).ToArray();
            return rects.All(r => r.Left >= -.1 && r.Right <= panel.ActualWidth + .1) &&
                rects.SelectMany((r, i) => rects.Skip(i + 1).Select(other => r.Right <= other.Left + .1 ||
                    other.Right <= r.Left + .1 || r.Bottom <= other.Top + .1 || other.Bottom <= r.Top + .1)).All(ok => ok);
        }
        Layout();
        check("remote summary: five status badges stay on one row above two server columns", OneRow() && Fits());
        host.Width = 355; Layout();
        check("remote summary: unequal label widths use one row whenever their total fits", OneRow() && Fits());
        badges[^1].Visibility = Visibility.Visible; host.Width = 470; Layout();
        check("remote summary: showing Other also fits one row when there is space", OneRow() && Fits());
        host.Width = 355; Layout();
        check("remote summary: a truly narrow bar wraps without clipping or overlap", !OneRow() && Fits());
        badges[^1].Visibility = Visibility.Collapsed; Layout();
        check("remote summary: hiding Other immediately restores a single row", OneRow() && Fits());
        badges[1].Width = 175; Layout();
        check("remote summary: a growing count is measured before deciding to wrap", !OneRow() && Fits());
        host.Width = 470; Layout();
        check("remote summary: widening the bar restores the row without a server breakpoint", OneRow() && Fits());
    }

    private static void CheckIndependentStacks(Action<string, bool> check)
    {
        // The approved preview: 6/4/3/2/1 selected sessions. A row-based layout
        // wastes the tall first server's height beneath its shorter neighbours.
        var panel = new RemoteDashboardPanel(3, 230);
        var cards = new[] { 6, 4, 3, 2, 1 }.Select(n => new Border
            { Height = 48 + 44 * n, Margin = new Thickness(0, 0, 0, RemoteDashboardLayout.Gap) }).ToArray();
        foreach (var card in cards) panel.Children.Add(card);
        var scroll = new RemoteDashboardScrollViewer { Content = panel };
        var host = new Border { Width = 850, Height = 440, Child = scroll };
        void Layout()
        {
            host.Measure(new Size(850, 440)); host.Arrange(new Rect(0, 0, 850, 440)); host.UpdateLayout();
        }
        Layout();
        var before = cards.Select(c => c.TranslatePoint(new Point(), host)).ToArray();
        check("remote native layout: all sixteen preview sessions fit without scrolling",
            scroll.ComputedVerticalScrollBarVisibility == Visibility.Collapsed && cards.All(c => c.TranslatePoint(new Point(0, c.ActualHeight), host).Y <= host.ActualHeight));
        check("remote native layout: short servers stack without a row-height gap",
            Math.Abs(before[3].X - before[2].X) < .1 && Math.Abs(before[3].Y - before[2].Y - cards[2].ActualHeight - RemoteDashboardLayout.Gap) < .1 &&
            Math.Abs(before[4].X - before[1].X) < .1 && Math.Abs(before[4].Y - before[1].Y - cards[1].ActualHeight - RemoteDashboardLayout.Gap) < .1);
        cards[1].Height = 48; Layout();
        var after = cards.Select(c => c.TranslatePoint(new Point(), host)).ToArray();
        check("remote native layout: folding retains column assignments and other columns do not move",
            after.Zip(before, (a, b) => Math.Abs(a.X - b.X) < .1).All(ok => ok) &&
            new[] { 0, 2, 3 }.All(i => Math.Abs(after[i].Y - before[i].Y) < .1) &&
            Math.Abs(after[4].Y - before[4].Y + 4 * 44) < .1);
        cards[1].Height = 48 + 44 * 4; Layout();
        check("remote native layout: expanding restores the same server positions without overlaps",
            cards.Select(c => c.TranslatePoint(new Point(), host)).Zip(before, (a, b) => Math.Abs(a.X - b.X) < .1 && Math.Abs(a.Y - b.Y) < .1).All(ok => ok));
    }

    private static void CheckScrolling(Action<string, bool> check)
    {
        foreach (double width in new[] { 520d, 760, 1000 })
        foreach (double height in new[] { 200d, 1000 })
        {
            int columns = RemoteDashboardLayout.Columns(width);
            var panel = new RemoteDashboardPanel(columns, RemoteDashboardLayout.CardWidth(width, columns));
            var cards = Enumerable.Range(0, 9).Select(_ => new Border { Height = 84, Margin = new Thickness(0, 0, 0, 10) }).ToArray();
            foreach (var card in cards) panel.Children.Add(card);
            var scroll = new RemoteDashboardScrollViewer { Content = panel };
            var summary = new Border { Height = 32, HorizontalAlignment = HorizontalAlignment.Center };
            summary.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(FrameworkElement.ActualWidth)) { Source = panel });
            var grid = new Grid();
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new());
            grid.Children.Add(summary); Grid.SetRow(scroll, 1); grid.Children.Add(scroll);
            var host = new Border { Width = width, Height = height, Padding = new Thickness(RemoteDashboardLayout.Padding), Child = grid };
            void Layout()
            {
                host.Measure(new Size(width, height)); host.Arrange(new Rect(0, 0, width, height)); host.UpdateLayout();
            }
            Layout();
            // The fixture has no dispatcher window; settle its ActualWidth binding.
            summary.GetBindingExpression(FrameworkElement.WidthProperty)!.UpdateTarget(); Layout();
            check($"remote native layout: the scrollbar is {(height < 300 ? "visible" : "hidden")} at {width:0}x{height:0}",
                scroll.ComputedVerticalScrollBarVisibility == (height < 300 ? Visibility.Visible : Visibility.Collapsed));
            check($"remote native layout: card columns stay centred with scrolling at {width:0}x{height:0}", CentredTracks(cards, host));
            double groupLeft = panel.TranslatePoint(new Point(), host).X, summaryLeft = summary.TranslatePoint(new Point(), host).X;
            check($"remote native layout: summary and card area share both edges at {width:0}x{height:0}",
                Math.Abs(groupLeft - summaryLeft) < .75 && Math.Abs(panel.ActualWidth - summary.ActualWidth) < .75);
        }
    }
}
