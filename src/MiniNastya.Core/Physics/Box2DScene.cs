using Box2D.NET;
using static Box2D.NET.B2Bodies;
using static Box2D.NET.B2Geometries;
using static Box2D.NET.B2Joints;
using static Box2D.NET.B2MathFunction;
using static Box2D.NET.B2MotorJoints;
using static Box2D.NET.B2Shapes;
using static Box2D.NET.B2Types;
using static Box2D.NET.B2Worlds;

namespace MiniNastya.Core.Physics;

// The only type that knows about Box2D. Interface coordinates are DIP, with positive Y down.
internal sealed class Box2DScene : IDisposable
{
    private const float DipPerMeter = 100;
    private const double WallThickness = 64;
    private static readonly B2Rot Upright = b2MakeRot(0);
    private static readonly Dip Down = new(0, 1);
    private static readonly Dip Right = new(1, 0);
    private readonly B2WorldId world;
    private readonly B2BodyId character;
    private readonly B2BodyId cursor;
    private readonly B2ShapeId[] shapes;
    private readonly BodyGeometry geometry;
    private readonly GripModel gripModel;
    private readonly Dip origin;
    private readonly Dictionary<B2ShapeId, Obstacle> obstacles = new();
    private readonly Dictionary<string, Obstacle> platforms = new(StringComparer.Ordinal);
    private readonly List<B2ShapeId> walls = new(4);
    private PhysicsSettings settings;
    private B2JointId joint;
    private bool gripping;
    private bool disposed;
    private Arena bounds;
    private double angle;
    private double bottomBefore;

    internal Box2DScene(Dip start, Arena bounds, BodyGeometry geometry, PhysicsSettings settings, GripModel gripModel)
    {
        this.geometry = geometry;
        this.settings = settings;
        this.gripModel = gripModel;
        origin = new(bounds.Left, bounds.Top);
        var worldDef = b2DefaultWorldDef();
        worldDef.enableContinuous = true;
        worldDef.hitEventThreshold = 0.4f;
        worldDef.restitutionThreshold = 0.95f;
        world = b2CreateWorld(worldDef);

        var body = b2DefaultBodyDef();
        body.type = B2BodyType.b2_dynamicBody;
        body.position = Position(start);
        body.isBullet = true;
        body.sleepThreshold = 0.035f;
        character = b2CreateBody(world, body);
        var collider = b2DefaultShapeDef();
        collider.enableHitEvents = true;
        shapes =
        [
            b2CreateCapsuleShape(character, collider,
                new B2Capsule(Vector(geometry.Head), Vector(geometry.CapsuleHeel), Metric(geometry.Radius))),
            b2CreateCircleShape(character, collider, new B2Circle(Vector(geometry.LeftSole), Metric(geometry.FootRadius))),
            b2CreateCircleShape(character, collider, new B2Circle(Vector(geometry.RightSole), Metric(geometry.FootRadius)))
        ];

        body = b2DefaultBodyDef();
        body.type = B2BodyType.b2_kinematicBody;
        cursor = b2CreateBody(world, body);
        SetSettings(settings);
        SetBounds(bounds);
        b2World_SetPreSolveCallback(world, FilterPlatform, this);
    }

    internal Kinematics Read() => new(FromPosition(b2Body_GetPosition(character)),
        FromVector(b2Body_GetLinearVelocity(character)), angle, b2Body_GetAngularVelocity(character),
        b2Body_IsAwake(character));

    internal void SetSettings(PhysicsSettings next)
    {
        settings = next;
        b2World_SetGravity(world, Vector(Down * next.Gravity));
        b2World_SetMaximumLinearSpeed(world, Metric(next.LinearSpeedLimit));
        b2Body_SetMassData(character, new B2MassData((float)next.Mass, default, (float)(next.Inertia / (DipPerMeter * DipPerMeter))));
        b2Body_SetLinearDamping(character, (float)next.LinearDamping);
        b2Body_SetAngularDamping(character, (float)next.AngularDamping);
        foreach (var shape in shapes)
        {
            b2Shape_SetFriction(shape, (float)next.Friction);
            b2Shape_SetRestitution(shape, (float)next.Restitution);
        }

        if (gripping && gripModel == GripModel.Motor)
            ConfigureJoint();
        LimitSpeed();
    }

    internal void BeginGrip(Dip point, Dip localAnchor)
    {
        b2Body_SetTransform(cursor, Position(point), Upright);
        b2Body_SetLinearVelocity(cursor, default);
        joint = gripModel == GripModel.Revolute ? CreatePin(localAnchor) : CreateMotor(localAnchor);
        gripping = true;
        b2Body_SetAwake(character, true);
    }

