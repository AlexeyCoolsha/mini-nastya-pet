using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MiniNastya.Core.Physics;

namespace MiniNastya.App;

// Capture the garment once. A change of pose must not change the dye mid-drag.
internal sealed class FabricGrip
{
    private Color dye = Top;
    private FabricPalette? palette;
    private static readonly Color Top = Color.FromRgb(37, 32, 30);
    private static readonly Color Pants = Color.FromRgb(88, 81, 79);
    private Dip root, pull;
    private double? lastHeld;

    internal void Press(Dip local, BitmapSource? pixels, PoseTransform? pose)
    {
        lastHeld = null;
        dye = local.Y < -17 ? Top : Pants;
        if (pixels is null || pose is not { } shown) return;
        var origin = shown.Frame.Anchor("CenterOfMass");
        var point = origin + new Vector(local.X, local.Y) / shown.Scale;
        var foot = shown.Frame.Anchor("FootAnchor");
        // On the v2 standing rig the waistband is 34 source pixels above the center.
        var upper = point.Y < origin.Y - (foot.Y - origin.Y) * .26;
        dye = upper ? Top : Pants;
        var patch = new Int32Rect((int)point.X - 3, (int)point.Y - 3, 7, 7);
        if (patch.X < 0 || patch.Y < 0 || patch.X + 7 > pixels.PixelWidth || patch.Y + 7 > pixels.PixelHeight)
            return;
        var data = new byte[7 * 7 * 4];
        pixels.CopyPixels(patch, data, 28, 0);
        int r = 0, g = 0, b = 0, count = 0;
        for (int i = 0; i < data.Length; i += 4)
        {
            // Exclude transparent pixels, warm hair/skin, black outlines and bright highlights.
            if (data[i + 3] < 250 || data[i + 1] is < 18 or > 120 ||
                Math.Abs(data[i + 2] - data[i]) > 25) continue;
            b += data[i];
            g += data[i + 1];
            r += data[i + 2];
            count++;
        }
        if (count < 8) return;
        // A black sleeve can extend below the waistband. Shoes stay part of the lower outfit.
        if (!upper && local.Y < 24 && Math.Abs(local.X) > 11 && g / count < 48) dye = Top;
        if (Math.Abs(g / count - dye.G) <= 30)
            dye = Color.FromRgb((byte)(r / count), (byte)(g / count), (byte)(b / count));
    }

    // Only move the visual root. Search in unrotated sprite pixels so rotation
    // cannot change the chosen overlap or feed back into the physics solver.
    private (FrameImage Image, int X, int Y, int Radius)? previous;
    private Point? inside;

    internal void DrawBehind(DrawingContext dc, FabricFold fold, PoseTransform pose,
        BitmapSource pixels, double x = 0, double y = 0)
    {
        var local = pose.Unmap(fold.Root);
        var radius = Math.Max(1, (int)Math.Round(2 * fold.Scale / pose.Scale));
        var key = (pose.Frame.Image, (int)Math.Round(local.X), (int)Math.Round(local.Y), radius);
        if (previous != key)
        {
            previous = key;
            inside = FindInterior(pixels, key.Item2, key.Item3, radius);
        }
        if (inside is { } anchor)
        {
            if (palette?.Dye != fold.Dye) palette = new FabricPalette(fold.Dye);
            (fold with { Root = pose.Map(anchor) }).Draw(dc, palette, x, y);
        }
    }

    private byte[] patchPixels = [];

