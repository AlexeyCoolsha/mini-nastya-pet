using System.Windows;
using System.Windows.Media.Imaging;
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

    internal static bool IsCollar(PoseTransform pose, Point position, BodyGeometry geometry, double screenUnitsPerDip)
    {
        var local = pose.Unmap(position);
        if (pose.Frame.Hitbox.TryGetValue("collar", out var shape))
        {
            var inside = false;
            for (var i = 0; i < shape.Length; i++)
            {
                var a = shape[i];
                var b = shape[(i + 1) % shape.Length];
                if ((a.Y > local.Y) != (b.Y > local.Y) && local.X < (b.X - a.X) * (local.Y - a.Y) / (b.Y - a.Y) + a.X)
                    inside = !inside;
            }
            return inside;
        }

        // The base pack predates interaction art. Test a compact zone around its fixed v2 collar.
        var (sin, cos) = Math.SinCos(pose.Angle);
        var anchor = pose.Target + new Vector(geometry.Collar.X * cos - geometry.Collar.Y * sin,
            geometry.Collar.X * sin + geometry.Collar.Y * cos) * screenUnitsPerDip;
        return (position - anchor).Length <= 19 * screenUnitsPerDip;
    }

    internal static bool HitsSilhouette(PoseTransform pose, Point position, BitmapSource pixels, double unitsPerDip)
    {
        var local = pose.Unmap(position);
        var tolerance = 2 * unitsPerDip / pose.Scale;
        var left = (int)Math.Max(0, Math.Floor(local.X - tolerance));
        var right = (int)Math.Min(pixels.PixelWidth, Math.Floor(local.X + tolerance) + 1);
        var top = (int)Math.Max(0, Math.Floor(local.Y - tolerance));
        var bottom = (int)Math.Min(pixels.PixelHeight, Math.Floor(local.Y + tolerance) + 1);
        if (left >= right || top >= bottom)
            return false;
        var stride = (right - left) * 4;
        var alpha = new byte[stride * (bottom - top)];
        pixels.CopyPixels(new Int32Rect(left, top, right - left, bottom - top), alpha, stride, 0);
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            if (alpha[(y - top) * stride + (x - left) * 4 + 3] == 0)
                continue;
            var dx = Math.Max(0, Math.Max(x - local.X, local.X - x - 1));
            var dy = Math.Max(0, Math.Max(y - local.Y, local.Y - y - 1));
            if (dx * dx + dy * dy <= tolerance * tolerance)
                return true;
        }
        return false;
    }
}
