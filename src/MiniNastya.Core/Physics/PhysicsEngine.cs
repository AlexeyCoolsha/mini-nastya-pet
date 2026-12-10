namespace MiniNastya.Core.Physics;

public sealed class PhysicsEngine
{
    public const double StepSeconds = 1.0 / 120;
    public const int MaxStepsPerUpdate = 8;
    private const double MaxConstraintCorrection = 42;
    private static readonly Dip Down = new(0, 1);
    private static readonly Dip Right = new(1, 0);

    private readonly MotionFeedback feedback = new();
    private readonly Queue<PhysicsEvent> events = new();
    private readonly Queue<PointerSample> pointerSamples = new();
    private BodyPhase phase = BodyPhase.Airborne;
    private LandingStage stage = LandingStage.Falling;
    private Dip center;
    private Dip velocity;
    private Dip acceleration;
    private double angle;
    private double omega;
    private double angularAcceleration;
    private Dip clothForce;
    private Dip? grab;
    private Dip previousGrab;
    private PointerSample pointer;
    private PointerSample latest;
    private double heldSeconds;
    private double contactSeconds;
    private double time;
    private double wallTime;
    private bool clockStarted;
    private WorldSnapshot world;
    private Surface? localSurface;
    private Contact? contact;
    private string? supportId;
    private Dip supportVelocity;
    private double desiredGroundSpeed;
    private PoseSignals poseSignals;
    private bool bounced;

    public PhysicsEngine(Dip start, WorldSnapshot world, PhysicsSettings? settings = null, BodyGeometry? geometry = null)
    {
        if (!start.IsPosition)
            throw new ArgumentOutOfRangeException(nameof(start));
        this.world = world;
        Geometry = geometry ?? new();
        Geometry.Validate();
        Settings = settings ?? new();
        Settings.Validate();
        center = start;
        ConstrainWalls(includeFloor: true);
        if (Extreme(Down).Y >= world.Bounds.Bottom - 1e-8)
        {
            phase = BodyPhase.Supported;
            stage = LandingStage.Stable;
            supportId = world.Floor.Id;
        }
        Current = Previous = Snapshot();
    }

    public PhysicsSettings Settings { get; private set; }
    public BodyGeometry Geometry { get; }
    public PhysicsState Current { get; private set; }
    public PhysicsState Previous { get; private set; }
    public Surface? LocalSurface => localSurface;
    public double Interpolation => Math.Clamp((wallTime - time) / StepSeconds, 0, 1);
    public long Steps { get; private set; }

    public void SetSettings(PhysicsSettings settings)
    {
        settings.Validate();
        Settings = settings;
    }

    public void SetGroundIntent(double horizontalSpeed)
    {
        if (!double.IsFinite(horizontalSpeed))
            throw new ArgumentOutOfRangeException(nameof(horizontalSpeed));
        desiredGroundSpeed = Math.Clamp(horizontalSpeed, -500, 500);
    }

    public bool TryReadEvent(out PhysicsEvent value) => events.TryDequeue(out value);

    public int AdvanceTo(double now, WorldSnapshot snapshot)
    {
        if (!double.IsFinite(now) || now < wallTime || now > 1e9)
            throw new ArgumentOutOfRangeException(nameof(now));
        ChangeWorld(snapshot);
        if (!clockStarted)
        {
            ResetClock(now);
            return 0;
        }

        wallTime = now;
        if (now - time > (MaxStepsPerUpdate + 1) * StepSeconds)
        {
            time = now - MaxStepsPerUpdate * StepSeconds;
            if (phase == BodyPhase.Held)
            {
                // Commit the newest available position with zero inferred pointer speed across the gap.
                while (pointerSamples.TryPeek(out var sample) && sample.Time <= now)
                    pointer = pointerSamples.Dequeue();
                pointer = pointer with { Time = time };
                previousGrab = pointer.Position;
            }
            Previous = Current;
            Publish(PhysicsEventKind.TimeDiscontinuity);
        }

        var count = 0;
        while (count < MaxStepsPerUpdate && time + StepSeconds <= now + 1e-10)
        {
            time += StepSeconds;
            Previous = Current;
            Tick();
            Current = Snapshot();
            count++;
            Steps++;
        }
        return count;
    }

