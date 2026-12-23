namespace MiniNastya.Core.Physics;

public enum DropMode { Local, World }

public sealed record PhysicsSettings
{
    public const double DefaultStep = 1.0 / 60;

    public static PhysicsSettings Interactive { get; } = new()
    {
        TimeStep = 1.0 / 120,
        DragFrequency = 6.5,
        DragDamping = 0.6,
        Inertia = 3000,
        AngularDamping = 3.8,
        LinearSpeedLimit = 5200,
        MaxDragForce = 65000,
        RestLength = 48,
        StretchLimit = 100,
        ElasticGrip = true,
        TransferToCollar = true,
        PointerSmoothing = 0.016
    };

    public bool ElasticGrip { get; init; }
    public bool TransferToCollar { get; init; }
    public double PointerSmoothing { get; init; } = 0.032;
    public double Mass { get; init; } = 1;
    public double Inertia { get; init; } = 1250;
    public double Gravity { get; init; } = 1350;
    public double LinearDamping { get; init; } = 0.28;
    public double AngularDamping { get; init; } = 1.80;
    public double DragFrequency { get; init; } = 4;
    public double DragDamping { get; init; } = 0.72;
    public double MaxDragForce { get; init; } = 22_000;
    public double RestLength { get; init; } = 46;
    public double StretchLimit { get; init; } = 106;
    public double Friction { get; init; } = 0.65;
    public double Restitution { get; init; } = 0.23;
    public double LocalDrop { get; init; } = 32;
    public double LinearSpeedLimit { get; init; } = 2500;
    public double AngularSpeedLimit { get; init; } = 33;
    public double TimeStep { get; init; } = DefaultStep;
    public int SubSteps { get; init; } = 4;
    public double DragThreshold { get; init; } = 6;
    public double DizzinessGain { get; init; } = 0.26;
    public double DizzinessRecovery { get; init; } = 0.12;
    public double SurprisedAt { get; init; } = 0.20;
    public double LightDizzyAt { get; init; } = 0.40;
    public double DizzyAt { get; init; } = 0.60;
    public double RestAt { get; init; } = 0.80;
    public double ReactionHysteresis { get; init; } = 0.035;
    public DropMode DropMode { get; init; } = DropMode.World;
    public double MaxLength => RestLength + StretchLimit;

    public void Validate()
    {
        Range(PointerSmoothing, 0.001, 0.1, nameof(PointerSmoothing));
        Range(Mass, 0.4, 4, nameof(Mass));
        Range(Inertia, 450, 4500, nameof(Inertia));
        Range(Gravity, 200, 2400, nameof(Gravity));
        Range(LinearDamping, 0, 3, nameof(LinearDamping));
        Range(AngularDamping, 0.15, 5, nameof(AngularDamping));
        Range(DragFrequency, 1.5, 12, nameof(DragFrequency));
        Range(DragDamping, 0.20, 1.50, nameof(DragDamping));
        Range(MaxDragForce, 2000, 65000, nameof(MaxDragForce));
        Range(RestLength, 0, 75, nameof(RestLength));
        Range(StretchLimit, 30, 150, nameof(StretchLimit));
        Range(Friction, 0, 1, nameof(Friction));
        Range(Restitution, 0, 0.6, nameof(Restitution));
        Range(LocalDrop, 15, 50, nameof(LocalDrop));
        Range(LinearSpeedLimit, 500, 6000, nameof(LinearSpeedLimit));
        Range(AngularSpeedLimit, 8, 40, nameof(AngularSpeedLimit));
        Range(TimeStep, 1.0 / 120, 1.0 / 30, nameof(TimeStep));
        Range(SubSteps, 2, 8, nameof(SubSteps));
        Range(DragThreshold, 2, 16, nameof(DragThreshold));
        Range(DizzinessGain, 0.05, 0.6, nameof(DizzinessGain));
        Range(DizzinessRecovery, 0.025, 0.5, nameof(DizzinessRecovery));
        Range(ReactionHysteresis, 0.01, 0.075, nameof(ReactionHysteresis));
        Range(SurprisedAt, ReactionHysteresis, 1, nameof(SurprisedAt));
        Range(LightDizzyAt, SurprisedAt + ReactionHysteresis, 1, nameof(LightDizzyAt));
        Range(DizzyAt, LightDizzyAt + ReactionHysteresis, 1, nameof(DizzyAt));
        Range(RestAt, DizzyAt + ReactionHysteresis, 1, nameof(RestAt));
        if (!Enum.IsDefined(DropMode))
            throw new ArgumentOutOfRangeException(nameof(DropMode));
    }

    private static void Range(double value, double min, double max, string name)
    {
        if (!(value >= min && value <= max))
            throw new ArgumentOutOfRangeException(name, value, $"Expected [{min}, {max}].");
    }
}
