using System.IO;
using System.Text.Json;
using MiniNastya.App;
using MiniNastya.Core.Physics;

internal static partial class Program
{
    private static void Compare(string packPath, string baselinePath, string outputPath)
    {
        var pack = CharacterPack.Load(packPath);
        using var preview = new PhysicsPreview(pack, new FrameCache());
        Directory.CreateDirectory(outputPath);
        var saved = Directory.GetFiles(baselinePath, "*.json").Where(path =>
            !Path.GetFileName(path).EndsWith(".metrics.json", StringComparison.Ordinal) &&
            Path.GetFileName(path) != "summary.json").Order(StringComparer.Ordinal).ToArray();
        Require(saved.Length == 14, "Expected the 14 baseline A input files");
        var report = new Dictionary<string, object>();
        var cadence = new Dictionary<string, object>();
        var options = new JsonSerializerOptions(PhysicsTrace.Json) { IgnoreReadOnlyProperties = false };
        var seed = PhysicsTrace.Load(Path.Combine(baselinePath, "slow.json"));
        foreach (var path in saved)
            CompareTrace(Path.GetFileNameWithoutExtension(path), PhysicsTrace.Load(path));

        var torso = seed.Start;
        var shoe = seed.Start + seed.Geometry.Foot - new Dip(0, 5);
        var air = seed with { Start = seed.Start - new Dip(0, 240) };
        foreach (var (name, local) in new[] { ("torso", default(Dip)), ("shoe", shoe - torso),
                     ("collar", seed.Geometry.Collar), ("head", seed.Geometry.Head) })
        {
            var down = air.Start + local;
            AddTrace("hit-" + name, Build(air,
                [new(0.01, TraceInput.Down, down, Captured: true, Button: true),
                 new(0.08, TraceInput.Move, down + new Dip(12, -6), Button: true),
                 new(0.58, TraceInput.Up, down + new Dip(12, -6), Button: false)], 2, 60));
        }
        foreach (var (name, elapsed) in new[] { ("start", 0.041), ("middle", 0.111), ("end", 0.211) })
        {
            var hold = new List<TraceEntry> { new(0.001, TraceInput.Down, air.Start, Captured: true, Button: true) };
            for (var i = 1; i < elapsed * 120; i++)
                hold.Add(new(0.001 + i / 120.0, TraceInput.Move, air.Start + new Dip(i * 4, -i), Button: true));
            hold.Add(new(0.001 + elapsed, TraceInput.Up, air.Start + new Dip(elapsed * 480, -elapsed * 120), Button: false));
            AddTrace("transfer-" + name, Build(air, hold, 2, 60));
        }
        var strong = PhysicsTrace.Load(Path.Combine(baselinePath, "strong-throw.json"));
        var flying = preview.ProbeTrace(strong, true, true, PreviewPhysicsMode.Revolute);
        var frame = flying.Metrics!.Frames.First(f => f.Time > 2.58 && f.Time < 2.63);
        var recatch = frame.Pose.Center;
        var recatchInputs = new[] { new TraceEntry(frame.Time + 0.001, TraceInput.Down, recatch, Captured: true, Button: true),
            new(frame.Time + 0.012, TraceInput.Move, recatch + new Dip(10, -5), Button: true),
            new(frame.Time + 0.21, TraceInput.Up, recatch + new Dip(10, -5), Button: false) };
        AddTrace("recatch-visible", strong with { Input = strong.Input.Concat(recatchInputs).OrderBy(entry => entry.Time).ToList() });
        CompareCadence("slow", seed, 3);
        CompareCadence("fast", PhysicsTrace.Load(Path.Combine(baselinePath, "fast.json")), 2.5);
        File.WriteAllText(Path.Combine(outputPath, "summary.json"), JsonSerializer.Serialize(new
        {
            seed.Height, Cases = report, Cadence = cadence
        }, options));
        Console.WriteLine($"{report.Count} input traces compared in all three modes; same-mode diagnostics on/off matched fixed states");

        void CompareCadence(string name, PhysicsTrace trace, double end)
        {
            var reference = preview.ProbeTrace(trace, true, true, PreviewPhysicsMode.Revolute);
            var input = trace.Input.Where(entry => entry.Kind != TraceInput.Frame).ToArray();
            var seconds = (int)trace.Input[^1].Time;
            var data = new Dictionary<int, object>();
            foreach (var hz in new[] { 30, 60, 120, 144 })
            {
                var frameEvents = Enumerable.Range(0, seconds * hz + 1).Select(i => new TraceEntry(i / (double)hz, TraceInput.Frame));
                var variant = trace with { Input = input.Concat(frameEvents).OrderBy(entry => entry.Time).ToList() };
                var run = preview.ProbeTrace(variant, true, true, PreviewPhysicsMode.Revolute);
                Require(reference.FixedStates.SequenceEqual(run.FixedStates), $"{name} changes fixed physics at {hz} FPS");
                var frames = run.Metrics!.Frames;
                var shared = frames.Join(reference.Metrics!.Frames, f => Math.Round(f.Time, 9), f => Math.Round(f.Time, 9),
                    (a, b) => new { Position = (a.Pose.Center - b.Pose.Center).Length, Angle = Math.Abs(a.Pose.Angle - b.Pose.Angle) }).ToArray();
                data[hz] = new
                {
                    Shared = shared.Length, MaxDip = shared.Max(s => s.Position), MaxRad = shared.Max(s => s.Angle),
                    Visible = Error(frames.Where(f => f.Time >= 2.2 && f.Time <= end).Select(f => f.VisibleError))
                };
            }
            cadence[name] = data;
        }

        void AddTrace(string name, PhysicsTrace trace)
        {
            var path = Path.Combine(outputPath, name + ".input.json");
            File.WriteAllText(path, JsonSerializer.Serialize(trace, PhysicsTrace.Json));
            CompareTrace(name, PhysicsTrace.Load(path));
        }

        void CompareTrace(string name, PhysicsTrace trace)
        {
            var result = new Dictionary<string, object>();
            foreach (var mode in Enum.GetValues<PreviewPhysicsMode>())
            {
                var off = preview.ProbeTrace(trace, false, false, mode);
                var on = preview.ProbeTrace(trace, true, true, mode);
                var data = on.Metrics!;
                Require(off.Final == on.Final && off.FixedStates.SequenceEqual(on.FixedStates), $"Mode/diagnostics changed {name} {mode}");
                Require(data.DiscardedEvents == 0, $"Event overflow {name} {mode}");
                Require(on.FixedStates.All(state => state.Center.IsPosition && double.IsFinite(state.Angle)), $"Nonfinite {name} {mode}");
                var (from, to) = name switch
                {
                    "slow" => (2.2, 3.0), "fast" or "weak-throw" or "strong-throw" => (2.2, 2.5),
                    "small" => (2.2, 4.5), "circle-cw" or "circle-ccw" => (2.2, 4.85),
                    "wall" => (2.2, 2.85), _ => (0, trace.Input[^1].Time)
                };
                var steps = data.Steps.Where(s => s.Fixed.Time >= from && s.Fixed.Time <= to).ToArray();
                var frames = data.Frames.Where(s => s.Time >= from && s.Time <= to).ToArray();
                var releases = data.Events.Where(e => e.Event.Kind is PhysicsEventKind.Released or PhysicsEventKind.GrabCancelled).ToArray();
                var lastRelease = releases.LastOrDefault();
                var land = data.Events.FirstOrDefault(e => e.Event.Kind == PhysicsEventKind.ContactBegin &&
                    lastRelease is not null && e.Event.Time >= lastRelease.Event.Time);
                var settled = data.Events.FirstOrDefault(e => e.Event.Kind == PhysicsEventKind.Settled &&
                    lastRelease is not null && e.Event.Time >= lastRelease.Event.Time);
                var grabs = data.Events.Count(e => e.Event.Kind == PhysicsEventKind.GrabStarted);
                var turns = data.Events.Where(e => e.Event.Kind == PhysicsEventKind.FullTurn && e.Event.Time >= from &&
                    e.Event.Time <= to).ToArray();
                var hold = steps.Where(s => s.Fixed.State.Phase == BodyPhase.Held).ToArray();
                var bounds = trace.Bounds;
                var penetration = data.Steps.Select(s => Penetration(s.Fixed.State, trace.Geometry, bounds)).Max();
                result[mode.ToString()] = new
                {
                    Grabs = grabs, Releases = releases.Length, Range = land is not null && lastRelease is not null
                        ? Math.Abs(land.Center.X - lastRelease.Center.X) : (double?)null,
                    Pointer = Error(hold.Select(s => s.PointerError)), Joint = Error(hold.Select(s => s.JointError)),
                    Visible = Error(frames.Select(s => s.VisibleError)), Last = lastRelease, Land = land, Settled = settled,
                    MaxAngle = hold.Length == 0 ? (double?)null : hold.Max(s => Math.Abs(s.Fixed.State.Angle) * 180 / Math.PI),
                    LastPhase = on.Final.Phase, on.Final.ClockwiseTurns, on.Final.CounterclockwiseTurns,
                    TurnsInWindow = turns.Length, MaximumPenetration = penetration,
                    WallLimitedSteps = hold.Count(s => s.Fixed.TargetLimited == true),
                    EndTransfer = hold.LastOrDefault()?.Fixed.TakeUpProgress,
                    MoveAnchor = hold.FirstOrDefault()?.Fixed.InitialLocalAnchor,
                    HoldSteps = hold.Length,
                    PeakSpeed = data.Steps.Max(s => s.Fixed.State.Velocity.Length),
                    Hits = name == "100-cycles" ? null : data.Hits
                };
                if (mode == PreviewPhysicsMode.Revolute)
                {
                    if (name is "focus-lost" or "capture-lost")
                        Require(lastRelease?.Event is { Kind: PhysicsEventKind.GrabCancelled, ThrowGain: null }, $"B did not safely cancel {name}");
                    if (name.StartsWith("transfer-", StringComparison.Ordinal))
                        Require(lastRelease?.Event is { Kind: PhysicsEventKind.Released, ThrowGain: 1 } && grabs == 1 &&
                            releases.Length == 1 && hold.LastOrDefault()?.Fixed.TakeUpProgress < 1, $"Unexpected release while transferring: {name}");
                    if (name is "hit-torso" or "hit-shoe" or "hit-head" or "hit-collar")
                        Require(grabs == 1 && releases.Length == 1 && hold.LastOrDefault()?.Fixed.TakeUpProgress == 1,
                            $"B did not catch and transfer: {name}");
                    if (name == "recatch-visible")
                        Require(grabs == 2, "B did not re-catch the visible torso in flight");
                    if (name == "wall")
                        Require(lastRelease?.Event.Kind == PhysicsEventKind.Released && hold.Any(s => s.Fixed.TargetLimited == true),
                            "B lost capture at the wall");
                }
                if (name != "100-cycles")
                    data.Write(Path.Combine(outputPath, $"{name}.{mode}.metrics.json"), trace);
                if (name is "slow" or "fast" or "wall" or "circle-cw" or "transfer-middle")
                    SavePng(new PhysicsTracePlot(trace, data), Path.Combine(outputPath, $"{name}.{mode}.png"), 920, 660);
                Console.WriteLine($"{name,-19} {mode,-14} grabs {grabs,3}, hold {hold.Length,4} steps, release {lastRelease?.Event.Kind}, penetration {penetration:F2} DIP");
            }
            report[name] = result;
        }
    }

    private static double Penetration(PhysicsState state, BodyGeometry geometry, Arena bounds)
    {
        var a = state.Angle;
        var x = state.Center;
        return Math.Max(0, new[] {
            bounds.Left - geometry.Extreme(x, a, new(-1, 0)).X,
            geometry.Extreme(x, a, new(1, 0)).X - bounds.Right,
            bounds.Top - geometry.Extreme(x, a, new(0, -1)).Y,
            geometry.Extreme(x, a, new(0, 1)).Y - bounds.Bottom
        }.Max());
    }
}
