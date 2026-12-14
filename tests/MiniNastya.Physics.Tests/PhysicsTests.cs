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
        using var scene = new Scene();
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
            Assert.True(lag.Y * y < -2, $"Vertical lag was {lag.Y:0.0} DIP");
        Assert.Equal(BodyPhase.Held, s.Phase);
        Assert.True(s.ClothLength <= scene.Engine.Settings.MaxLength + 1e-6);
    }

    [Fact]
    public void ReversalKeepsVelocityAndStopDampsToUprightWithoutCountingSwings()
    {
        using var scene = new Scene();
        HaltUnderPointer(scene);
        var start = scene.Time;
        scene.Run(0.3, t => new((t - start) * 360, 0));
        Assert.True(scene.Engine.Current.Velocity.X > 120);
        var right = new Dip((scene.Time - start) * 360, 0);
        start = scene.Time;
        scene.Run(Dt, t => right + new Dip(-360 * (t - start), 0));
        Assert.True(scene.Engine.Current.Velocity.X > 20);
        scene.Run(0.35, t => right + new Dip(-360 * (t - start), 0));
        Assert.True(scene.Engine.Current.Velocity.X < -80);
        var stop = right + new Dip(-360 * (scene.Time - start), 0);
        scene.Run(7, _ => stop);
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
        using var scene = new Scene();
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
        Assert.Equal(held.AngularVelocity, scene.Engine.Current.AngularVelocity);
        Assert.Equal(held.Velocity, scene.Engine.Current.Velocity);
        Assert.Null(scene.Engine.Current.Grab);
        scene.Run(5);
        Assert.True(scene.Engine.Current.Phase == BodyPhase.Supported, scene.Engine.Current.ToString());
        Assert.InRange(Math.Abs(scene.Engine.Current.RenderAngle), 0, 0.11);
        Assert.True(scene.Engine.Current.Dizziness < held.Dizziness - 0.22);
        scene.Run(8);
        Assert.Equal(Reaction.Playful, scene.Engine.Current.Reaction);
        Assert.Equal(0, scene.Engine.Current.Dizziness);
    }

    [Fact]
    public void ReversingAnOrbitProducesOppositeTurnsWithoutAngleWrap()
    {
        using var scene = new Scene();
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
        Assert.InRange(Math.Abs(scene.Engine.Current.RenderAngle), 0, 0.09);
        Assert.InRange(Math.Abs(scene.Engine.Current.AngularVelocity), 0, 0.24);
    }

    [Fact]
    public void ClickThresholdDoesNotMoveBodyAndCancelIsIdempotent()
    {
        using var scene = new Scene();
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
    public void LocalDropReportsBounceAndSettlesWithOrderedEvents()
    {
        using var scene = new Scene(settings: new() { DropMode = DropMode.Local });
        HaltUnderPointer(scene);
        var released = scene.Engine.Current;
        scene.Engine.Release();
        var support = Assert.IsType<Surface>(scene.Engine.LocalSurface);
        Assert.Equal(released.Foot.Position.Y + 32, support.Y, 3);

        var stages = new HashSet<LandingStage>();
        scene.Run(3, inspect: s =>
        {
            stages.Add(s.Stage);
            Assert.True(s.Foot.Position.Y <= support.Y + 1);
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
        using var scene = new Scene(world, new() { DropMode = mode, Restitution = 0 });
        HaltUnderPointer(scene);
        Assert.True(scene.Engine.Current.Foot.Position.Y < y);
        scene.Engine.Release();
        scene.Run(2);
        Assert.Equal(surface.Id, scene.Engine.Current.SupportId);
        Assert.InRange(scene.Engine.Current.Foot.Position.Y, surface.Y - 1, surface.Y + 1);
        Assert.DoesNotContain(scene.Events(), e => e.Contact?.SurfaceId == "second");
    }

    [Fact]
    public void MovingSupportCarriesBodyAndDisappearancePreservesMomentum()
    {
        var surface = new Surface("window", -450, 450, 270, new(80, 20));
        using var scene = new Scene(settings: new() { DropMode = DropMode.World, Restitution = 0 });
        HaltUnderPointer(scene);
        scene.Engine.Release();
        var reference = scene.Time;
        scene.Run(1.7, worldAt: t => new WorldSnapshot(Open.Bounds,
            [surface with { Left = surface.Left + 80 * (t - reference), Right = surface.Right + 80 * (t - reference),
                Y = surface.Y + 20 * (t - reference) }], referenceTime: t));
        var on = scene.Engine.Current;
        Assert.Equal("window", on.SupportId);
        Assert.InRange(on.Velocity.X, 79, 81);
        var height = surface.Y + 20 * (scene.Time - reference);
        Assert.InRange(on.Foot.Position.Y, height - 1, height + 1);
        scene.Run(Dt);
        Assert.Null(scene.Engine.Current.SupportId);
        Assert.InRange(scene.Engine.Current.Velocity.X, 78, 82);
        Assert.Equal(BodyPhase.Airborne, scene.Engine.Current.Phase);
    }

    [Fact]
    public void LocalDropScalesAndStopsAtNewFloorAfterResize()
    {
        var rig = new BodyGeometry { SizeScale = 1.5 };
        using var scene = new Scene(settings: new() { DropMode = DropMode.Local }, geometry: rig);
        HaltUnderPointer(scene);
        var foot = scene.Engine.Current.Foot.Position.Y;
        scene.Engine.Release();
        Assert.Equal(foot + 48, scene.Engine.LocalSurface!.Y, 8);

        var resized = new WorldSnapshot(new Arena(-90, -260, 145, foot + 12));
        scene.Run(2, inspect: s => Assert.True(s.Foot.Position.Y <= resized.Bounds.Bottom + 1),
            worldAt: _ => resized);
        Assert.Null(scene.Engine.LocalSurface);
        Assert.Equal(resized.Floor.Id, scene.Engine.Current.SupportId);
    }

    [Fact]
    public void StationaryPointerJustOutsideAnEdgeKeepsTheLinkWhenReachable()
    {
        var world = new WorldSnapshot(new Arena(-330, -330, 330, 440));
        using var scene = new Scene(world);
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
        using var scene = new Scene(world, new() { DropMode = DropMode.World, Restitution = 0 });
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
        var expected = Trace(1, 1);
        Assert.Equal(expected, Trace(2, 4));
        Assert.Equal(expected, Trace(4, 2));
        Assert.Equal(expected, Trace(6, 12));
    }

    [Fact]
    public void HitchAndResumeHaveBoundedWorkAndDoNotReplayStaleCursorInput()
    {
        using var scene = new Scene();
        HaltUnderPointer(scene);
        var before = scene.Engine.Steps;
        Assert.Equal(PhysicsEngine.MaxStepsPerUpdate, scene.Engine.AdvanceTo(scene.Time + 30, Open));
        Assert.Equal(before + PhysicsEngine.MaxStepsPerUpdate, scene.Engine.Steps);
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
        using var scene = new Scene();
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
        using var scene = new Scene();
        HaltUnderPointer(scene);
        var edge = new WorldSnapshot(new Arena(-250, -360, 250, 150), topology: 1);
        scene.Run(Dt, worldAt: _ => edge);
        Assert.Null(scene.Engine.Current.Grab);
        Assert.Contains(scene.Events(), e => e.Reason == CancelReason.TopologyChanged);
        scene.Run(4, worldAt: _ => edge);
        Assert.True(scene.Engine.Current.Foot.Position.Y <= edge.Bounds.Bottom + 1);
        Assert.Equal(BodyPhase.Supported, scene.Engine.Current.Phase);
    }

    [Fact]
    public void ExtremeSettingsAndWorldEdgesRemainFiniteAndBounded()
    {
        var w = new WorldSnapshot(new Arena(-340, -350, 340, 350));
        var settings = new PhysicsSettings { Mass = 0.4, Inertia = 450, Gravity = 2400, DragFrequency = 8, MaxDragForce = 45000,
            DragDamping = 1.5, StretchLimit = 30, Restitution = 0.5, AngularSpeedLimit = 36 };
        using var scene = new Scene(w, settings);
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
        using var scene = new Scene();
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Engine.SetSettings(new() { Mass = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Engine.SetSettings(new() { RestAt = 0.2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Engine.AdvanceTo(double.PositiveInfinity, Open));
        Assert.False(scene.Engine.BeginGrab(new Dip(double.NaN, 0)));
        HaltUnderPointer(scene);
        Assert.False(scene.Engine.SamplePointer(scene.Time, new Dip(double.PositiveInfinity, 0)));
        Assert.True(scene.Engine.Current.Center.IsPosition);
    }

    [Fact]
    public void ThrowRangeDependsOnBodyVelocityRatherThanCursorDistance()
    {
        var weak = Throw(new Dip(140, 0));
        var strong = Throw(new Dip(720, 0));
        Assert.True(strong.Velocity.X > weak.Velocity.X * 2);
        Assert.True(strong.Range > weak.Range + 180, $"{strong.Range:0.0} vs {weak.Range:0.0} DIP");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(570)]
    public void UpwardAndDiagonalThrowsFollowBallisticMotionAndCanBeCaught(double horizontal)
    {
        using var scene = new Scene();
        HaltUnderPointer(scene);
        var t0 = scene.Time;
        var cursor = new Dip(horizontal, -630);
        scene.Run(0.25, t => cursor * (t - t0));
        var before = scene.Engine.Current;
        Assert.True(before.Velocity.Y < -260);
        Assert.True(scene.Engine.Release());
        Assert.Equal(before.Velocity, scene.Engine.Current.Velocity);
        Assert.Equal(before.AngularVelocity, scene.Engine.Current.AngularVelocity);
        scene.Run(0.20);
        var rising = scene.Engine.Current;
        Assert.True(rising.Center.Y < before.Center.Y - 40);
        if (horizontal > 0)
            Assert.True(rising.Center.X > before.Center.X + 55);
        scene.Run(0.42);
        Assert.True(scene.Engine.Current.Velocity.Y > 0);
        var midair = scene.Engine.Current;
        Assert.Equal(BodyPhase.Airborne, midair.Phase);
        Assert.True(scene.Engine.BeginGrab(midair.Collar.Position));
        Assert.Equal(midair.Center, scene.Engine.Current.Center);
        Assert.Equal(midair.Velocity, scene.Engine.Current.Velocity);
    }

    [Fact]
    public void FastThrowHitsSideAndFloorWithoutTunnelingAndEventuallySleeps()
    {
        var w = new WorldSnapshot(new Arena(-420, -550, 420, 400));
        using var scene = new Scene(w);
        HaltUnderPointer(scene);
        var start = scene.Time;
        scene.Run(0.21, t => new Dip((t - start) * 1450, (t - start) * -180));
        Assert.True(scene.Engine.Current.Velocity.X > 600);
        Assert.True(scene.Engine.Release());
        var view = scene.Engine;
        scene.Run(7, inspect: s =>
        {
            Assert.InRange(s.Center.X, w.Bounds.Left, w.Bounds.Right);
            Assert.True(s.Foot.Position.Y <= w.Bounds.Bottom + 2);
        });
        Assert.Contains(scene.Events(), e => e.Kind == PhysicsEventKind.Impact && e.Contact?.SurfaceId == "$right");
        Assert.Equal(w.Floor.Id, view.Current.SupportId);
        Assert.True(view.Current.Sleeping);
        Assert.Equal(BodyPhase.Supported, view.Current.Phase);
    }

    [Fact]
    public void ChangingTimeStepKeepsPoseAndUsesTheConfiguredCadence()
    {
        using var scene = new Scene();
        HaltUnderPointer(scene);
        var engine = scene.Engine;
        var position = engine.Current.Center;
        engine.SetSettings(engine.Settings with { TimeStep = 1.0 / 120, SubSteps = 3 });
        Assert.Equal(position, engine.Current.Center);
        Assert.Equal(2, engine.AdvanceTo(scene.Time + Dt, Open));
    }

    private static (Dip Velocity, double Range) Throw(Dip cursorVelocity)
    {
        using var scene = new Scene();
        HaltUnderPointer(scene);
        var start = scene.Time;
        scene.Run(0.30, t => cursorVelocity * (t - start));
        var held = scene.Engine.Current;
        Assert.True(scene.Engine.Release());
        Assert.Equal(held.Velocity, scene.Engine.Current.Velocity);
        double range = 0;
        scene.Run(1.7, inspect: s =>
        {
            if (s.Phase == BodyPhase.Airborne)
                range = Math.Max(range, s.Center.X - held.Center.X);
        });
        return (held.Velocity, range);
    }

    private static PhysicsState[] Trace(int batch, int renderStride)
    {
        using var scene = new Scene();
        HaltUnderPointer(scene);
        var start = scene.Time;
        var states = new List<PhysicsState>();
        for (var i = 1; i <= 192; i++)
        {
            var elapsed = i * Dt;
            Assert.True(scene.Engine.SamplePointer(start + elapsed,
                new(90 * (Math.Cos(elapsed * 8) - 1), 90 * Math.Sin(elapsed * 8))));
            if (i % renderStride == 0)
                _ = scene.Engine.SamplePose(start + elapsed);
            if (i % batch == 0)
                scene.Engine.AdvanceTo(start + elapsed, Open);
            if (i % 12 == 0)
                states.Add(scene.Engine.Current);
        }
        return states.ToArray();
    }

    [Theory]
    [InlineData(2, CancelReason.None)]
    [InlineData(7, CancelReason.None)]
    [InlineData(12, CancelReason.None)]
    [InlineData(7, CancelReason.LostCapture)]
    [InlineData(7, CancelReason.FocusLost)]
    public void PinCatchAndEarlyReleasePreserveThePhysicalState(int frames, CancelReason reason)
    {
        using var engine = new PhysicsEngine(new Dip(0, 100), Open, gripModel: GripModel.Revolute);
        engine.ResetClock(0);
        engine.AdvanceTo(6 * Dt, Open);
        var gesture = new PointerGesture(engine, deduplicate: true);
        var before = engine.Current;
        var local = engine.Geometry.Foot;
        var hit = before.Center + local.Rotate(before.Angle);
        Assert.True(gesture.Press(hit, local));
        Assert.Equal(BodyPhase.Held, engine.Current.Phase);
        Assert.Equal(local, engine.LocalGripAnchor);
        Assert.Equal(before.Center, engine.Current.Center);
        Assert.Equal(before.Angle, engine.Current.Angle);
        Assert.Equal(before.Velocity, engine.Current.Velocity);
        Assert.Equal(before.AngularVelocity, engine.Current.AngularVelocity);
        PhysicsStepObservation step = default;
        engine.StepObserved += observed => step = observed;
        for (var i = 1; i <= frames; i++)
        {
            var time = (6 + i) * Dt;
            gesture.Move(time, hit + new Dip(i * 5, -i * 3));
            engine.AdvanceTo(time, Open);
        }
        Assert.Equal(local, step.InitialLocalAnchor);
        Assert.InRange(step.TakeUpProgress!.Value, 0.001, 0.99);
        Assert.True((engine.LocalGripAnchor - engine.Geometry.Collar).Length < (local - engine.Geometry.Collar).Length);
        var held = engine.Current;
        var drawn = engine.SamplePose();
        if (reason == CancelReason.None)
            Assert.Equal(GestureResult.Released, gesture.Release());
        else
            Assert.Equal(GestureResult.Cancelled, gesture.Cancel(reason));
        Assert.Equal(BodyPhase.Airborne, engine.Current.Phase);
        Assert.Null(engine.JointTarget);
        Assert.Equal(drawn.Center, engine.SamplePose().Center);
        Assert.Equal(drawn.Angle, engine.SamplePose().Angle);
        Assert.Equal(held.Center, engine.Current.Center);
        Assert.Equal(held.Angle, engine.Current.Angle);
        Assert.Equal(held.Velocity, engine.Current.Velocity);
        Assert.Equal(held.AngularVelocity, engine.Current.AngularVelocity);
        var events = new List<PhysicsEvent>();
        while (engine.TryReadEvent(out var entry))
            events.Add(entry);
        var end = Assert.Single(events, e => e.Kind is PhysicsEventKind.Released or PhysicsEventKind.GrabCancelled);
        Assert.Equal(reason, end.Reason);
        Assert.Equal(reason == CancelReason.None ? 1.0 : null, end.ThrowGain);
        Assert.Equal(GestureResult.None, gesture.Release());
        Assert.True(gesture.Press(engine.Current.Collar.Position, engine.Geometry.Collar));
        Assert.Equal(engine.Geometry.Collar, engine.LocalGripAnchor);
    }

    [Fact]
    public void PinKeepsCaptureAtWallAndFollowsThePointerBack()
    {
        var world = new WorldSnapshot(new Arena(0, 0, 420, 680));
        using var engine = new PhysicsEngine(new Dip(210, 330), world, gripModel: GripModel.Revolute);
        engine.ResetClock(0);
        var hit = engine.Current.Collar.Position;
        Assert.True(engine.BeginGrab(hit, engine.Geometry.Collar));
        var constrained = 0;
        engine.StepObserved += step =>
        {
            if (step.TargetLimited == true)
                constrained++;
            Assert.InRange(engine.Geometry.Extreme(step.State.Center, step.State.Angle, new(1, 0)).X, 0, 421);
        };
        for (var i = 1; i <= 138; i++)
        {
            var delta = 9 * (i <= 60 ? i : Math.Max(0, 120 - i));
            Assert.True(engine.SamplePointer(i * Dt, hit + new Dip(delta, 0)));
            engine.AdvanceTo(i * Dt, world);
            Assert.Equal(BodyPhase.Held, engine.Current.Phase);
        }
        Assert.True(constrained > 20);
        Assert.InRange((hit - engine.Current.Collar.Position).Length, 0, 1);
        Assert.True(engine.Release());
        Assert.Null(engine.JointTarget);
    }

    [Fact]
    public void PinDelaysTransferByTheFloorAndResumesItAfterLifting()
    {
        var world = new WorldSnapshot(new Arena(0, 0, 420, 680));
        var geometry = new BodyGeometry();
        using var engine = new PhysicsEngine(new Dip(210, world.Bounds.Bottom - geometry.Foot.Y), world,
            geometry: geometry, gripModel: GripModel.Revolute);
        engine.ResetClock(0);
        var hit = engine.Current.Foot.Position;
        Assert.True(engine.BeginGrab(hit, geometry.Foot));
        PhysicsStepObservation step = default;
        engine.StepObserved += observed => step = observed;
        for (var i = 1; i <= 30; i++)
            engine.AdvanceTo(i * Dt, world);
        Assert.True(step.TargetLimited);
        Assert.InRange(step.TakeUpProgress!.Value, 0, 0.99);
        Assert.Equal(BodyPhase.Held, engine.Current.Phase);
        for (var i = 31; i <= 112; i++)
        {
            Assert.True(engine.SamplePointer(i * Dt, hit - new Dip(0, Math.Min(i - 30, 24) * 7.5)));
            engine.AdvanceTo(i * Dt, world);
        }
        Assert.False(step.TargetLimited);
        Assert.Equal(1, step.TakeUpProgress);
        Assert.Equal(geometry.Collar, step.LocalAnchor);
        Assert.Equal(BodyPhase.Held, engine.Current.Phase);
    }

    [Fact]
    public void PinRepeatedGripAndThrowDecorrelateFromThePreviousAnchor()
    {
        var world = new WorldSnapshot(new Arena(-800, -200, 800, 360));
        using var engine = new PhysicsEngine(new Dip(0, 210), world, gripModel: GripModel.Revolute);
        var tick = 0;
        engine.ResetClock(0);
        var boosted = 0;
        for (var cycle = 0; cycle < 100; cycle++)
        {
            var point = engine.Current.Collar.Position;
            Assert.True(engine.BeginGrab(point, engine.Geometry.Collar));
            for (var i = 1; i <= 28; i++)
            {
                var elapsed = ++tick * Dt;
                var offset = new Dip(0, -Math.Min(i, 20) * 4 - Math.Max(0, i - 20) * 6);
                Assert.True(engine.SamplePointer(elapsed, point + offset));
                engine.AdvanceTo(elapsed, world);
            }
            Assert.NotNull(engine.JointTarget);
            var before = engine.Current;
            Assert.True(engine.Release());
            Assert.Null(engine.JointTarget);
            Assert.Equal(before.Center, engine.Current.Center);
            Assert.Equal(before.Angle, engine.Current.Angle);
            Assert.Equal(before.AngularVelocity, engine.Current.AngularVelocity);
            var observed = new List<PhysicsEvent>();
            while (engine.TryReadEvent(out var entry))
                observed.Add(entry);
            var release = Assert.Single(observed, e => e.Kind == PhysicsEventKind.Released);
            Assert.InRange(release.ThrowGain!.Value, 1, engine.Settings.ThrowGain);
            if (release.ThrowGain > 1)
                boosted++;
            Assert.InRange((engine.Current.Velocity - before.Velocity * release.ThrowGain.Value).Length, 0, 0.01);
            for (var i = 0; i < 145; i++)
                engine.AdvanceTo(++tick * Dt, world);
            Assert.True(engine.Current.Center.IsPosition);
            Assert.InRange(engine.Current.Velocity.Length, 0, engine.Settings.LinearSpeedLimit + 0.01);
        }
        Assert.True(boosted > 90);
        Assert.Equal(0, engine.DiscardedEvents);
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

    private sealed class Scene : IDisposable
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
        public void Dispose() => Engine.Dispose();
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