    // The host calls this at resume, after cancelling any unavailable grab. No suspended time is integrated.
    public void ResetClock(double now)
    {
        if (!double.IsFinite(now) || now < wallTime || now > 1e9)
            throw new ArgumentOutOfRangeException(nameof(now));
        time = wallTime = now;
        clockStarted = true;
        pointerSamples.Clear();
        if (grab is { } held)
        {
            pointer = latest = new(now, held);
            previousGrab = held;
        }
        Previous = Current;
    }

    public bool BeginGrab(Dip at)
    {
        if (phase == BodyPhase.Held || !at.IsPosition || (at - AttachmentAt(Geometry.Collar).Position).Length > Settings.MaxLength)
            return false;
        grab = previousGrab = at;
        pointer = latest = new(wallTime, at);
        pointerSamples.Clear();
        heldSeconds = 0;
        localSurface = null;
        supportId = null;
        supportVelocity = default;
        contact = null;
        clothForce = default;
        bounced = false;
        feedback.TrackTurn(angle, false);
        stage = LandingStage.None;
        ChangePhase(BodyPhase.Held);
        Publish(PhysicsEventKind.GrabStarted);
        Current = Snapshot();
        return true;
    }

    public bool SamplePointer(double timestamp, Dip position)
    {
        if (phase != BodyPhase.Held)
            return false;
        if (!double.IsFinite(timestamp) || timestamp < latest.Time || timestamp > 1e9)
            return false;
        var jump = (position - latest.Position).Length;
        if (!position.IsPosition || jump > Math.Clamp((timestamp - latest.Time) * 6500, 54, 120) ||
            pointerSamples.Count >= 1024)
        {
            Release(CancelReason.PointerDiscontinuity);
            return false;
        }

        latest = new(timestamp, position);
        pointerSamples.Enqueue(latest);
        return true;
    }

    public bool Release(CancelReason reason = CancelReason.None)
    {
        if (phase != BodyPhase.Held)
            return false;
        var retention = reason == CancelReason.None ? 1 : 0.35;
        velocity *= Settings.LinearRetention * retention;
        omega *= Settings.AngularRetention * retention;
        if (Settings.DropMode == DropMode.Local)
        {
            // Limit rise and sideways travel in the short-drop mode. Preserve the direction of the throw.
            velocity = new(Math.Clamp(velocity.X, -360, 360), Math.Clamp(velocity.Y, -125, 480));
            var foot = Extreme(Down).Y;
            var targetY = Math.Clamp(foot + Settings.LocalDrop * Geometry.SizeScale, world.Bounds.Top, world.Bounds.Bottom);
            if (targetY < world.Bounds.Bottom)
                localSurface = new(WorldSnapshot.LocalId, world.Bounds.Left, world.Bounds.Right, targetY);
        }

        stage = LandingStage.Falling;
        grab = null;
        pointerSamples.Clear();
        clothForce = default;
        supportId = null;
        supportVelocity = default;
        ChangePhase(BodyPhase.Airborne);
        Publish(reason == CancelReason.None ? PhysicsEventKind.Released : PhysicsEventKind.GrabCancelled, reason);
        Current = Snapshot();
        return true;
    }

    public PhysicsPose SamplePose(double? renderTime = null)
    {
        var alpha = renderTime is { } elapsed && double.IsFinite(elapsed)
            ? Math.Clamp((elapsed - time) / StepSeconds, 0, 1)
            : Interpolation;
        var p = Previous.Center + (Current.Center - Previous.Center) * alpha;
        var a = Previous.Angle + (Current.Angle - Previous.Angle) * alpha;
        var collar = Geometry.Collar.Rotate(a);
        Dip? live = phase == BodyPhase.Held ? latest.Position : null;
        if (live is { } point)
        {
            var link = p + collar - point;
            p += link.Limited(Settings.MaxLength) - link;
        }
        return new(p, a, live, p + collar, Geometry.Extreme(p, a, Down));
    }

