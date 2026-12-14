using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using MiniNastya.Core.Physics;

namespace MiniNastya.App;

internal enum TraceInput { Tick, Frame, Down, Move, Up, Focus, Cancel }

internal sealed record TraceEntry(double Time, TraceInput Kind, Dip? Point = null, bool? Hit = null,
    bool? Captured = null, bool? Button = null, CancelReason Reason = CancelReason.None, string? Clip = null,
    int? Frame = null, int SkippedFrames = 0, bool? Focused = null);

internal sealed record PhysicsTrace(int Version, string Preset, Arena Bounds, Surface[] Platforms, Dip Start,
    BodyGeometry Geometry, PhysicsSettings Settings, double PixelsToDip, Dip DpiScale, double Height, List<TraceEntry> Input)
{
    internal const int Format = 1;
    internal const string Baseline = "A / E04-R / Box2D.NET 3.1.654";
    internal const int MaxEntries = 150_000;
    public PreviewPhysicsMode? SourceMode { get; init; }
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, IgnoreReadOnlyProperties = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal WorldSnapshot CreateWorld() => new(Bounds, Platforms);

    internal static PhysicsTrace Load(string path)
    {
        if (new FileInfo(path).Length > 32_000_000)
            throw new InvalidDataException("Файл записи превышает 32 МБ.");
        var trace = JsonSerializer.Deserialize<PhysicsTrace>(File.ReadAllText(path), Json);
        if (trace is null || trace.Version != Format || trace.Preset != Baseline || trace.Settings is null ||
            trace.Geometry is null || trace.Platforms is null || trace.Platforms.Length > 2 ||
            trace.Platforms.Any(platform => platform is null) || trace.Input is null ||
            trace.Input.Count is < 1 or > MaxEntries || !trace.Start.IsPosition ||
            !(trace.PixelsToDip is > 0 and <= 16) || !(trace.Height is > 0 and <= 3000) ||
            !(trace.DpiScale.X is > 0 and <= 16) || !(trace.DpiScale.Y is > 0 and <= 16))
            throw new InvalidDataException("Неподдерживаемая запись варианта A.");
        double previous = 0;
        foreach (var entry in trace.Input)
        {
            if (entry is null || !(entry.Time >= previous && entry.Time <= 900) ||
                entry.Point is { IsPosition: false } ||
                (entry.Kind is TraceInput.Down or TraceInput.Move or TraceInput.Up && entry.Point is null) ||
                entry.SkippedFrames is < 0 or > 54000)
                throw new InvalidDataException("Недопустимое событие в записи.");
            previous = entry.Time;
        }
        trace.Settings.Validate();
        using var validation = new PhysicsEngine(trace.Start, trace.CreateWorld(), trace.Settings, trace.Geometry);
        return trace;
    }
}

internal sealed record TraceStep(PhysicsStepObservation Fixed, double? PointerError, double? JointError,
    double? RestError, double? InputAgeMs, bool NearLinearLimit, bool NearForceLimit);

internal sealed record TraceFrame(double Time, string? Clip, int? Frame, PhysicsPose Pose, Dip? VisibleCollar,
    Dip? ArtGrab, Dip? TetherEnd, double? VisibleError, double? ClothEndError);

internal sealed record TraceEvent(PhysicsEvent Event, Dip Center, Dip Velocity, double Angle, double Omega);

internal sealed record TraceHit(double Time, Dip Point, Dip LocalHit, bool BaselineHit, bool Captured,
    bool? VisiblePixel, string? Rejection);

internal sealed class TraceMetrics
{
    public string? Variant { get; init; }
    public List<TraceStep> Steps { get; } = [];
    public List<TraceFrame> Frames { get; } = [];
    public List<TraceEvent> Events { get; } = [];
    public List<TraceHit> Hits { get; } = [];
    public int SkippedFrames { get; set; }
    public long DiscardedEvents { get; set; }

    internal static double? Distance(Dip? a, Dip? b) => a is { } p && b is { } q ? (p - q).Length : null;

    internal void OnStep(PhysicsStepObservation frame, double zero, PhysicsSettings settings)
    {
        var s = frame.State;
        var anchor = frame.WorldAnchor ?? s.Collar.Position;
        Steps.Add(new(frame with { Time = frame.Time - zero, PointerTime = frame.PointerTime - zero },
            Distance(anchor, s.Grab), Distance(anchor, frame.JointTarget),
            Distance(anchor, frame.RestTarget),
            frame.PointerTime is { } time ? Math.Max(0, frame.Time - time) * 1000 : null,
            s.Velocity.Length >= settings.LinearSpeedLimit * 0.999,
            s.ClothForce.Length >= settings.MaxDragForce * 0.999));
    }

