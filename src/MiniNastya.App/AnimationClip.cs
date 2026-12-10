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
    FrameEvent[] Events)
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
    string Support = "Ground")
{
    internal Point Map(Point local)
    {
        var offset = new Vector(Frame.RenderOffset.X, Frame.RenderOffset.Y);
        var delta = (local + offset) - (Frame.Anchor(Support) + offset);
        return Target + new Vector(Mirror ? -delta.X : delta.X, delta.Y) * Scale;
    }

    internal Rect Bounds => new(Map(new Point()), Map(new Point(Frame.Image.Region.Width, Frame.Image.Region.Height)));

    internal string AnchorLabel(string name) => (Mirror, name) switch
    {
        (true, "LeftHandAnchor") => "RightHandAnchor",
        (true, "RightHandAnchor") => "LeftHandAnchor",
        _ => name
    };
}
