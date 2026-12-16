using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Modified by the SessionMonitor contributors.
// Use the approved SessionMonitor artwork for every size of the app and installer icon.
// Usage: dotnet run --project scripts/icon -c Release -- <output.ico> <preview.png>
internal static class Program
{
    // One frame for every size Windows asks for at the common display scales (100 %–300 %), so no size is resampled from another:
    // task bar 24·scale (24, 30, 36, 42, 48, 54, 60, 72), notification area 16·scale (16, 20, 24, 28, 32, 36, 40, 48),
    // Explorer and desktop 32·scale (32, 40, 48, 56, 64, 72, 80, 96), plus 128 and 256 for large views.
    private static readonly int[] Sizes = [16, 20, 24, 28, 30, 32, 36, 40, 42, 48, 54, 56, 60, 64, 72, 80, 96, 128, 256];

    [STAThread]
    private static void Main(string[] args)
    {
        string icoPath = args.Length > 0 ? args[0] : "BrimDeck.ico";
        string previewPath = args.Length > 1 ? args[1] : "icon-preview.png";
        var master = new Uri(Path.Combine(AppContext.BaseDirectory, "SessionMonitor.png"));
        var frames = Sizes.Select(size => (Size: size, Png: Encode(Render(master, size)))).ToList();
        WriteIco(icoPath, frames);
        File.WriteAllBytes(previewPath, Encode(Preview(frames.Select(f => Decode(f.Png)).ToList())));
        Console.WriteLine($"icon: {icoPath} ({new FileInfo(icoPath).Length} bytes); preview: {previewPath}");
    }

    private static BitmapSource Render(Uri master, int size)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = master;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = size;
        bitmap.EndInit();
        if (bitmap.PixelHeight != size)
            throw new InvalidDataException("The SessionMonitor icon must be square.");
        bitmap.Freeze();
        return bitmap;
    }

    // Three bands: a dark task bar, a light task bar, and the tray overflow panel at 150 % (24 px).
    private static RenderTargetBitmap Preview(IReadOnlyList<BitmapSource> frames)
    {
        const int band = 300, panelHeight = 120;
        int width = 48 + frames.Sum(f => f.PixelWidth + 22);
        int height = band * 2 + panelHeight;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x22, 0x28)), null, new Rect(0, 0, width, band));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xEE, 0xF0, 0xF3)), null, new Rect(0, band, width, band));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x46, 0x56, 0x6C)), null, new Rect(0, band * 2, width, panelHeight));
            double x = 24;
            foreach (var frame in frames)
            {
                foreach (int row in new[] { 0, 1 })
                {
                    double y = row * band + (band - frame.PixelHeight) / 2;
                    dc.DrawImage(frame, new Rect(Math.Round(x), Math.Round(y), frame.PixelWidth, frame.PixelHeight));
                }
                x += frame.PixelWidth + 22;
            }
            var tray = frames.First(f => f.PixelWidth == 24);
            for (int i = 0; i < 5; i++)
                dc.DrawImage(tray, new Rect(24 + i * 40 + 8, band * 2 + 48, 24, 24));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return bitmap;
    }

    private static byte[] Encode(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static BitmapSource Decode(byte[] png)
    {
        var decoder = new PngBitmapDecoder(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return decoder.Frames[0];
    }

    private static void WriteIco(string path, IReadOnlyList<(int Size, byte[] Png)> frames)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)frames.Count);
        int offset = 6 + 16 * frames.Count;
        foreach (var (size, png) in frames)
        {
            writer.Write((byte)(size >= 256 ? 0 : size)); writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0); writer.Write((byte)0);
            writer.Write((ushort)1); writer.Write((ushort)32);
            writer.Write(png.Length); writer.Write(offset);
            offset += png.Length;
        }
        foreach (var (_, png) in frames) writer.Write(png);
    }
}
