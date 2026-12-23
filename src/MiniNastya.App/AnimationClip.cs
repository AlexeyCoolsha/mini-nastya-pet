using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiniNastya.App;

internal enum InterruptPolicy { Restart, Resume, Block }
internal enum ExitPoint { Immediate, Marker, End }
internal enum FrameEventType { FootContact, InterruptPoint, PropAttach }

internal sealed record FrameEvent(FrameEventType Type, string? Name);
internal sealed record ClipTransition(string TargetClipId, ExitPoint Exit, string? Marker, int EntryFrame, string Anchor);
internal sealed record FrameImage(string Path, Int32Rect Region, string PixelHash);

internal sealed record AnimationFrame(
    FrameImage Image,
    double DurationMs,
    IReadOnlyDictionary<string, Point> Anchors,
    IReadOnlyDictionary<string, Point[]> Hitbox,
    Point RenderOffset,
    FrameEvent[] Events,
    double? PreviewAngleDegrees = null)
{
    // Keep the body's horizontal registration while the feet alternate or leave the ground.
    internal Point Ground => new(Anchors["BodyAnchor"].X, Anchors["FootAnchor"].Y);
    internal Point Anchor(string name) => name == "Ground" ? Ground : Anchors[name];
}

internal sealed record AnimationClip(
    string Id,
    bool Loop,
    int Priority,
    InterruptPolicy InterruptPolicy,
    bool AllowMirror,
    string? NextClipId,
    ClipTransition[] Transitions,
    AnimationFrame[] Frames)
{
    internal double DurationMs { get; } = Frames.Sum(frame => frame.DurationMs);
    internal int UniqueFrames { get; } = Frames.Select(frame => frame.Image.PixelHash).Distinct().Count();
    internal bool HasEvents { get; } = Frames.Any(frame => frame.Events.Length != 0);
}

internal readonly record struct PoseTransform(AnimationFrame Frame, Point Target, double Scale, bool Mirror = false,
    string Support = "Ground", double Angle = 0, double LegShear = 0)
{
    internal Point Map(Point local)
    {
        var point = MapUnrotated(local);
        if (Angle == 0)
            return point;
        var (sin, cos) = Math.SinCos(Angle);
        var x = point.X - Target.X;
        var y = point.Y - Target.Y;
        return Target + new Vector(x * cos - y * sin, x * sin + y * cos);
    }

    private Point MapUnrotated(Point local)
    {
        var offset = new Vector(Frame.RenderOffset.X, Frame.RenderOffset.Y);
        var delta = (local + offset) - (Frame.Anchor(Support) + offset);
        var x = (Mirror ? -delta.X : delta.X) + LegShear * Math.Max(0, delta.Y);
        return Target + new Vector(x, delta.Y) * Scale;
    }

    internal Rect UnrotatedBounds
    {
        get
        {
            var flat = this with { LegShear = 0 };
            return new(flat.MapUnrotated(new Point()),
                flat.MapUnrotated(new Point(Frame.Image.Region.Width, Frame.Image.Region.Height)));
        }
    }

    // Only the active decoded bitmaps retain their two views. A one-row overlap
    // at the waist prevents a transparent seam through a rotating character.
    private sealed class Parts(BitmapSource pixels, int waist)
    {
        internal readonly int Waist = waist;
        internal readonly BitmapSource Top = Part(pixels, 0, waist + 1);
        internal readonly BitmapSource Bottom = Part(pixels, waist, pixels.PixelHeight - waist);

        private static BitmapSource Part(BitmapSource pixels, int y, int height)
        {
            var part = new CroppedBitmap(pixels, new(0, y, pixels.PixelWidth, height));
            part.Freeze();
            return part;
        }
    }

    private static readonly ConditionalWeakTable<BitmapSource, Parts> Segments = new();

    internal void DrawBody(DrawingContext dc, BitmapSource image, double offsetX = 0, double offsetY = 0)
    {
        var rect = UnrotatedBounds;
        rect.Offset(-offsetX, -offsetY);
        var waist = (int)Math.Round(Frame.Anchor(Support).Y);
        if (LegShear == 0 || waist <= 0 || waist >= image.PixelHeight - 1)
        {
            dc.DrawImage(image, rect);
            return;
        }
        if (!Segments.TryGetValue(image, out var parts) || parts.Waist != waist)
        {
            parts = new Parts(image, waist);
            Segments.AddOrUpdate(image, parts);
        }
        var y = Target.Y - offsetY;
        dc.DrawImage(parts.Top, new Rect(rect.X, rect.Y, rect.Width, (waist + 1) * Scale));
        dc.PushTransform(new MatrixTransform(1, 0, LegShear, 1, -LegShear * y, 0));
        dc.DrawImage(parts.Bottom, new Rect(rect.X, rect.Top + waist * Scale, rect.Width, parts.Bottom.PixelHeight * Scale));
        dc.Pop();
    }

    internal Rect Bounds
    {
        get
        {
            if (Angle == 0 && LegShear == 0)
                return UnrotatedBounds;
            var width = Frame.Image.Region.Width;
            var height = Frame.Image.Region.Height;
            var bounds = new Rect(Map(new Point()), Map(new Point(width, height)));
            bounds.Union(Map(new Point(width, 0)));
            bounds.Union(Map(new Point(0, height)));
            if (LegShear != 0)
            {
                var waist = Frame.Anchor(Support).Y;
                bounds.Union(Map(new Point(0, waist)));
                bounds.Union(Map(new Point(width, waist)));
            }
            return bounds;
        }
    }

    internal Point Unmap(Point world)
    {
        var (sin, cos) = Math.SinCos(Angle);
        var delta = world - Target;
        var x = delta.X * cos + delta.Y * sin;
        var y = -delta.X * sin + delta.Y * cos;
        x -= LegShear * Math.Max(0, y);
        return Frame.Anchor(Support) + new Vector((Mirror ? -x : x) / Scale, y / Scale);
    }

    internal string AnchorLabel(string name) => (Mirror, name) switch
    {
        (true, "LeftHandAnchor") => "RightHandAnchor",
        (true, "RightHandAnchor") => "LeftHandAnchor",
        _ => name
    };
}
