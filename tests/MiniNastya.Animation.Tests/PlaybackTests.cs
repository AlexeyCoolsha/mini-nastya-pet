using System.Windows;
using MiniNastya.App;
using Xunit;

namespace MiniNastya.Animation.Tests;

public sealed class PlaybackTests
{
    [Theory]
    [InlineData(7)]
    [InlineData(17)]
    [InlineData(33)]
    [InlineData(250)]
    public void RendersAtDifferentRatesObserveTheSameClock(int sampleMs)
    {
        var clip = Clip("cycle", true, Frame(3), Frame(17), Frame(87));
        var single = Player(clip);
        var sampled = Player(clip);
        single.Request(clip.Id, "test");
        sampled.Request(clip.Id, "test");
        single.Advance(10_381);
        for (var now = 0; now < 10_381; now += sampleMs)
        {
            sampled.Advance(Math.Min(sampleMs, 10_381 - now));
            _ = sampled.Frame;
        }
        Assert.Equal(single.Index, sampled.Index);
        Assert.Equal(single.RemainingMs, sampled.RemainingMs);
    }

    [Fact]
    public void EmitsEventsAtBoundariesAndWrapsWithoutDroppingElapsedTime()
    {
        var clip = Clip("cycle", true, Frame(10, "first", "second"), Frame(20, "third"));
        var player = Player(clip);
        var events = RecordEvents(player);
        player.Request(clip.Id, "test");
        player.Advance(9);
        Assert.Equal(0, player.Index);
        player.Advance(1);
        Assert.Equal(1, player.Index);
        player.Advance(62);
        Assert.Equal(1, player.Index);
        Assert.Equal(18, player.RemainingMs);
        Assert.Equal(new[] { "first", "second", "third", "first", "second", "third", "first", "second", "third" },
            events);
        player.Seek(clip.Id, 0);
        player.Advance(120, emitEvents: false);
        Assert.Equal(9, events.Count);
    }

    [Fact]
    public void OnceCompletesOnceAndEitherHoldsOrFollowsItsDeclaredSuccessor()
    {
        var idle = Clip("idle", true, Frame(20));
        var once = Clip("once", false, Frame(10), Frame(21)) with { NextClipId = idle.Id };
        var player = Player(idle, once);
        var completed = new List<string>();
        player.ClipCompleted += completed.Add;
        player.FollowNext = false;
        player.Request(once.Id, "test");
        player.Advance(400);
        player.Advance(100);
        Assert.True(player.Completed);
        Assert.Equal(1, player.Index);
        Assert.Equal(new[] { "once" }, completed);
        player.FollowNext = true;
        player.Request(once.Id, "again", restart: true);
        player.Advance(35);
        Assert.Equal("idle", player.Clip!.Id);
        Assert.Equal(16, player.RemainingMs);
        Assert.Equal(new[] { "once", "once" }, completed);
    }

    [Fact]
    public void ResumesOnlyInTheSameContextAndDoesNotRepeatFrameEvents()
    {
        var movement = Clip("movement", true, Frame(100, "step")) with { InterruptPolicy = InterruptPolicy.Resume };
        var reaction = Clip("reaction", false, Frame(30, "react")) with { Priority = 2, NextClipId = movement.Id };
        var player = Player(movement, reaction);
        var events = RecordEvents(player);
        player.Request(movement.Id, "start", "bench");
        player.Advance(40);
        player.Request(movement.Id, "same", "bench");
        Assert.Equal(60, player.RemainingMs);
        player.Request(reaction.Id, "interrupt", "bench");
        Assert.False(player.Request(movement.Id, "too early", "bench"));
        player.Advance(32);
        Assert.Equal(58, player.RemainingMs);
        Assert.Equal(new[] { "step", "react" }, events);
        player.Request(reaction.Id, "different context", "floor");
        player.Advance(30);
        Assert.Equal(100, player.RemainingMs);
        player.Request(movement.Id, "restart", "floor", restart: true);
        Assert.Equal(new[] { "step", "react", "react", "step", "step" }, events);
    }

    [Theory]
    [InlineData("marker", 10)]
    [InlineData("end", 40)]
    [InlineData("immediate", 0)]
    public void DeclaredTransitionUsesExitAndEntryAndPreservesTheSelectedAnchor(string mode, int boundary)
    {
        var exit = Enum.Parse<ExitPoint>(mode, ignoreCase: true);
        var reaction = Clip("reaction", true, Frame(30), Frame(20) with { Anchors = Anchors(9, 8) });
        var source = Clip("source", true, Frame(10), Frame(30) with
        {
            Events = [new(FrameEventType.InterruptPoint, "pivot")]
        }) with
        {
            InterruptPolicy = InterruptPolicy.Block,
            Transitions = [new(reaction.Id, exit, "pivot", 1, "HeadAnchor")]
        };
        var player = Player(source, reaction);
        player.Request(source.Id, "test");
        var target = new Point(50, 80);
        var old = new PoseTransform(player.Frame!, target, 2).Map(player.Frame!.Anchor("HeadAnchor"));
        Assert.False(player.Request("absent", "missing"));
        Assert.True(player.Request(reaction.Id, "transition"));
        if (boundary > 0)
        {
            player.Advance(boundary - 1);
            Assert.Equal(source, player.Clip);
            Assert.True(player.HasPendingTransition);
            player.Advance(1);
        }
        Assert.Equal(reaction, player.Clip);
        Assert.Equal(1, player.Index);
        Assert.Equal(old, new PoseTransform(player.Frame!, target + player.GroundOffset * 2, 2)
            .Map(player.Frame!.Anchor("HeadAnchor")));
        Assert.False(player.HasPendingTransition);
    }