    private B2JointId CreatePin(Dip localAnchor)
    {
        var def = b2DefaultRevoluteJointDef();
        def.@base.bodyIdA = cursor;
        def.@base.bodyIdB = character;
        def.@base.localFrameA = new B2Transform(default, Upright);
        def.@base.localFrameB = new B2Transform(Vector(localAnchor), Upright);
        def.enableMotor = def.enableLimit = def.enableSpring = false;
        return b2CreateRevoluteJoint(world, def);
    }

    private B2JointId CreateMotor(Dip localAnchor)
    {
        var def = b2DefaultMotorJointDef();
        def.@base.bodyIdA = cursor;
        def.@base.bodyIdB = character;
        def.@base.localFrameA = new B2Transform(default, Upright);
        def.@base.localFrameB = new B2Transform(Vector(localAnchor), Upright);
        def.linearHertz = (float)settings.DragFrequency;
        def.linearDampingRatio = (float)settings.DragDamping;
        def.maxSpringForce = Metric(settings.MaxDragForce);
        def.maxVelocityForce = def.maxVelocityTorque = def.maxSpringTorque = 0;
        return b2CreateMotorJoint(world, def);
    }

    internal void MoveLocalPin(Dip oldAnchor, Dip newAnchor)
    {
        var shift = (newAnchor - oldAnchor).Rotate(angle);
        // Keep the existing joint error at the instant of changing coordinates. The cursor
        // velocity for this step includes the inverse of this shift to reach the input target.
        b2Body_SetTransform(cursor, b2Body_GetPosition(cursor) + Vector(shift), Upright);
        b2Joint_SetLocalFrameB(joint, new B2Transform(Vector(newAnchor), Upright));
    }

    internal void ApplyThrowImpulse(Dip impulse) => b2Body_ApplyLinearImpulseToCenter(character, Vector(impulse), true);

    internal void EndGrip()
    {
        if (!gripping)
            return;
        b2DestroyJoint(joint, wakeAttached: true);
        b2Body_SetLinearVelocity(cursor, default);
        gripping = false;
    }

    private void ConfigureJoint()
    {
        b2MotorJoint_SetLinearHertz(joint, (float)settings.DragFrequency);
        b2MotorJoint_SetLinearDampingRatio(joint, (float)settings.DragDamping);
        b2MotorJoint_SetMaxSpringForce(joint, Metric(settings.MaxDragForce));
    }

    internal Dip GripForce => gripping ? FromVector(b2Joint_GetConstraintForce(joint)) : default;
    internal Dip? GripTarget => gripping ? FromPosition(b2Body_GetPosition(cursor)) : null;
    internal bool AngularLimit { get; private set; }
    internal bool CursorLimit { get; private set; }

    internal void Step(double dt, Dip? target, double recoveryAcceleration, double groundAcceleration)
    {
        var before = Read();
        bottomBefore = geometry.Extreme(before.Center, before.Angle, Down).Y;
        CursorLimit = false;
        if (target is { } held)
        {
            var delta = held - FromPosition(b2Body_GetPosition(cursor));
            var maximum = gripModel == GripModel.Revolute ? settings.LinearSpeedLimit : 6300;
            CursorLimit = (delta / dt).Length > maximum;
            b2Body_SetLinearVelocity(cursor, Vector((delta / dt).Limited(maximum)));
        }
        if (recoveryAcceleration != 0)
            b2Body_ApplyTorque(character, (float)(settings.Inertia * recoveryAcceleration /
                (DipPerMeter * DipPerMeter)), true);
        if (groundAcceleration != 0)
            b2Body_ApplyForceToCenter(character, Vector(Right * (settings.Mass * groundAcceleration)), true);
        b2World_Step(world, (float)dt, settings.SubSteps);
        var rawAngle = b2Rot_GetAngle(b2Body_GetRotation(character));
        angle += Math.IEEERemainder(rawAngle - angle, Math.Tau);
        LimitSpeed();
    }

    internal Contact? GroundContact()
    {
        var capacity = b2Body_GetContactCapacity(character);
        if (capacity == 0)
            return null;
        Span<B2ContactData> contacts = capacity <= 32 ? stackalloc B2ContactData[capacity] : new B2ContactData[capacity];
        var count = b2Body_GetContactData(character, contacts, capacity);
        Contact? best = null;
        for (var i = 0; i < count; i++)
        {
            var data = contacts[i];
            if (!TryObstacle(data.shapeIdA, data.shapeIdB, out var surface, out var sign) || !surface.IsSupport ||
                sign * data.manifold.normal.Y < 0.60)
                continue;
            for (var j = 0; j < data.manifold.pointCount; j++)
            {
                var point = data.manifold.points[j];
                if (point.separation > 0.01f && point.totalNormalImpulse <= 0)
                    continue;
                var hit = ToContact(surface, point.point, -point.normalVelocity, data.manifold.normal, sign);
                if (best is null || hit.ImpactSpeed > best.Value.ImpactSpeed)
                    best = hit;
            }
        }

        return best;
    }