    private void Tick()
    {
        var priorVelocity = velocity;
        var priorOmega = omega;
        var priorContact = Extreme(Down);
        clothForce = default;

        if (phase == BodyPhase.Held)
            StepHeld();
        else if (supportId is not null && GetSupport(supportId, time) is { } surface &&
                 surface.Contains(priorContact.X + surface.Velocity.X * StepSeconds))
            StepSupported(surface);
        else
            StepAirborne();

        ConstrainWalls(includeFloor: false);
        if (supportId is null && ResolveSurface(priorContact, out var hit, out var point))
            Touch(hit, point);
        if (phase == BodyPhase.Held && grab is { } anchor &&
            (AttachmentAt(Geometry.Collar).Position - anchor).Length > Settings.MaxLength + 0.01)
            Release(CancelReason.Unreachable);
        if (supportId is not null && phase != BodyPhase.Held)
            FinishRecovery();

        acceleration = (velocity - priorVelocity) / StepSeconds;
        angularAcceleration = (omega - priorOmega) / StepSeconds;
        var free = phase is BodyPhase.Held or BodyPhase.Airborne || stage == LandingStage.Bouncing;
        var turn = feedback.TrackTurn(angle, free);
        if (turn != 0)
            Publish(PhysicsEventKind.FullTurn, turn: turn);
        if (feedback.UpdateDizziness(omega, free, Settings, StepSeconds))
            Publish(PhysicsEventKind.ReactionChanged);

        var equilibrium = new Dip(0, Settings.RestLength + Settings.Mass * Settings.Gravity / Settings.ClothStiffness)
            - Geometry.Collar;
        var held = grab.HasValue;
        var lean = held ? center - grab!.Value - equilibrium : default;
        poseSignals = feedback.UpdatePose(velocity, lean, Stretch(), held, StepSeconds);
    }

    private void StepHeld()
    {
        while (pointerSamples.TryPeek(out var sample) && sample.Time <= time + 1e-10)
            pointer = pointerSamples.Dequeue();
        var target = pointer.Position;
        if (pointerSamples.TryPeek(out var following) && following.Time > pointer.Time &&
            following.Time - pointer.Time <= 0.10)
        {
            var fraction = Math.Clamp((time - pointer.Time) / (following.Time - pointer.Time), 0, 1);
            target += (following.Position - target) * fraction;
        }

        var targetVelocity = ((target - previousGrab) / StepSeconds).Limited(3000);
        previousGrab = target;
        grab = target;
        heldSeconds += StepSeconds;

        var collar = AttachmentAt(Geometry.Collar);
        var link = target - collar.Position;
        var length = link.Length;
        var drag = new Dip(velocity.X * 3.2, velocity.Y * 10);
        var force = (Down * Settings.Gravity - drag) * Settings.Mass;
        var torque = 0.0;
        if (length > Settings.RestLength)
        {
            var direction = link / length;
            var rate = Dip.Dot(targetVelocity - collar.Velocity, direction);
            // The spring is a one-sided connection: compression can make cloth slack, never push the body.
            var pull = Math.Clamp(Settings.ClothStiffness * (length - Settings.RestLength) +
                Settings.ClothDamping * rate, 0, Settings.Mass * 20_000);
            clothForce = direction * (pull * Math.Min(1, heldSeconds / 0.08));
            force += clothForce;
            torque = Dip.Cross(collar.Position - center, clothForce);
        }

        Integrate(force / Settings.Mass, torque / Settings.Inertia, Settings.AngularDamping);
        collar = AttachmentAt(Geometry.Collar);
        link = collar.Position - target;
        length = link.Length;
        if (length <= Settings.MaxLength)
            return;
        var excess = length - Settings.MaxLength;
        if (excess > MaxConstraintCorrection)
        {
            Release(CancelReason.Unreachable);
            return;
        }

        var normal = link / length;
        center -= normal * excess;
        var separating = Dip.Dot(collar.Velocity - targetVelocity, normal);
        if (separating > 0)
        {
            var lever = Dip.Cross(collar.Position - (center + normal * excess), normal);
            var inverseMass = 1 / Settings.Mass + lever * lever / Settings.Inertia;
            var impulse = separating / inverseMass;
            velocity = (velocity - normal * (impulse / Settings.Mass)).Limited(Settings.LinearSpeedLimit);
            omega = Math.Clamp(omega - lever * impulse / Settings.Inertia,
                -Settings.AngularSpeedLimit, Settings.AngularSpeedLimit);
            clothForce -= normal * (impulse / StepSeconds);
        }
    }

