using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MiniNastya.App;
using MiniNastya.Core.Physics;

internal static class Program
{
    private const int InputHz = 120;

    [STAThread]
    private static void Main(string[] args)
    {
        Directory.CreateDirectory(args[1]);
        using var preview = new PhysicsPreview(CharacterPack.Load(args[0]), new FrameCache());
        var viewport = new Size(1400, 900);
        preview.Measure(viewport);
        preview.Arrange(new Rect(viewport));
        preview.UpdateLayout();
        var seed = preview.CreateProbeTrace(new(0, 0, 1100, 680));
        var height = seed.Height;
        var hertz = new[] { 30, 60, 75, 90, 120, 144, 165, 240, 360 };
        Console.WriteLine($"H = {height:F3} DIP; geometry {JsonSerializer.Serialize(seed.Geometry, PhysicsTrace.Json)}");

        var output = new Dictionary<string, object>();
        var line = Drive(seed, "slow", 1, 0.8, 0, 60);
        var baseData = Run("slow", line, 2.2, 3.0, graph: true);
        Run("fast", Drive(seed, "fast", 6, 0.3, 0, 60), 2.2, 2.5, graph: true);
        Run("small", Drive(seed, "small", 0.05 / 0.10, 0.10, 0, 60), 2.2, 4.5);
        Run("weak-throw", Drive(seed, "throw", 1.2, 0.3, 0, 60), 2.2, 2.5);
        var flying = Drive(seed, "throw", 4, 0.3, 0, 60);
        var flight = Run("strong-throw", flying, 2.2, 2.5);
        var airborne = flight.Metrics!.Frames.First(f => f.Time > 2.59);
        var recatch = airborne.Pose.Collar;
        var recatchInput = new[] { new TraceEntry(airborne.Time + 0.001, TraceInput.Down, recatch, Captured: true, Button: true),
            new(airborne.Time + 0.009, TraceInput.Move, recatch + new Dip(8, 0), Button: true),
            new(airborne.Time + 0.25, TraceInput.Up, recatch + new Dip(8, 0), Button: false) };
        Run("recatch-collar", flying with { Input = flying.Input.Concat(recatchInput).OrderBy(entry => entry.Time).ToList() },
            airborne.Time, airborne.Time + 0.25);
        foreach (var direction in new[] { 1, -1 })
            Run(direction == 1 ? "circle-cw" : "circle-ccw", Drive(seed, "circle", 0, 2.65, direction, 60),
                2.2, 4.85, graph: direction == 1);
        Run("focus-lost", Drive(seed, "focus", 1, 0.3, 0, 60), 2.2, 2.5);
        Run("capture-lost", Drive(seed, "capture", 1, 0.3, 0, 60), 2.2, 2.5);
        var narrow = preview.CreateProbeTrace(new(0, 0, 420, 680));
        Run("wall", Drive(narrow, "wall", 6, 0.65, 0, 60), 2.2, 2.85);
        Run("local", Drive(seed with { Settings = seed.Settings with { DropMode = DropMode.Local } },
            "still", 0, 0.3, 0, 60), 2.2, 2.5);
        Run("misses", ProbeHits(seed), 0, 1);
        Run("100-cycles", Repeat(seed), 0, 0);

        foreach (var rate in hertz.Where(rate => rate != 60))
        {
            var other = preview.ProbeTrace(Drive(seed, "slow", 1, 0.8, 0, rate), true, true);
            Require(baseData.FixedStates.SequenceEqual(other.FixedStates), $"Render frequency {rate} changes physics");
            var frames = other.Metrics!.Frames;
            // Compare poses only at timestamps actually published by both schedules, before rounding to pixels.
            var shared = baseData.Metrics!.Frames.Join(frames, f => Math.Round(f.Time, 9), f => Math.Round(f.Time, 9),
                (a, b) => new { Position = (a.Pose.Center - b.Pose.Center).Length, Angle = Math.Abs(a.Pose.Angle - b.Pose.Angle) }).ToArray();
            output[$"fps-{rate}"] = new { Frames = frames.Count, Shared = shared.Length,
                MaxDip = shared.Max(s => s.Position), MaxRad = shared.Max(s => s.Angle) };
        }

        // Inspect the actual moving sprite, before landing resets the pose.
        foreach (var t in new[] { 2.25, 2.35, 2.45 })
        {
            var trace = Drive(seed, "fast", 6, .3, 0, 60);
            preview.ProbeTrace(trace with { Input = trace.Input.Where(entry => entry.Time <= t).ToList() }, true, true);
            SavePng(preview, Path.Combine(args[1], $"held-{(int)Math.Round(t * 100)}.png"), 1400, 900);
        }

        File.WriteAllText(Path.Combine(args[1], "summary.json"), JsonSerializer.Serialize(new { H = height, Cases = output },
            new JsonSerializerOptions(PhysicsTrace.Json) { IgnoreReadOnlyProperties = false }));
        Console.WriteLine($"{output.Count} cases; fixed-state equality, WPF trace JSON round trip, CSV/JSON and graph rasterization OK");

        (PhysicsState Final, PhysicsState[] FixedStates, TraceMetrics? Metrics) Run(string name, PhysicsTrace trace,
            double from, double to, bool graph = false)
        {
            var path = Path.Combine(args[1], name + ".json");
            File.WriteAllText(path, JsonSerializer.Serialize(trace, PhysicsTrace.Json));
            var loaded = PhysicsTrace.Load(path);
            var off = preview.ProbeTrace(trace, false, false);
            var on = preview.ProbeTrace(loaded, true, true);
            Require(off.Final == on.Final && off.FixedStates.SequenceEqual(on.FixedStates), $"Diagnostics changed {name}");
            var metrics = on.Metrics!;
            var steps = metrics.Steps.Where(s => s.Fixed.Time >= from && s.Fixed.Time <= to).ToArray();
            var frames = metrics.Frames.Where(s => s.Time >= from && s.Time <= to).ToArray();
            var ended = metrics.Events.LastOrDefault(e => e.Event.Kind is PhysicsEventKind.Released or PhysicsEventKind.GrabCancelled);
            var landed = metrics.Events.FirstOrDefault(e => e.Event.Kind == PhysicsEventKind.ContactBegin &&
                ended is not null && e.Event.Time >= ended.Event.Time);
            var settled = metrics.Events.FirstOrDefault(e => e.Event.Kind == PhysicsEventKind.Settled &&
                ended is not null && e.Event.Time >= ended.Event.Time);
            var accepted = metrics.Hits.Count(h => h.Captured);
            var grabbed = metrics.Events.Count(e => e.Event.Kind == PhysicsEventKind.GrabStarted);
            var released = metrics.Events.Count(e => e.Event.Kind == PhysicsEventKind.Released);
            if (name == "100-cycles")
                Require(grabbed == 100 && released == 100 && on.Final.Phase == BodyPhase.Supported,
                    $"Expected 100 complete cycles: {grabbed}/{released}, {on.Final.Phase}");
            else if (name != "misses")
                Require(grabbed >= 1 && ended is not null, $"No hold and end for {name}: accepted={accepted}, grabs={grabbed}");
            if (name == "recatch-collar")
                Require(grabbed == 2, "Airborne collar re-catch failed");
            if (name == "wall")
                Require(ended?.Event is { Kind: PhysicsEventKind.Released, Reason: CancelReason.None },
                    "A wall impact must keep the grip until button up");
            if (name == "misses")
                Require(metrics.Hits.All(hit => hit.VisiblePixel == hit.Captured), "Diagnostics changed silhouette hit testing");
            if (name is "slow" or "fast" or "circle-cw" or "circle-ccw")
            {
                var tips = frames.Where(frame => frame.Pose.Grab.HasValue).ToArray();
                Require(tips.Length > 0 && tips.All(frame => frame.ClothEndError <= 1.41), $"Visible grip drift in {name}");
                Require(steps.Where(s => s.Fixed.State.Grab.HasValue).All(s => s.HandError <= 1.41),
                    $"Physical grip drift in {name}");
            }
            Require(metrics.DiscardedEvents == 0, $"Lost physics events for {name}");
            var maxima = steps.Length == 0 ? null : new
            {
                Angle = steps.Max(s => Math.Abs(s.Fixed.State.Angle)) * 180 / Math.PI,
                Speed = steps.Max(s => s.Fixed.State.Velocity.Length),
                Omega = steps.Max(s => Math.Abs(s.Fixed.State.AngularVelocity))
            };
            output[name] = new
            {
                FixedSteps = on.FixedStates.Length, Frames = metrics.Frames.Count, Accepted = accepted, Grabs = grabbed,
                Releases = released, End = ended, Land = landed, Settle = settled,
                Range = ended is not null && landed is not null ? Math.Abs(landed.Center.X - ended.Center.X) : (double?)null,
                Pointer = Error(steps.Select(s => s.PointerError)), Joint = Error(steps.Select(s => s.JointError)),
                Hand = Error(steps.Select(s => TraceMetrics.Distance(s.Fixed.JointTarget, s.Fixed.State.Grab))),
                Rest = Error(steps.Select(s => s.RestError)), Visible = Error(frames.Select(f => f.VisibleError)),
                ClothEnd = Error(frames.Select(f => f.ClothEndError)), InputAge = Error(steps.Select(s => s.InputAgeMs)),
                Maxima = maxima, on.Final.ClockwiseTurns, on.Final.CounterclockwiseTurns, LastPhase = on.Final.Phase,
                AngularCaps = steps.Count(s => s.Fixed.AngularLimit), CursorCaps = steps.Count(s => s.Fixed.CursorLimit),
                LinearNearCaps = steps.Count(s => s.NearLinearLimit), ForceNearCaps = steps.Count(s => s.NearForceLimit),
                DistinctClips = metrics.Frames.Select(f => f.Clip).OfType<string>().Distinct().ToArray(),
                Hits = name == "misses" ? metrics.Hits : null
            };
            // Keep the 100-cycle input and summary without duplicating all of its per-step state on disk.
            if (name != "100-cycles")
                metrics.Write(Path.Combine(args[1], name + ".metrics.json"), loaded);
            if (graph)
            {
                SavePng(new PhysicsTracePlot(trace, metrics), Path.Combine(args[1], name + ".png"), 920, 660);
                SavePng(preview, Path.Combine(args[1], "preview.png"), 1400, 900);
            }
            Console.WriteLine($"{name}: {on.FixedStates.Length} steps, {grabbed} grabs, {released} releases");
            return on;
        }
    }

