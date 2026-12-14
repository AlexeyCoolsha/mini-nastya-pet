using System.Windows;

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
    string Support = "Ground", double Angle = 0)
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
        return Target + new Vector(Mirror ? -delta.X : delta.X, delta.Y) * Scale;
    }

    internal Rect UnrotatedBounds => new(MapUnrotated(new Point()),
        MapUnrotated(new Point(Frame.Image.Region.Width, Frame.Image.Region.Height)));

    internal Rect Bounds
    {
        get
        {
            if (Angle == 0)
                return UnrotatedBounds;
            var width = Frame.Image.Region.Width;
            var height = Frame.Image.Region.Height;
            var bounds = new Rect(Map(new Point()), Map(new Point(width, height)));
            bounds.Union(Map(new Point(width, 0)));
            bounds.Union(Map(new Point(0, height)));
            return bounds;
        }
    }

    internal Point Unmap(Point world)
    {
        var (sin, cos) = Math.SinCos(Angle);
        var delta = world - Target;
        var x = delta.X * cos + delta.Y * sin;
        var y = -delta.X * sin + delta.Y * cos;
        return Frame.Anchor(Support) + new Vector((Mirror ? -x : x) / Scale, y / Scale);
    }

    internal string AnchorLabel(string name) => (Mirror, name) switch
    {
        (true, "LeftHandAnchor") => "RightHandAnchor",
        (true, "RightHandAnchor") => "LeftHandAnchor",
        _ => name
    };
}
