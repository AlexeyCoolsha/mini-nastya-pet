namespace MiniNastya.Core.Physics;

public enum GestureResult { None, Click, GrabStarted, Released, Cancelled }

// Input adapters own hit testing, capture and the coordinate frame. This gate owns gesture classification.
public sealed class PointerGesture(PhysicsEngine physics, bool deduplicate = false)
{
    private Dip down;
    private Dip last;
    private bool pressed;
    private bool dragging;

    public bool IsPressed => pressed;
    public bool IsDragging => dragging;

    public bool Press(Dip position, Dip? localHit = null)
    {
        if (pressed || !position.IsPosition)
            return false;
        if (physics.UsesPin)
        {
            if (!physics.BeginGrab(position, localHit))
                return false;
            dragging = true;
        }
        down = last = position;
        return pressed = true;
    }

    public GestureResult Move(double time, Dip position)
    {
        if (!pressed)
            return GestureResult.None;
        if (deduplicate && position == last)
            return GestureResult.None;
        last = position;
        if (!dragging && position.IsPosition && (position - down).Length < physics.Settings.DragThreshold)
            return GestureResult.None;
        if (!dragging)
        {
            if (!physics.BeginGrab(position))
                return Cancel(CancelReason.Unreachable);
            dragging = true;
            return GestureResult.GrabStarted;
        }

        return physics.SamplePointer(time, position) ? GestureResult.None : Cancel(CancelReason.PointerDiscontinuity);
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
