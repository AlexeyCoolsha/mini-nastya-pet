namespace MiniNastya.Core.Physics;

// Kinematic cursor and a movable revolute attachment. Box2D supplies the two reaction axes.
internal sealed class PinGrip(BodyGeometry geometry, Box2DScene scene)
{
    private const double MaxLocalTransferSpeed = 300;
    private static readonly Dip Right = new(1, 0);
    private static readonly Dip Down = new(0, 1);
    private readonly Queue<(double Time, Dip Point)> recent = new();
    private Dip initialOffset;
    private double elapsed;
    private double offsetElapsed;
    internal Dip InitialLocal { get; private set; }
    internal Dip Local { get; private set; }
    internal double Progress { get; private set; }
    internal bool TargetLimited { get; private set; }

    internal void Begin(Dip local, Dip pointer, Box2DScene.Kinematics body, double time)
    {
        InitialLocal = Local = local;
        elapsed = offsetElapsed = 0;
        Progress = local == geometry.Collar ? 1 : 0;
        TargetLimited = false;
        var physical = body.Center + local.Rotate(body.Angle);
        initialOffset = physical - pointer;
        ResetMotion(time, pointer);
        scene.BeginGrip(physical, local);
    }

    internal void ResetMotion(double time, Dip pointer)
    {
        recent.Clear();
        recent.Enqueue((time, pointer));
    }

    internal void RecordMotion(double time, Dip point)
    {
        recent.Enqueue((time, point));
        while (recent.Count > 1 && (recent.Count > 128 || time - recent.Peek().Time > 0.06))
            recent.Dequeue();
    }

    internal Dip Target(Dip pointer, Box2DScene.Kinematics body, WorldSnapshot world, double time, double dt, PhysicsSettings settings)
    {
        offsetElapsed += dt;
        var requested = pointer + initialOffset * (1 - Smooth(offsetElapsed / 0.06));
        // The peak derivative of smoothstep is 1.5. Extend long transfers (for example shoe to collar).
        var duration = Math.Max(settings.GripTransferSeconds, (geometry.Collar - InitialLocal).Length * 1.5 / MaxLocalTransferSpeed);
        var next = Math.Clamp((elapsed + dt) / duration, 0, 1);
        var candidate = InitialLocal + (geometry.Collar - InitialLocal) * Smooth(next);
        var target = Project(requested, candidate, body, world, time);
        if (candidate != Local)
        {
            var oldTarget = Project(requested, Local, body, world, time);
            // Delay the transfer if the next anchor would press further into an obstacle.
            if ((target - requested).Length <= (oldTarget - requested).Length + 0.5)
            {
                scene.MoveLocalPin(Local, candidate);
                Local = candidate;
                elapsed += dt;
                Progress = next;
            }
            else
                target = oldTarget;
        }
        TargetLimited = (target - requested).Length > 0.01;
        return target;
    }

    internal double ReleaseGain(double now, double speed, PhysicsSettings settings)
    {
        if (Progress < 1 || TargetLimited || recent.Count < 2 || speed <= 100)
            return 1;
        var first = recent.Peek();
        var last = recent.Last();
        var span = last.Time - first.Time;
        if (span < 0.02 || now - last.Time > 0.075)
            return 1;
        var cursorSpeed = (last.Point - first.Point).Length / span;
        var weight = Smooth((cursorSpeed - 90) / 300);
        return Math.Min(1 + (settings.ThrowGain - 1) * weight, Math.Max(1, settings.LinearSpeedLimit / speed));
    }

    private Dip Project(Dip target, Dip local, Box2DScene.Kinematics body, WorldSnapshot world, double time)
    {
        var angle = body.Angle;
        var r = local.Rotate(angle);
        var bounds = world.Bounds;
        var left = geometry.Extreme(default, angle, Right * -1).X;
        var right = geometry.Extreme(default, angle, Right).X;
        var top = geometry.Extreme(default, angle, Down * -1).Y;
        var bottom = geometry.Extreme(default, angle, Down).Y;
        const double skin = 0.6;
        var x = Fit(target.X, bounds.Left + r.X - left + skin, bounds.Right + r.X - right - skin);
        var floor = bounds.Bottom;
        foreach (var source in world.Platforms)
        {
            var support = world.At(source, time);
            // A one-way segment only restricts the target when approaching it from above.
            if (body.Center.Y + bottom <= support.Y + 1 &&
                x - r.X + right >= support.Left && x - r.X + left <= support.Right)
                floor = Math.Min(floor, support.Y);
        }
        return new(x, Fit(target.Y, bounds.Top + r.Y - top + skin, floor + r.Y - bottom - skin));
    }

    private static double Fit(double target, double min, double max) => min <= max ? Math.Clamp(target, min, max) : (min + max) / 2;

    private static double Smooth(double progress)
    {
        var t = Math.Clamp(progress, 0, 1);
        return t * t * (3 - 2 * t);
    }
}
