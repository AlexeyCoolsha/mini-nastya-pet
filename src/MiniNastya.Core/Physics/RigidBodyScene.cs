namespace MiniNastya.Core.Physics;

// One rigid body in screen coordinates. All lengths are DIP, time is in seconds.
internal sealed class RigidBodyScene(Dip start, Arena bounds, BodyGeometry geometry, PhysicsSettings settings)
{
    internal readonly record struct Kinematics(Dip Center, Dip Velocity, double Angle, double Omega, bool Awake);
    internal readonly record struct Collision(Contact Contact, bool IsGround);
    private static readonly Dip Down = new(0, 1), Right = new(1, 0);
    private Dip center = geometry.InsideBounds(bounds, start, 0), velocity;
    // Conservative radius for all orientations. Near any boundary use the exact contact points.
    private readonly double extent = Math.Max(
        Math.Max(geometry.Head.Length, geometry.CapsuleHeel.Length) + geometry.Radius,
        Math.Max(geometry.LeftSole.Length, geometry.RightSole.Length) + geometry.FootRadius);
    private double angle, omega, quietTime;
    private Contact? ground;
    private Collision? hit;
    internal Dip? GripTarget { get; private set; }
    internal Dip GripForce { get; private set; }
    internal bool AngularLimit { get; private set; }
    internal bool CursorLimit { get; private set; }
    internal Dip ConstrainPose(WorldSnapshot world, Dip desired, double orientation)
    {
        if (desired.X - extent >= bounds.Left && desired.X + extent <= bounds.Right &&
            desired.Y - extent >= bounds.Top && desired.Y + extent <= bounds.Bottom) return desired;
        var area = world.MultiDisplay ? world.RegionAt(geometry, desired, orientation).Area : bounds;
        return geometry.InsideBounds(area, desired, orientation);
    }

    internal Kinematics Read() => new(center, velocity, angle, omega, quietTime < 0.35);
    internal Contact? GroundContact() => ground;
    internal Collision? StrongestHit() => hit;
    internal void SetSettings(PhysicsSettings value)
    {
        settings = value;
        LimitSpeed();
    }

    internal double TetherLength { get; set; }
    internal Dip GripLocal { get; private set; }
    private Dip pressedLocal, gripCorrection, anchorVelocity;
    private double transferDuration;
    internal double TransferProgress { get; private set; }

    internal void BeginGrip(Dip point, Dip local, double minimumArm)
    {
        GripLocal = pressedLocal = local;
        var radius = local.Length;
        // Exact center has no radial direction. Bias toward the head in body space.
        var direction = radius > 1e-6 ? local / radius : new Dip(0, -1);
        gripCorrection = settings.TransferToCollar && settings.ElasticGrip
            ? geometry.Collar - local : direction * Math.Max(0, minimumArm - radius);
        // Long transfers (e.g. from a shoe) take longer. No retargeting on button up.
        transferDuration = settings.TransferToCollar ? Math.Clamp(gripCorrection.Length / 350, .16, .30) : .1;
        TransferProgress = gripCorrection.Length < 1e-6 ? 1 : 0;
        anchorVelocity = default;
        GripTarget = point;
        fastVelocity = slowVelocity = default;
        brakeWeight = 0;
        arc = accumulatedTurn = 0;
        quietTime = 0;
    }

    private void AdjustGrip(double elapsed)
    {
        var t = Math.Clamp(elapsed / transferDuration, 0, 1);
        TransferProgress = gripCorrection.Length < 1e-6 ? 1 : t * t * (3 - 2 * t);
        GripLocal = pressedLocal + gripCorrection * TransferProgress;
        // Local sliding speed only enters the dashpot, never the body's release velocity.
        anchorVelocity = gripCorrection * (6 * t * (1 - t) / transferDuration);
    }
    internal void EndGrip()
    {
        GripTarget = null;
        GripForce = default;
    }

    internal void SetBounds(Arena value)
    {
        bounds = value;
        MoveInsideBounds(center);
    }

    internal void MoveInsideBounds(Dip desired)
    {
        var next = geometry.InsideBounds(bounds, desired, angle);
        var delta = next - center;
        velocity = new(delta.X * velocity.X < 0 ? 0 : velocity.X, delta.Y * velocity.Y < 0 ? 0 : velocity.Y);
        center = next;
    }

    // The lag between two filtered velocities estimates signed curvature over time.
    // Straight pulls have zero cross product, even on reversal.
    private Dip fastVelocity, slowVelocity;
    private double accumulatedTurn, brakeWeight, arc;

