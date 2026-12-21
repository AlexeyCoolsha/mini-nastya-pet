using System.Windows.Threading;

namespace MiniNastya.App;

// Timers are only wake-up requests. Monotonic elapsed time drives animation, and presentation
// samples the latest pose independently. Nothing in this clock advances world simulation.
internal sealed class AnimationClock : IDisposable
{
    private readonly AnimationPlayer player;
    private readonly Action render;
    private readonly DispatcherTimer animation = new(DispatcherPriority.Input);
    private bool pending;
    internal Action? RequestFrame { get; set; }
    private readonly bool emitEvents;
    private readonly TimeProvider time;
    private long timestamp;

    internal AnimationClock(AnimationPlayer player, Action render, bool emitEvents = true, TimeProvider? time = null)
    {
        this.player = player;
        this.render = render;
        this.emitEvents = emitEvents;
        this.time = time ?? TimeProvider.System;
        animation.Tick += Tick;
    }

    internal bool Running { get; private set; }
    internal double Speed { get; set; } = 1;

    internal void Sync()
    {
        if (!Running)
            return;
        var now = time.GetTimestamp();
        player.Advance(time.GetElapsedTime(timestamp, now).TotalMilliseconds * Speed, emitEvents);
        timestamp = now;
    }

    internal void Start()
    {
        if (!Running)
        {
            timestamp = time.GetTimestamp();
            Running = true;
        }
        Schedule();
    }

    internal void Schedule()
    {
        animation.Stop();
        if (!Running || player.Clip is not { } clip ||
            clip.Loop && clip.Frames.Length == 1 && player.Frame!.Events.Length == 0 && !player.HasPendingTransition)
            return;
        var remaining = player.RemainingMs / Speed;
        if (double.IsFinite(remaining))
        {
            animation.Interval = TimeSpan.FromMilliseconds(Math.Max(1, remaining));
            animation.Start();
        }
    }

    internal void Invalidate()
    {
        if (RequestFrame is { } request) { request(); return; }
        if (pending) return;
        pending = true;
        System.Windows.Media.CompositionTarget.Rendering += Render;
    }

    internal void Stop(bool preserveElapsed = false)
    {
        if (preserveElapsed)
            Sync();
        Running = false;
        animation.Stop();
        if (pending) System.Windows.Media.CompositionTarget.Rendering -= Render;
        pending = false;
    }

    private void Tick(object? sender, EventArgs args)
    {
        Sync();
        Invalidate();
        Schedule();
    }

    private void Render(object? sender, EventArgs args)
    {
        if (pending) System.Windows.Media.CompositionTarget.Rendering -= Render;
        pending = false;
        Sync();
        render();
        Schedule();
    }

    public void Dispose() => Stop();
}
