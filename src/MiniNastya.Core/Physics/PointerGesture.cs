namespace MiniNastya.Core.Physics;

public enum GestureResult { None, Click, GrabStarted, Released, Cancelled }

// Input adapters own hit testing, capture and the coordinate frame. This gate owns gesture classification.
public sealed class PointerGesture(PhysicsEngine physics)
{
    private Dip down;
    private bool pressed;
    private bool dragging;

    public bool IsPressed => pressed;
    public bool IsDragging => dragging;

    public bool Press(Dip position)
    {
        if (pressed || !position.IsPosition)
            return false;
        down = position;
        return pressed = true;
    }

    public GestureResult Move(double time, Dip position)
    {
        if (!pressed)
            return GestureResult.None;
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