    private void StepAirborne()
    {
        if (supportId is not null)
        {
            supportId = null;
            supportVelocity = default;
            contact = null;
            bounced = false;
            ChangePhase(BodyPhase.Airborne);
        }

        var foot = Extreme(Down);
        var gap = Math.Max(0, NearestBelow(foot).Y - foot.Y);
        if (phase == BodyPhase.Airborne)
            stage = gap <= 26 && velocity.Y >= 0 ? LandingStage.Preparing : LandingStage.Falling;

        // Bounded cartoon righting torque on approach. Full turns remain possible while the body has energy.
        var approach = 1 - Math.Clamp(gap / 165, 0, 1);
        var upright = Math.IEEERemainder(angle, Math.Tau);
        var righting = Math.Clamp(-upright * (111 * approach), -105, 105);
        Integrate(Down * Settings.Gravity, righting, Settings.AngularDamping + 9 * approach);
    }

    private void StepSupported(Surface surface)
    {
        var damping = 5 + 13 * Settings.Friction;
        var relativeX = velocity.X - supportVelocity.X;
        var targetX = phase == BodyPhase.Supported ? desiredGroundSpeed : 0;
        relativeX = targetX + (relativeX - targetX) * Math.Exp(-damping * StepSeconds);
        supportVelocity = surface.Velocity;
        velocity = (new Dip(relativeX, 0) + supportVelocity).Limited(Settings.LinearSpeedLimit);
        center += new Dip(velocity.X * StepSeconds, 0);

        var upright = Math.IEEERemainder(angle, Math.Tau);
        omega = Math.Clamp((omega - upright * 185 * StepSeconds) * Math.Exp(-17 * StepSeconds),
            -Settings.AngularSpeedLimit, Settings.AngularSpeedLimit);
        angle += omega * StepSeconds;
        var foot = Extreme(Down);
        center += Down * (surface.Y - foot.Y);
        if (contact is { } c)
            contact = c with { Point = Extreme(Down), SurfaceVelocity = surface.Velocity };

        contactSeconds += StepSeconds;
        if (phase == BodyPhase.Landing && contactSeconds >= 0.08)
        {
            stage = LandingStage.Recovering;
            ChangePhase(BodyPhase.Recovering);
        }

        if (!surface.Contains(Extreme(Down).X))
        {
            supportId = null;
            contact = null;
            stage = LandingStage.Falling;
            ChangePhase(BodyPhase.Airborne);
        }
    }

    private void FinishRecovery()
    {
        if (phase != BodyPhase.Recovering || contactSeconds < 0.19 || Math.Abs(omega) > 0.09 ||
            Math.Abs(Math.IEEERemainder(angle, Math.Tau)) > 0.012 || (velocity - supportVelocity).Length > 4)
            return;
        angle -= Math.IEEERemainder(angle, Math.Tau);
        omega = 0;
        velocity = supportVelocity;
        if (GetSupport(supportId!, time) is { } surface)
        {
            center += Down * (surface.Y - Extreme(Down).Y);
            if (contact is { } c)
                contact = c with { Point = Extreme(Down) };
        }

        stage = LandingStage.Stable;
        ChangePhase(BodyPhase.Supported);
        Publish(PhysicsEventKind.Settled);
    }