    private Point? FindInterior(BitmapSource pixels, int cx, int cy, int r)
    {
        var reach = 20 * r;
        var left = Math.Max(0, cx - reach);
        var top = Math.Max(0, cy - reach);
        var width = Math.Min(pixels.PixelWidth, cx + reach + 1) - left;
        var height = Math.Min(pixels.PixelHeight, cy + reach + 1) - top;
        if (width <= 0 || height <= 0) return null;
        var bytes = width * height * 4;
        if (patchPixels.Length < bytes) patchPixels = new byte[bytes];
        var data = patchPixels;
        pixels.CopyPixels(new Int32Rect(left, top, width, height), data, width * 4, 0);
        bool Solid(int i, int j) => data[(j * width + i) * 4 + 3] >= 248;
        var u = cx - left;
        var v = cy - top;
        if (u >= r && v >= r && u + r < width && v + r < height && Solid(u, v) &&
            Solid(u - r, v) && Solid(u + r, v) && Solid(u, v - r) && Solid(u, v + r))
            return new Point(cx + .5, cy + .5);
        Point? best = null;
        var cost = double.PositiveInfinity;
        for (var j = 0; j < height; j++)
        for (var i = 0; i < width; i++)
        {
            if (!Solid(i, j)) continue;
            var dx = left + i - cx;
            var dy = top + j - cy;
            var distance = (double)dx * dx + (double)dy * dy;
            if (distance >= cost) continue;
            if (i < r || j < r || i + r >= width || j + r >= height ||
                !Solid(i - r, j) || !Solid(i + r, j) || !Solid(i, j - r) || !Solid(i, j + r))
                distance += 36.0 * r * r;
            if (distance >= cost) continue;
            cost = distance;
            best = new Point(left + i + .5, top + j + .5);
        }
        return best;
    }

    internal FabricFold? Sample(PhysicsPose pose, double time, Point center, double scale)
    {
        if (pose.Grab is { } cursor)
        {
            root = (pose.Collar - pose.Center).Rotate(-pose.Angle);
            pull = (cursor - pose.Collar).Rotate(-pose.Angle);
            // An unreachable hand (past a wall or a desktop warp) must not grow
            // an unbounded strip of fabric. Preserve the real pointer in the pose.
            if (pose.FabricLimit > 0 && pull.Length > pose.FabricLimit)
                pull *= pose.FabricLimit / pull.Length;
            lastHeld = time;
        }
        if (lastHeld is not { } held || time < held || time - held >= .105)
        {
            lastHeld = null;
            return null;
        }
        // Recoil in body coordinates, including when released during a spin.
        var remaining = 1 - (time - held) / .105;
        var a = root.Rotate(pose.Angle) * scale;
        var d = pull.Rotate(pose.Angle) * (scale * remaining * remaining);
        var start = center + new Vector(a.X, a.Y);
        return new(start, start + new Vector(d.X, d.Y), scale, dye);
    }
}

// WPF can share immutable brushes and pens across all frames of a grip.
internal sealed class FabricPalette
{
    internal Color Dye { get; }
    internal Brush Cloth { get; }
    internal Pen Edge { get; }
    internal Brush[] Pleats { get; }
    internal Pen Shadow { get; }
    internal Pen Highlight { get; }

    internal FabricPalette(Color dye)
    {
        Dye = dye;
        Color Tone(double f) => Color.FromRgb((byte)(dye.R * f), (byte)(dye.G * f), (byte)(dye.B * f));
        Cloth = new LinearGradientBrush
        {
            StartPoint = new(0, .5), EndPoint = new(1, .5),
            GradientStops = new()
            {
                new(Tone(.54), 0), new(Tone(1.12), .24), new(Tone(.83), .41),
                new(Tone(1.18), .55), new(Tone(.77), .72), new(Tone(.48), 1)
            }
        };
        Edge = new Pen(new SolidColorBrush(Tone(.32)), .85);
        Pleats = [new SolidColorBrush(Tone(.58)), new SolidColorBrush(Tone(1.39)),
            new SolidColorBrush(Tone(.54)), new SolidColorBrush(Tone(1.21)), new SolidColorBrush(Tone(.49))];
        Shadow = new Pen(new SolidColorBrush(Color.FromArgb(95, 10, 7, 8)), .65);
        Highlight = new Pen(new SolidColorBrush(Tone(1.34)), .54);
        Cloth.Freeze();
        Edge.Freeze();
        foreach (var brush in Pleats) brush.Freeze();
        Shadow.Freeze();
        Highlight.Freeze();
    }
}

