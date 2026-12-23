namespace MiniNastya.Core.Physics;

public enum BodyPhase { Supported, Held, Airborne, Landing, Recovering }
public enum LandingStage { None, Falling, Preparing, Bouncing, Cushioning, Recovering, Stable }
public enum Reaction { Playful, Surprised, LightDizzy, Dizzy, NeedsRest }
public enum LeanDirection { Neutral, Right, DownRight, Down, DownLeft, Left, UpLeft, Up, UpRight }
public enum TensionBand { Light, Medium, Strong }
public enum PhysicsEventKind
{
    GrabStarted, Released, GrabCancelled, PhaseChanged, ContactBegin, Impact, Settled, FullTurn, ReactionChanged,
    TimeDiscontinuity
}
public enum CancelReason { None, LostCapture, FocusLost, Suspended, TopologyChanged, PointerDiscontinuity, Unreachable }

public readonly record struct PoseSignals(Dip Motion, Dip Lean, LeanDirection Direction, TensionBand Tension);

// Position and velocity of an attachment on the rigid body. Consumers can simulate local lag independently.
public readonly record struct Attachment(Dip Position, Dip Velocity);
public readonly record struct Contact(string SurfaceId, Dip Point, double ImpactSpeed, double Intensity, Dip SurfaceVelocity)
{
    // Outward from the obstacle, in world axes. A level floor points up (0, -1).
    public Dip Normal { get; init; }
}

public readonly record struct PhysicsEvent(PhysicsEventKind Kind, double Time, BodyPhase Phase,
    Contact? Contact = null, CancelReason Reason = CancelReason.None, Reaction Reaction = Reaction.Playful, int Turn = 0);

public readonly record struct PhysicsState(
    Dip Center, Dip Velocity, Dip Acceleration, double Angle, double AngularVelocity, double AngularAcceleration,
    double Torque, double AngularMomentum, BodyPhase Phase, LandingStage Stage, Dip? Grab, Attachment Collar,
    Attachment Head, Attachment Foot, Attachment Hair, Attachment LeftHand, Attachment RightHand, Dip ClothForce,
    double ClothLength, double Stretch, Contact? Contact, string? SupportId, double Dizziness, Reaction Reaction,
    long ClockwiseTurns, long CounterclockwiseTurns, int ConsecutiveTurns, PoseSignals Pose, bool Sleeping)
{
    // Tangent of the lower body's small relative bend. Render only, never a collider.
    public double LegShear { get; init; }
    public double ResidualSpeed => Velocity.Length;
    public double RenderAngle => Math.IEEERemainder(Angle, Math.Tau);
}

public readonly record struct PhysicsPose(Dip Center, double Angle, Dip? Grab, Dip Collar, Dip ContactPoint)
{
    public double LegShear { get; init; }
    public double FabricLimit { get; init; }
}

public readonly record struct PhysicsStepObservation(long Step, double Time, PhysicsState State, Dip? JointTarget,
    Dip? RestTarget, Dip? LatestPointer, double? PointerTime, Contact? Hit, bool AngularLimit, bool CursorLimit,
    Dip LocalAnchor, double? TakeUpProgress);

internal sealed class MotionFeedback
{
    private Dip motion;
    private Dip lean;
    private LeanDirection direction;
    private TensionBand tension;
    private double turnOrigin;
    private double extreme;
    private int turnDirection;
    private double fastSeconds;
    private double quietSeconds;
    private int fastDirection;
    private double timeSinceFast;
    private double reversal;
    private int consecutiveTurns;

    internal long Clockwise { get; private set; }
    internal long Counterclockwise { get; private set; }
    internal int Consecutive => consecutiveTurns;
    internal double Dizziness { get; private set; }
    internal Reaction Reaction { get; private set; }

