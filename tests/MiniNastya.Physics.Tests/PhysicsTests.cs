using MiniNastya.Core.Physics;
using Xunit;

namespace MiniNastya.Physics.Tests;

public sealed class PhysicsTests(Xunit.Abstractions.ITestOutputHelper output)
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
    public void FirstJumpAndBurstKeepGestureUntilButtonUp()
    {
        using var scene = new Scene();
        var gesture = new PointerGesture(scene.Engine);
        Assert.True(gesture.Press(scene.Engine.Current.Collar.Position));
        Assert.Equal(GestureResult.GrabStarted, gesture.Move(0, new(900, -800)));
        for (var i = 0; i < 2048; i++)
            gesture.Move(0, new(i % 2 == 0 ? -900 : 900, 600));
        gesture.Move(0, new(double.NaN, 0));
        scene.Run(0.1);
        Assert.Equal(new Dip(900, 600), scene.Engine.SamplePose().Grab);
        Assert.True(gesture.IsDragging);
        Assert.Equal(GestureResult.Released, gesture.Release());
        Assert.Equal(GestureResult.None, gesture.Release());
        Assert.Null(scene.Engine.SamplePose().Grab);
    }

    [Fact]
    public void PointerRemainsExactEvenOutsideArenaUntilRelease()
    {
        using var scene = new Scene();
        HaltUnderPointer(scene);
        var point = new Dip(24, -23);
        Assert.True(scene.Engine.SamplePointer(scene.Time, point));
        var view = scene.Engine.SamplePose();
        Assert.Equal(point, view.Grab);
        Assert.True((view.Collar - point).Length <= scene.Engine.Settings.MaxLength + 1e-6);
        var far = new Dip(50000, -70000);
        Assert.True(scene.Engine.SamplePointer(scene.Time, far));
        scene.Run(0.2);
        Assert.Equal(far, scene.Engine.SamplePose().Grab);
        Assert.DoesNotContain(scene.Events(), e => e.Kind == PhysicsEventKind.GrabCancelled);
        Assert.True(scene.Engine.Release());
        Assert.Null(scene.Engine.SamplePose().Grab);
        scene.Run(4);
        Assert.Equal(BodyPhase.Supported, scene.Engine.Current.Phase);
    }

    [Fact]
    public void LayoutChangeRevalidatesSupportAndPreservesHeldGesture()
    {
        using var scene = new Scene();
        HaltUnderPointer(scene);
        var edge = new WorldSnapshot(new Arena(-250, -360, 250, 150), topology: 1);
        scene.Run(Dt, worldAt: _ => edge);
        Assert.NotNull(scene.Engine.Current.Grab);
        Assert.True(scene.Engine.Release());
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
            scene.Run(Dt, _ => to, s =>
            {
                Assert.True(s.Center.IsPosition);
                Assert.True(w.Bounds.Left <= s.Center.X && s.Center.X <= w.Bounds.Right);
                Assert.True(s.Velocity.Length <= settings.LinearSpeedLimit + 1e-6);
                Assert.True(Math.Abs(s.AngularVelocity) <= settings.AngularSpeedLimit + 1e-6);
                Assert.True(double.IsFinite(s.Torque) && double.IsFinite(s.ClothForce.Length) && double.IsFinite(s.Acceleration.Length));
                Assert.InRange(s.Dizziness, 0, 1);
                Assert.Equal(BodyPhase.Held, s.Phase);
                var desired = s.Grab!.Value - scene.Engine.Geometry.Collar.Rotate(s.Angle);
                var nearest = scene.Engine.Geometry.InsideBounds(w.Bounds, desired, s.Angle);
                var minimum = (desired - nearest).Length;
                Assert.True(s.ClothLength <= Math.Max(settings.MaxLength, minimum) + 0.011);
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

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(240)]
    public void FastDragTracksPointerWithInertia(int hz)
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive);
        HaltUnderPointer(scene);
        double peak = 0, sum = 0, swing = 0, extension = 0, lateral = 0;
        var count = 0;
        for (int i = 1; i <= hz; i++)
        {
            var t = (double)i / hz;
            var point = new Dip(260 * Math.Sin(2 * Math.PI * t), 70 * Math.Sin(4 * Math.PI * t));
            scene.Engine.SamplePointer(scene.Time + t, point);
            scene.Engine.AdvanceTo(scene.Time + t, Open);
            var view = scene.Engine.SamplePose();
            Assert.Equal(point, view.Grab);
            var link = view.Collar - point;
            extension = Math.Max(extension, link.Length - scene.Engine.Settings.RestLength);
            if (link.Length >= scene.Engine.Settings.RestLength)
                lateral = Math.Max(lateral, Math.Abs(link.X) / link.Length);
            var lag = Math.Abs(link.X);
            peak = Math.Max(peak, lag);
            sum += lag;
            swing = Math.Max(swing, Math.Abs(view.Angle));
            count++;
        }
        output.WriteLine($"hz={hz} mean={sum / count:F2} peak={peak:F2} swing={swing:F2}");
        output.WriteLine($"radial extension={extension:F2} lateral={lateral:F3}");
        Assert.True(lateral > 0.7);
        Assert.InRange(extension, 20, scene.Engine.Settings.StretchLimit);
        Assert.True(peak < scene.Engine.Settings.MaxLength);
        Assert.True(swing > 0.3);
    }

    [Fact]
    public void HeldPoseAdvancesBetweenTicksAndDoesNotRewindOnThrow()
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive);
        HaltUnderPointer(scene);
        var start = scene.Time;
        scene.Run(0.3, t => new Dip((t - start) * 650, 0));
        var engine = scene.Engine;
        var step = engine.Settings.TimeStep;
        var first = engine.SamplePose(scene.Time);
        var middle = engine.SamplePose(scene.Time + step * 0.5);
        Assert.True(middle.Center.X > first.Center.X);
        Assert.True(engine.Release());
        var released = engine.SamplePose(scene.Time + step * 0.5);
        Assert.Equal(middle.Center, released.Center);
        Assert.Equal(middle.Angle, released.Angle);
        Assert.Null(released.Grab);
        Assert.True(engine.Current.Velocity.X > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WallImpactDuringDragKeepsGripUntilRelease(bool interactive)
    {
        using var scene = new Scene(new WorldSnapshot(new Arena(-420, -550, 420, 400)),
            interactive ? PhysicsSettings.Interactive : new PhysicsSettings());
        HaltUnderPointer(scene);
        var start = scene.Time;
        scene.Run(0.7, t => new Dip(Math.Min(420, (t - start) * 1450), -40),
            s => Assert.Equal(BodyPhase.Held, s.Phase));
        var events = scene.Events();
        Assert.Contains(events, e => e.Kind == PhysicsEventKind.Impact && e.Contact?.SurfaceId == "$right");
        Assert.DoesNotContain(events, e => e.Kind is PhysicsEventKind.GrabCancelled or PhysicsEventKind.Released);
        Assert.True(scene.Engine.Release());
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
    [InlineData(1, 60)]
    [InlineData(-1, 144)]
    [InlineData(1, 30)]
    public void FastOrbitFollowsPointerDirection(int sign, int hz)
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive);
        HaltUnderPointer(scene);
        var engine = scene.Engine;
        double previous = 0, peak = 0, angle = 0, minimum = double.MaxValue;
        for (int i = 1; i <= 4 * hz; i++)
        {
            var t = (double)i / hz;
            var now = scene.Time + t;
            var point = new Dip(Math.Sin(t * 15), -sign * Math.Cos(t * 15)) * (140 * Math.Min(1, t / .35));
            engine.SamplePointer(now, point);
            engine.AdvanceTo(now, Open);
            var current = engine.SamplePose(now).Angle * sign;
            if (i == hz) angle = current;
            if (i > hz)
            {
                var speed = (current - previous) * hz;
                peak = Math.Max(peak, speed);
                minimum = Math.Min(minimum, speed);
            }
            previous = current;
        }
        output.WriteLine($"spin={sign} hz={hz} min={minimum:F2} peak={peak:F2} total={previous-angle:F2}");
        Assert.InRange(previous - angle, 43, 47);
        Assert.InRange(minimum, 5, 16);
        Assert.InRange(peak, 14, 24);
    }

    [Fact]
    public void AbruptStopAfterLoopsDoesNotReplayPath()
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive);
        HaltUnderPointer(scene);
        var engine = scene.Engine;
        var stop = new Dip(140, 0);
        double overshoot = 0, tail = 0, radialPeak = 0, residualStretch = 0;
        for (int i = -240; i <= 480; i++)
        {
            double t = i / 120.0;
            var now = scene.Time + 2 + t;
            var point = t < 0 ? stop.Rotate(t * 15) : stop;
            engine.SamplePointer(now, point);
            engine.AdvanceTo(now, Open);
            var error = (engine.SamplePose(now).Collar - stop - new Dip(0, engine.Settings.RestLength)).Length;
            if (i > 0) overshoot = Math.Max(overshoot, error);
            if (i >= 0)
            {
                Assert.True((engine.JointTarget!.Value - stop).Length < 1e-6);
                radialPeak = Math.Max(radialPeak, (engine.SamplePose(now).Collar - stop).Length);
            }
            if (i >= 12)
                residualStretch = Math.Max(residualStretch, engine.Current.ClothLength - engine.Settings.RestLength);
            if (i >= 420) tail = Math.Max(tail, error);
        }
        output.WriteLine($"stop peak={overshoot:F2} tail={tail:F2}");
        output.WriteLine($"radial stop={radialPeak:F2} residual={residualStretch:F2}");
        Assert.True(radialPeak < engine.Settings.MaxLength);
        Assert.True(residualStretch < engine.Settings.StretchLimit / 2);
        Assert.InRange(tail, 0, 8);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void HeldBodySwingsAboutStationaryCursorAndSettles(int sign)
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive);
        HaltUnderPointer(scene);
        var start = scene.Time;
        var stop = new Dip(sign * 100, 0);
        scene.Run(0.25, t => stop * ((t - start) / 0.25));
        var tilt = sign * scene.Engine.Current.Angle;
        double rebound = 0, drift = 0;
        scene.Run(1.5, _ => stop, state =>
        {
            rebound = Math.Max(rebound, -sign * state.Angle);
            if (scene.Time > start + 0.35)
                drift = Math.Max(drift, Math.Abs(scene.Engine.SamplePose().Collar.X - stop.X));
        });
        scene.Run(3, _ => stop);
        var final = scene.Engine.Current;
        output.WriteLine($"pendulum tilt={tilt:F3} rebound={rebound:F3} drift={drift:F2} final={final.Angle:F3}");
        Assert.True(tilt > 0.3);
        Assert.InRange(rebound, 0.1, tilt);
        Assert.InRange(drift, 10, scene.Engine.Settings.RestLength);
        Assert.InRange(Math.Abs(final.Angle), 0, 0.05);
        Assert.Equal(BodyPhase.Held, final.Phase);
    }

    [Theory]
    [InlineData(0, 64)]
    [InlineData(0, -60)]
    [InlineData(15, 5)]
    public void DragKeepsPressedPointDuringSwing(double x, double y)
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive with { TransferToCollar = false });
        var engine = scene.Engine;
        var gesture = new PointerGesture(engine);
        var before = engine.SamplePose();
        var local = new Dip(x, y);
        var down = before.Center + local.Rotate(before.Angle);
        Assert.True(gesture.Press(down));
        var cursor = down + new Dip(10, -5);
        Assert.Equal(GestureResult.GrabStarted, gesture.Move(0, cursor));
        Assert.Equal(before.Center, engine.SamplePose().Center);
        Assert.True((engine.SamplePose().Collar - down).Length < 0.001);
        scene.Run(0.1, _ => cursor);
        var pose = engine.SamplePose();
        var offset = (pose.Collar - pose.Center).Rotate(-pose.Angle);
        Assert.True((offset - local).Length < 0.001);
        scene.Run(0.2, _ => cursor);
        pose = engine.SamplePose();
        Assert.True(((pose.Collar - pose.Center).Rotate(-pose.Angle) - local).Length < 0.001);
        Assert.True((pose.Collar - engine.Current.Collar.Position).Length < 0.001);
        Assert.Equal(cursor, pose.Grab);
        Assert.Equal(GestureResult.Released, gesture.Release());
    }

    [Fact]
    public void CatchAtFootCannotTeleportToDistantPointer()
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive);
        var engine = scene.Engine;
        var gesture = new PointerGesture(engine);
        var start = engine.SamplePose().Center;
        Assert.True(gesture.Press(start + engine.Geometry.Foot));
        var cursor = new Dip(700, -250);
        Assert.Equal(GestureResult.GrabStarted, gesture.Move(0, cursor));
        Assert.Equal(start, engine.SamplePose().Center);
        var last = start;
        for (int i = 1; i <= 120; i++)
        {
            var time = i / 120.0;
            gesture.Move(time, cursor);
            engine.AdvanceTo(time, Open);
            Assert.True((engine.Current.Center - last).Length <= engine.Settings.LinearSpeedLimit / 120 + 1e-6);
            last = engine.Current.Center;
            Assert.Equal(cursor, engine.SamplePose().Grab);
        }
        Assert.True((engine.Current.Collar.Position - cursor).Length < engine.Settings.MaxLength);
    }

    [Fact]
    public void SpringStretchesOvershootsAndSettlesBelowCursor()
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive);
        HaltUnderPointer(scene);
        var engine = scene.Engine;
        var start = engine.Current.Collar.Position;
        var span = new Dip(0, engine.Settings.RestLength);
        Assert.InRange((start - span).Length, 0, 1);
        Assert.InRange(engine.Current.Center.Y + engine.Geometry.Head.Y - engine.Geometry.Radius, 8, 14);
        var cursor = new Dip(0, -80);
        var step = engine.Settings.TimeStep;
        double overshoot = 0;
        for (int i = 1; i <= 120; i++)
        {
            var now = scene.Time + i * step;
            engine.SamplePointer(now, cursor);
            engine.AdvanceTo(now, Open);
            Assert.True((engine.JointTarget!.Value - cursor).Length < 1e-6);
            if (i == 1)
            {
                Assert.InRange(start.Y - engine.Current.Collar.Position.Y, 0.01, 4);
                Assert.True(engine.Current.ClothForce.Y < 0);
            }
            overshoot = Math.Max(overshoot, cursor.Y + span.Y - engine.Current.Collar.Position.Y);
        }
        var error = (engine.Current.Collar.Position - cursor - span).Length;
        output.WriteLine($"spring overshoot={overshoot:F2} settled={error:F2}");
        Assert.InRange(overshoot, 1, 35);
        Assert.InRange(error, 0, 1);
    }

    [Fact]
    public void TetherPullsAlongTheActualLinkAndLeavesSlackUnloaded()
    {
        var settings = PhysicsSettings.Interactive;
        foreach (var distance in new[] { 24.0, 80.0 })
        {
            using var scene = new Scene(settings: settings);
            HaltUnderPointer(scene);
            var engine = scene.Engine;
            var cursor = engine.Current.Collar.Position + new Dip(distance, 0);
            var now = scene.Time + settings.TimeStep;
            engine.SamplePointer(now, cursor);
            engine.AdvanceTo(now, Open);
            var state = engine.Current;
            var force = state.ClothForce;
            if (distance < settings.RestLength)
                Assert.True(force.Length < 100);
            else
            {
                var link = cursor - state.Collar.Position;
                Assert.True(force.X > 0);
                Assert.True(Dip.Dot(force, link) > 0.96 * force.Length * link.Length);
                Assert.True(state.AngularVelocity > 0);
            }
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(-1, true)]
    [InlineData(1, true, 1)]
    [InlineData(-1, true, 1)]
    [InlineData(1, true, 2)]
    [InlineData(-1, true, 2)]
    [InlineData(1, true, 3)]
    [InlineData(-1, true, 3)]
    [InlineData(1, false, 0, 1600)]
    [InlineData(-1, false, 0, 1600)]
    public void WideSweepAndOrbitBrakeWithoutAnotherTurn(int sign, bool orbit, int quarter = 0, int distance = 900)
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive);
        HaltUnderPointer(scene);
        var engine = scene.Engine;
        var end = new Dip(distance * sign, 0);
        var from = distance > 900 ? end * -0.5 : default;
        if (from != default) scene.Run(3, _ => from);
        double initial = 0, excursion = 0, arrival = double.PositiveInfinity;
        for (int i = -120; i <= 120; i++)
        {
            var t = i / 120.0;
            var now = scene.Time + 1 + t;
            var point = orbit ? new Dip(140, 0).Rotate(quarter * Math.PI / 2 + Math.Min(0, t) * 15 * sign)
                : from + end * Math.Clamp(1 + t / 0.1, 0, 1);
            engine.SamplePointer(now, point);
            engine.AdvanceTo(now, Open);
            if (i == 0) initial = engine.Current.Angle;
            if (i < 0) continue;
            excursion = Math.Max(excursion, Math.Abs(engine.Current.Angle - initial));
            if (engine.Current.ClothLength >= 100) arrival = double.PositiveInfinity;
            else arrival = Math.Min(arrival, t);
        }
        output.WriteLine($"brake orbit={orbit} sign={sign} quarter={quarter} distance={distance} arrival={arrival:F3} maxAngle={excursion:F2}");
        Assert.True(arrival <= (distance > 900 ? 0.30 : 0.16));
        Assert.True(excursion < Math.Tau);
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

    [Fact]
    public void CentralGripSpinsInBothDirections()
    {
        foreach (var radius in new[] { 0, 3, 6, 8, 10, 12 })
        {
            var turns = new List<double>();
            for (int i = 0; i < 8; ++i)
            foreach (int sign in new[] { -1, 1 })
            {
                using var scene = new Scene(settings: PhysicsSettings.Interactive);
                var engine = scene.Engine;
                var gesture = new PointerGesture(engine);
                var local = new Dip(Math.Sin(i * Math.PI / 4), -Math.Cos(i * Math.PI / 4)) * radius;
                var down = engine.SamplePose().Center + local;
                Assert.True(gesture.Press(down));
                Assert.Equal(GestureResult.GrabStarted, gesture.Move(0, down + new Dip(10, 0)));
                Dip Orbit(double t) => down + new Dip(Math.Sin(t * 15), -sign * Math.Cos(t * 15)) * (140 * Math.Min(1, t / .35));
                Assert.True((engine.SamplePose().Collar - down).Length < 0.001);
                scene.Run(1, Orbit);
                var held = engine.SamplePose();
                var actual = (held.Collar - held.Center).Rotate(-held.Angle);
                var expected = engine.Geometry.Collar;
                Assert.True((actual - expected).Length < 0.001);
                var angle = engine.SamplePose().Angle;
                scene.Run(3, Orbit);
                turns.Add(sign * (engine.SamplePose().Angle - angle) / Math.Tau);
            }
            Assert.InRange(turns.Min(), 6.5, 8);
            output.WriteLine($"radius={radius} min={turns.Min():F2} max={turns.Max():F2}");
        }
    }

    [Theory]
    [InlineData(12, 12)]
    [InlineData(24, 10)]
    [InlineData(40, 8)]
    [InlineData(60, 10)]
    [InlineData(80, 12)]
    public void CompactOrbitAfterCollarTransfer(int radius, int rate)
    {
        foreach (var sign in new[] { -1, 1 })
        {
            using var scene = new Scene(settings: PhysicsSettings.Interactive);
            var engine = scene.Engine;
            var gesture = new PointerGesture(engine);
            var down = engine.SamplePose().Center + new Dip(11, 12);
            Assert.True(gesture.Press(down));
            Assert.Equal(GestureResult.GrabStarted, gesture.Move(0, down + new Dip(10, 0)));
            scene.Run(3, _ => down);
            var start = engine.SamplePose().Angle;
            scene.Run(4, t => down + new Dip(radius, 0).Rotate((t - 3) * sign * rate) * Math.Min(1, (t - 3) / .35));
            var turns = sign * (engine.SamplePose().Angle - start) / Math.Tau;
            output.WriteLine($"radius={radius} sign={sign} start={start:F2} turns={turns:F2}");
            Assert.InRange(turns, 3.5, 8);
            var end = engine.SamplePose();
            scene.Run(1, _ => end.Grab!.Value);
            Assert.True(Math.Abs(engine.SamplePose().Angle - end.Angle) < Math.Tau);
        }
    }

    [Fact]
    public void CornerDragDoesNotStartContinuousSpin()
    {
        using var scene = new Scene(settings: PhysicsSettings.Interactive);
        HaltUnderPointer(scene);
        var start = scene.Time;
        var angle = scene.Engine.SamplePose().Angle;
        scene.Run(2, t => new Dip(Math.Min(t - start, .4), Math.Clamp(t - start - .4, 0, .4)) * 300,
            _ => Assert.True(Math.Abs(scene.Engine.SamplePose().Angle - angle) < Math.PI));
    }

    [Theory]
    [InlineData(32, 0)]
    [InlineData(135, 0)]
    [InlineData(250, 13)]
    public void CatchInFlightBrakesImmediatelyWithoutWaitingForDrag(int gap, int side)
    {
        var world = new WorldSnapshot(new Arena(-900, -4500, 900, 0));
        var settings = PhysicsSettings.Interactive with { LinearDamping = 0 };
        using var engine = new PhysicsEngine(new(0, -3700), world, settings);
        engine.ResetClock(0);
        var tick = 0;
        void Step() => engine.AdvanceTo(++tick * settings.TimeStep, world);
        while (engine.SamplePose().ContactPoint.Y < -gap && tick < 320) Step();
        var before = engine.Current;
        Assert.True(before.Velocity.Y > 2900);
        var hand = before.Center + new Dip(side, -30);
        var gesture = new PointerGesture(engine);
        Assert.True(gesture.Press(hand));
        Assert.True(gesture.IsDragging);
        Assert.Equal(before.Center, engine.Current.Center);
        Assert.Equal(before.Velocity, engine.Current.Velocity);
        var previous = before.Center;
        double maxStep = 0;
        for (int i = 0; i < 120; i++)
        {
            // No move event until long after the old click threshold would have failed.
            if (i == 36) gesture.Move(tick * settings.TimeStep, hand + new Dip(8, 0));
            Step();
            if (i == 0 && gap > 100)
                Assert.InRange(engine.Current.Velocity.Y, before.Velocity.Y - 650, before.Velocity.Y);
            maxStep = Math.Max(maxStep, (engine.Current.Center - previous).Length);
            Assert.True(engine.SamplePose().ContactPoint.Y <= .001);
            Assert.Equal(BodyPhase.Held, engine.Current.Phase);
            previous = engine.Current.Center;
        }
        output.WriteLine($"catch={gap} speed={before.Velocity.Y:F1} maxStep={maxStep:F2}");
        Assert.True(maxStep <= before.Velocity.Y * settings.TimeStep + .1);
        Assert.Equal(GestureResult.Released, gesture.Release());
    }

    [Theory]
    [InlineData(60)]
    [InlineData(144)]
    [InlineData(240)]
    public void FastLandingDoesNotRewindTheRenderedBody(int hz)
    {
        var world = new WorldSnapshot(new Arena(-900, -4500, 900, 0));
        using var engine = new PhysicsEngine(new(0, -3700), world,
            PhysicsSettings.Interactive with { LinearDamping = 0 });
        engine.ResetClock(0);
        var previous = engine.SamplePose();
        for (int i = 1; i <= 3 * hz; i++)
        {
            double now = (double)i / hz;
            engine.AdvanceTo(now, world);
            var shown = engine.SamplePose(now);
            if (engine.Current.Phase == BodyPhase.Landing)
            {
                var rise = previous.Center.Y - shown.Center.Y;
                output.WriteLine($"landing={hz} rise={rise:F2} speed={engine.Current.Velocity.Y:F1}");
                Assert.True(rise <= Math.Max(0, -engine.Current.Velocity.Y) / hz + 1);
                Assert.True(shown.Center.Y >= engine.Current.Center.Y - Math.Abs(engine.Current.Velocity.Y) * engine.Settings.TimeStep - .1);
                return;
            }
            previous = shown;
        }
        Assert.Fail("Floor contact was missed.");
    }

    [Theory]
    [InlineData(0, -60)]
    [InlineData(-18, 8)]
    [InlineData(0, 0)]
    [InlineData(0, 64)]
    public void TransferSlidesInTheBodyWithoutApplyingAReleaseImpulse(int x, int y)
    {
        foreach (var releaseStep in new[] { 1, 10, 20, 40 })
        {
            using var e = new PhysicsEngine(default, Open, PhysicsSettings.Interactive);
            e.ResetClock(0);
            var grip = new PointerGesture(e);
            var local = new Dip(x, y);
            var previous = local;
            Assert.True(grip.Press(local, local));
            Assert.True(grip.IsDragging);
            for (int i = 1; i <= releaseStep; i++)
            {
                double time = i / 120.0;
                grip.Move(time, local + new Dip(time * 180, -time * 320));
                e.AdvanceTo(time, Open);
                var state = e.Current;
                var at = (state.Collar.Position - state.Center).Rotate(-state.Angle);
                Assert.InRange((at - previous).Length, 0, 4.5);
                Assert.True((at - e.Geometry.Collar).Length <= (previous - e.Geometry.Collar).Length + 1e-8);
                previous = at;
            }
            if (releaseStep == 40) Assert.True((previous - e.Geometry.Collar).Length < .001);
            var held = e.Current;
            Assert.Equal(GestureResult.Released, grip.Release());
            Assert.Equal(held.Center, e.Current.Center);
            Assert.Equal(held.Angle, e.Current.Angle);
            Assert.Equal(held.Velocity, e.Current.Velocity);
            Assert.Equal(held.AngularMomentum, e.Current.AngularMomentum);
            Assert.Null(e.JointTarget);
        }
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(125)]
    [InlineData(500)]
    [InlineData(1000)]
    public void ReciprocatingInputKeepsVerticalSwingWithoutContinuousTurns(int mouse)
    {
        foreach (bool abrupt in new[] { false, true })
        {
            using var e = new PhysicsEngine(default, Open, PhysicsSettings.Interactive);
            e.ResetClock(0);
            Assert.True(e.BeginGrab(e.Geometry.Collar));
            double low = 900, high = -900, peak = 0;
            int k = 0;
            for (int i = 1; i <= 14 * 120; i++)
            {
                while (k * 120 < i * mouse)
                {
                    var t = ++k / (double)mouse;
                    var u = Math.Clamp(t - 3, 0, 4);
                    var x = abrupt ? 400 - Math.Abs((2400 * u + 400) % 1600 - 800) : 240 * Math.Sin(6 * u);
                    Assert.True(e.SamplePointer(t, e.Geometry.Collar + new Dip(x, 0)));
                }
                e.AdvanceTo(i / 120.0, Open);
                if (i <= 360 || i > 840) continue;
                peak = Math.Max(peak, Math.Abs(e.Current.Angle));
                low = Math.Min(low, e.Current.Center.Y);
                high = Math.Max(high, e.Current.Center.Y);
            }
            Assert.InRange(peak, .2, Math.Tau);
            Assert.True(high - low > 25);
            Assert.True(e.Current.Velocity.Length < 1 && Math.Abs(e.Current.AngularVelocity) < .05);
        }
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(125)]
    [InlineData(500)]
    [InlineData(1000)]
    public void AlternatingCornersDoNotWindUpTheFabric(int mouseHz)
    {
        using var engine = new PhysicsEngine(default, Open, PhysicsSettings.Interactive);
        engine.ResetClock(0);
        Assert.True(engine.BeginGrab(engine.Geometry.Collar));
        var packet = 0;
        double start = 0, peakLength = 0;
        for (int step = 1; step <= 7 * 120; step++)
        {
            while ((packet + 1) * 120 <= step * mouseHz)
            {
                var t = ++packet / (double)mouseHz;
                var u = Math.Max(0, t - 3);
                var offset = new Dip(220 * u, 80 - Math.Abs((780 * u + 80) % 320 - 160));
                Assert.True(engine.SamplePointer(t, engine.Geometry.Collar + offset));
            }
            engine.AdvanceTo(step / 120.0, Open);
            if (step == 3 * 120) start = engine.Current.Angle;
            var state = engine.Current;
            Assert.Equal(BodyPhase.Held, state.Phase);
            Assert.True(state.ClothForce.Length <= engine.Settings.MaxDragForce + 1e-6);
            peakLength = Math.Max(peakLength, state.ClothLength);
        }
        Assert.True(peakLength <= engine.Settings.MaxLength);
        Assert.True(Math.Abs(engine.Current.Angle - start) < Math.Tau);
    }

    [Fact]
    public void InputBurstAndHitchRetainRecentSamplesWithoutUsingTheFuture()
    {
        using var e = new PhysicsEngine(default, Open, PhysicsSettings.Interactive);
        e.ResetClock(0);
        Assert.True(e.BeginGrab(default));
        for (int i = 1; i <= 8000; i++) Assert.True(e.SamplePointer(i / 8000.0, new(i / 8.0, 0)));
        Assert.Equal(1024, e.PendingPointerSamples);
        Assert.Equal(6976, e.DiscardedPointerSamples);
        var observations = new List<PhysicsStepObservation>();
        e.StepObserved += observations.Add;
        Assert.Equal(6, e.AdvanceTo(1, Open));
        foreach (var observation in observations)
        {
            Assert.True(observation.PointerTime <= observation.Time + 1e-9);
            Assert.Equal(1000 * observation.PointerTime!.Value, observation.State.Grab!.Value.X, 6);
            Assert.Equal(BodyPhase.Held, observation.State.Phase);
        }
        Assert.Equal(0, e.PendingPointerSamples);
        Assert.False(e.SamplePointer(.2, default));
        Assert.False(e.SamplePointer(1, new(double.PositiveInfinity, 0)));
        Assert.True(e.Release(CancelReason.FocusLost));
        Assert.False(e.Release());
    }

    [Theory]
    [InlineData(231226)]
    [InlineData(20261222)]
    public void MixedStressResizesHitchesAndRepeatedCatches(int seed)
    {
        var random = new Random(seed);
        var world = Open;
        using var e = new PhysicsEngine(default, world, PhysicsSettings.Interactive);
        e.ResetClock(0);
        var gesture = new PointerGesture(e);
        double t = 0;
        int caught = 0;
        for (int i = 0; i < 30000; i++)
        {
            t += i % 313 == 0 ? .8 : random.Next(1, 36) * .001;
            if (i % 791 == 0)
                world = new(new(-1100, -900, random.Next(300, 1200), random.Next(250, 900)), topology: i);
            if (!gesture.IsPressed && random.NextDouble() < .15)
            {
                var pose = e.SamplePose();
                var local = new Dip(random.Next(-14, 15), random.Next(-60, 61));
                Assert.True(gesture.Press(pose.Center + local.Rotate(pose.Angle), local));
                caught++;
            }
            if (gesture.IsPressed && i % 11 != 0)
                gesture.Move(t, new(random.Next(-1400, 1400), random.Next(-1100, 1000)));
            Assert.InRange(e.AdvanceTo(t, world), 0, PhysicsEngine.MaxStepsPerUpdate);
            var s = e.Current;
            Assert.True(s.Center.IsPosition && double.IsFinite(s.Angle + s.AngularAcceleration + s.ClothForce.Length));
            Assert.True(s.Velocity.Length <= e.Settings.LinearSpeedLimit + 1e-7);
            Assert.InRange(Math.Abs(s.AngularVelocity), 0, e.Settings.AngularSpeedLimit);
            Assert.True((e.Geometry.InsideBounds(world.Bounds, s.Center, s.Angle) - s.Center).Length < 1e-6);
            Assert.Equal(gesture.IsDragging, s.Phase == BodyPhase.Held);
            if (i % 173 == 0) gesture.Cancel(CancelReason.Suspended);
            else if (random.NextDouble() < .04) gesture.Release();
            while (e.TryReadEvent(out _)) { }
        }
        Assert.True(caught > 900);
        Assert.Equal(0, e.DiscardedEvents);
    }

    [Fact]
    public void ThrowsAndCatchesRemainContinuousOnEverySideOfTheApex()
    {
        foreach (var phase in new[] { -1, 0, 1 })
        {
            using var e = new PhysicsEngine(new(0, 0), Open, PhysicsSettings.Interactive);
            e.ResetClock(0);
            var grip = new PointerGesture(e);
            var down = e.Geometry.Collar;
            Assert.True(grip.Press(down, down));
            int i = 0;
            void Step() => e.AdvanceTo(++i / 120.0, Open);
            for (; i < 180;)
            {
                var t = (i + 1) / 120.0;
                grip.Move(t, down + new Dip(350, -850) * Math.Max(0, t - 1.25));
                Step();
            }
            Assert.Equal(GestureResult.Released, grip.Release());
            Assert.True(e.Current.Velocity.Y < -300);
            if (phase >= 0)
                while (e.Current.Velocity.Y < phase * 150 && i < 420) Step();
            var before = e.Current;
            Assert.Equal(BodyPhase.Airborne, before.Phase);
            if (phase == 0) Assert.InRange(before.Velocity.Y, 0, 12);
            var local = new Dip(11, 42);
            Assert.True(grip.Press(before.Center + local.Rotate(before.Angle), local));
            Assert.Equal(BodyPhase.Held, e.Current.Phase);
            Assert.Equal(before.Velocity, e.Current.Velocity);
            Assert.Equal(before.AngularVelocity, e.Current.AngularVelocity);
            Assert.Equal(before.Center, e.Current.Center);
            Assert.Equal(before.Angle, e.Current.Angle);
            Step();
            Assert.True((e.Current.Center - before.Center).Length < 20);
        }
    }

    [Fact]
    public void LowerBodyLagsAndRelaxesWithoutChangingTheRigidFrame()
    {
        using var e = new PhysicsEngine(default, Open, PhysicsSettings.Interactive);
        e.ResetClock(0);
        Assert.True(e.BeginGrab(default));
        double max = 0;
        for (int i = 1; i <= 360; i++)
        {
            var t = i / 120.0;
            if (i <= 240) e.SamplePointer(t, new(130 * Math.Sin(t * 11), 0));
            else if (i == 241) e.Release();
            e.AdvanceTo(t, Open);
            var pose = e.SamplePose();
            Assert.InRange(Math.Abs(pose.LegShear), 0, .1);
            max = Math.Max(max, Math.Abs(pose.LegShear));
            Assert.Equal(e.Current.Center, e.SamplePose(0).Center);
        }
        Assert.True(max > .01);
        Assert.Equal(0, e.SamplePose().LegShear, 5);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 30)]
    [InlineData(false, 30)]
    public void WorkAreasAllowOnlyRealSeams(bool vertical, int gap)
    {
        var world = WorldSnapshot.Desktop(vertical
            ? [new(-550, -900, 400, -gap), new(-360, 0, 550, 900)]
            : [new(-900, -450, -gap, 450), new(0, -350, 900, 550)]);
        var axis = vertical ? new Dip(0, 1) : new Dip(1, 0);
        using var e = new PhysicsEngine(axis * -300, world, PhysicsSettings.Interactive);
        e.ResetClock(0);
        var hand = e.Current.Collar.Position;
        Assert.True(e.BeginGrab(hand));
        for (int i = 1; i <= 420; i++)
        {
            var t = i / 120.0;
            var target = hand + axis * (620 * Math.Min(t, 1));
            Assert.True(e.SamplePointer(t, target));
            var previous = e.Current.Center;
            e.AdvanceTo(t, world);
            Assert.Equal(BodyPhase.Held, e.Current.Phase);
            Assert.Equal(target, e.SamplePose().Grab);
            Assert.True((e.Current.Center - previous).Length < 20);
            if (gap != 0) Assert.True(Dip.Dot(e.Current.Center, axis) < -gap);
        }
        if (gap == 0) Assert.True(Dip.Dot(e.Current.Center, axis) > 250);
        Assert.True(e.Release());
        for (int i = 421; i <= 1420; i++) e.AdvanceTo(i / 120.0, world);
        Assert.Equal(BodyPhase.Supported, e.Current.Phase);
        var floor = vertical ? (gap == 0 ? 900 : -gap) : (gap == 0 ? 550 : 450);
        Assert.Equal(floor, e.Current.Foot.Position.Y, 3);
    }

    [Fact]
    public void OneHundredSpinReleasesReachTheFloorAndRest()
    {
        var world = new WorldSnapshot(new(-480, -500, 480, 450));
        for (int trial = 0; trial < 100; trial++)
        {
            using var e = new PhysicsEngine(default, world, PhysicsSettings.Interactive);
            e.ResetClock(0);
            Assert.True(e.BeginGrab(e.Geometry.Collar));
            var sign = trial % 2 == 0 ? 1 : -1;
            var radius = 30 + trial % 8 * 19;
            var rate = 6 + trial % 17;
            var until = 200 + trial;
            for (int i = 1; i <= until; i++)
            {
                var t = i / 120.0;
                Assert.True(e.SamplePointer(t, new Dip(radius * Math.Min(t / .5, 1), 0).Rotate(t * rate * sign)));
                e.AdvanceTo(t, world);
            }
            var held = e.Current;
            Assert.True(e.Release());
            Assert.Equal(held.AngularVelocity, e.Current.AngularVelocity);
            Assert.Equal(held.Velocity, e.Current.Velocity);
            for (int i = until + 1; i <= until + 1800 && !e.Current.Sleeping; i++)
            {
                e.AdvanceTo(i / 120.0, world);
                var state = e.Current;
                var valid = e.Geometry.InsideBounds(world.Bounds, state.Center, state.Angle);
                Assert.InRange((valid - state.Center).Length, 0, 1e-6);
            }
            Assert.True(e.Current.Sleeping && e.Current.Phase == BodyPhase.Supported,
                $"throw {trial}: {e.Current.Phase} angle={e.Current.RenderAngle}, speed={e.Current.Velocity.Length}");
        }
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