    private double OrbitAcceleration(Dip speed, double dt)
    {
        const double lag = 0.09;
        // A remote desktop warp must not populate the velocity filter for several frames.
        fastVelocity += (speed.Limited(settings.LinearSpeedLimit * 2) - fastVelocity) * (1 - Math.Exp(-dt / 0.035));
        slowVelocity += (fastVelocity - slowVelocity) * (1 - Math.Exp(-dt / lag));
        var magnitude = slowVelocity.Length;
        var rate = Dip.Cross(slowVelocity, fastVelocity) / (lag * Math.Max(3600, magnitude * magnitude));
        // Require a sustained arc so a single right-angle drag cannot trigger spin.
        // A collinear reversal has large acceleration but sweeps no area.
        // Track the recent signed arc separately from the compact-orbit assist.
        var curvature = Math.Clamp(rate, -16, 16) * Math.Clamp(magnitude / 60, 0, 1);
        arc = arc * Math.Exp(-dt / .22) + curvature * dt;
        if (brakeWeight > .85 || magnitude < 24 || Math.Abs(rate) < 1.5 || rate * accumulatedTurn < 0)
            accumulatedTurn = 0;
        if (magnitude >= 24 && Math.Abs(rate) >= 1.5)
            accumulatedTurn = Math.Clamp(accumulatedTurn + Math.Clamp(rate, -16, 16) * dt, -3, 3);
        var weight = Math.Clamp(Math.Abs(accumulatedTurn) - 2, 0, 1)
            * Math.Clamp((magnitude - 24) / 28, 0, 1)
            * Math.Clamp((900 - magnitude) / 250, 0, 1)
            * Math.Clamp((Math.Abs(rate) - 1.5) / 2.5, 0, 1);
        // Filter memory is not input. Never spin up after the hand stops.
        weight *= Math.Clamp(speed.Length / 50, 0, 1);
        return weight * Math.Clamp((Math.Clamp(rate, -16, 16) - omega) * 24, -190, 190);
    }

    internal void Step(WorldSnapshot world, Surface? local, double time, double dt, Dip? target,
        double recovery, double drive, double heldSeconds, Dip measuredVelocity)
    {
        hit = null;
        AngularLimit = CursorLimit = false;
        var cursor = GripTarget ?? default;
        var speed = ((target ?? cursor) - cursor) / dt;
        CursorLimit = !settings.ElasticGrip && speed.Length > 6300;
        if (CursorLimit) speed = speed.Limited(6300);
        var braking = target.HasValue && settings.ElasticGrip
            ? Math.Clamp(1 - measuredVelocity.Length / 160, 0, 1) : 0;
        // A single repeated mouse sample should not engage the full brake.
        brakeWeight += (braking - brakeWeight) * (1 - Math.Exp(-dt / .016));
        var assist = target.HasValue && settings.ElasticGrip ? OrbitAcceleration(measuredVelocity, dt) : 0;
        var pointerVelocity = measuredVelocity.Limited(settings.LinearSpeedLimit);
        var h = dt / settings.SubSteps;
        var axial = settings.ElasticGrip && target.HasValue
            ? (1 - Math.Clamp(Math.Abs(arc) / .55, 0, 1)) * Math.Clamp(fastVelocity.Length / 300, 0, 1)
            : 0;
        for (int i = 0; i < settings.SubSteps; i++)
        {
            var incomingSpeed = velocity.Length;
            var nearSupport = world.MultiDisplay || local is not null || !world.Platforms.IsEmpty ||
                center.Y + extent + settings.LinearSpeedLimit * h >= world.Bounds.Bottom;
            var bottom = nearSupport ? geometry.Extreme(center, angle, Down) : default;
            ground = null;
            if (target.HasValue)
            {
                if (TransferProgress < 1) AdjustGrip(heldSeconds - dt + (i + 1) * h);
                Pull(cursor, settings.ElasticGrip ? fastVelocity * (.25 * (1 - braking)) : speed, h, pointerVelocity);
                if (braking > 0) BrakeOrbit(cursor, brakeWeight, h);
                cursor += speed * h;
                GripTarget = settings.ElasticGrip && i + 1 == settings.SubSteps ? target : cursor;
            }
            var drag = settings.LinearDamping + (target.HasValue && settings.ElasticGrip ? 2.1 : 0);
            velocity = (velocity + new Dip(drive, settings.Gravity) * h) / (1 + drag * h);
            // Increase drag progressively near the spin limit, only while held.
            var excess = target.HasValue ? Math.Max(0, Math.Abs(omega) - settings.AngularSpeedLimit * 0.5) : 0;
            // Fabric shear dissipates fast axial swings. This torque can only
            // remove energy, has no target angle and fades on sustained arcs.
            var shear = axial * Math.Max(0, Math.Abs(omega) - 2.5) * 12;
            omega = (omega + (recovery + assist) * h) / (1 + (settings.AngularDamping + excess * 1.5 + shear) * h);
            LimitSpeed(incomingSpeed);
            center += velocity * h;
            angle += omega * h;
            var floor = world.Floor;
            if (world.MultiDisplay)
                (bounds, floor) = world.RegionAt(geometry, center, angle);
            if (center.X - extent <= bounds.Left) Wall("$left", Right, bounds.Left);
            if (center.X + extent >= bounds.Right) Wall("$right", Right * -1, -bounds.Right);
            if (center.Y - extent <= bounds.Top) Wall("$ceiling", Down, bounds.Top);
            if (nearSupport || center.Y + extent >= world.Bounds.Bottom)
                Land(world, local, bottom, time + (i + 1) * h, h, floor);
            // At rest both soles support the body. A single extreme point would
            // alternate between the two soles and inject a small rocking impulse.
            if (target == null && ground is { } support &&
                Math.Abs(Math.IEEERemainder(angle, Math.Tau)) < 0.1 &&
                Math.Abs(omega) < 0.4 && (drive != 0 || (velocity - support.SurfaceVelocity).Length < 18))
            {
                velocity = drive == 0 ? support.SurfaceVelocity : new Dip(velocity.X, support.SurfaceVelocity.Y);
                omega = 0;
                angle = Math.Round(angle / Math.Tau) * Math.Tau;
                center += Down * (support.Point.Y - geometry.Extreme(center, angle, Down).Y);
            }
            LimitSpeed(incomingSpeed);
        }
        quietTime = target == null && ground.HasValue && velocity.Length < 0.5 && Math.Abs(omega) < 0.01
            ? quietTime + dt : 0;
    }