    internal Collision? StrongestHit()
    {
        var events = b2World_GetContactEvents(world);
        Collision? strongest = null;
        for (var i = 0; i < events.hitCount; i++)
        {
            var hit = events.hitEvents[i];
            if (!TryObstacle(hit.shapeIdA, hit.shapeIdB, out var surface, out var sign))
                continue;
            var contact = ToContact(surface, hit.point, hit.approachSpeed, hit.normal, sign);
            if (strongest is null || contact.ImpactSpeed > strongest.Value.Contact.ImpactSpeed)
                strongest = new(contact, surface.IsSupport && sign * hit.normal.Y > 0.60);
        }
        return strongest;
    }

    private Contact ToContact(Obstacle obstacle, B2Vec2 point, float speed, B2Vec2 normal, int sign)
    {
        var impact = Math.Max(0, speed * DipPerMeter);
        return new(obstacle.Id, FromPosition(point), impact, Math.Clamp(impact / 850, 0, 1), obstacle.Velocity)
        {
            Normal = new Dip(-sign * normal.X, -sign * normal.Y)
        };
    }

    internal void SyncSurfaces(WorldSnapshot snapshot, Surface? local, double stepStart, double dt, string? supporting)
    {
        foreach (var surface in snapshot.Platforms)
            SyncPlatform(snapshot.At(surface, stepStart), snapshot.At(surface, stepStart + dt), dt);
        if (local is not null)
            SyncPlatform(local, local, dt);

        for (var index = platformOrder.Count - 1; index >= 0; --index)
        {
            var id = platformOrder[index];
            var platform = platforms[id];
            if (!platform.Seen)
            {
                obstacles.Remove(platform.Shape);
                b2DestroyBody(platform.Body);
                platforms.Remove(id);
                platformOrder.RemoveAt(index);
            }
            else
            {
                platform.Seen = false;
                platform.WasSupporting = platform.Id == supporting;
            }
        }
    }

    private readonly List<string> platformOrder = [];

    private void SyncPlatform(Surface start, Surface end, double dt)
    {
        if (end.Y < bounds.Top || end.Y > bounds.Bottom || end.Right - end.Left < 2 ||
            end.Velocity.Length > settings.LinearSpeedLimit)
            return;

        var width = end.Right - end.Left;
        var desiredStart = new Dip((start.Left + start.Right) / 2, start.Y);
        var desiredEnd = new Dip((end.Left + end.Right) / 2, end.Y);
        if (!platforms.TryGetValue(end.Id, out var platform))
        {
            var body = b2DefaultBodyDef();
            body.type = B2BodyType.b2_kinematicBody;
            body.position = Position(desiredStart);
            var handle = b2CreateBody(world, body);
            var def = b2DefaultShapeDef();
            def.material.friction = 0.75f;
            def.enablePreSolveEvents = true;
            var shape = b2CreateSegmentShape(handle, def, new B2Segment(Vector(new Dip(-width / 2, 0)),
                Vector(new Dip(width / 2, 0))));
            platform = new(end.Id, handle, shape, isSupport: true, oneWay: true) { Width = width };
            obstacles.Add(shape, platform);
            platforms.Add(end.Id, platform);
            platformOrder.Add(end.Id);
        }
        else if (Math.Abs(width - platform.Width) > 0.01)
        {
            b2Shape_SetSegment(platform.Shape, new B2Segment(Vector(new Dip(-width / 2, 0)), Vector(new Dip(width / 2, 0))));
            platform.Width = width;
        }

        var actual = FromPosition(b2Body_GetPosition(platform.Body));
        if ((actual - desiredStart).Length > 3)
        {
            b2Body_SetTransform(platform.Body, Position(desiredStart), Upright);
            actual = desiredStart;
        }
        platform.Y = start.Y;
        platform.Velocity = (desiredEnd - desiredStart) / dt;
        platform.Seen = true;
        b2Body_SetLinearVelocity(platform.Body, Vector((desiredEnd - actual) / dt));
    }