    private static object? Error(IEnumerable<double?> values)
    {
        var sorted = values.OfType<double>().Order().ToArray();
        return sorted.Length == 0 ? null : new { Count = sorted.Length,
            Mean = sorted.Average(), P95 = sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1],
            P99 = sorted[(int)Math.Ceiling(sorted.Length * 0.99) - 1], Peak = sorted[^1] };
    }

    private static PhysicsTrace Drive(PhysicsTrace seed, string kind, double speed, double duration, int direction, int fps)
    {
        var start = seed.Start + seed.Geometry.Collar;
        var top = start - new Dip(0, 245);
        var leave = 2.2 + duration;
        var input = new List<TraceEntry> { new(0, TraceInput.Down, start, Captured: true, Button: true) };
        var last = start;
        for (var i = 1; i < (int)Math.Round(leave * InputHz); i++)
        {
            var t = i / (double)InputHz;
            var elapsed = Math.Clamp(t - 2.2, 0, duration);
            var radius = 108 * Math.Min(1, elapsed / 0.55);
            var offset = kind == "circle"
                ? new Dip(Math.Sin(elapsed * 10) * radius, -direction * Math.Cos(elapsed * 10) * radius)
                : new Dip(seed.Height * speed * elapsed, 0);
            last = start + (top - start) * Math.Clamp(t / 0.7, 0, 1) + offset;
            input.Add(new(t, TraceInput.Move, last, Button: true));
        }
        if (kind == "focus")
            input.Add(new(leave, TraceInput.Focus, Focused: false));
        if (kind is "focus" or "capture")
            input.Add(new(leave, TraceInput.Cancel, Captured: kind == "focus",
                Reason: kind == "focus" ? CancelReason.FocusLost : CancelReason.LostCapture));
        else
        {
            // Hold the final pointer still to measure damping before quiet release in the straight runs.
            var stop = kind is "slow" or "fast" or "small" ? 2.0 : 0;
            input.Add(new(leave + stop, TraceInput.Up, last, Button: false));
        }
        return Build(seed, input, 11, fps);
    }

    private static PhysicsTrace ProbeHits(PhysicsTrace seed)
    {
        var at = seed.Start;
        var collar = at + seed.Geometry.Collar;
        var mark = at + seed.Geometry.Head - new Dip(0, seed.Geometry.Radius + 10);
        var points = new[] { at, at + seed.Geometry.Foot - new Dip(0, 5), collar, mark, new Dip(30, 30) };
        var input = new List<TraceEntry>();
        for (var i = 0; i < points.Length; i++)
        {
            var time = 0.1 + i * 0.15;
            input.Add(new(time, TraceInput.Down, points[i], Captured: true, Button: true));
            input.Add(new(time + 0.03, TraceInput.Up, points[i], Button: false));
        }
        return Build(seed, input, 1, 60);
    }

    private static PhysicsTrace Repeat(PhysicsTrace seed)
    {
        var scene = seed with { Settings = seed.Settings with { DropMode = DropMode.Local } };
        var at = seed.Start + seed.Geometry.Collar;
        var input = new List<TraceEntry>();
        for (var cycle = 0; cycle < 100; cycle++)
        {
            var start = cycle * 1.6;
            input.Add(new(start, TraceInput.Down, at, Hit: true, Captured: true, Button: true));
            for (var step = 1; step <= 20; step++)
                input.Add(new(start + step / 120.0, TraceInput.Move, at - new Dip(0, step * 2), Button: true));
            input.Add(new(start + 0.18, TraceInput.Up, at - new Dip(0, 42), Button: false));
        }
        return Build(scene, input, 161, 30);
    }

    private static PhysicsTrace Build(PhysicsTrace seed, List<TraceEntry> input, int seconds, int fps)
    {
        input.AddRange(Enumerable.Range(1, seconds * InputHz).Select(i => new TraceEntry(i / (double)InputHz, TraceInput.Tick)));
        input.AddRange(Enumerable.Range(0, seconds * fps + 1).Select(i => new TraceEntry(i / (double)fps, TraceInput.Frame)));
        return seed with { Input = input.OrderBy(entry => entry.Time).ToList() };
    }

    private static void SavePng(FrameworkElement element, string path, int width, int height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}
