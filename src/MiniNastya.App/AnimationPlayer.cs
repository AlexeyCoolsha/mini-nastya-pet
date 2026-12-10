using System.Windows;

namespace MiniNastya.App;

internal sealed class AnimationPlayer(IReadOnlyDictionary<string, AnimationClip> clips)
{
    private sealed record PlayRequest(AnimationClip Clip, bool Restart, string Context, string Reason,
        ClipTransition? Transition);
    private sealed record ResumePoint(AnimationClip Clip, int Index, double Elapsed, string Context, bool Visited);

    private PlayRequest? pending;
    private ResumePoint? interrupted;
    private double elapsed;
    private string context = "";

    internal AnimationClip? Clip { get; private set; }
    internal int Index { get; private set; }
    internal AnimationFrame? Frame => Clip?.Frames[Index];
    internal bool Completed { get; private set; }
    internal bool HasPendingTransition => pending is not null;
    internal bool FollowNext { get; set; } = true;
    internal FrameImage? NextImage => pending?.Transition is { } transition
        ? pending.Clip.Frames[transition.EntryFrame].Image
        : Clip is null ? null
        : Index + 1 < Clip.Frames.Length ? Clip.Frames[Index + 1].Image
        : Clip.Loop ? Clip.Frames[0].Image
        : FollowNext && Clip.NextClipId is { } next && clips.TryGetValue(next, out var nextClip)
            ? nextClip.Frames[0].Image : null;
    internal string Reason { get; private set; } = "";
    internal Vector GroundOffset { get; private set; }
    internal double RemainingMs => Completed || Frame is null ? double.PositiveInfinity : Frame.DurationMs - elapsed;
    internal event Action<string, int, FrameEvent>? EventEntered;
    internal event Action<string>? ClipCompleted;

    // The host serializes requests, elapsed time and observation on its dispatcher.
    internal bool Request(string id, string reason, string context = "", bool restart = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        if (!clips.TryGetValue(id, out var target))
            return false;
        if (Clip == target && !restart)
        {
            if (this.context != context)
            {
                interrupted = null;
                pending = null;
                this.context = context;
            }
            return true;
        }

        var transition = Clip?.Transitions.FirstOrDefault(candidate => candidate.TargetClipId == id);
        if (Clip is not null && !Completed && Clip != target &&
            (Clip.Transitions.Length > 0 && transition is null ||
             transition is null && (Clip.InterruptPolicy == InterruptPolicy.Block || target.Priority < Clip.Priority)))
            return false;

        var request = new PlayRequest(target, restart, context, reason, transition);
        if (pending is not null && target.Priority < pending.Clip.Priority)
            return false;

        if (Clip != target && !Completed && transition is { Exit: ExitPoint.Marker } && !HasMarker(Frame!, transition))
        {
            if (!Clip!.Loop && !Clip.Frames.Skip(Index + 1).Any(frame => HasMarker(frame, transition)))
                return false;
            pending = request;
            return true;
        }
        if (Clip != target && !Completed && transition?.Exit == ExitPoint.End)
        {
            pending = request;
            return true;
        }

        Enter(request);
        return true;
    }

    internal void Advance(double deltaMs, bool emitEvents = true)
    {
        if (!double.IsFinite(deltaMs) || deltaMs < 0)
            throw new ArgumentOutOfRangeException(nameof(deltaMs));

        while (Frame is not null && !Completed)
        {
            // Only skip whole loops when doing so cannot skip observable events or exits.
            if (Clip!.Loop && pending is null && (!emitEvents || EventEntered is null || !Clip.HasEvents))
                deltaMs %= Clip.DurationMs;

            var remaining = RemainingMs;
            if (deltaMs < remaining)
            {
                elapsed += deltaMs;
                return;
            }

            deltaMs -= remaining;
            var atEnd = Index + 1 == Clip.Frames.Length;
            elapsed = Frame.DurationMs;
            if (atEnd && !Clip.Loop)
            {
                Completed = true;
                if (emitEvents)
                    ClipCompleted?.Invoke(Clip.Id);
            }

            if (atEnd && pending?.Transition?.Exit == ExitPoint.End)
            {
                Enter(pending, emitEvents, cycleEnded: Clip.Loop);
                continue;
            }

            if (Completed)
            {
                if (FollowNext && Clip.NextClipId is { } next && clips.TryGetValue(next, out var nextClip))
                {
                    Enter(new PlayRequest(nextClip, false, context, "Завершение клипа", null), emitEvents);
                    continue;
                }
                return;
            }

            Index = atEnd ? 0 : Index + 1;
            elapsed = 0;
            EmitFrameEvents(emitEvents);
            TryMarker(emitEvents);
        }
    }

    // The editor chooses the exact clip and frame and mutes game events.
    internal void Seek(string id, int index)
    {
        var clip = clips[id];
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, clip.Frames.Length);
        Clip = clip;
        Index = index;
        elapsed = 0;
        GroundOffset = default;
        Completed = false;
        pending = null;
        interrupted = null;
        context = "";
        Reason = "Покадровый просмотр";
    }

    private void Enter(PlayRequest request, bool emitEvents = true, bool cycleEnded = false)
    {
        var old = Frame;
        var resume = interrupted;
        var canResume = !request.Restart && request.Transition is null &&
            resume?.Clip == request.Clip && resume.Context == request.Context;
        // Returning consumes the saved phase. A different context invalidates it.
        if (canResume || request.Restart || request.Context != context)
            interrupted = null;
        else if (Clip is not null && Clip != request.Clip && !Completed && Clip.InterruptPolicy == InterruptPolicy.Resume)
            interrupted = cycleEnded ? new ResumePoint(Clip, 0, 0, context, false) :
                new ResumePoint(Clip, Index, elapsed, context, true);

        Clip = request.Clip;
        Index = canResume ? resume!.Index : request.Transition?.EntryFrame ?? 0;
        elapsed = canResume ? resume!.Elapsed : 0;
        if (old is not null && request.Transition is { } transition)
        {
            GroundOffset += (old.Anchor(transition.Anchor) - old.Ground) -
                (Frame!.Anchor(transition.Anchor) - Frame.Ground);
        }
        Completed = false;
        pending = null;
        context = request.Context;
        Reason = request.Reason;
        if (!canResume || !resume!.Visited)
            EmitFrameEvents(emitEvents);
    }

    private void TryMarker(bool emitEvents)
    {
        if (pending?.Transition is { Exit: ExitPoint.Marker } transition && HasMarker(Frame!, transition))
            Enter(pending, emitEvents);
    }

    private static bool HasMarker(AnimationFrame frame, ClipTransition transition) => frame.Events.Any(frameEvent =>
        frameEvent.Type == FrameEventType.InterruptPoint && frameEvent.Name == transition.Marker);

    private void EmitFrameEvents(bool enabled)
    {
        if (enabled)
            foreach (var frameEvent in Frame!.Events)
                EventEntered?.Invoke(Clip!.Id, Index, frameEvent);
    }
}