    internal void SetBounds(Arena value)
    {
        if (value == bounds)
            return;
        foreach (var shape in walls)
        {
            var obstacle = obstacles[shape];
            obstacles.Remove(shape);
            b2DestroyBody(obstacle.Body);
        }
        walls.Clear();
        bounds = value;
        var x = (bounds.Left + bounds.Right) / 2;
        var y = (bounds.Top + bounds.Bottom) / 2;
        var pad = WallThickness / 2;
        Wall(WorldSnapshot.FloorId, new(x, bounds.Bottom + pad), bounds.Width + WallThickness, WallThickness, true);
        Wall("$ceiling", new(x, bounds.Top - pad), bounds.Width + WallThickness, WallThickness);
        Wall("$left", new(bounds.Left - pad, y), WallThickness, bounds.Height + WallThickness);
        Wall("$right", new(bounds.Right + pad, y), WallThickness, bounds.Height + WallThickness);

        // A monitor/work-area change may leave the old position inside a newly placed wall.
        var body = Read();
        var min = new Dip(bounds.Left - (geometry.Extreme(body.Center, angle, Right * -1).X - body.Center.X),
            bounds.Top - (geometry.Extreme(body.Center, angle, Down * -1).Y - body.Center.Y));
        var max = new Dip(bounds.Right - (geometry.Extreme(body.Center, angle, Right).X - body.Center.X),
            bounds.Bottom - (geometry.Extreme(body.Center, angle, Down).Y - body.Center.Y));
        var corrected = new Dip(min.X <= max.X ? Math.Clamp(body.Center.X, min.X, max.X) : x,
            min.Y <= max.Y ? Math.Clamp(body.Center.Y, min.Y, max.Y) : max.Y);
        if ((body.Center - corrected).Length > 0.01)
        {
            b2Body_SetTransform(character, Position(corrected), b2Body_GetRotation(character));
            var v = body.Velocity;
            b2Body_SetLinearVelocity(character, Vector(new Dip(
                (body.Center.X - corrected.X) * v.X > 0 ? 0 : v.X,
                (body.Center.Y - corrected.Y) * v.Y > 0 ? 0 : v.Y)));
        }
    }

    private void Wall(string id, Dip center, double width, double height, bool isSupport = false)
    {
        var body = b2DefaultBodyDef();
        body.position = Position(center);
        var handle = b2CreateBody(world, body);
        var def = b2DefaultShapeDef();
        def.material.friction = 0.75f;
        var box = b2MakeBox(Metric(width / 2), Metric(height / 2));
        var shape = b2CreatePolygonShape(handle, def, box);
        obstacles.Add(shape, new(id, handle, shape, isSupport, oneWay: false));
        walls.Add(shape);
    }

    private static bool FilterPlatform(B2ShapeId a, B2ShapeId b, B2Vec2 point, B2Vec2 normal, object context)
    {
        var scene = (Box2DScene)context;
        return !scene.TryObstacle(a, b, out var obstacle, out var sign) || !obstacle.OneWay ||
            sign * normal.Y > 0.60 && (obstacle.WasSupporting || scene.bottomBefore <= obstacle.Y + 3);
    }

    private bool TryObstacle(B2ShapeId a, B2ShapeId b, out Obstacle obstacle, out int sign)
    {
        // Box2D reports the normal from shape A to shape B. The game expects a normal toward ground.
        sign = 1;
        if (obstacles.TryGetValue(b, out obstacle!))
            return true;
        sign = -1;
        return obstacles.TryGetValue(a, out obstacle!);
    }

    private void LimitSpeed()
    {
        var v = FromVector(b2Body_GetLinearVelocity(character));
        if (v.Length > settings.LinearSpeedLimit)
            b2Body_SetLinearVelocity(character, Vector(v.Limited(settings.LinearSpeedLimit)));
        var omega = b2Body_GetAngularVelocity(character);
        AngularLimit = Math.Abs(omega) > settings.AngularSpeedLimit;
        if (AngularLimit)
            b2Body_SetAngularVelocity(character, (float)Math.CopySign(settings.AngularSpeedLimit, omega));
    }

    private static float Metric(double dip) => (float)(dip / DipPerMeter);
    private static B2Vec2 Vector(Dip delta) => new(Metric(delta.X), Metric(delta.Y));
    private static Dip FromVector(B2Vec2 value) => new(value.X * DipPerMeter, value.Y * DipPerMeter);
    private B2Vec2 Position(Dip point) => Vector(point - origin);
    private Dip FromPosition(B2Vec2 value) => FromVector(value) + origin;

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        b2DestroyWorld(world);
    }

    internal readonly record struct Kinematics(Dip Center, Dip Velocity, double Angle, double Omega, bool Awake);
    internal readonly record struct Collision(Contact Contact, bool IsGround);

    private sealed class Obstacle(string id, B2BodyId body, B2ShapeId shape, bool isSupport, bool oneWay)
    {
        internal readonly string Id = id;
        internal readonly B2BodyId Body = body;
        internal readonly B2ShapeId Shape = shape;
        internal readonly bool IsSupport = isSupport;
        internal readonly bool OneWay = oneWay;
        internal Dip Velocity;
        internal double Width;
        internal double Y;
        internal bool Seen;
        internal bool WasSupporting;
    }
}