    private void Integrate(Dip linear, double angular, double damping)
    {
        velocity = (velocity + linear * StepSeconds).Limited(Settings.LinearSpeedLimit);
        omega = Math.Clamp((omega + angular * StepSeconds) * Math.Exp(-damping * StepSeconds),
            -Settings.AngularSpeedLimit, Settings.AngularSpeedLimit);
        center += velocity * StepSeconds;
        angle += omega * StepSeconds;
    }

    private void Touch(Surface surface, Dip point)
    {
        var foot = Extreme(Down);
        var lever = foot.X - center.X;
        center += new Dip(point.X - foot.X, surface.Y - foot.Y);
        var relative = velocity - surface.Velocity;
        var normalSpeed = Math.Max(0, relative.Y + lever * omega);
        var friction = 1 - Settings.Friction * 0.55;

        if (phase == BodyPhase.Held)
        {
            velocity = new Dip(relative.X * friction, Math.Min(0, relative.Y)) + surface.Velocity;
            omega *= 0.91;
            return;
        }

        var speed = Math.Max(normalSpeed, Math.Max(0, relative.Y));
        var firstImpact = phase != BodyPhase.Landing;
        var bounce = !bounced && speed * Settings.Restitution >= 36;
        contact = new(surface.Id, point, firstImpact ? speed : contact?.ImpactSpeed ?? speed,
            firstImpact ? Math.Clamp(speed / 650, 0, 1) : contact?.Intensity ?? 0, surface.Velocity);
        velocity = new Dip(relative.X * friction, bounce ? -Math.Min(125, speed * Settings.Restitution) : 0) +
            surface.Velocity;
        omega *= bounce ? 0.67 : 0.50;
        bounced |= bounce;
        contactSeconds = 0;
        supportVelocity = surface.Velocity;
        supportId = bounce ? null : surface.Id;
        stage = bounce ? LandingStage.Bouncing : LandingStage.Cushioning;
        ChangePhase(BodyPhase.Landing);
        if (firstImpact)
            Publish(PhysicsEventKind.ContactBegin);
    }

    private Surface NearestBelow(Dip foot)
    {
        var nearest = world.Floor;
        if (localSurface is { } local && local.Contains(foot.X) && local.Y >= foot.Y && local.Y < nearest.Y)
            nearest = local;
        foreach (var source in world.Platforms)
        {
            var surface = world.At(source, time);
            if (surface.Contains(foot.X) && surface.Y >= foot.Y - 0.01 && surface.Y <= nearest.Y &&
                surface.Y >= world.Bounds.Top)
                nearest = surface;
        }
        return nearest;
    }

    private bool ResolveSurface(Dip from, out Surface hit, out Dip point)
    {
        var to = Extreme(Down);
        var fraction = double.PositiveInfinity;
        Surface? best = null;
        var intersection = default(Dip);

        foreach (var source in world.Platforms)
            Consider(world.At(source, time - StepSeconds), world.At(source, time), isFloor: false);
        if (localSurface is { } local && phase != BodyPhase.Held)
            Consider(local, local, isFloor: false);
        Consider(world.Floor, world.Floor, isFloor: true);
        hit = best!;
        point = intersection;
        return best is not null;

        void Consider(Surface old, Surface next, bool isFloor)
        {
            if (next.Y > world.Bounds.Bottom || next.Y < world.Bounds.Top ||
                next.Velocity.Length > Settings.LinearSpeedLimit)
                return;
            var startGap = old.Y - from.Y;
            var endGap = next.Y - to.Y;
            if (endGap > 0 || (!isFloor && startGap < -0.01))
                return;
            var closing = startGap - endGap;
            if (closing <= 1e-10 && !(isFloor && endGap < 0))
                return;
            var t = startGap <= 0 ? 0 : startGap / closing;
            if (t >= fraction)
                return;
            var x = from.X + (to.X - from.X) * t;
            if (!isFloor &&
                (x < old.Left + (next.Left - old.Left) * t || x > old.Right + (next.Right - old.Right) * t))
                return;
            var contactX = x + (next.Left - old.Left) * (1 - t);
            if (isFloor || phase == BodyPhase.Held)
                contactX = Math.Clamp(to.X, next.Left, next.Right);
            fraction = t;
            best = next;
            intersection = new(contactX, next.Y);
        }
    }

