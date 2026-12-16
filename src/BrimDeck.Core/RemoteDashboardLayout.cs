namespace BrimDeck.Core;

public static class RemoteDashboardLayout
{
    public const double Padding = 14, Gap = 10, ScrollbarRoom = 18, MinimumCardWidth = 218, MaximumCardWidth = 230;
    public const double DefaultWidth = 850, DefaultHeight = 540;
    public static int Columns(double pageWidth) => !double.IsFinite(pageWidth) ? 1 :
        Math.Clamp((int)Math.Floor((Math.Clamp(pageWidth, 0, DeckPages.MaxWidth) - 2 * Padding - ScrollbarRoom + Gap) / (MinimumCardWidth + Gap)), 1, 4);

    // Fewer servers must never divide the whole viewport into oversized cards.
    public static double CardWidth(double pageWidth, int columns)
    {
        pageWidth = double.IsFinite(pageWidth) ? Math.Clamp(pageWidth, 0, DeckPages.MaxWidth) : DeckPages.MinWidth;
        columns = Math.Clamp(columns, 1, 4);
        return Math.Clamp(Math.Floor((pageWidth - 2 * Padding - ScrollbarRoom - (columns - 1) * Gap) / columns), MinimumCardWidth, MaximumCardWidth);
    }
}
