using System.Windows;
using MiniNastya.Core.Physics;

namespace MiniNastya.App;

// Requests clips at changes of physics state. AnimationPlayer still owns timing, priority and transitions.
internal sealed class PhysicsAnimation(CharacterPack pack, AnimationPlayer player)
{
    private (BodyPhase Phase, LandingStage Stage, LeanDirection Direction, TensionBand Tension, Reaction Reaction, bool Spin)? previous;
    private double impactCooldownUntil;

    internal PhysicsEvent? Update(PhysicsEngine physics)
    {
        PhysicsEvent? last = null;
        PhysicsEvent? action = null;
        var state = physics.Current;
        while (physics.TryReadEvent(out var change))
        {
            if (change.Kind != PhysicsEventKind.PhaseChanged)
                last = change;
            if (change.Kind is PhysicsEventKind.GrabStarted or PhysicsEventKind.Released or PhysicsEventKind.ContactBegin or
                PhysicsEventKind.Settled)
                action = change;
            else if (action is null && change.Kind == PhysicsEventKind.Impact && change.Time >= impactCooldownUntil)
                action = change;
        }

        var spinning = Math.Abs(state.AngularVelocity) > 5;
        var key = (state.Phase, state.Stage, state.Pose.Direction, state.Pose.Tension, state.Reaction, spinning);
        if (key == previous && action is null)
            return last;
        previous = key;
        if (action is { } evt && RequestEvent(evt, state, spinning))
            return last;

        switch (state.Phase)
        {
            case BodyPhase.Held:
                if (state.Reaction >= Reaction.Dizzy && Request("drag_spin_dizzy", "look_up"))
                    break;
                if (spinning && Request("drag_spin_fast"))
                    break;
                var heading = state.Pose.Direction switch
                {
                    LeanDirection.Left => "right",
                    LeanDirection.UpLeft => "down_right",
                    LeanDirection.Up => "down",
                    LeanDirection.UpRight => "down_left",
                    LeanDirection.Right => "left",
                    LeanDirection.DownRight => "up_left",
                    LeanDirection.Down => "up",
                    LeanDirection.DownLeft => "up_right",
                    _ => ""
                };
                var strength = state.Pose.Tension.ToString().ToLowerInvariant();
                Request($"drag_{heading}_{strength}", $"drag_{heading}", "drag_idle",
                    $"look_{heading.Split('_')[0]}", pack.IdleId);
                break;
            case BodyPhase.Airborne:
                Request(spinning ? "fall_spin" : null, "fall", "look_down", pack.IdleId);
                break;
            case BodyPhase.Landing:
            case BodyPhase.Recovering:
                Request(state.Reaction >= Reaction.LightDizzy ? "land_dizzy" : null,
                    state.Stage == LandingStage.Bouncing ? "land_bounce" : "land_recover", pack.IdleId);
                break;
            case BodyPhase.Supported:
                Request(state.Reaction == Reaction.NeedsRest ? "dizzy_sit" : null,
                    state.Reaction >= Reaction.LightDizzy ? "dizzy_idle" : null,
                    state.Reaction >= Reaction.Dizzy ? "look_down" : null, pack.IdleId);
                break;
        }
        return last;
    }

    private bool RequestEvent(PhysicsEvent change, PhysicsState state, bool spinning)
    {
        switch (change.Kind)
        {
            case PhysicsEventKind.GrabStarted:
                return Request("grab_start", "grab_surprised_happy");
            case PhysicsEventKind.Released:
                return Request(spinning ? "release_spin" : null, "release_airborne", "release_collar");
            case PhysicsEventKind.ContactBegin:
                return Request(state.Reaction >= Reaction.LightDizzy ? "land_dizzy" : null,
                    change.Contact?.Intensity > 0.5 ? "land_crouch" : "land_soft");
            case PhysicsEventKind.Settled:
                return Request(state.Reaction >= Reaction.LightDizzy ? "dizzy_idle" : null, "happy_after_drag");
            case PhysicsEventKind.Impact when change.Contact?.Intensity > 0.40:
                impactCooldownUntil = change.Time + 0.45;
                return Request("land_crouch", "blink");
            default:
                return false;
        }
    }

    private bool Request(params string?[] ids)
    {
        foreach (var id in ids)
            if (id is not null && player.Request(id, "Состояние физики"))
                return true;
        return false;
    }

    internal static BodyGeometry GeometryFor(AnimationFrame frame, double scale)
    {
        var anchor = frame.Anchors["CenterOfMass"];
        Dip Map(string key, Dip fallback)
        {
            if (!frame.Anchors.TryGetValue(key, out var value))
                return fallback;
            var offset = (value - anchor) * scale;
            var point = new Dip(offset.X, offset.Y);
            return point.Length <= 250 ? point : fallback;
        }

        var defaults = new BodyGeometry();
        var collar = Map("CollarAnchor", defaults.Collar);
        var foot = Map("FootAnchor", defaults.Foot);
        return defaults with
        {
            Collar = collar.Length >= 4 ? collar : defaults.Collar,
            Head = Map("HeadAnchor", defaults.Head),
            Foot = foot.Y >= defaults.Radius ? foot : defaults.Foot,
            LeftHand = Map("LeftHandAnchor", defaults.LeftHand),
            RightHand = Map("RightHandAnchor", defaults.RightHand)
        };
    }
}

// Screen-space diagnostics shared by the desktop and Preview.
internal readonly record struct GripGuide(Point Cursor, Point Target, Point Attachment, Point Collar)
{
    internal Rect Bounds
    {
        get
        {
            var bounds = new Rect(Cursor, Attachment);
            bounds.Union(Target);
            bounds.Union(Collar);
            bounds.Inflate(8, 8);
            return bounds;
        }
    }

    internal void Draw(System.Windows.Media.DrawingContext dc, double x = 0, double y = 0)
    {
        var offset = new Vector(x, y);
        dc.DrawLine(Outline, Cursor - offset, Attachment - offset);
        dc.DrawLine(ThreadPen, Cursor - offset, Attachment - offset);
        dc.DrawEllipse(System.Windows.Media.Brushes.Cyan, Border, Cursor - offset, 4, 4);
        dc.DrawEllipse(System.Windows.Media.Brushes.LimeGreen, Border, Target - offset, 4, 4);
        dc.DrawEllipse(System.Windows.Media.Brushes.Gold, Border, Attachment - offset, 3, 3);
        dc.DrawEllipse(null, CollarPen, Collar - offset, 6, 6);
    }

    private static readonly System.Windows.Media.Pen Outline = new(System.Windows.Media.Brushes.Black, 3);
    private static readonly System.Windows.Media.Pen ThreadPen = new(System.Windows.Media.Brushes.Gold, 1.5);
    private static readonly System.Windows.Media.Pen Border = new(System.Windows.Media.Brushes.Black, 1);
    private static readonly System.Windows.Media.Pen CollarPen = new(System.Windows.Media.Brushes.DeepPink, 2);
}