internal readonly record struct FabricFold(Point Root, Point Tip, double Scale, Color Dye)
{
    internal Rect Bounds
    {
        get
        {
            var bounds = new Rect(Root, Tip);
            bounds.Inflate(14 * Scale, 14 * Scale);
            return bounds;
        }
    }

    // Work in DIP along the pull axis. Only the free middle bows under gravity.
    internal void Draw(DrawingContext dc, FabricPalette palette, double x = 0, double y = 0)
    {
        var axis = Tip - Root;
        var length = axis.Length / Scale;
        if (length < .5) return;
        axis.Normalize();
        var tension = length / (length + 45);
        var w = (10 - 3 * tension) * Math.Min(1, length / 12);
        var tip = Math.Min(w * .45, 3.25 - 1.46 * tension);
        var sag = -axis.X * Math.Min(11, length * .18) * (1 - tension);
        dc.PushTransform(new MatrixTransform(axis.Y * Scale, -axis.X * Scale,
            axis.X * Scale, axis.Y * Scale, Root.X - x, Root.Y - y));
        var shell = new StreamGeometry();
        using (var path = shell.Open())
        {
            path.BeginFigure(new(-w * .83, 0), true, true);
            var pinch = length - tip * 1.65;
            path.BezierTo(new(-w * .62, length * .09), new(sag - tip * 1.48, length * .32),
                new(-tip * .82, pinch), true, true);
            path.BezierTo(new(-tip * 1.18, length - tip * .62), new(-tip * .93, length + tip * .11),
                new(-tip * .13, length), true, true);
            path.BezierTo(new(tip * .74, length - tip * .15), new(tip * 1.18, length - tip * .42),
                new(tip * .77, pinch), true, true);
            path.BezierTo(new(sag + tip * 1.56, length * .48), new(w * .34, length * .12),
                new(w * .83, 0), true, true);
            path.BezierTo(new(w, -w), new(-w, -w), new(-w * .83, 0), true, true);
        }
        dc.DrawGeometry(palette.Cloth, palette.Edge, shell);
        // Uneven folds converge at the pinch. The ridges taper rather than scaling like a texture.
        void Pleat(double side, double width, double end, Brush brush)
        {
            var crease = new StreamGeometry();
            using (var path = crease.Open())
            {
                path.BeginFigure(new(w * side, -w * .45), true, true);
                path.BezierTo(new(w * side * .37, length * .14), new(sag * .57 + side * tip, length * .42),
                    new(side * tip * .65 + sag * .27, length * end), true, true);
                path.BezierTo(new(sag * .56 + side * tip + width * .12, length * .42),
                    new(w * side * .37 + width, length * .13), new(w * side + width, -w * .45), true, true);
            }
            dc.DrawGeometry(brush, null, crease);
        }
        dc.PushClip(shell);
        Pleat(-.68, w * .28, .82, palette.Pleats[0]);
        Pleat(-.36, w * .21, .94, palette.Pleats[1]);
        Pleat(.06, w * .3, .87, palette.Pleats[2]);
        Pleat(.4, w * .14, .68, palette.Pleats[3]);
        // A short diagonal tuck where the fingers compress the cloth.
        var tuck = new StreamGeometry();
        using (var path = tuck.Open())
        {
            path.BeginFigure(new(-tip, length - 2.8 * tip), true, true);
            path.QuadraticBezierTo(new(0, length - 1.67 * tip), new(.82 * tip, length - 1.63 * tip), true, true);
            path.QuadraticBezierTo(new(-tip, length - 1.45 * tip), new(-tip, length - 2.8 * tip), true, true);
        }
        dc.DrawGeometry(palette.Pleats[4], null, tuck);
        dc.DrawLine(palette.Shadow, new(-tip, length - 1.85 * tip), new(.54 * tip, length - 1.36 * tip));
        dc.DrawLine(palette.Highlight,
            new(-.46 * tip, length - 1.45 * tip), new(.58 * tip, length - 1.13 * tip));
        dc.Pop();
        dc.Pop();
    }
}
