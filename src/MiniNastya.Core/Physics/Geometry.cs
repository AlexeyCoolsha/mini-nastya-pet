namespace MiniNastya.Core.Physics;

public readonly record struct Dip(double X, double Y)
{
    internal const double CoordinateLimit = 1_000_000;
    public double Length => Math.Sqrt(X * X + Y * Y);
    public bool IsPosition => Math.Abs(X) <= CoordinateLimit && Math.Abs(Y) <= CoordinateLimit;

    public static Dip operator +(Dip a, Dip b) => new(a.X + b.X, a.Y + b.Y);
    public static Dip operator -(Dip a, Dip b) => new(a.X - b.X, a.Y - b.Y);
    public static Dip operator *(Dip a, double s) => new(a.X * s, a.Y * s);
    public static Dip operator /(Dip a, double s) => a * (1 / s);
    public static double Dot(Dip a, Dip b) => a.X * b.X + a.Y * b.Y;
    public static double Cross(Dip a, Dip b) => a.X * b.Y - a.Y * b.X;
    public Dip Perpendicular() => new(-Y, X);

    public Dip Rotate(double angle)
    {
        var (sin, cos) = Math.SinCos(angle);
        return new(X * cos - Y * sin, X * sin + Y * cos);
    }

    internal Dip Limited(double max)
    {
        var length = Length;
        return length > max ? this * (max / length) : this;
    }
}

public readonly record struct Arena(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
    internal bool IsValid => new Dip(Left, Top).IsPosition && new Dip(Right, Bottom).IsPosition &&
        Width > 0 && Height > 0;
}

public sealed record Surface(string Id, double Left, double Right, double Y, Dip Velocity = default)
{
    internal bool Contains(double x) => x >= Left && x <= Right;

    internal Surface Move(double seconds)
    {
        if (Velocity == default || seconds == 0)
            return this;
        return this with { Left = Left + Velocity.X * seconds, Right = Right + Velocity.X * seconds,
            Y = Y + Velocity.Y * seconds };
    }
}

public sealed class WorldSnapshot
{
    internal const string FloorId = "$floor";
    internal const string LocalId = "$local";
    private readonly Surface[] platforms;
    private readonly List<(Arena Area, Surface Floor)> regions = [];

    // Work areas stay in a single coordinate frame for the whole drag and throw.
    // The overlap of two touching edges creates a corridor. No rectangle bridges
    // diagonally adjacent monitors, task bars or gaps in the virtual desktop.
    public static WorldSnapshot Desktop(IReadOnlyList<Arena> areas, long topology = 0)
    {
        if (areas.Count == 0 || areas.Any(a => !a.IsValid))
            throw new ArgumentException("Expected nonempty work areas.", nameof(areas));
        var world = new WorldSnapshot(new(areas.Min(a => a.Left), areas.Min(a => a.Top),
            areas.Max(a => a.Right), areas.Max(a => a.Bottom)), topology: topology);
        if (areas.Count == 1) return world;
        void Include(Arena rect)
        {
            if (rect.IsValid) world.regions.Add((rect, new(FloorId, rect.Left, rect.Right, rect.Bottom)));
        }
        foreach (var a in areas) Include(a);
        foreach (var a in areas)
        foreach (var b in areas)
        {
            if (Math.Abs(a.Right - b.Left) < 1e-6)
                Include(new(a.Left, Math.Max(a.Top, b.Top), b.Right, Math.Min(a.Bottom, b.Bottom)));
            if (Math.Abs(a.Bottom - b.Top) < 1e-6)
                Include(new(Math.Max(a.Left, b.Left), a.Top, Math.Min(a.Right, b.Right), b.Bottom));
        }
        return world;
    }

    internal bool MultiDisplay => regions.Count != 0;
    internal (Arena Area, Surface Floor) RegionAt(BodyGeometry geometry, Dip point, double angle)
    {
        if (!MultiDisplay) return (Bounds, Floor);
        var best = regions[0];
        var distance = double.PositiveInfinity;
        foreach (var region in regions)
        {
            var delta = geometry.InsideBounds(region.Area, point, angle) - point;
            var cost = Dip.Dot(delta, delta);
            if (cost == 0) return region;
            if (cost >= distance) continue;
            best = region;
            distance = cost;
        }
        return best;
    }