    internal void Write(string path, PhysicsTrace trace)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(new { Trace = trace, Metrics = this }, new JsonSerializerOptions(PhysicsTrace.Json)
        {
            IgnoreReadOnlyProperties = false
        }));
        using var csv = File.CreateText(Path.ChangeExtension(path, ".csv"));
        csv.WriteLine("series,seconds,step,phase,center_x,center_y,vx,vy,angle,omega,pointer_error_dip,joint_error_dip,rest_error_dip,visible_error_dip,cloth_end_error_dip,input_age_ms,contact_x,contact_y,normal_x,normal_y,impact_speed,angular_cap,cursor_cap,near_linear_cap,near_force_cap,event,reason,anchor_x,anchor_y,local_anchor_x,local_anchor_y,transfer_progress,target_limited,throw_gain");
        void Row(params object?[] fields) => csv.WriteLine(string.Join(',', fields.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))));
        foreach (var sample in Steps)
        {
            var f = sample.Fixed;
            var s = f.State;
            var hit = f.Hit ?? s.Contact;
            var anchor = s.Grab.HasValue ? f.WorldAnchor ?? s.Collar.Position : (Dip?)null;
            Row("step", f.Time, f.Step, s.Phase, s.Center.X, s.Center.Y, s.Velocity.X, s.Velocity.Y, s.Angle,
                s.AngularVelocity, sample.PointerError, sample.JointError, sample.RestError, null, null, sample.InputAgeMs,
                hit?.Point.X, hit?.Point.Y, hit?.Normal.X, hit?.Normal.Y, hit?.ImpactSpeed, f.AngularLimit, f.CursorLimit,
                sample.NearLinearLimit, sample.NearForceLimit, null, null, anchor?.X, anchor?.Y,
                anchor.HasValue ? f.LocalAnchor.X : null, anchor.HasValue ? f.LocalAnchor.Y : null,
                f.TakeUpProgress, f.TargetLimited, null);
        }
        foreach (var f in Frames)
            Row("frame", f.Time, null, null, f.Pose.Center.X, f.Pose.Center.Y, null, null, f.Pose.Angle,
                null, null, null, null, f.VisibleError, f.ClothEndError, null, null, null, null, null, null, null,
                null, null, null, null, null, null, null, null, null, null, null, null);
        foreach (var e in Events)
        {
            var c = e.Event.Contact;
            Row("event", e.Event.Time, null, e.Event.Phase, e.Center.X, e.Center.Y, e.Velocity.X, e.Velocity.Y,
                e.Angle, e.Omega, null, null, null, null, null, null, c?.Point.X, c?.Point.Y, c?.Normal.X,
                c?.Normal.Y, c?.ImpactSpeed, null, null, null, null, e.Event.Kind, e.Event.Reason, null, null, null,
                null, null, null, e.Event.ThrowGain);
        }
    }
}

internal sealed class PhysicsTracePlot(PhysicsTrace trace, TraceMetrics data) : FrameworkElement
{
    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.White, null, new Rect(RenderSize));
        if (ActualWidth < 220 || ActualHeight < 220)
            return;
        var height = (ActualHeight - 28) / 3;
        var width = ActualWidth - 80;
        var last = Math.Max(0.001, trace.Input[^1].Time);
        var errors = data.Steps.SelectMany(step => new[] { step.PointerError, step.JointError })
            .Concat(data.Frames.Select(frame => frame.VisibleError)).DefaultIfEmpty();
        Graph("Ошибка, DIP · физический якорь к курсору (синий) и цели (зелёный), видимый воротник к курсору (красный)", 0,
            0, last, 0, Math.Max(1, errors.Max() ?? 0), false,
            (Brushes.RoyalBlue, data.Steps.Select(s => (s.Fixed.Time, s.PointerError))),
            (Brushes.SeaGreen, data.Steps.Select(s => (s.Fixed.Time, s.JointError))),
            (Brushes.IndianRed, data.Frames.Select(f => (f.Time, f.VisibleError))));
        Graph("Траектория, DIP · центр (синий), указатель (красный)", 1, trace.Bounds.Left, trace.Bounds.Right,
            trace.Bounds.Top, trace.Bounds.Bottom, true,
            (Brushes.RoyalBlue, data.Steps.Select(s => (s.Fixed.State.Center.X, (double?)s.Fixed.State.Center.Y))),
            (Brushes.IndianRed, data.Steps.Select(s => (s.Fixed.State.Grab?.X ?? 0, s.Fixed.State.Grab?.Y))));
        var omega = Math.Max(1, data.Steps.Max(s => Math.Abs(s.Fixed.State.AngularVelocity)));
        Graph("Угловая скорость, рад/с", 2, 0, last, -omega, omega, false,
            (Brushes.RoyalBlue, data.Steps.Select(s => (s.Fixed.Time, (double?)s.Fixed.State.AngularVelocity))));

        void Graph(string title, int row, double x0, double x1, double y0, double y1, bool down,
            params (Brush Color, IEnumerable<(double X, double? Y)> Points)[] lines)
        {
            var top = 14 + row * height;
            var box = new Rect(53, top + 23, width, Math.Max(1, height - 48));
            Label(title, 12, top);
            Label((down ? y0 : y1).ToString("0.##"), 4, box.Top);
            Label((down ? y1 : y0).ToString("0.##"), 4, box.Bottom - 14);
            Label(x0.ToString("0.##"), box.Left, box.Bottom + 3);
            Label(x1.ToString("0.##") + (down ? " DIP" : " с"), box.Right - 50, box.Bottom + 3);
            dc.DrawRectangle(null, new Pen(Brushes.DarkGray, 1), box);
            dc.PushClip(new RectangleGeometry(box));
            foreach (var (color, points) in lines)
            {
                var path = new StreamGeometry();
                using (var context = path.Open())
                {
                    var started = false;
                    foreach (var (x, y) in points)
                    {
                        if (y is not { } valid)
                        {
                            started = false;
                            continue;
                        }
                        var point = new Point(box.Left + box.Width * (x - x0) / (x1 - x0),
                            box.Top + box.Height * (down ? valid - y0 : y1 - valid) / (y1 - y0));
                        if (started)
                            context.LineTo(point, true, false);
                        else
                            context.BeginFigure(point, false, false);
                        started = true;
                    }
                }
                dc.DrawGeometry(null, new Pen(color, 1.4), path);
            }
            dc.Pop();
        }

        void Label(string value, double x, double y) => dc.DrawText(new FormattedText(value, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, Brushes.Black,
            VisualTreeHelper.GetDpi(this).PixelsPerDip), new Point(x, y));
    }
}
