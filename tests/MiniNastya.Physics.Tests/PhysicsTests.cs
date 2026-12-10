using MiniNastya.Core.Physics;
using Xunit;

namespace MiniNastya.Physics.Tests;

public sealed class PhysicsTests
{
    private static readonly WorldSnapshot Open = new(new Arena(-1100, -900, 1100, 900));
    private const double Dt = PhysicsEngine.StepSeconds;

    [Theory]
    [InlineData(1, 0)]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(1, -1)]
    [InlineData(-1, 1)]
    [InlineData(-1, -1)]
    public void BodyLagsInBothAxes(int x, int y)
    {
        var scene = new Scene();
        HaltUnderPointer(scene);
        var settled = scene.Engine.Current.Center;
        var start = scene.Time;
        var delta = new Dip(x, y) * 245;
        scene.Run(0.20, t => delta * (t - start));
        var s = scene.Engine.Current;
        var lag = s.Center - delta * (scene.Time - start) - settled;
        if (x != 0)
            Assert.True(lag.X * x < -8, $"Horizontal lag was {lag.X:0.0} DIP");
        if (y != 0)
            Assert.True(lag.Y * y < -4, $"Vertical lag was {lag.Y:0.0} DIP");
        Assert.Equal(BodyPhase.Held, s.Phase);
        Assert.True(s.ClothLength <= scene.Engine.Settings.MaxLength + 1e-6);
    }

    [Fact]
    public void ReversalKeepsVelocityAndStopDampsToUprightWithoutCountingSwings()
    {
        var scene = new Scene();
        HaltUnderPointer(scene);
        var start = scene.Time;
        scene.Run(0.3, t => new((t - start) * 360, 0));
        Assert.True(scene.Engine.Current.Velocity.X > 120);
        var right = new Dip((scene.Time - start) * 360, 0);
        start = scene.Time;
        scene.Run(Dt, t => right + new Dip(-360 * (t - start), 0));
        Assert.True(scene.Engine.Current.Velocity.X > 60);
        scene.Run(0.35, t => right + new Dip(-360 * (t - start), 0));
        Assert.True(scene.Engine.Current.Velocity.X < -80);
        var stop = right + new Dip(-360 * (scene.Time - start), 0);
        scene.Run(6, _ => stop);
        var s = scene.Engine.Current;
        Assert.InRange(Math.Abs(s.RenderAngle), 0, 0.045);
        Assert.InRange(s.ResidualSpeed, 0, 4);
        Assert.Equal(0, s.ClockwiseTurns + s.CounterclockwiseTurns);
        Assert.InRange(s.Dizziness, 0, 0.025);
        Assert.Equal(LeanDirection.Neutral, s.Pose.Direction);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void CircularDriveProducesRepeatedTurnsAndReleasesWithAngularMomentum(int sign)
    {
        var scene = new Scene();
        HaltUnderPointer(scene);
        Orbit(scene, sign, 9);
        var held = scene.Engine.Current;
        Assert.Equal(BodyPhase.Held, held.Phase);
        Assert.True(sign > 0 ? held.ClockwiseTurns >= 4 : held.CounterclockwiseTurns >= 4, held.ToString());
        Assert.True(Math.Abs(held.Angle) > 4 * Math.Tau, held.ToString());
        Assert.True(held.Dizziness >= 0.60, held.ToString());
        Assert.True(Math.Abs(held.AngularVelocity) > 4, held.ToString());
        Assert.Equal(scene.Engine.Settings.Inertia * held.AngularVelocity, held.AngularMomentum, 8);
        Assert.True(scene.Engine.Release());
        Assert.Equal(held.Center, scene.Engine.Current.Center);
        Assert.Equal(held.Angle, scene.Engine.Current.Angle);
        Assert.Equal(held.AngularVelocity * scene.Engine.Settings.AngularRetention, scene.Engine.Current.AngularVelocity, 8);
        Assert.Null(scene.Engine.Current.Grab);
        scene.Run(4);
        Assert.Equal(BodyPhase.Supported, scene.Engine.Current.Phase);
        Assert.InRange(Math.Abs(scene.Engine.Current.RenderAngle), 0, 0.001);
        Assert.True(scene.Engine.Current.Dizziness < held.Dizziness - 0.22);
        scene.Run(8);
        Assert.Equal(Reaction.Playful, scene.Engine.Current.Reaction);
        Assert.Equal(0, scene.Engine.Current.Dizziness);
    }

    [Fact]
    public void ReversingAnOrbitProducesOppositeTurnsWithoutAngleWrap()
    {
        var scene = new Scene();
        HaltUnderPointer(scene);
        Orbit(scene, 1, 5);
        var before = scene.Engine.Current;
        Orbit(scene, -1, 7, scene.Engine.Current.Grab!.Value);
        Assert.True(before.ClockwiseTurns >= 3, before.ToString());
        var after = scene.Engine.Current;
        Assert.True(after.CounterclockwiseTurns >= 3, after.ToString());
        Assert.True(after.Angle < before.Angle - Math.Tau);
        Assert.Equal(BodyPhase.Held, after.Phase);
        scene.Run(9, _ => after.Grab!.Value);
        Assert.InRange(Math.Abs(scene.Engine.Current.RenderAngle), 0, 0.04);
        Assert.InRange(Math.Abs(scene.Engine.Current.AngularVelocity), 0, 0.15);
    }

    [Fact]
    public void ClickThresholdDoesNotMoveBodyAndCancelIsIdempotent()
    {
        var scene = new Scene();
        scene.Run(0.5);
        var engine = scene.Engine;
        var grip = engine.Current.Collar.Position - new Dip(0, 54);
        var sceneGesture = new PointerGesture(engine);
        Assert.True(sceneGesture.Press(grip));
        Assert.Equal(GestureResult.None, sceneGesture.Move(scene.Time, grip + new Dip(3, -2)));
        Assert.Equal(GestureResult.Click, sceneGesture.Release());

        var p = engine.Current.Center;
        Assert.True(sceneGesture.Press(grip));
        Assert.Equal(GestureResult.GrabStarted, sceneGesture.Move(scene.Time, grip + new Dip(0, -7)));
        Assert.Equal(p, engine.Current.Center);
        Assert.Equal(GestureResult.Cancelled, sceneGesture.Cancel(CancelReason.LostCapture));
        Assert.Equal(GestureResult.None, sceneGesture.Release());
        Assert.False(engine.Release());
        Assert.Single(scene.Events(), e => e.Kind == PhysicsEventKind.GrabCancelled);
    }

    [Fact]
    public void LocalDropBouncesOnceAndSettlesWithOrderedEvents()
    {
        var scene = new Scene();
        HaltUnderPointer(scene);
        var released = scene.Engine.Current;
        scene.Engine.Release();
        var support = Assert.IsType<Surface>(scene.Engine.LocalSurface);
        Assert.Equal(released.Foot.Position.Y + 32, support.Y, 3);

        var stages = new HashSet<LandingStage>();
        scene.Run(3, inspect: s =>
        {
            stages.Add(s.Stage);
            Assert.True(s.Foot.Position.Y <= support.Y + 0.001);
        });
        Assert.Contains(LandingStage.Preparing, stages);
        Assert.Contains(LandingStage.Bouncing, stages);
        Assert.Contains(LandingStage.Cushioning, stages);
        Assert.Contains(LandingStage.Recovering, stages);
        Assert.Contains(LandingStage.Stable, stages);
        var events = scene.Events().Where(e => e.Kind is PhysicsEventKind.Released or PhysicsEventKind.ContactBegin or
            PhysicsEventKind.Settled).ToArray();
        Assert.Equal([PhysicsEventKind.Released, PhysicsEventKind.ContactBegin, PhysicsEventKind.Settled],
            events.Select(e => e.Kind));
        Assert.InRange(events[1].Contact!.Value.ImpactSpeed, 210, 350);
        Assert.Equal(support.Id, scene.Engine.Current.SupportId);
    }

    [Theory]
    [InlineData(DropMode.Local, 170)]
    [InlineData(DropMode.World, 330)]
    public void FirstSweptContactWinsEvenWithAnotherSurfaceBelow(DropMode mode, double y)
    {
        var surface = new Surface("first", -300, 300, y);
        var world = new WorldSnapshot(Open.Bounds, [new("second", -400, 400, y + 3), surface]);
        var scene = new Scene(world, new() { DropMode = mode, Restitution = 0 });
        HaltUnderPointer(scene);
        Assert.True(scene.Engine.Current.Foot.Position.Y < y);
        scene.Engine.Release();
        scene.Run(2);
        Assert.Equal(surface.Id, scene.Engine.Current.SupportId);
        Assert.Equal(surface.Y, scene.Engine.Current.Foot.Position.Y, 7);
        Assert.DoesNotContain(scene.Events(), e => e.Contact?.SurfaceId == "second");
    }

    [Fact]
    public void MovingSupportCarriesBodyAndDisappearancePreservesMomentum()
    {
        var surface = new Surface("window", -450, 450, 270, new(80, 20));
        var scene = new Scene(settings: new() { DropMode = DropMode.World, Restitution = 0 });
        HaltUnderPointer(scene);
        scene.Engine.Release();
        var reference = scene.Time;
        scene.Run(1.7, worldAt: t => new WorldSnapshot(Open.Bounds,
            [surface with { Left = surface.Left + 80 * (t - reference), Right = surface.Right + 80 * (t - reference),
                Y = surface.Y + 20 * (t - reference) }], referenceTime: t));
        var on = scene.Engine.Current;
        Assert.Equal("window", on.SupportId);
        Assert.Equal(80, on.Velocity.X, 2);
        Assert.Equal(surface.Y + 20 * (scene.Time - reference), on.Foot.Position.Y, 6);
        scene.Run(Dt);
        Assert.Null(scene.Engine.Current.SupportId);
        Assert.Equal(80, scene.Engine.Current.Velocity.X, 2);
        Assert.Equal(BodyPhase.Airborne, scene.Engine.Current.Phase);
    }

    [Fact]
    public void LocalDropScalesAndStopsAtNewFloorAfterResize()
    {
        var rig = new BodyGeometry { SizeScale = 1.5 };
        var scene = new Scene(geometry: rig);
        HaltUnderPointer(scene);
        var foot = scene.Engine.Current.Foot.Position.Y;
        scene.Engine.Release();
        Assert.Equal(foot + 48, scene.Engine.LocalSurface!.Y, 8);

        var resized = new WorldSnapshot(new Arena(-90, -260, 145, foot + 12));
        scene.Run(2, inspect: s => Assert.True(s.Foot.Position.Y <= resized.Bounds.Bottom + 0.001),
            worldAt: _ => resized);
        Assert.Null(scene.Engine.LocalSurface);
        Assert.Equal(resized.Floor.Id, scene.Engine.Current.SupportId);
    }

    [Fact]
    public void StationaryPointerJustOutsideAnEdgeKeepsTheLinkWhenReachable()
    {
        var world = new WorldSnapshot(new Arena(-330, -330, 330, 440));
        var scene = new Scene(world);
        HaltUnderPointer(scene);
        var start = scene.Time;
        var outside = new Dip(345, 0);
        scene.Run(1.6, t => outside * Math.Min(1, (t - start) / 1.3));
        Assert.Equal(BodyPhase.Held, scene.Engine.Current.Phase);
        Assert.Equal(outside, scene.Engine.SamplePose().Grab);
        Assert.True(scene.Engine.Current.Center.X < world.Bounds.Right);
        Assert.True(scene.Engine.Current.ClothLength < scene.Engine.Settings.MaxLength);
    }

    [Fact]
    public void GroundIntentWalksOffTheSegmentAndFindsTheNextSurface()
    {
        var world = new WorldSnapshot(Open.Bounds, [new("ledge", -70, 70, 190)]);
        var scene = new Scene(world, new() { DropMode = DropMode.World, Restitution = 0 });
        scene.Run(1.2);
        Assert.Equal("ledge", scene.Engine.Current.SupportId);
        scene.Engine.SetGroundIntent(230);
        scene.Run(0.7);
        Assert.Equal(BodyPhase.Airborne, scene.Engine.Current.Phase);
        scene.Engine.SetGroundIntent(0);
        scene.Run(3);
        Assert.Equal(world.Floor.Id, scene.Engine.Current.SupportId);
    }

    [Fact]
    public void DifferentUpdateAndRenderCadencesHaveIdenticalFixedStates()
    {
        var expected = Trace(1);
        Assert.Equal(expected, Trace(2));
        Assert.Equal(expected, Trace(4));
        Assert.Equal(expected, Trace(8));
    }

    [Fact]
    public void HitchAndResumeHaveBoundedWorkAndDoNotReplayStaleCursorInput()
    {
        var scene = new Scene();
        HaltUnderPointer(scene);
        var before = scene.Engine.Steps;
        Assert.Equal(8, scene.Engine.AdvanceTo(scene.Time + 30, Open));
        Assert.Equal(before + 8, scene.Engine.Steps);
        Assert.Contains(scene.Events(), e => e.Kind == PhysicsEventKind.TimeDiscontinuity);
        scene.Engine.Release(CancelReason.Suspended);
        var state = scene.Engine.Current;
        scene.Engine.ResetClock(scene.Time + 800);
        Assert.Equal(0, scene.Engine.AdvanceTo(scene.Time + 800.003, Open));
        Assert.Equal(state, scene.Engine.Current);
    }

    [Fact]
    public void PointerRemainsExactOnPresentationAndUnreachableJumpsCancel()
    {
        var scene = new Scene();
        HaltUnderPointer(scene);
        var point = new Dip(24, -23);
        Assert.True(scene.Engine.SamplePointer(scene.Time, point));
        var view = scene.Engine.SamplePose();
        Assert.Equal(point, view.Grab);
        Assert.True((view.Collar - point).Length <= scene.Engine.Settings.MaxLength + 1e-6);
        Assert.False(scene.Engine.SamplePointer(scene.Time, new(50000, -70000)));
        Assert.Null(scene.Engine.SamplePose().Grab);
        Assert.Contains(scene.Events(), e => e.Reason == CancelReason.PointerDiscontinuity);
        scene.Run(4);
        Assert.Equal(BodyPhase.Supported, scene.Engine.Current.Phase);
    }

    [Fact]
    public void LayoutChangeRevalidatesSupportAndCancelsHeldGesture()
    {
        var scene = new Scene();
        HaltUnderPointer(scene);
        var edge = new WorldSnapshot(new Arena(-250, -360, 250, 150), topology: 1);
        scene.Run(Dt, worldAt: _ => edge);
        Assert.Null(scene.Engine.Current.Grab);
        Assert.Contains(scene.Events(), e => e.Reason == CancelReason.TopologyChanged);
        scene.Run(4, worldAt: _ => edge);
        Assert.True(scene.Engine.Current.Foot.Position.Y <= edge.Bounds.Bottom + 1e-6);
        Assert.Equal(BodyPhase.Supported, scene.Engine.Current.Phase);
    }

    [Fact]
    public void ExtremeSettingsAndWorldEdgesRemainFiniteAndBounded()
    {
        var w = new WorldSnapshot(new Arena(-340, -350, 340, 350));
        var settings = new PhysicsSettings { Mass = 0.4, Inertia = 450, Gravity = 2400, ClothStiffness = 550,
            ClothDamping = 32, StretchLimit = 16, Restitution = 0.5, AngularSpeedLimit = 36 };
        var scene = new Scene(w, settings);
        HaltUnderPointer(scene);
        var random = new Random(735);
        var start = scene.Time;
        var to = default(Dip);
        for (var i = 0; i < 1200; i++)
        {
            to += new Dip(random.Next(-45, 46), random.Next(-45, 46));
            to = new Dip(Math.Clamp(to.X, -357, 357), Math.Clamp(to.Y, -370, 352));
            if (scene.Engine.Current.Phase != BodyPhase.Held && i % 12 == 0)
                scene.Engine.BeginGrab(scene.Engine.Current.Collar.Position - new Dip(0, 44));
            scene.Run(Dt, _ => to, s =>
            {
                Assert.True(s.Center.IsPosition);
                Assert.True(w.Bounds.Left <= s.Center.X && s.Center.X <= w.Bounds.Right);
                Assert.True(s.Velocity.Length <= settings.LinearSpeedLimit + 1e-6);
                Assert.True(Math.Abs(s.AngularVelocity) <= settings.AngularSpeedLimit + 1e-6);
                Assert.True(double.IsFinite(s.Torque) && double.IsFinite(s.ClothForce.Length) && double.IsFinite(s.Acceleration.Length));
                Assert.InRange(s.Dizziness, 0, 1);
                Assert.True(s.ClothLength <= settings.MaxLength + 0.011);
            });
        }
        Assert.True(scene.Time > start + 9.9);
        scene.Engine.Release();
        scene.Run(5);
        Assert.Equal(BodyPhase.Supported, scene.Engine.Current.Phase);
    }

    [Fact]
    public void InvalidSettingsAndInputsNeverEnterTheSimulation()
    {
        var scene = new Scene();
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Engine.SetSettings(new() { Mass = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Engine.SetSettings(new() { RestAt = 0.2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Engine.AdvanceTo(double.PositiveInfinity, Open));
        Assert.False(scene.Engine.BeginGrab(new Dip(double.NaN, 0)));
        HaltUnderPointer(scene);
        Assert.False(scene.Engine.SamplePointer(scene.Time, new Dip(double.PositiveInfinity, 0)));
        Assert.True(scene.Engine.Current.Center.IsPosition);
    }

    private static PhysicsState[] Trace(int batch)
    {
        var scene = new Scene();
        HaltUnderPointer(scene);
        var start = scene.Time;
        var states = new List<PhysicsState>();
        for (var i = 1; i <= 192; i++)
        {
            var elapsed = i * Dt;
            Assert.True(scene.Engine.SamplePointer(start + elapsed,
                new(90 * (Math.Cos(elapsed * 8) - 1), 90 * Math.Sin(elapsed * 8))));
            _ = scene.Engine.SamplePose();
            if (i % batch == 0)
                scene.Engine.AdvanceTo(start + elapsed, Open);
            if (i % 8 == 0)
                states.Add(scene.Engine.Current);
        }
        return states.ToArray();
    }

    private static void Orbit(Scene scene, int sign, double seconds, Dip? origin = null)
    {
        var start = scene.Time;
        var from = origin ?? default;
        scene.Run(seconds, t =>
        {
            var elapsed = t - start;
            var radius = 108 * Math.Min(1, elapsed / 0.55);
            return from + new Dip(Math.Sin(elapsed * 10) * radius, -sign * Math.Cos(elapsed * 10) * radius);
        });
    }

    private static void HaltUnderPointer(Scene scene)
    {
        Assert.True(scene.Engine.BeginGrab(default));
        scene.Run(2.5, _ => default);
        Assert.Equal(BodyPhase.Held, scene.Engine.Current.Phase);
    }

    private sealed class Scene
    {
        private readonly WorldSnapshot world;
        private int frame;
        public Scene(WorldSnapshot? world = null, PhysicsSettings? settings = null, BodyGeometry? geometry = null)
        {
            this.world = world ?? Open;
            Engine = new PhysicsEngine(new Dip(0, 88), this.world, settings, geometry);
            Engine.ResetClock(0);
        }

        public PhysicsEngine Engine { get; }
        public double Time => frame * Dt;

        public void Run(double seconds, Func<double, Dip>? input = null, Action<PhysicsState>? inspect = null,
            Func<double, WorldSnapshot>? worldAt = null)
        {
            var count = (int)Math.Round(seconds / Dt);
            for (var i = 0; i < count; i++)
            {
                frame++;
                if (input is not null)
                    Engine.SamplePointer(Time, input(Time));
                Engine.AdvanceTo(Time, worldAt?.Invoke(Time) ?? world);
                inspect?.Invoke(Engine.Current);
            }
        }

        public List<PhysicsEvent> Events()
        {
            var result = new List<PhysicsEvent>();
            while (Engine.TryReadEvent(out var e))
                result.Add(e);
            return result;
        }
    }
}