    internal int TrackTurn(double angle, bool enabled)
    {
        if (!enabled)
        {
            turnOrigin = extreme = angle;
            turnDirection = consecutiveTurns = 0;
            return 0;
        }

        // A swing back starts at the extremum, never at the previous wrap boundary.
        var fromExtreme = angle - extreme;
        if (turnDirection == 0 && fromExtreme != 0)
            turnDirection = Math.Sign(fromExtreme);
        if (fromExtreme * turnDirection > 0)
            extreme = angle;
        else if (fromExtreme * turnDirection < -0.16)
        {
            turnOrigin = extreme;
            extreme = angle;
            turnDirection = -turnDirection;
            consecutiveTurns = 0;
        }

        if ((angle - turnOrigin) * turnDirection < Math.Tau)
            return 0;
        turnOrigin += turnDirection * Math.Tau;
        consecutiveTurns++;
        if (turnDirection > 0)
            Clockwise++;
        else
            Counterclockwise++;
        return turnDirection;
    }

    internal bool UpdateDizziness(double omega, bool airborne, PhysicsSettings settings, double dt)
    {
        var speed = airborne ? Math.Abs(omega) : 0;
        var intensity = Math.Clamp((speed - 4.5) / 11, 0, 1);
        timeSinceFast += dt;
        reversal = Math.Max(0, reversal - dt * 2.5);
        if (intensity > 0)
        {
            var sign = Math.Sign(omega);
            if (fastDirection != 0 && sign != fastDirection && timeSinceFast < 0.30)
                reversal = Math.Min(1, intensity * 2);
            fastDirection = sign;
            timeSinceFast = 0;
            quietSeconds = 0;
            fastSeconds += dt;
            var duration = Math.Clamp((fastSeconds - 0.12) / 0.7, 0, 1);
            var turns = Math.Min(consecutiveTurns, 6);
            Dizziness = Math.Min(1, Dizziness + settings.DizzinessGain * dt * intensity * duration *
                (0.50 + 0.14 * turns + 0.22 * reversal));
        }
        else
        {
            quietSeconds += dt;
            if (quietSeconds > 0.45)
                fastSeconds = 0;
            Dizziness = Math.Max(0, Dizziness - settings.DizzinessRecovery * dt);
        }

        ReadOnlySpan<double> thresholds = [settings.SurprisedAt, settings.LightDizzyAt, settings.DizzyAt, settings.RestAt];
        var level = (int)Reaction;
        while (level < thresholds.Length && Dizziness >= thresholds[level])
            level++;
        while (level > 0 && Dizziness <= thresholds[level - 1] - settings.ReactionHysteresis)
            level--;
        if (level == (int)Reaction)
            return false;
        Reaction = (Reaction)level;
        return true;
    }

    internal PoseSignals UpdatePose(Dip velocity, Dip offset, double stretch, bool held, double dt)
    {
        var blend = 1 - Math.Exp(-dt * 19);
        motion += (velocity - motion) * blend;
        lean += (offset - lean) * blend;
        var length = lean.Length;
        if (!held || length < 4)
            direction = LeanDirection.Neutral;
        else if (length > 7 || direction != LeanDirection.Neutral)
        {
            var heading = Math.Atan2(lean.Y, lean.X);
            var sector = Math.PI / 4;
            if (direction == LeanDirection.Neutral ||
                Math.Abs(Math.IEEERemainder(heading - ((int)direction - 1) * sector, Math.Tau)) > sector / 2 + 0.11)
            {
                var index = (int)Math.Round(heading / sector);
                direction = (LeanDirection)(1 + (index + 8) % 8);
            }
        }

        if (!held || stretch < 0.27)
            tension = TensionBand.Light;
        else if (stretch > 0.73)
            tension = TensionBand.Strong;
        else if ((tension == TensionBand.Light && stretch > 0.36) ||
                 (tension == TensionBand.Strong && stretch < 0.64))
            tension = TensionBand.Medium;

        return new(motion, held ? lean : default, direction, tension);
    }
}