    // Solve the spring at the pressed point in radial and tangential directions.
    // The tangential impulse accelerates both the center and the rotation.
    private void Pull(Dip cursor, Dip dampingReference, double h, Dip pointerVelocity)
    {
        var arm = GripLocal.Rotate(angle);
        var tangent = arm.Perpendicular();
        var frequency = Math.Tau * settings.DragFrequency;
        var stiffness = frequency * frequency;
        var damping = 2 * settings.DragDamping * frequency + h * stiffness;
        var relative = dampingReference - velocity - tangent * omega;
        var stretch = cursor - center - arm;
        if (settings.ElasticGrip)
        {
            // Leave tangential motion free so the body can swing around the cursor.
            var length = stretch.Length;
            GripForce = default;
            if (length < 1e-6) return;
            var axis = stretch / length;
            var lever = Dip.Cross(arm, axis);
            var inverseMass = 1 / settings.Mass + lever * lever / settings.Inertia;
            // Dissipate radial speed as the fabric folds, without a compressive spring.
            // As the seam reaches its strain limit, damp relative to the moving hand.
            // At ordinary loads most of the inertial lag remains.
            var taut = Math.Clamp((length - TetherLength) / settings.StretchLimit, 0, 1);
            var sliding = TransferProgress < 1 ? anchorVelocity.Rotate(angle) : default;
            var radialSpeed = Dip.Dot(relative - sliding + dampingReference * (3 * taut * taut), axis);
            // The radial stopping distance v²/(2a) estimates how much stretch a
            // reversal will consume before the capped force can arrest the slip.
            // Trust the measured hand velocity as that distance or the actual
            // strain grows. Keep a compliant response at ordinary speeds.
            var slip = Dip.Dot(pointerVelocity - velocity - tangent * omega - sliding, axis);
            var stoppingDistance = slip * slip / (2 * inverseMass * settings.MaxDragForce);
            var speedRatio = Math.Sqrt(Math.Min(1, stoppingDistance / settings.StretchLimit));
            radialSpeed += Math.Max(speedRatio, taut * taut) * (slip - radialSpeed);
            // Blend in dissipation across the slack boundary. No stored spring
            // energy below rest length and no singular impulse at the hand.
            var dampingWeight = radialSpeed < 0
                ? Math.Clamp(length / 16, 0, 1)
                : Math.Clamp((length - TetherLength) / 5, 0, 1);
            var pull = stiffness * Math.Max(0, length - TetherLength) + damping * dampingWeight * radialSpeed;
            var tension = pull / ((1 + h * damping) * inverseMass);
            GripForce = axis * Math.Clamp(tension, -settings.MaxDragForce, settings.MaxDragForce);
            Impulse(arm, GripForce * h);
            return;
        }
        var acceleration = (stretch * stiffness + relative * damping) / (1 + h * damping);
        var inertia = settings.Inertia / settings.Mass + Dip.Dot(arm, arm);
        GripForce = ((acceleration - tangent * (Dip.Dot(tangent, acceleration) / inertia))
            * settings.Mass).Limited(settings.MaxDragForce);
        Impulse(arm, GripForce * h);
    }

