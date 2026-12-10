namespace MiniNastya.Core.Physics;

public enum DropMode { Local, World }

public sealed record PhysicsSettings
{
    public double Mass { get; init; } = 1;
    public double Inertia { get; init; } = 1250;
    public double Gravity { get; init; } = 1350;
    public double ClothStiffness { get; init; } = 260;
    public double ClothDamping { get; init; } = 11;
    public double RestLength { get; init; } = 49;
    public double StretchLimit { get; init; } = 54;
    public double AngularDamping { get; init; } = 0.95;
    public double Friction { get; init; } = 0.65;
    public double Restitution { get; init; } = 0.23;
    public double LinearRetention { get; init; } = 0.63;
    public double AngularRetention { get; init; } = 0.73;
    public double LocalDrop { get; init; } = 32;
    public double LinearSpeedLimit { get; init; } = 2500;
    public double AngularSpeedLimit { get; init; } = 26;
    public double DragThreshold { get; init; } = 6;
    public double DizzinessGain { get; init; } = 0.26;
    public double DizzinessRecovery { get; init; } = 0.12;
    public double SurprisedAt { get; init; } = 0.20;
    public double LightDizzyAt { get; init; } = 0.40;
    public double DizzyAt { get; init; } = 0.60;
    public double RestAt { get; init; } = 0.80;
    public double ReactionHysteresis { get; init; } = 0.035;
    public DropMode DropMode { get; init; }
    public double MaxLength => RestLength + StretchLimit;

    public void Validate()
    {
        Range(Mass, 0.4, 4, nameof(Mass));
        Range(Inertia, 450, 4500, nameof(Inertia));
        Range(Gravity, 200, 2400, nameof(Gravity));
        Range(ClothStiffness, 100, 550, nameof(ClothStiffness));
        Range(ClothDamping, 2, 32, nameof(ClothDamping));
        Range(RestLength, 44, 80, nameof(RestLength));
        Range(StretchLimit, 16, 95, nameof(StretchLimit));
        Range(AngularDamping, 0.3, 5, nameof(AngularDamping));
        Range(Friction, 0.1, 1, nameof(Friction));
        Range(Restitution, 0, 0.5, nameof(Restitution));
        Range(LinearRetention, 0.05, 1, nameof(LinearRetention));
        Range(AngularRetention, 0.05, 1, nameof(AngularRetention));
        Range(LocalDrop, 15, 50, nameof(LocalDrop));
        Range(LinearSpeedLimit, 500, 3000, nameof(LinearSpeedLimit));
        Range(AngularSpeedLimit, 8, 36, nameof(AngularSpeedLimit));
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
