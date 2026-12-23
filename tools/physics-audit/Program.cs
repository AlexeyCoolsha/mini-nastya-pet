using System.Diagnostics;
using System.Globalization;
using MiniNastya.Core.Physics;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var room = new WorldSnapshot(new(-5000, -5000, 5000, 5000));
var preset = PhysicsSettings.Interactive;
var output = args.FirstOrDefault() ?? "artifacts/audit";
Directory.CreateDirectory(output);
using var csv = File.CreateText(Path.Combine(output, "trials.csv"));
csv.WriteLine("path,hz,substeps,mouse,turns,afterStop,linkMax,tailSpeed,tailOmega,verticalSpan,settleSec,peakOmega,losses,invalid");
var trials = 0;
var failures = 0;
foreach (int hz in new[] { 60, 120 })
foreach (int n in new[] { 2, 4, 8 })
foreach (int mouse in new[] { 30, 60, 125, 500, 1000 })
foreach (string path in new[] { "slow", "fast", "reversal", "vertical", "diagonal", "wave", "small",
    "slowCW", "slowCCW", "circle", "reverse", "ellipse", "eight", "spiral", "zigzag", "tremor", "random" })
{
    var step = 1.0 / hz;
    using var body = new PhysicsEngine(default, room, preset with { TimeStep = step, SubSteps = n });
    body.ResetClock(0);
    var hand = body.Geometry.Collar;
    body.BeginGrab(hand);
    var random = new Random(231226);
    var knots = Enumerable.Range(0, 42).Select(_ => new Dip(random.Next(-200, 201), random.Next(-120, 121))).ToArray();
    Dip Point(double t)
    {
        var u = Math.Clamp(t - 3, 0, 4);
        var r = Math.Min(1, u / .35);
        var k = (int)(u * 10);
        return hand + (path switch
        {
            "slow" => new Dip(140 * u, 0),
            "fast" => new Dip(1100 * u, 0),
            "reversal" => new Dip(400 - Math.Abs((2400 * u + 400) % 1600 - 800), 0),
            "vertical" => new Dip(0, -750 * u),
            "diagonal" => new Dip(700, -700) * u,
            "wave" => new Dip(240 * Math.Sin(6 * u), 0),
            "small" => new Dip(7 * Math.Min(1, u / .1), 0),
            "slowCW" => new Dip(30 * r, 0).Rotate(4 * u),
            "slowCCW" => new Dip(30 * r, 0).Rotate(-4 * u),
            "circle" => new Dip(140 * r, 0).Rotate(15 * u),
            "reverse" => new Dip(90 * r, 0).Rotate(12 * (2 - Math.Abs(2 - u))),
            "ellipse" => new Dip(155 * Math.Cos(10 * u), 75 * Math.Sin(10 * u)) * r,
            "eight" => new Dip(160 * Math.Sin(5 * u), 110 * Math.Sin(10 * u)),
            "spiral" => new Dip(45 * u, 0).Rotate(10 * u),
            "zigzag" => new Dip(220 * u, 80 - Math.Abs((780 * u + 80) % 320 - 160)),
            "tremor" => new Dip(Math.Sin(47 * u), Math.Sin(71 * u)),
            _ => (knots[k] + (knots[k + 1] - knots[k]) * (u * 10 - k)) * r
        });
    }
    int sample = 0, invalid = 0, losses = 0;
    double start = 0, end = 0, after = 0, length = 0, max = 0, low = 5000, high = -5000, settle = 0;
    for (int i = 1; i <= 14 * hz; i++)
    {
        double t = i * step;
        // The next input brackets the current fixed step. It is never a velocity estimate at release.
        while (sample < (int)Math.Ceiling(t * mouse - 1e-8))
        {
            double at = ++sample / (double)mouse;
            if (!body.SamplePointer(at, Point(at))) invalid++;
        }
        var previous = body.Current;
        body.AdvanceTo(t, room);
        var s = body.Current;
        if (s.Phase != BodyPhase.Held) losses++;
        if (!s.Center.IsPosition || !double.IsFinite(s.Angle + s.Velocity.Length + s.AngularVelocity + s.ClothForce.Length)
            || (s.Center - previous.Center).Length > step * preset.LinearSpeedLimit + .001) invalid++;
        if (i == hz * 3) start = s.Angle;
        if (i == hz * 7) end = s.Angle;
        if (t > 7)
        {
            after = Math.Max(after, Math.Abs(s.Angle - end) / Math.Tau);
            if (s.Velocity.Length > 5 || Math.Abs(s.AngularVelocity) > .1) settle = t - 7;
        }
        if (t > 3 && t <= 7)
        {
            low = Math.Min(low, s.Center.Y);
            high = Math.Max(high, s.Center.Y);
            max = Math.Max(max, Math.Abs(s.AngularVelocity));
            length = Math.Max(length, s.ClothLength);
        }
    }
    csv.WriteLine($"{path},{hz},{n},{mouse},{(end-start)/Math.Tau:F4},{after:F4},{length:F2},{body.Current.Velocity.Length:F3},{body.Current.AngularVelocity:F3},{high-low:F2},{settle:F3},{max:F3},{losses},{invalid}");
    failures += losses + invalid;
    trials++;
}
Console.WriteLine($"{trials} trials, losses or invalid states: {failures}");
using var process = Process.GetCurrentProcess();
using var engine = new PhysicsEngine(new Dip(0, 88), room, preset);
engine.ResetClock(0);
engine.BeginGrab(default);
var samples = new double[36000];
for (int run = 0; run < 6; run++)
{
    var cpu = process.TotalProcessorTime;
    var allocated = GC.GetAllocatedBytesForCurrentThread();
    var gc = GC.CollectionCount(0);
    var pause = GC.GetTotalPauseDuration();
    var start = Stopwatch.GetTimestamp();
    for (int i = 0; i < samples.Length; i++)
    {
        var begin = Stopwatch.GetTimestamp();
        var t = (run * samples.Length + i + 1) / 120.0;
        engine.SamplePointer(t, new Dip(140, 0).Rotate(t * 15));
        engine.AdvanceTo(t, room);
        _ = engine.SamplePose(t);
        _ = engine.SamplePose(t + 1.0 / 240);
        while (engine.TryReadEvent(out _)) { }
        samples[i] = Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
    }
    var elapsed = Stopwatch.GetElapsedTime(start);
    var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
    var duration = process.TotalProcessorTime - cpu;
    Array.Sort(samples);
    process.Refresh();
    Console.WriteLine($"batch {run}: {elapsed.TotalMilliseconds:F2} ms CPU {duration.TotalMilliseconds:F1} ms, " +
        $"p50/95/99 {samples[18000]}/{samples[34200]}/{samples[35640]} us; allocated {bytes} B, " +
        $"Gen0 {GC.CollectionCount(0)-gc}, pauses {(GC.GetTotalPauseDuration()-pause).TotalMilliseconds:F2} ms, " +
        $"RSS {process.WorkingSet64/1048576.0:F2} MiB");
}
return failures == 0 ? 0 : 1;
