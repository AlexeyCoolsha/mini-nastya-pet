namespace MiniNastya.Core.Physics;

public enum GestureResult { None, Click, GrabStarted, Released, Cancelled }

// Input adapters own hit testing, capture and the coordinate frame. This gate owns gesture classification.
public sealed class PointerGesture(PhysicsEngine physics)
{
    private Dip down, local;
    private bool pressed;
    private bool dragging;

    public bool IsPressed => pressed;
    public bool IsDragging => dragging;

    public bool Press(Dip position, Dip? visibleLocal = null)
    {
        if (pressed || !position.IsPosition || physics.Current.Grab.HasValue)
            return false;
        down = position;
        var pose = physics.SamplePose();
        local = visibleLocal ?? (position - pose.Center).Rotate(-pose.Angle);
        if (!local.IsPosition) return false;
        // A flying body must feel the hand on button-down, even if the pointer
        // stays still. Waiting for the click threshold creates a distant stale anchor.
        var body = physics.Current;
        if (physics.Settings.ElasticGrip && body.Phase is BodyPhase.Airborne or BodyPhase.Landing or BodyPhase.Recovering &&
            (visibleLocal.HasValue || body.Velocity.Length > 1 || Math.Abs(body.AngularVelocity) > .1))
        {
            if (!physics.BeginGrab(down, local)) return false;
            dragging = true;
        }
        return pressed = true;
    }

    public GestureResult Move(double time, Dip position)
    {
        if (!pressed || !double.IsFinite(time) || time < 0 || time > 1e9)
            return GestureResult.None;
        if (!dragging && position.IsPosition && (position - down).Length < physics.Settings.DragThreshold)
            return GestureResult.None;
        if (!dragging)
        {
            if (!position.IsPosition)
                return GestureResult.None;
            if (!physics.BeginGrab(down, local))
                return Cancel(CancelReason.Unreachable);
            physics.SamplePointer(time, position);
            dragging = true;
            return GestureResult.GrabStarted;
        }

        physics.SamplePointer(time, position);
        return GestureResult.None;
    }

    public GestureResult Release()
    {
        if (!pressed)
            return GestureResult.None;
        var result = !dragging ? GestureResult.Click :
            physics.Release() ? GestureResult.Released : GestureResult.Cancelled;
        pressed = dragging = false;
        return result;
    }

    public GestureResult Cancel(CancelReason reason)
    {
        if (!pressed)
            return GestureResult.None;
        if (dragging)
            physics.Release(reason);
        pressed = dragging = false;
        return GestureResult.Cancelled;
    }
}
