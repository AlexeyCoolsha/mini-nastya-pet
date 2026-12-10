using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiniNastya.App;

internal static class TestCharacter
{
    internal const int Width = 128;
    internal const int Height = 156;

    internal static BitmapSource Render(uint dpi, bool smiling)
    {
        var scale = dpi / 96.0;
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(Width * scale), (int)Math.Ceiling(Height * scale), dpi, dpi, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var outline = new Pen(Brush("#A0593944"), 2);

            void Shape(string path, string color, Pen? border = null) =>
                context.DrawGeometry(Brush(color), border, Geometry.Parse(path));

            void Oval(double x, double y, double radiusX, double radiusY, string color, Pen? border = null) =>
                context.DrawEllipse(Brush(color), border, new Point(x, y), radiusX, radiusY);

            Shape("M 37,30 C 32,10 52,4 67,7 C 101,7 102,31 99,50 L 100,68 " +
                "Q 97,83 78,76 L 48,83 Q 29,80 32,65 Z", "#704753", outline);
            Shape("M 49,103 Q 64,99 81,106 L 87,137 Q 87,144 76,145 L 68,122 " +
                "L 63,143 Q 57,149 46,143 Z", "#817B8A", outline);
            Shape("M 46,141 L 61,141 Q 67,149 59,151 L 43,151 Q 37,150 42,145 Z", "#423342", outline);
            Shape("M 76,141 L 87,140 Q 97,146 93,151 L 77,151 Q 72,149 76,141 Z", "#423342", outline);

            // The bent arm and torso frame an alpha-zero opening for cross-process hit testing.
            Shape("M 77,73 Q 91,71 99,80 L 109,91 Q 115,99 107,106 L 88,117 " +
                "Q 82,120 79,114 Q 77,111 82,108 L 99,98 Q 102,96 98,93 L 87,85 Z",
                "#F4BB9E", outline);
            Shape("M 49,72 Q 57,66 68,70 Q 81,67 90,78 L 85,91 L 81,88 L 84,111 " +
                "Q 66,120 47,112 L 50,87 L 42,92 L 36,84 Z", "#332D3D", outline);
            Shape("M 37,86 L 44,91 L 36,110 Q 34,115 29,112 Q 25,110 28,105 Z", "#F4BB9E", outline);

            Oval(66, 45, 28, 27, "#F6C3A6", outline);
            Shape("M 38,50 Q 29,25 45,15 Q 64,3 83,15 Q 101,23 96,48 Q 86,42 77,22 " +
                "Q 62,39 38,40 Z", "#754957", outline);
            Shape("M 39,31 Q 53,12 69,15 Q 56,19 43,35 Z", "#A66A6E");
            Oval(55, 47, 2.8, 4, "#463747");
            Oval(76, 47, 2.8, 4, "#463747");
            Oval(48, 54, 4.5, 2.2, "#82DA7E83");
            Oval(83, 54, 4.5, 2.2, "#82DA7E83");
            if (smiling)
                Shape("M 59,56 Q 66,59 73,56 Q 70,69 64,65 Q 60,63 59,56 Z", "#923F58");
            else
                context.DrawGeometry(null, new Pen(Brush("#923F58"), 1.6), Geometry.Parse("M 61,57 Q 66,62 71,57"));
        }

        bitmap.Render(drawing);
        bitmap.Freeze();
        return bitmap;
    }

    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
}
