using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using MiniNastya.Core.Physics;

namespace MiniNastya.App;

// Opt-in, finite synthetic run. Never captures a button or moves the OS pointer.
// Measures application submissions, not DWM presentation or photon latency.
internal sealed class MotionProbe
{
    private readonly List<double> frames = new(4096);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private double lastInput, start;
    private readonly List<double> inputAge = new(4096);
    private Dip origin;
    private PhysicsEngine? body;
    private long initialStep;
    private int lost;
    private double direction;

    internal void Drive(PhysicsEngine engine, double now, double offset)
    {
        if (body is null)
        {
            body = engine;
            start = now;
            initialStep = engine.Steps;
            direction = offset;
            origin = engine.Current.Collar.Position;
            if (!engine.BeginGrab(origin)) lost++;
        }
        double t = now - start;
        if (engine != body || engine.Current.Phase != BodyPhase.Held) { lost++; return; }
        var lift = new Dip(direction, -240) * Math.Clamp(t / .7, 0, 1);
        var orbit = new Dip(96, 0).Rotate(t * 11) * Math.Clamp((t - .7) / .3, 0, 1);
        engine.SamplePointer(now, origin + lift + orbit);
        lastInput = clock.Elapsed.TotalMilliseconds;
    }

    internal void Submitted()
    {
        double ms = clock.Elapsed.TotalMilliseconds;
        if (ms < 1200 || body is null) return;
        frames.Add(ms);
        inputAge.Add(ms - lastInput);
    }

    internal void Measure(string path, bool preview, Action<int> finish)
    {
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) { }
        var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes();
        var pauses = GC.GetTotalPauseDuration();
        var collections = GC.CollectionCount(0);
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(7) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            process.Refresh();
            var seconds = clock.Elapsed.TotalSeconds;
            var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            var allocatedBytes = GC.GetTotalAllocatedBytes() - allocated;
            var gcPauseMs = (GC.GetTotalPauseDuration() - pauses).TotalMilliseconds;
            var gen0 = GC.CollectionCount(0) - collections;
            var gaps = frames.Zip(frames.Skip(1), (a, b) => b - a).Order().ToArray();
            double P(double p) => gaps.Length == 0 ? 0 : gaps[(int)Math.Ceiling(p * gaps.Length) - 1];
            var median = P(.50);
            var report = new
            {
                Mode = preview ? "WPF OnRender" : "UpdateLayeredWindow", seconds, Frames = frames.Count,
                Rate = gaps.Length == 0 ? 0 : 1000 / gaps.Average(),
                P50 = median, P95 = P(.95), P99 = P(.99), Max = P(1),
                Over16ms67 = gaps.Count(g => g > 1000.0 / 60),
                EstimatedSkipped = median <= 0 ? 0 : gaps.Sum(g => Math.Max(0, (int)Math.Round(g / median) - 1)),
                SampleToSubmitP95 = inputAge.Count == 0 ? 0 : inputAge.Order().ElementAt((int)(inputAge.Count * .95)),
                Steps = body?.Steps - initialStep, lost, cpuMs, allocatedBytes, gen0, gcPauseMs,
                process.WorkingSet64, process.PeakWorkingSet64, FrameTimesMs = frames
            };
            process.Dispose();
            File.WriteAllText(path, JsonSerializer.Serialize(report));
            finish(gaps.Length > 0 && lost == 0 ? 0 : 2);
        };
        timer.Start();
    }
}
