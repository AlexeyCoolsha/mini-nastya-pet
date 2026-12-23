namespace MiniNastya.Core.Physics;

public sealed class PhysicsEngine : IDisposable
{
    public const double StepSeconds = PhysicsSettings.DefaultStep;
    public const int MaxStepsPerUpdate = 6;
    private static readonly Dip Down = new(0, 1);

    private readonly MotionFeedback feedback = new();
    private readonly Queue<PhysicsEvent> events = new();
    private readonly Queue<PointerSample> pointerSamples = new();
    private readonly RigidBodyScene scene;
    private WorldSnapshot world;
    private RigidBodyScene.Kinematics body;
    private BodyPhase phase = BodyPhase.Airborne;
    private LandingStage stage = LandingStage.Falling;
    private Contact? contact;
    private string? supportId;
    private Surface? localSurface;
    private Dip? grab;
    private Dip takeupOffset;
    private Dip GripLocal => grab.HasValue ? scene.GripLocal : Geometry.Collar;
    private Dip filteredTarget;
    private Dip acceleration;
    private double angularAcceleration;
    private double legShear, shearVelocity;
    private double heldSeconds;
    private double contactSeconds;
    private double sinceLanding;
    private double desiredGroundSpeed;
    private PoseSignals poseSignals;
    private PointerSample pointer;
    private PointerSample latest;
    private Dip measuredVelocity;
    private double velocityExpires;
    private double time;
    private double wallTime;
    private bool clockStarted;
    private bool disposed;
    private Contact? lastHit;

    public PhysicsEngine(Dip start, WorldSnapshot world, PhysicsSettings? settings = null, BodyGeometry? geometry = null)
    {
        if (!start.IsPosition)
            throw new ArgumentOutOfRangeException(nameof(start));
        this.world = world;
        Geometry = geometry ?? (settings?.ElasticGrip == true ? BodyGeometry.ShoulderRig : new());
        Geometry.Validate();
        Settings = settings ?? new();
        Settings.Validate();
        var region = world.RegionAt(Geometry, start, 0);
        scene = new(start, region.Area, Geometry, Settings);
        body = scene.Read();
        if (Bottom.Y >= region.Area.Bottom - 0.05)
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
    public double Interpolation => Math.Clamp((wallTime - time) / Settings.TimeStep, 0, 1);
    public long Steps { get; private set; }
    public event Action<PhysicsStepObservation>? StepObserved;
    public event Action<PhysicsEvent, PhysicsState>? EventObserved;
    public long DiscardedEvents { get; private set; }
    public long DiscardedPointerSamples { get; private set; }
    public int PendingPointerSamples => pointerSamples.Count;
    public Dip? LatestPointer => grab.HasValue ? latest.Position : null;
    public double? InputAgeMs => grab.HasValue ? Math.Max(0, time - pointer.Time) * 1000 : null;
    public Dip? JointTarget => scene.GripTarget;
    public Contact? LastHit => lastHit;

    public void SetSettings(PhysicsSettings settings)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        settings.Validate();
        if (settings == Settings)
            return;
        var stepChanged = settings.TimeStep != Settings.TimeStep;
        Settings = settings;
        scene.SetSettings(settings);
        body = scene.Read();
        Current = Snapshot();
        if (stepChanged && clockStarted)
        {
            time = wallTime;
            Previous = Current;
        }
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
        ObjectDisposedException.ThrowIf(disposed, this);
        CheckTime(now);
        ChangeWorld(snapshot);
        if (!clockStarted)
        {
            ResetClock(now);
            return 0;
        }

        wallTime = now;
        var dt = Settings.TimeStep;
        if (now - time > (MaxStepsPerUpdate + 1) * dt)
        {
            time = now - MaxStepsPerUpdate * dt;
            if (grab.HasValue)
            {
                // Skip only stale input. Keep the final catch-up window time-aligned.
                while (pointerSamples.TryPeek(out var sample) && sample.Time <= time)
                {
                    pointer = pointerSamples.Dequeue();
                    DiscardedPointerSamples++;
                }
            }
            Previous = Current;
            Publish(PhysicsEventKind.TimeDiscontinuity);
        }

        var count = 0;
        while (count < MaxStepsPerUpdate && time + dt <= now + 1e-10)
        {
            var start = time;
            time += dt;
            Previous = Current;
            Tick(start, dt);
            Current = Snapshot();
            count++;
            Steps++;
            StepObserved?.Invoke(new(Steps, time, Current, scene.GripTarget,
                grab is { } at ? at + Down * Settings.RestLength : null,
                grab.HasValue ? latest.Position : null, grab.HasValue ? pointer.Time : null,
                lastHit, scene.AngularLimit, scene.CursorLimit, GripLocal,
                grab.HasValue ? scene.TransferProgress : null));
        }
        return count;
    }