    // Dissipate excess angular momentum around a stopped hand. Keep slow swings
    // and motion toward a distant hand free of the added tangential drag.
    private void BrakeOrbit(Dip hand, double amount, double h)
    {
        var radius = center - hand;
        var tangent = radius.Perpendicular() / Math.Max(1, radius.Length);
        var sideways = Dip.Dot(velocity, tangent);
        var fast = Math.Clamp((Math.Abs(sideways) - 300) / 400, 0, 1);
        velocity -= tangent * (sideways * (1 - Math.Exp(-amount * fast * 32 * h)));
        var spin = Math.Clamp((Math.Abs(omega) - 4) / 5, 0, 1);
        omega *= Math.Exp(-amount * spin * 32 * h);
    }

    private void Impulse(Dip arm, Dip impulse)
    {
        velocity += impulse / settings.Mass;
        omega += Dip.Cross(arm, impulse) / settings.Inertia;
    }

    private void LimitSpeed(double incomingSpeed = 0)
    {
        var limit = settings.LinearSpeedLimit;
        if (settings.ElasticGrip && GripTarget is { } hand)
        {
            // Reserve the extra speed for stretched tethers. Use the remaining
            // stopping distance to ease back to the normal orbit speed.
            var distance = (hand - center - GripLocal.Rotate(angle)).Length;
            var extra = Math.Max(0, distance - settings.MaxLength);
            var approach = Math.Sqrt(2500 * 2500 + 2 * settings.MaxDragForce / settings.Mass * extra);
            // Do not discard momentum on a fast catch. Allow the spring and drag
            // to slow the body, while preventing further acceleration above the cap.
            limit = Math.Min(limit, Math.Max(incomingSpeed, approach));
        }
        velocity = velocity.Limited(limit);
        AngularLimit |= Math.Abs(omega) > settings.AngularSpeedLimit;
        omega = Math.Clamp(omega, -settings.AngularSpeedLimit, settings.AngularSpeedLimit);
    }

    private void Wall(string id, Dip normal, double plane)
    {
        var point = geometry.Extreme(center, angle, normal * -1);
        var depth = plane - Dip.Dot(point, normal);
        if (depth >= 0)
            Resolve(id, point, normal, depth, default, false);
    }

    private void Land(WorldSnapshot world, Surface? local, Dip previous, double time, double h, Surface surface)
    {
        var point = geometry.Extreme(center, angle, Down);
        if (local != null) Consider(local);
        foreach (var item in world.Platforms) Consider(world.At(item, time));

        void Consider(Surface candidate)
        {
            if (candidate.Y < surface.Y && previous.Y <= candidate.Y - candidate.Velocity.Y * h + 0.5 &&
                candidate.Contains(point.X) && point.Y >= candidate.Y)
                surface = candidate;
        }

        if (point.Y < surface.Y) return;
        Resolve(surface.Id, point, Down * -1, point.Y - surface.Y, surface.Velocity, true);
    }

    private void Resolve(string id, Dip point, Dip normal, double depth, Dip motion, bool floor)
    {
        var arm = point - center;
        center += normal * depth;
        var relative = velocity + arm.Perpendicular() * omega - motion;
        var speed = Math.Max(0, -Dip.Dot(relative, normal));
        var contact = new Contact(id, point + normal * depth, speed, Math.Min(1, speed / 850), motion)
            { Normal = normal };
        if (floor) ground = contact;
        if (hit == null || speed > hit.Value.Contact.ImpactSpeed) hit = new(contact, floor);
        var lever = Dip.Cross(arm, normal);
        var bounce = speed > 70 ? settings.Restitution : 0;
        var impulse = speed * (1 + bounce) / (1 / settings.Mass + lever * lever / settings.Inertia);
        Impulse(arm, normal * impulse);
        var tangent = normal.Perpendicular();
        var slip = Dip.Dot(velocity - motion + arm.Perpendicular() * omega, tangent);
        var radius = Dip.Cross(arm, tangent);
        var friction = settings.Friction * impulse;
        Impulse(arm, tangent * Math.Clamp(-slip / (1 / settings.Mass + radius * radius / settings.Inertia),
            -friction, friction));
    }
}
