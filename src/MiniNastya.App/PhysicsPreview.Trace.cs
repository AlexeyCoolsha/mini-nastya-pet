using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using MiniNastya.Core.Physics;

namespace MiniNastya.App;

internal sealed partial class PhysicsPreview
{
    private readonly DispatcherTimer replayTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(8) };
    private readonly Stopwatch replayClock = new();
    private readonly TextBlock traceStatus = new() { VerticalAlignment = VerticalAlignment.Center };
    private PhysicsTrace? recording;
    private PhysicsTrace? savedTrace;
    private PhysicsTrace? replay;
    private TraceMetrics? activeMetrics;
    private TraceMetrics? savedMetrics;
    private double traceZero;
    private int replayIndex;
    private double replayTime;
    private bool replayRequested;

    private WrapPanel TraceControls()
    {
        var row = new WrapPanel();
        foreach (var button in new[]
        {
            ButtonFor("Записать", StartRecording), ButtonFor("Стоп", StopTrace),
            ButtonFor("Открыть запись", OpenTrace), ButtonFor("Повторить", ReplayTrace),
            ButtonFor("Экспорт JSON / CSV", ExportTrace), ButtonFor("Графики", ShowTracePlot)
        })
        {
            button.Margin = new Thickness(0, 0, 7, 5);
            row.Children.Add(button);
        }
        row.Children.Add(traceStatus);
        replayTimer.Tick += (_, _) => AdvanceReplay(replayClock.Elapsed.TotalSeconds);
        return row;
    }

    private void StartRecording()
    {
        EndReplay();
        if (!running)
            return;
        var dpi = VisualTreeHelper.GetDpi(canvas);
        var canonicalHeight = CanonicalHeight();
        var zero = now;
        ResetBody(zero);
        // Use the requested initial pose, for exact replay.
        recording = new(PhysicsTrace.Format, PhysicsTrace.Baseline, world.Bounds, world.Platforms.ToArray(),
            new(world.Bounds.Width / 2, world.Bounds.Bottom - geometry.Foot.Y), geometry, settings,
            scale, new(dpi.DpiScaleX, dpi.DpiScaleY), canonicalHeight, []);
        Observe(zero);
        Record(new(zero, TraceInput.Focus, Focused: Window.GetWindow(this)?.IsActive));
        PresentAt();
        traceStatus.Text = "Запись";
    }

    internal double CanonicalHeight()
    {
        if (pack.IdleId is { } idle)
        {
            var image = pack.Clips[idle].Frames[0].Image;
            try
            {
                var (region, pixels) = PngFrames.Read(image.Path, image.Region);
                var top = region.Height;
                var bottom = -1;
                for (var i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] == 0)
                        continue;
                    var row = (i / 4) / region.Width;
                    top = Math.Min(top, row);
                    bottom = Math.Max(bottom, row);
                }
                if (bottom >= top)
                    return (bottom - top + 1) * scale;
            }
            catch (Exception exception) when (CharacterPack.IsResourceError(exception))
            {
                ShowResourceError(exception.Message);
            }
        }
        return geometry.Foot.Y - geometry.Head.Y + geometry.Radius;
    }

    private TraceMetrics Observe(double zero)
    {
        traceZero = zero;
        activeMetrics = new();
        physics.StepObserved += ObserveStep;
        physics.EventObserved += ObserveEvent;
        return activeMetrics;
    }

    private void ObserveStep(PhysicsStepObservation step) => activeMetrics!.OnStep(step, traceZero, physics.Settings, physics.PendingPointerSamples, physics.DiscardedPointerSamples);

    private void ObserveEvent(PhysicsEvent entry, PhysicsState state) => activeMetrics!.Events.Add(new(
        entry with { Time = entry.Time - traceZero }, state.Center, state.Velocity, state.Angle, state.AngularVelocity));

    private void ObserveHit(double time, Dip point, bool hit, bool captured)
    {
        if (activeMetrics is { } data)
            data.Hits.Add(new(time - traceZero, point, canvas.ToLocal(point), hit, captured, canvas.VisiblePixel(point),
                !hit ? "OutsideGripZone" : !captured ? "CaptureFailed" : gesture.IsPressed ? "AlreadyPressed" : null));
        if (overlay.IsChecked == true)
            canvas.SetHit(point);
    }

    private TraceMetrics? StopObserving()
    {
        physics.StepObserved -= ObserveStep;
        physics.EventObserved -= ObserveEvent;
        var result = activeMetrics;
        if (result is not null)
        {
            result.DiscardedEvents = physics.DiscardedEvents;
            result.DiscardedPointerSamples = physics.DiscardedPointerSamples;
        }
        activeMetrics = null;
        return result;
    }

    private void Record(TraceEntry entry)
    {
        if (recording is not { } trace)
            return;
        var relative = entry.Time - traceZero;
        if (trace.Input.Count >= PhysicsTrace.MaxEntries || relative > 900)
        {
            FinishRecording();
            return;
        }
        // Capture checks can synchronously produce another WPF event. Preserve dispatcher order in that case.
        trace.Input.Add(entry with { Time = Math.Max(relative, trace.Input.Count == 0 ? 0 : trace.Input[^1].Time) });
    }

    private void FinishRecording()
    {
        if (recording is not { } trace)
            return;
        recording = null;
        savedTrace = trace;
        savedMetrics = StopObserving();
        traceStatus.Text = $"Трасса · {trace.Input.Count} записей";
    }

    private void StopTrace()
    {
        FinishRecording();
        EndReplay();
    }

    internal void SetWindowFocused(bool focused)
    {
        if (recording is not null)
            Record(new(now, TraceInput.Focus, Focused: focused));
        if (!focused && gesture.IsPressed) StopGesture(CancelReason.FocusLost);
    }

    private void OpenTrace()
    {
        var dialog = new OpenFileDialog { Filter = "Запись физики (*.json)|*.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        WithTraceFile(() =>
        {
            var trace = PhysicsTrace.Load(dialog.FileName);
            ValidateReplayPack(trace);
            StopTrace();
            savedTrace = trace;
            savedMetrics = null;
            traceStatus.Text = "Запись открыта";
        });
    }

    private void ReplayTrace()
    {
        if (recording is not null)
        {
            traceStatus.Text = "Сначала остановите запись";
            return;
        }
        if (savedTrace is not { } trace)
        {
            traceStatus.Text = "Откройте или запишите трассу";
            return;
        }
        BeginReplay(trace, observe: true);
        replayRequested = true;
        UpdateClock();
        traceStatus.Text = "Повтор";
    }

    private void ValidateReplayPack(PhysicsTrace trace)
    {
        if (trace.Geometry != geometry || trace.PixelsToDip != scale)
            throw new InvalidDataException("Геометрия или масштаб открытого пакета персонажа отличаются от записи.");
    }

    private TraceMetrics? BeginReplay(PhysicsTrace trace, bool observe)
    {
        ValidateReplayPack(trace);
        FinishRecording();
        CancelPointer(CancelReason.LostCapture);
        replay = trace;
        replayRequested = false;
        replayClock.Reset();
        savedMetrics = null;
        replayIndex = 0;
        replayTime = 0;
        lastFrameMs = 0;
        UpdateClock();
        physics.Dispose();
        world = trace.CreateWorld();
        physics = new(trace.Start, world, trace.Settings, trace.Geometry);
        physics.ResetClock(0);
        gesture = new(physics);
        ResetAnimation();
        canvas.SetFit(true);
        canvas.SetHit(null);
        parameters.IsEnabled = platforms.IsEnabled = localDrop.IsEnabled = false;
        PresentAt(0, traceFrame: false);
        return observe ? Observe(0) : null;
    }

    private void AdvanceReplay(double until)
    {
        if (replay is not { } trace)
            return;
        while (replayIndex < trace.Input.Count && trace.Input[replayIndex].Time <= until)
        {
            var input = trace.Input[replayIndex++];
            player.Advance((input.Time - replayTime) * 1000, emitEvents: true);
            replayTime = input.Time;
            ApplyReplay(input);
        }
        if (replayIndex < trace.Input.Count)
            return;
        replayTimer.Stop();
        replayClock.Stop();
        replayRequested = false;
        if (activeMetrics is not null)
            savedMetrics = StopObserving();
        savedTrace = trace;
        renderRate = (savedMetrics?.Frames.Count ?? 0) / Math.Max(0.001, replayTime);
        simulationRate = physics.Steps / Math.Max(0.001, replayTime);
        ShowMetrics();
        traceStatus.Text = "Повтор завершён";
    }

    private void ApplyReplay(TraceEntry input)
    {
        switch (input.Kind)
        {
            case TraceInput.Tick:
                UpdatePhysics(input.Time);
                break;
            case TraceInput.Frame:
                if (activeMetrics?.Frames is { Count: > 0 } previous)
                    lastFrameMs = (input.Time - previous[^1].Time) * 1000;
                PresentAt(input.Time, input.SkippedFrames, recordedClip: input.Clip, recordedFrame: input.Frame);
                break;
            case TraceInput.Down when input.Point is { } down:
                var hit = input.Hit ?? canvas.CanGrab(down);
                var captured = hit && input.Captured == true;
                ObserveHit(input.Time, down, hit, captured);
                if (captured) physics.AdvanceTo(input.Time, world);
                if (captured && gesture.Press(down, canvas.LocalPoint(down)))
                    canvas.PressFabric(down);
                break;
            case TraceInput.Move when input.Point is { } move:
                MovePointer(input.Time, move);
                break;
            case TraceInput.Up when input.Point is { } up:
                ReleasePointer(input.Time, up);
                break;
            case TraceInput.Focus when input.Focused == false:
                CancelPointer(CancelReason.FocusLost);
                break;
            case TraceInput.Cancel:
                CancelPointer(input.Reason);
                break;
        }
    }

    private void EndReplay()
    {
        if (replay is null)
            return;
        replayTimer.Stop();
        replayClock.Stop();
        replayRequested = false;
        StopObserving();
        replay = null;
        canvas.SetFit(false);
        canvas.SetHit(null);
        parameters.IsEnabled = platforms.IsEnabled = localDrop.IsEnabled = true;
        ResizeWorld();
        ResetBody();
        UpdateClock();
    }

    private void UpdateReplayClock(bool available)
    {
        if (available && replayRequested)
        {
            replayClock.Start();
            replayTimer.Start();
        }
        else
        {
            replayClock.Stop();
            replayTimer.Stop();
        }
    }

    // The automatic WPF probe uses the same adapter calls as the replay button, without dispatcher pacing.
    internal (PhysicsState Final, PhysicsState[] FixedStates, TraceMetrics? Metrics) ProbeTrace(PhysicsTrace trace, bool observe,
        bool diagnostics)
    {
        overlay.IsChecked = diagnostics;
        metrics.Visibility = diagnostics ? Visibility.Visible : Visibility.Collapsed;
        var data = BeginReplay(trace, observe);
        var states = new List<PhysicsState>();
        void Collect(PhysicsStepObservation step) => states.Add(step.State);
        physics.StepObserved += Collect;
        try { AdvanceReplay(double.PositiveInfinity); }
        finally { physics.StepObserved -= Collect; }
        return (physics.Current, states.ToArray(), data);
    }

    internal PhysicsTrace CreateProbeTrace(Arena bounds)
    {
        return new(PhysicsTrace.Format, PhysicsTrace.Baseline, bounds, [],
            new(bounds.Left + bounds.Width / 2, bounds.Bottom - geometry.Foot.Y), geometry, PhysicsSettings.Interactive, scale, new(1, 1),
            CanonicalHeight(), []);
    }

    private void ExportTrace()
    {
        if (savedTrace is not { } trace)
        {
            traceStatus.Text = "Откройте или запишите трассу";
            return;
        }
        var dialog = new SaveFileDialog { Filter = "Запись физики (*.json)|*.json", FileName = "physics-trace.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        WithTraceFile(() =>
        {
            using (var stream = File.Create(dialog.FileName))
                JsonSerializer.Serialize(stream, trace, new JsonSerializerOptions(PhysicsTrace.Json) { WriteIndented = false });
            savedMetrics?.Write(Path.ChangeExtension(dialog.FileName, ".metrics.json"), trace);
            traceStatus.Text = "Экспорт завершён";
        });
    }

    private void ShowTracePlot()
    {
        if (savedTrace is not { } trace || savedMetrics is not { } result || result.Steps.Count == 0)
        {
            traceStatus.Text = "Для графиков нужен прогон";
            return;
        }
        var owner = Window.GetWindow(this);
        new Window
        {
            Owner = owner, Title = "Физика · графики", Width = 890, Height = 680,
            MinWidth = 720, MinHeight = 440, Content = new PhysicsTracePlot(trace, result),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        }.Show();
    }

    private void WithTraceFile(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            MessageBox.Show(Window.GetWindow(this), error.Message, "Физика", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