    public void ResetClock(double now)
    {
        CheckTime(now);
        time = wallTime = now;
        clockStarted = true;
        pointerSamples.Clear();
        velocityExpires = 0;
        if (grab.HasValue)
            pointer = latest = new(now, latest.Position);
        Previous = Current;
    }

    public bool BeginGrab(Dip at) => BeginGrab(at, null);

    internal bool BeginGrab(Dip at, Dip? local)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var collar = AttachmentAt(local ?? Geometry.Collar).Position;
        if (grab.HasValue || !at.IsPosition || (local == null && (at - collar).Length > Settings.MaxLength))
            return false;
        grab = at;
        pointer = latest = new(wallTime, at);
        pointerSamples.Clear();
        heldSeconds = 0;
        measuredVelocity = default;
        velocityExpires = 0;
        takeupOffset = collar - at;
        filteredTarget = collar;
        var pressedLocal = local ?? Geometry.Collar;
        scene.BeginGrip(Settings.ElasticGrip ? at : collar, pressedLocal, local.HasValue && Settings.ElasticGrip ? 10 : 0);
        body = scene.Read();
        localSurface = null;
        supportId = null;
        contact = null;
        contactSeconds = sinceLanding = 0;
        feedback.TrackTurn(body.Angle, false);
        stage = LandingStage.None;
        ChangePhase(BodyPhase.Held);
        Publish(PhysicsEventKind.GrabStarted);
        Current = Previous = Snapshot();
        return true;
    }

    public bool SamplePointer(double timestamp, Dip position)
    {
        if (!grab.HasValue)
            return false;
        if (!double.IsFinite(timestamp) || timestamp < latest.Time || timestamp > 1e9)
            return false;
        if (!position.IsPosition)
            return false;
        if (pointerSamples.Count >= 1024)
        {
            pointerSamples.Dequeue();
            DiscardedPointerSamples++;
        }
        latest = new(timestamp, position);
        pointerSamples.Enqueue(latest);
        return true;
    }

    public bool Release(CancelReason reason = CancelReason.None)
    {
        if (!grab.HasValue)
            return false;
        scene.EndGrip();
        // Removing the joint is the only handoff. No controller impulse, velocity reset, or orientation change.
        body = scene.Read();
        if (Settings.DropMode == DropMode.Local)
        {
            var targetY = Math.Clamp(Bottom.Y + Settings.LocalDrop * Geometry.SizeScale, world.Bounds.Top, world.Bounds.Bottom);
            if (targetY < world.Bounds.Bottom)
                localSurface = new(WorldSnapshot.LocalId, world.Bounds.Left, world.Bounds.Right, targetY);
        }

        stage = LandingStage.Falling;
        grab = null;
        pointerSamples.Clear();
        supportId = null;
        contact = null;
        contactSeconds = sinceLanding = 0;
        ChangePhase(BodyPhase.Airborne);
        Publish(reason == CancelReason.None ? PhysicsEventKind.Released : PhysicsEventKind.GrabCancelled, reason);
        Current = Snapshot();
        return true;
    }

    public PhysicsPose SamplePose(double? renderTime = null)
    {
        var alpha = renderTime is { } elapsed && double.IsFinite(elapsed)
            ? Math.Clamp((elapsed - time) / Settings.TimeStep, 0, 1)
            : Interpolation;
        var p = Previous.Center + (Current.Center - Previous.Center) * alpha;
        var a = Previous.Angle + (Current.Angle - Previous.Angle) * alpha;
        if (grab.HasValue || Current.Phase is BodyPhase.Airborne or BodyPhase.Landing)
        {
            // Keep the same presentation clock through release and bounce. Never feed prediction into simulation.
            var residual = alpha * Settings.TimeStep;
            a = Current.Angle + Current.AngularVelocity * residual;
            var predicted = Current.Center + Current.Velocity * residual;
            p = scene.ConstrainPose(world, predicted, a);
            if (grab.HasValue && !Settings.ElasticGrip)
                p = LimitGrip(p, a, latest.Position);
        }
        return new(p, a, grab.HasValue ? latest.Position : null, p + GripLocal.Rotate(a),
            Geometry.Extreme(p, a, Down)) { LegShear = legShear, FabricLimit = Settings.MaxLength };
    }

    // Project the collar onto the reach limit, keeping the body inside the arena.
    // At an unreachable corner the pointer stays exact and the wall takes priority.
    private Dip LimitGrip(Dip center, double angle, Dip anchor)
    {
        var target = anchor - GripLocal.Rotate(angle);
        var delta = center - target;
        var distance = delta.Length;
        if (distance <= Settings.MaxLength)
            return center;
        var limited = Geometry.InsideBounds(world.Bounds, target + delta * (Settings.MaxLength / distance), angle);
        return (limited - target).Length <= Settings.MaxLength + 1e-6
            ? limited : Geometry.InsideBounds(world.Bounds, target, angle);
    }

    private void Tick(double stepStart, double dt)
    {
        var before = body;
        Dip? target = null;
        if (grab.HasValue)
        {
            heldSeconds += dt;
            grab = ReadPointer();
            var blend = Math.Clamp(heldSeconds / 0.13, 0, 1);
            var extension = Math.Clamp(heldSeconds / 0.22, 0, 1);
            extension *= extension * (3 - 2 * extension);
            scene.TetherLength = Settings.ElasticGrip ? Settings.RestLength * extension : 0;

            if (Settings.ElasticGrip)
            {
                // The hand is the spring endpoint. Only the body carries momentum.
                target = grab.Value;
            }
            else
            {
                var destination = grab.Value + takeupOffset * (1 - blend) + Down * (Settings.RestLength * blend);
                filteredTarget += (destination - filteredTarget) * (1 - Math.Exp(-dt / Settings.PointerSmoothing));
                target = filteredTarget;
            }
        }

        var recover = 0.0;
        var groundedDrive = 0.0;
        if (supportId is not null && phase != BodyPhase.Held)
        {
            var upright = Math.IEEERemainder(body.Angle, Math.Tau);
            var relative = body.Velocity - (contact?.SurfaceVelocity ?? default);
            if (phase != BodyPhase.Supported && contactSeconds > 0.085 && Math.Abs(body.Omega) < 4.5 &&
                relative.Length < 105 && (Math.Abs(upright) > 0.018 || Math.Abs(body.Omega) > 0.12))
                recover = Math.Clamp(-upright * 165 - body.Omega * 29, -230, 230);
            if (phase == BodyPhase.Recovering && Math.Abs(upright) < 0.26 && Math.Abs(relative.X) > 4)
                groundedDrive = Math.Clamp(-relative.X * 11, -500, 500);
            if (phase == BodyPhase.Supported && (desiredGroundSpeed != 0 || Math.Abs(relative.X) > 20))
                groundedDrive = Math.Clamp((desiredGroundSpeed - relative.X) * 13, -1500, 1500);
        }

        scene.Step(world, localSurface, stepStart, dt, target, recover, groundedDrive, heldSeconds,
            time <= velocityExpires ? measuredVelocity : default);
        body = scene.Read();
        if (!Settings.ElasticGrip && grab is { } anchor)
        {
            var corrected = LimitGrip(body.Center, body.Angle, anchor);
            if (corrected != body.Center)
            {
                scene.MoveInsideBounds(corrected);
                body = scene.Read();
                // Constrain the spring only along blocked axes. Preserve tangential motion.
                var arm = GripLocal.Rotate(body.Angle);
                filteredTarget = Geometry.InsideBounds(world.Bounds, filteredTarget - arm, body.Angle) + arm;
            }
        }
        acceleration = (body.Velocity - before.Velocity) / dt;
        angularAcceleration = (body.Omega - before.Omega) / dt;

        var collision = scene.StrongestHit();
        lastHit = collision?.Contact;
        if (collision is { Contact.ImpactSpeed: >= 120 } hit)
            Publish(PhysicsEventKind.Impact, impact: hit.Contact);

        if (!grab.HasValue)
            UpdateLanding(scene.GroundContact(), collision is { IsGround: true } tracked ? tracked.Contact : null, dt);

        var free = phase is BodyPhase.Held or BodyPhase.Airborne || stage == LandingStage.Bouncing;
        var turn = feedback.TrackTurn(body.Angle, free);
        if (turn != 0)
            Publish(PhysicsEventKind.FullTurn, turn: turn);
        if (feedback.UpdateDizziness(body.Omega, free, Settings, dt))
            Publish(PhysicsEventKind.ReactionChanged);

        var equilibrium = Down * Settings.RestLength - GripLocal;
        var lean = grab is { } point ? body.Center - point - equilibrium : default;
        poseSignals = feedback.UpdatePose(body.Velocity, lean, Stretch(), grab.HasValue, dt);
        AdvanceLegs(dt);
    }

    private void AdvanceLegs(double dt)
    {
        // A damped flex mode driven by the lateral acceleration of the lower body.
        // Gravity alone does not bend a freely falling body. Implicit Euler remains
        // stable when Preview switches the fixed rate between 30 and 120 Hz.
        var lateral = (acceleration - Down * Settings.Gravity).Rotate(-body.Angle).X
            - angularAcceleration * Geometry.Foot.Y * .5;
        var target = grab.HasValue ? -.09 * Math.Tanh(lateral / 6500) : 0;
        const double frequency = 28;
        var k = frequency * frequency;
        shearVelocity = (shearVelocity + dt * k * (target - legShear)) / (1 + dt * (1.7 * frequency + dt * k));
        legShear = Math.Clamp(legShear + shearVelocity * dt, -.10, .10);
        if (!grab.HasValue && Math.Abs(legShear) + Math.Abs(shearVelocity) < 1e-4)
            legShear = shearVelocity = 0;
    }

    private Dip ReadPointer()
    {
        var previous = pointer;
        while (pointerSamples.TryPeek(out var sample) && sample.Time <= time + 1e-10)
            pointer = pointerSamples.Dequeue();

        // Estimate on the full packet consumed by this tick, not on two adjacent
        // USB events. Hold the estimate only until the next sample is due.
        var elapsed = pointer.Time - previous.Time;
        if (elapsed > 1e-6 && elapsed <= .1)
        {
            measuredVelocity = (pointer.Position - previous.Position) / elapsed;
            velocityExpires = pointer.Time + Math.Clamp(elapsed, Settings.TimeStep, 1.0 / 30);
        }
        else if (elapsed > .1 || pointer.Position != previous.Position)
            velocityExpires = 0;

        // Only use samples available at the step's own timestamp. A faster display
        // must not change the path by revealing a later event to the interpolator.
        if (Settings.ElasticGrip) return pointer.Position;
        if (pointerSamples.TryPeek(out var next) && next.Time > pointer.Time && next.Time - pointer.Time <= 0.10)
        {
            var alpha = Math.Clamp((time - pointer.Time) / (next.Time - pointer.Time), 0, 1);
            return pointer.Position + (next.Position - pointer.Position) * alpha;
        }
        return pointer.Position;
    }

    private void UpdateLanding(Contact? ground, Contact? impact, double dt)
    {
        if (phase == BodyPhase.Airborne && (impact ?? ground) is { } landing)
        {
            contact = landing;
            sinceLanding = 0;
            stage = LandingStage.Cushioning;
            ChangePhase(BodyPhase.Landing);
            Publish(PhysicsEventKind.ContactBegin);
        }
        if (ground is not { } found)
        {
            supportId = null;
            contactSeconds = 0;
            sinceLanding += dt;
            if (phase == BodyPhase.Landing && sinceLanding < 0.36)
                stage = LandingStage.Bouncing;
            else
            {
                var gap = NearestY(Bottom) - Bottom.Y;
                stage = body.Velocity.Y >= 0 && gap <= 26 ? LandingStage.Preparing : LandingStage.Falling;
                contact = null;
                ChangePhase(BodyPhase.Airborne);
            }
            return;
        }

        sinceLanding = 0;
        supportId = found.SurfaceId;
        contactSeconds += dt;
        var retained = contact ?? found;
        contact = found with { ImpactSpeed = retained.ImpactSpeed, Intensity = retained.Intensity };
        if (phase == BodyPhase.Supported)
            return;

        if (body.Velocity.Y - found.SurfaceVelocity.Y < -30)
            stage = LandingStage.Bouncing;
        else if (phase == BodyPhase.Landing && contactSeconds <= 0.08)
            stage = LandingStage.Cushioning;
        else if (contactSeconds > 0.08 && phase == BodyPhase.Landing)
        {
            stage = LandingStage.Recovering;
            ChangePhase(BodyPhase.Recovering);
        }
        else if (phase == BodyPhase.Recovering)
            stage = LandingStage.Recovering;
        if (contactSeconds < 0.22 || phase != BodyPhase.Recovering ||
            (body.Velocity - found.SurfaceVelocity).Length > 16 || Math.Abs(body.Omega) > 0.25 ||
            Math.Abs(Math.IEEERemainder(body.Angle, Math.Tau)) > 0.11)
            return;

        stage = LandingStage.Stable;
        ChangePhase(BodyPhase.Supported);
        Publish(PhysicsEventKind.Settled);
    }

    private double NearestY(Dip foot)
    {
        var y = world.RegionAt(Geometry, body.Center, body.Angle).Area.Bottom;
        if (localSurface is { } local && local.Contains(foot.X) && local.Y >= foot.Y)
            y = Math.Min(y, local.Y);
        foreach (var source in world.Platforms)
        {
            var surface = world.At(source, time);
            if (surface.Contains(foot.X) && surface.Y >= foot.Y && surface.Y >= world.Bounds.Top)
                y = Math.Min(y, surface.Y);
        }
        return y;
    }

    private void ChangeWorld(WorldSnapshot snapshot)
    {
        if (ReferenceEquals(world, snapshot))
            return;
        var topology = snapshot.Topology != world.Topology;
        var resized = snapshot.Bounds != world.Bounds || world.MultiDisplay || snapshot.MultiDisplay;
        world = snapshot;
        if (topology || resized)
        {
            localSurface = null;
            scene.SetBounds(world.RegionAt(Geometry, body.Center, body.Angle).Area);
            body = scene.Read();
            Current = Previous = Snapshot();
        }
    }

    private Dip Bottom => Geometry.Extreme(body.Center, body.Angle, Down);
    private Attachment AttachmentAt(Dip local)
    {
        var offset = local.Rotate(body.Angle);
        return new(body.Center + offset, body.Velocity + offset.Perpendicular() * body.Omega);
    }

    private double Length() => grab is { } point ? (AttachmentAt(GripLocal).Position - point).Length : 0;
    private double Stretch() => Math.Clamp((Length() - Settings.RestLength) / Settings.StretchLimit, 0, 1);

    private PhysicsState Snapshot() => new(body.Center, body.Velocity, acceleration, body.Angle, body.Omega, angularAcceleration,
        Settings.Inertia * angularAcceleration, Settings.Inertia * body.Omega, phase, stage, grab, AttachmentAt(GripLocal),
        AttachmentAt(Geometry.Head), AttachmentAt(Geometry.Foot), AttachmentAt(Geometry.Hair), AttachmentAt(Geometry.LeftHand),
        AttachmentAt(Geometry.RightHand), scene.GripForce, Length(), Stretch(), contact, supportId, feedback.Dizziness,
        feedback.Reaction, feedback.Clockwise, feedback.Counterclockwise, feedback.Consecutive, poseSignals, !body.Awake) { LegShear = legShear };

    private void CheckTime(double now)
    {
        if (!double.IsFinite(now) || now < wallTime || now > 1e9)
            throw new ArgumentOutOfRangeException(nameof(now));
    }

    private void ChangePhase(BodyPhase next)
    {
        if (phase == next)
            return;
        phase = next;
        Publish(PhysicsEventKind.PhaseChanged);
    }

    private void Publish(PhysicsEventKind kind, CancelReason reason = CancelReason.None, int turn = 0, Contact? impact = null)
    {
        if (events.Count == 256)
        {
            events.Dequeue();
            DiscardedEvents++;
        }
        var value = new PhysicsEvent(kind, time, phase, impact ?? contact, reason, feedback.Reaction, turn);
        events.Enqueue(value);
        EventObserved?.Invoke(value, Snapshot());
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
    }

    private readonly record struct PointerSample(double Time, Dip Position);
}