    public WorldSnapshot(Arena bounds, IEnumerable<Surface>? surfaces = null, long topology = 0,
        double referenceTime = 0)
    {
        if (!bounds.IsValid || !double.IsFinite(referenceTime) || referenceTime < 0)
            throw new ArgumentOutOfRangeException(nameof(bounds));
        Bounds = bounds;
        Topology = topology;
        ReferenceTime = referenceTime;
        platforms = (surfaces ?? []).OrderBy(surface => surface.Id, StringComparer.Ordinal).ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var surface in platforms)
        {
            if (string.IsNullOrWhiteSpace(surface.Id) || surface.Id.StartsWith('$') || !ids.Add(surface.Id) ||
                !new Dip(surface.Left, surface.Y).IsPosition || !new Dip(surface.Right, surface.Y).IsPosition ||
                surface.Left >= surface.Right || !(surface.Velocity.Length <= 800))
                throw new ArgumentException("Invalid or duplicate surface.", nameof(surfaces));
        }
        Floor = new(FloorId, bounds.Left, bounds.Right, bounds.Bottom);
    }

    public Arena Bounds { get; }
    public long Topology { get; }
    public double ReferenceTime { get; }
    public Surface Floor { get; }
    public ReadOnlySpan<Surface> Platforms => platforms;

    internal Surface At(Surface surface, double time)
    {
        var delta = time - ReferenceTime;
        var position = surface.Move(Math.Clamp(delta, -0.25, 0.25));
        return delta > 0.25 && position.Velocity != default ? position with { Velocity = default } : position;
    }
}

// Rigid, body-local points in DIP relative to the center of mass. Y points down.
public sealed record BodyGeometry
{
    public static BodyGeometry ShoulderRig { get; } = new() { Collar = new(0, -38.5) };
    public Dip Collar { get; init; } = new(0, -33.5);
    public Dip Head { get; init; } = new(0, -60.5);
    public Dip Foot { get; init; } = new(0, 64.5);
    public Dip Hair { get; init; } = new(0, -48);
    public Dip LeftHand { get; init; } = new(-18, 8);
    public Dip RightHand { get; init; } = new(18, 8);
    public double Radius { get; init; } = 15;
    public double SizeScale { get; init; } = 1;
    public double FootRadius => Math.Min(Radius * 0.45, Foot.Y * 0.2);
    public Dip CapsuleHeel => Foot - new Dip(0, Radius + FootRadius);
    public Dip LeftSole => Foot + new Dip(-FootRadius, -FootRadius);
    public Dip RightSole => Foot + new Dip(FootRadius, -FootRadius);

    internal void Validate()
    {
        if (!(Radius is >= 2 and <= 100) || !(SizeScale is >= 0.25 and <= 3) || !(Collar.Length is >= 4 and <= 250) ||
            !(Head.Length <= 250) || !(Foot.Y >= Radius && Foot.Length <= 250) ||
            !(Hair.Length <= 250) || !(LeftHand.Length <= 250) || !(RightHand.Length <= 250))
            throw new ArgumentOutOfRangeException(nameof(BodyGeometry));
    }

    public Dip InsideBounds(Arena bounds, Dip desired, double angle)
    {
        var x = (bounds.Left + bounds.Right) / 2;
        var right = new Dip(1, 0);
        var down = new Dip(0, 1);
        var min = new Dip(bounds.Left - Extreme(default, angle, right * -1).X,
            bounds.Top - Extreme(default, angle, down * -1).Y);
        var max = new Dip(bounds.Right - Extreme(default, angle, right).X,
            bounds.Bottom - Extreme(default, angle, down).Y);
        return new Dip(min.X <= max.X ? Math.Clamp(desired.X, min.X, max.X) : x,
            min.Y <= max.Y ? Math.Clamp(desired.Y, min.Y, max.Y) : max.Y);
    }

    internal Dip Extreme(Dip center, double angle, Dip direction)
    {
        var (sin, cos) = Math.SinCos(angle);
        Dip Rotate(Dip p) => new(p.X * cos - p.Y * sin, p.X * sin + p.Y * cos);
        var head = Rotate(Head);
        var heel = Rotate(CapsuleHeel);
        var capsule = (Dip.Dot(head, direction) > Dip.Dot(heel, direction) ? head : heel) + direction * Radius;
        var left = Rotate(LeftSole);
        var right = Rotate(RightSole);
        var soles = (Dip.Dot(left, direction) > Dip.Dot(right, direction) ? left : right) + direction * FootRadius;
        return center + (Dip.Dot(capsule, direction) > Dip.Dot(soles, direction) ? capsule : soles);
    }
}