    private Surface? GetSupport(string id, double at)
    {
        if (id == WorldSnapshot.FloorId)
            return world.Floor;
        if (id == WorldSnapshot.LocalId)
            return localSurface;
        foreach (var source in world.Platforms)
        {
            if (source.Id == id)
            {
                var surface = world.At(source, at);
                if (surface.Y >= world.Bounds.Top && surface.Y <= world.Bounds.Bottom &&
                    surface.Velocity.Length <= Settings.LinearSpeedLimit)
                    return surface;
                break;
            }
        }
        return null;
    }

    private void ChangeWorld(WorldSnapshot snapshot)
    {
        if (ReferenceEquals(world, snapshot))
            return;
        var topologyChanged = snapshot.Topology != world.Topology;
        if (topologyChanged || snapshot.Bounds != world.Bounds)
            localSurface = null;
        world = snapshot;
        if (topologyChanged && phase == BodyPhase.Held)
            Release(CancelReason.TopologyChanged);
    }

    private void ConstrainWalls(bool includeFloor)
    {
        var bounds = world.Bounds;
        var left = Extreme(Right * -1).X - center.X;
        var right = Extreme(Right).X - center.X;
        var top = Extreme(Down * -1).Y - center.Y;
        var bottom = Extreme(Down).Y - center.Y;
        var minX = bounds.Left - left;
        var maxX = bounds.Right - right;
        var minY = bounds.Top - top;
        var maxY = bounds.Bottom - bottom;
        var x = minX > maxX ? (bounds.Left + bounds.Right) / 2 : Math.Clamp(center.X, minX, maxX);
        var y = minY > maxY ? maxY : Math.Max(center.Y, minY);
        if (includeFloor)
            y = Math.Min(y, maxY);
        if (x != center.X && (center.X - x) * velocity.X > 0)
            velocity = new(0, velocity.Y);
        if (y != center.Y && (center.Y - y) * velocity.Y > 0)
            velocity = new(velocity.X, 0);
        center = new(x, y);
    }

    private Dip Extreme(Dip direction) => Geometry.Extreme(center, angle, direction);

    private Attachment AttachmentAt(Dip local)
    {
        var offset = local.Rotate(angle);
        return new(center + offset, velocity + offset.Perpendicular() * omega);
    }

    private double Length() => grab is { } point ? (AttachmentAt(Geometry.Collar).Position - point).Length : 0;

    private double Stretch() => Math.Clamp((Length() - Settings.RestLength) / Settings.StretchLimit, 0, 1);

    private PhysicsState Snapshot() => new(center, velocity, acceleration, angle, omega, angularAcceleration,
        Settings.Inertia * angularAcceleration, Settings.Inertia * omega, phase, stage, grab, AttachmentAt(Geometry.Collar),
        AttachmentAt(Geometry.Head), AttachmentAt(Geometry.Foot), AttachmentAt(Geometry.Hair), AttachmentAt(Geometry.LeftHand),
        AttachmentAt(Geometry.RightHand), clothForce, Length(), Stretch(), contact, supportId, feedback.Dizziness,
        feedback.Reaction, feedback.Clockwise, feedback.Counterclockwise, feedback.Consecutive, poseSignals);

    private void ChangePhase(BodyPhase next)
    {
        if (phase == next)
            return;
        phase = next;
        Publish(PhysicsEventKind.PhaseChanged);
    }

    private void Publish(PhysicsEventKind kind, CancelReason reason = CancelReason.None, int turn = 0)
    {
        if (events.Count == 256)
            events.Dequeue();
        events.Enqueue(new(kind, time, phase, contact, reason, feedback.Reaction, turn));
    }

    private readonly record struct PointerSample(double Time, Dip Position);
}