    [Fact]
    public void CropOffsetDoesNotMoveRegistrationAndReflectionSwapsHands()
    {
        var first = Frame(40);
        var shifted = first with
        {
            RenderOffset = new Point(13, 7),
            Anchors = first.Anchors.ToDictionary(entry => entry.Key, entry => entry.Value - new Vector(13, 7))
        };
        var target = new Point(-160, 87);
        foreach (var scale in new[] { 0.5, 0.75, 2.0 })
        {
            var pose = new PoseTransform(first, target, scale);
            var crop = new PoseTransform(shifted, target, scale);
            Assert.Equal(target, crop.Map(shifted.Ground));
            Assert.Equal(pose.Map(first.Anchor("HeadAnchor")), crop.Map(shifted.Anchor("HeadAnchor")));
            var centered = crop with { Support = "CenterOfMass" };
            Assert.Equal(target, centered.Map(shifted.Anchor("CenterOfMass")));
            Assert.Equal(target, (crop with { Support = "FootAnchor" }).Map(shifted.Anchor("FootAnchor")));
            var mirrored = pose with { Mirror = true };
            var hand = first.Anchor("LeftHandAnchor");
            Assert.Equal(2 * target.X - pose.Map(hand).X, mirrored.Map(hand).X);
            Assert.Equal("RightHandAnchor", mirrored.AnchorLabel("LeftHandAnchor"));
        }
    }

    [Theory]
    [InlineData(false, 0.73, 1.0)]
    [InlineData(true, 3.141592653589793, 1.5)]
    [InlineData(false, 13.41, 2.0)]
    public void RotatedAndMirroredPosePreservesRegistrationAndInvertsHitTesting(bool mirror, double angle, double scale)
    {
        var frame = Frame(40);
        var center = new Point(-160, 87);
        var pose = new PoseTransform(frame, center, scale, mirror, "CenterOfMass", angle);
        Assert.Equal(center, pose.Map(frame.Anchor("CenterOfMass")));
        var px = new Point(40, 100);
        Assert.InRange((pose.Unmap(pose.Map(px)) - px).Length, 0, 1e-8);
        var first = frame.Anchor("LeftHandAnchor");
        var second = frame.Anchor("RightHandAnchor");
        Assert.Equal((first - second).Length * scale, (pose.Map(first) - pose.Map(second)).Length, 8);
        foreach (var corner in new[] { new Point(0, 0), new Point(0, 310), new Point(220, 0), new Point(220, 310) })
        {
            var point = pose.Map(corner);
            Assert.InRange(point.X, pose.Bounds.Left - 1e-8, pose.Bounds.Right + 1e-8);
            Assert.InRange(point.Y, pose.Bounds.Top - 1e-8, pose.Bounds.Bottom + 1e-8);
        }
    }

    private static AnimationClip Clip(string id, bool loop, params AnimationFrame[] frames) =>
        new(id, loop, 0, InterruptPolicy.Restart, false, null, [], frames);

    private static AnimationFrame Frame(double duration, params string[] events) => new(
        new FrameImage("test.png", new Int32Rect(0, 0, 220, 310), "test"), duration, Anchors(3, 10),
        new Dictionary<string, Point[]>(), default, events.Select(name => new FrameEvent(FrameEventType.FootContact, name)).ToArray());

    private static Dictionary<string, Point> Anchors(double headX, double headY) => new()
    {
        ["BodyAnchor"] = new(70, 32),
        ["CenterOfMass"] = new(70, 32),
        ["FootAnchor"] = new(71, 44),
        ["HeadAnchor"] = new(headX, headY),
        ["LeftHandAnchor"] = new(8, 24),
        ["RightHandAnchor"] = new(80, 24)
    };

    private static AnimationPlayer Player(params AnimationClip[] clips) => new(clips.ToDictionary(clip => clip.Id));

    private static List<string> RecordEvents(AnimationPlayer player)
    {
        var events = new List<string>();
        player.EventEntered += (_, _, frameEvent) => events.Add(frameEvent.Name!);
        return events;
    }
}
