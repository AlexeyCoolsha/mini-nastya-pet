using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MiniNastya.Core.Physics;

namespace MiniNastya.App;

internal sealed partial class PhysicsPreview : UserControl, IDisposable
{
    private readonly PhysicsCanvas canvas;
    private readonly FramePresentation presentation;
    private readonly CharacterPack pack;
    private readonly AnimationPlayer player;
    private readonly AnimationClock animationClock;
    private PhysicsAnimation animation;
    private readonly double scale;
    private readonly DispatcherTimer timer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly TextBlock metrics = new() { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap, FontFamily = new("Consolas") };
    private readonly TextBlock note = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel parameters = new();
    private readonly CheckBox platforms = new() { Content = "Тестовые опоры" };
    private readonly CheckBox localDrop = new() { Content = "Локальная опора при отпускании" };
    private readonly CheckBox transfer = new() { Content = "Перенос к воротнику", IsChecked = true };
    private readonly CheckBox overlay = new() { Content = "Диагностика", IsChecked = false };
    private readonly List<Action<PhysicsSettings>> syncSliders = [];
    private readonly BodyGeometry geometry;
    private PhysicsSettings settings = PhysicsSettings.Interactive;
    private WorldSnapshot world = new(new Arena(0, 0, 560, 480));
    private PhysicsEngine physics;
    private PointerGesture gesture;
    private double now => clock.Elapsed.TotalSeconds;
    private double periodMs, lastFrameMs, lastRender;
    private double lastStats;
    private long stepCount;
    private int frameCount;
    private double renderRate;
    private double simulationRate;
    private TimeSpan? compositionTime;
    private bool suspended;
    private bool running;
    private bool closed;
    private bool initialized;
    private bool syncing;
    private string lastEvent = "—";

    internal PhysicsPreview(CharacterPack pack, FrameCache cache)
    {
        Background = new SolidColorBrush(Color.FromRgb(243, 241, 238));
        this.pack = pack;
        player = new AnimationPlayer(pack.RuntimeClips);
        animation = new PhysicsAnimation(pack, player);
        animationClock = new AnimationClock(player, Present);
        var frame = pack.IdleId is { } idle ? pack.Clips[idle].Frames[0] : null;
        scale = 1 / pack.PixelsPerDip;
        geometry = frame is null ? BodyGeometry.ShoulderRig : PhysicsAnimation.GeometryFor(frame, scale);
        canvas = new(geometry) { ClipToBounds = true };
        AutomationProperties.SetName(canvas, "Поле симуляции");
        presentation = new FramePresentation(cache, ShowResourceError);
        if (pack.IdleId is { } idleClip)
            player.Request(idleClip, "Предпросмотр физики");
        else
            note.Text = "Техническая фигура · кадр стойки недоступен";

        (physics, gesture) = CreateBody();
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new TextBlock
        {
            Text = "Зажмите любую часть персонажа. Приподнимите тело, затем ведите курсор по кругу.",
            TextWrapping = TextWrapping.Wrap
        });
        header.Children.Add(note);
        header.Children.Add(new TextBlock
        {
            Text = "Голубой — скорость · розовый — ускорение · жёлтый — натяжение · зелёный — коллайдер · пунктир — локальная опора",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, FontSize = 12
        });
        var toolbar = new WrapPanel();
        foreach (var control in new FrameworkElement[] { overlay, platforms, localDrop,
                     ButtonFor("Вернуть персонажа", () => { EndReplay(); ResetBody(); }), ButtonFor("Сбросить параметры", ResetParameters) })
        {
            control.Margin = new Thickness(0, 7, 12, 0);
            control.VerticalAlignment = VerticalAlignment.Center;
            toolbar.Children.Add(control);
        }
        header.Children.Add(toolbar);
        header.Children.Add(TraceControls());

        var sidebar = new DockPanel { Margin = new Thickness(14, 0, 0, 0) };
        DockPanel.SetDock(metrics, Dock.Top);
        sidebar.Children.Add(metrics);
        sidebar.Children.Add(new ScrollViewer
        {
            Content = parameters, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition());
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290) });
        content.Children.Add(canvas);
        Grid.SetColumn(sidebar, 1);
        content.Children.Add(sidebar);
        var root = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(content);
        Content = root;

        AddControls();
        canvas.SizeChanged += (_, _) => ResizeWorld();
        canvas.MouseLeftButtonDown += Press;
        canvas.MouseMove += Move;
        canvas.MouseLeftButtonUp += Release;
        canvas.LostMouseCapture += (_, _) =>
        {
            if (gesture.IsPressed && !canvas.IsMouseCaptured) StopGesture(CancelReason.LostCapture);
        };
        overlay.Click += (_, _) =>
        {
            metrics.Visibility = overlay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            if (replay is null)
                Present();
            else
                canvas.SetDiagnostics(overlay.IsChecked == true);
        };
        platforms.Click += (_, _) => ResizeWorld();
        localDrop.Click += (_, _) => ApplySettings(settings with
        {
            DropMode = localDrop.IsChecked == true ? DropMode.Local : DropMode.World
        });
        timer.Tick += (_, _) =>
        {
            var time = now;
            // Rendering owns normal updates. The watchdog only steps the fixed
            // clock if composition stalls or throttles an occluded window.
            if (time - lastRender < .024) return;
            if (gesture.IsPressed && !canvas.IsMouseCaptured && NativeMethods.GetCursorPos(out var cursor))
            {
                var point = ToDip(canvas.PointFromScreen(new System.Windows.Point(cursor.X, cursor.Y)));
                var held = NativeMethods.PrimaryButtonDown();
                if (recording is not null)
                    Record(new(time, held ? TraceInput.Move : TraceInput.Up, point, Button: held));
                if (held)
                    MovePointer(time, point);
                else
                    ReleasePointer(time, point);
            }
            if (recording is not null)
                Record(new(time, TraceInput.Tick));
            UpdatePhysics(time);
        };
        Loaded += (_, _) =>
        {
            ResizeWorld();
            if (!initialized)
            {
                initialized = true;
                ResetBody();
            }
            UpdateClock();
        };
        IsVisibleChanged += (_, _) => UpdateClock();
        Unloaded += (_, _) => UpdateClock();
    }

    internal void SetSystemPaused(bool value)
    {
        suspended = value;
        UpdateClock();
    }

    private void UpdateClock()
    {
        var available = IsLoaded && IsVisible && !closed && !suspended;
        UpdateReplayClock(available);
        var active = available && replay is null;
        if (running == active)
            return;
        running = active;
        if (active)
        {
            physics.ResetClock(now);
            periodMs = 0;
            lastStats = now;
            stepCount = physics.Steps;
            frameCount = 0;
            compositionTime = null;
            animationClock.Start();
            timer.Start();
            CompositionTarget.Rendering += Render;
        }
        else
        {
            StopGesture(CancelReason.Suspended);
            if (replay is null)
                FinishRecording();
            animationClock.Stop(preserveElapsed: true);
            timer.Stop();
            CompositionTarget.Rendering -= Render;
        }
    }

    private MotionProbe? probe;

    internal void Measure(MotionProbe measurement) => probe = canvas.Probe = measurement;

    private void UpdatePhysics(double time)
    {
        if (replay is null) probe?.Drive(physics, time, 0);
        physics.AdvanceTo(time, world);
        animationClock.Sync();
        var oldClip = player.Clip;
        if (animation.Update(physics) is { } change)
            lastEvent = change.Reason == CancelReason.None ? change.Kind.ToString() : $"{change.Kind} ({change.Reason})";
        if (player.Clip != oldClip)
            animationClock.Schedule();
        if (gesture.IsDragging && physics.Current.Phase != BodyPhase.Held)
            CancelPointer(CancelReason.Unreachable);
    }

    private void Render(object? sender, EventArgs args)
    {
        if (args is not RenderingEventArgs render || compositionTime == render.RenderingTime)
            return;
        var delta = (render.RenderingTime - (compositionTime ?? render.RenderingTime)).TotalMilliseconds;
        compositionTime = render.RenderingTime;
        lastFrameMs = delta;
        var time = lastRender = now;
        var skipped = periodMs > 0 ? Math.Max(0, (int)Math.Round(delta / periodMs) - 1) : 0;
        if (delta > 0 && delta < 50)
            periodMs = periodMs == 0 ? delta : periodMs + (delta - periodMs) * 0.15;
        if (recording is not null)
            Record(new(time, TraceInput.Tick));
        UpdatePhysics(time);
        frameCount++;
        PresentAt(time, skipped: skipped);
        var elapsed = time - lastStats;
        if (elapsed < 0.18)
            return;
        renderRate = frameCount / elapsed;
        simulationRate = (physics.Steps - stepCount) / elapsed;
        lastStats = time;
        stepCount = physics.Steps;
        frameCount = 0;
        ShowMetrics();
    }

    private void Present() => PresentAt();

    private void PresentAt(double? at = null, int skipped = 0, bool traceFrame = true, string? recordedClip = null,
        int? recordedFrame = null)
    {
        var clip = player.Clip;
        var frame = player.Frame;
        if (recordedClip is { } id && recordedFrame is { } savedIndex && pack.Clips.TryGetValue(id, out var saved) &&
            savedIndex >= 0 && savedIndex < saved.Frames.Length)
        {
            clip = saved;
            frame = saved.Frames[savedIndex];
        }
        if (frame is not null && canvas.CurrentFrame != frame)
        {
            try
            {
                presentation.Present(frame.Image, pixels => canvas.SetArt(frame, scale, pixels));
            }
            catch (Exception exception) when (CharacterPack.IsResourceError(exception))
            {
                ShowResourceError(exception.Message);
            }
        }
        var time = at ?? now;
        var pose = physics.SamplePose(time);
        canvas.SetConstraints(physics.JointTarget, physics.LastHit);
        canvas.SetPose(pose, physics.Current, world, physics.LocalSurface, overlay.IsChecked == true, time);
        if (traceFrame && activeMetrics is { } observation)
        {
            var current = canvas.CurrentFrame;
            int? index = clip is not null && current is not null ? Array.IndexOf(clip.Frames, current) : null;
            var label = index is >= 0 ? clip?.Id : null;
            var visible = canvas.VisibleCollar;
            Record(new(time, TraceInput.Frame, Clip: label, Frame: index, SkippedFrames: skipped));
            observation.Frames.Add(new(time - traceZero, label, index, pose, visible, canvas.ArtGrab, canvas.TetherEnd,
                TraceMetrics.Distance(visible, pose.Grab), TraceMetrics.Distance(canvas.TetherEnd, pose.Grab)));
            observation.SkippedFrames += skipped;
        }
    }

    private void ShowMetrics()
    {
        if (overlay.IsChecked != true) return;
        var s = physics.Current;
        static string Distance(Dip? a, Dip? b) => TraceMetrics.Distance(a, b)?.ToString("0.00") ?? "—";
        metrics.Text = $"{s.Phase} / {s.Stage}\n" +
            $"Событие: {lastEvent}\n" +
            $"Рендер {renderRate,3:0} FPS   Физика {simulationRate,3:0} Гц\n" +
            $"Кадр {lastFrameMs:0.00} мс · возраст {physics.InputAgeMs?.ToString("0.0") ?? "—"} мс\n" +
            $"Очередь {physics.PendingPointerSamples} · пропущено {physics.DiscardedPointerSamples}\n" +
            $"Угол {s.Angle * 180 / Math.PI:0.0}°   ω {s.AngularVelocity:0.0} рад/с\n" +
            $"Обороты ↻ {s.ClockwiseTurns} · ↺ {s.CounterclockwiseTurns}\n" +
            $"Головокружение {s.Dizziness:P0} · {s.Reaction}\n" +
            $"Связь {s.ClothLength:0.0} DIP · {s.Stretch:P0}\n" +
            $"Натяжение {s.ClothForce.Length:0} ед. массы·DIP/с²\n" +
            $"Скорость ({s.Velocity.X:0}, {s.Velocity.Y:0}) DIP/с\n" +
            $"Сон тела {(s.Sleeping ? "да" : "нет")}\n" +
            $"Опора {s.SupportId ?? "—"}  Удар {s.Contact?.ImpactSpeed ?? 0:0} DIP/с\n" +
            $"Хват → ввод {Distance(physics.JointTarget, s.Grab)} DIP\n" +
            $"Ткань → курсор {Distance(canvas.TetherEnd, canvas.DisplayedPointer)} DIP\n" +
            $"Видимый воротник → курсор {Distance(canvas.VisibleCollar, canvas.DisplayedPointer)} DIP";
    }

    private void Press(object sender, MouseButtonEventArgs args)
    {
        var at = ToDip(args.GetPosition(canvas));
        if (!running)
            return;
        var time = now;
        var hit = canvas.CanGrab(at);
        var captured = hit && canvas.CaptureMouse();
        if (recording is not null)
            Record(new(time, TraceInput.Down, at, hit, captured, true));
        ObserveHit(time, at, hit, captured);
        if (!captured)
            return;
        physics.AdvanceTo(time, world);
        if (!gesture.Press(at, canvas.LocalPoint(at)))
        {
            canvas.ReleaseMouseCapture();
            return;
        }
        canvas.PressFabric(at);
        args.Handled = true;
    }

    private void Move(object sender, MouseEventArgs args)
    {
        if (!running || (!gesture.IsPressed && recording is null))
            return;
        var point = ToDip(args.GetPosition(canvas));
        var time = now;
        if (recording is not null)
            Record(new(time, TraceInput.Move, point, Button: args.LeftButton == MouseButtonState.Pressed));
        MovePointer(time, point);
    }

    private void MovePointer(double time, Dip point)
    {
        if (!gesture.IsPressed)
            return;
        if (!gesture.IsDragging)
            physics.AdvanceTo(time, world);
        var result = gesture.Move(time, point);
        if (result == GestureResult.Cancelled)
            EndCapture();
    }

    private void Release(object sender, MouseButtonEventArgs args)
    {
        if (!running)
            return;
        var time = now;
        var point = ToDip(args.GetPosition(canvas));
        if (recording is not null)
            Record(new(time, TraceInput.Up, point, Button: false));
        if (!gesture.IsPressed)
            return;
        ReleasePointer(time, point);
        args.Handled = true;
    }

    private void ReleasePointer(double time, Dip point)
    {
        if (!gesture.IsPressed)
            return;
        if (gesture.IsDragging)
            gesture.Move(time, point);
        physics.AdvanceTo(time, world);
        if (gesture.Release() == GestureResult.Click)
        {
            lastEvent = "Click";
            player.Request("blink", "Клик в предпросмотре");
            animationClock.Schedule();
        }
        EndCapture();
    }

    internal void StopGesture(CancelReason reason)
    {
        if (replay is not null)
            return;
        if (recording is not null)
            Record(new(now, TraceInput.Cancel, Captured: canvas.IsMouseCaptured, Reason: reason));
        CancelPointer(reason);
    }

    private void CancelPointer(CancelReason reason)
    {
        gesture.Cancel(reason);
        EndCapture();
    }

    private void EndCapture()
    {
        if (canvas.IsMouseCaptured)
            canvas.ReleaseMouseCapture();
    }

    private void ResizeWorld()
    {
        if (replay is not null)
            return;
        FinishRecording();
        var width = Math.Max(1, canvas.ActualWidth);
        var height = Math.Max(1, canvas.ActualHeight);
        Surface[] surfaces = platforms.IsChecked == true
            ? [new("левая", width * 0.07, width * 0.39, height * 0.66),
               new("правая", width * 0.64, width * 0.93, height * 0.51)]
            : [];
        world = new(new Arena(0, 0, width, height), surfaces);
    }

    private (PhysicsEngine, PointerGesture) CreateBody(double? zero = null)
    {
        var w = world.Bounds;
        var start = new Dip(w.Width / 2, w.Bottom - geometry.Foot.Y);
        var engine = new PhysicsEngine(start, world, settings, geometry);
        engine.ResetClock(zero ?? now);
        return (engine, new PointerGesture(engine));
    }

    private void ResetBody() => ResetBody(null);

    private void ResetBody(double? zero)
    {
        FinishRecording();
        StopGesture(CancelReason.LostCapture);
        physics.Dispose();
        (physics, gesture) = CreateBody(zero);
        ResetAnimation();
        stepCount = 0;
        lastEvent = "—";
        Present();
    }

    private void ResetAnimation()
    {
        animation = new PhysicsAnimation(pack, player);
        if (pack.IdleId is { } idle)
        {
            player.Seek(idle, 0);
            animationClock.Schedule();
        }
    }

    private void ResetParameters()
    {
        ApplySettings(PhysicsSettings.Interactive);
        syncing = true;
        foreach (var sync in syncSliders)
            sync(settings);
        localDrop.IsChecked = false;
        transfer.IsChecked = true;
        syncing = false;
    }

    private void ApplySettings(PhysicsSettings next)
    {
        EndReplay();
        FinishRecording();
        physics.SetSettings(next);
        settings = next;
    }

    private void AddControls()
    {
        parameters.Children.Add(transfer);
        transfer.Click += (_, _) => ApplySettings(settings with { TransferToCollar = transfer.IsChecked == true });
        SliderFor("Масса", 0.4, 4, s => s.Mass, (s, v) => s with { Mass = v });
        SliderFor("Гравитация", 200, 2400, s => s.Gravity, (s, v) => s with { Gravity = v });
        SliderFor("Момент инерции", 450, 4500, s => s.Inertia, (s, v) => s with { Inertia = v });
        SliderFor("Частота пружины, Гц", 1.5, 12, s => s.DragFrequency, (s, v) => s with { DragFrequency = v });
        SliderFor("Затухание пружины", 0.2, 1.5, s => s.DragDamping, (s, v) => s with { DragDamping = v });
        SliderFor("Предел силы захвата", 2000, 65000, s => s.MaxDragForce, (s, v) => s with { MaxDragForce = v });
        SliderFor("Линейное демпфирование", 0, 3, s => s.LinearDamping, (s, v) => s with { LinearDamping = v });
        SliderFor("Угловое демпфирование", 0.15, 5, s => s.AngularDamping, (s, v) => s with { AngularDamping = v });
        SliderFor("Трение контакта", 0, 1, s => s.Friction, (s, v) => s with { Friction = v });
        SliderFor("Отскок", 0, 0.6, s => s.Restitution, (s, v) => s with { Restitution = v });
        SliderFor("Локальная глубина", 15, 50, s => s.LocalDrop, (s, v) => s with { LocalDrop = v });
        SliderFor("Предел линейной скорости", 500, 6000, s => s.LinearSpeedLimit, (s, v) => s with { LinearSpeedLimit = v });
        SliderFor("Предел угловой скорости", 8, 40, s => s.AngularSpeedLimit, (s, v) => s with { AngularSpeedLimit = v });
        SliderFor("Частота физики, Гц", 30, 120, s => 1 / s.TimeStep, (s, v) => s with { TimeStep = 1 / v });
        SliderFor("Порог перетаскивания", 2, 16, s => s.DragThreshold, (s, v) => s with { DragThreshold = v });
        SliderFor("Накопление головокружения", 0.05, 0.6, s => s.DizzinessGain, (s, v) => s with { DizzinessGain = v });
        SliderFor("Восстановление", 0.025, 0.5, s => s.DizzinessRecovery, (s, v) => s with { DizzinessRecovery = v });
        SliderFor("Порог головокружения", 0.27, 0.54, s => s.LightDizzyAt, (s, v) => s with { LightDizzyAt = v });
        SliderFor("Порог сильной реакции", 0.64, 0.95, s => s.RestAt, (s, v) => s with { RestAt = v });
    }

    private void SliderFor(string label, double min, double max, Func<PhysicsSettings, double> read,
        Func<PhysicsSettings, double, PhysicsSettings> update)
    {
        var value = new TextBlock { Text = $"{label} · {read(settings):0.##}", Margin = new Thickness(0, 5, 0, 0) };
        var slider = new Slider { Minimum = min, Maximum = max, Value = read(settings), SmallChange = (max - min) / 100 };
        AutomationProperties.SetName(slider, label);
        slider.ValueChanged += (_, args) =>
        {
            value.Text = $"{label} · {args.NewValue:0.##}";
            if (!syncing)
                ApplySettings(update(settings, args.NewValue));
        };
        syncSliders.Add(next => slider.Value = read(next));
        parameters.Children.Add(value);
        parameters.Children.Add(slider);
    }

    private void ShowResourceError(string error) => note.Text = $"Техническая фигура · {error}";

    public void Dispose()
    {
        if (closed)
            return;
        closed = true;
        replayTimer.Stop();
        UpdateClock();
        animationClock.Dispose();
        presentation.Dispose();
        physics.Dispose();
    }

    private static Button ButtonFor(string caption, Action action)
    {
        var button = new Button { Content = caption, Padding = new Thickness(9, 3, 9, 3) };
        button.Click += (_, _) => action();
        return button;
    }

    private static Dip ToDip(Point point) => new(point.X, point.Y);
}

internal sealed class PhysicsCanvas(BodyGeometry geometry) : FrameworkElement
{
    private static readonly Brush Background = new SolidColorBrush(Color.FromRgb(35, 38, 45));
    private static readonly Pen Support = new(Brushes.MediumTurquoise, 2);
    private static readonly Pen Speed = new(Brushes.LightSkyBlue, 2);
    private static readonly Pen Acceleration = new(Brushes.Salmon, 2);
    private static readonly Pen Force = new(Brushes.Gold, 2);
    private static readonly Pen Local = new(Brushes.Violet, 2) { DashStyle = DashStyles.Dash };
    private static readonly Brush Proxy = new SolidColorBrush(Color.FromRgb(146, 111, 130));
    private static readonly Brush ColliderTint = new SolidColorBrush(Color.FromArgb(60, 120, 255, 206));
    private readonly Pen collider = new(ColliderTint, geometry.Radius * 2)
    {
        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
    };
    private WorldSnapshot? world;
    private Surface? temporary;
    private PhysicsPose pose;
    private PhysicsState state;
    private bool debug;
    private BitmapSource? pixels;
    private AnimationFrame? frame;
    private double scale;
    private Dip? hitPoint;
    private Dip? target;
    private Contact? recentHit;
    private bool fitArena;
    private readonly FabricGrip fabric = new();
    private FabricFold? fold;

    internal void PressFabric(Dip point) => fabric.Press(LocalPoint(point), pixels,
        frame is { } art ? TransformFor(art) : null);

    internal MotionProbe? Probe { get; set; }
    internal AnimationFrame? CurrentFrame => frame;
    internal Dip? DisplayedPointer => pose.Grab;
    internal Dip ToLocal(Dip point) => (point - pose.Center).Rotate(-pose.Angle);

    internal Dip? VisibleCollar => ArtAnchor("CollarAnchor");
    internal Dip? ArtGrab => ArtAnchor("GrabAnchor");
    internal Dip? TetherEnd => pose.Grab.HasValue && fold is { } cloth ? ToDip(cloth.Tip) : null;

    private Dip? ArtAnchor(string key) => frame is { } art && pixels is not null && art.Anchors.TryGetValue(key, out var anchor)
        ? ToDip(TransformFor(art).Map(anchor)) : null;

    internal bool? VisiblePixel(Dip point)
    {
        if (frame is not { } art || pixels is null)
            return null;
        var local = TransformFor(art).Unmap(PointAt(point));
        if (local.X < 0 || local.Y < 0 || local.X >= pixels.PixelWidth || local.Y >= pixels.PixelHeight)
            return false;
        var buffer = new byte[4];
        pixels.CopyPixels(new Int32Rect((int)local.X, (int)local.Y, 1, 1), buffer, buffer.Length, 0);
        return buffer[3] != 0;
    }

    private PoseTransform TransformFor(AnimationFrame art) => new(art, PointAt(pose.Center), scale,
        Support: "CenterOfMass", Angle: pose.Angle, LegShear: pose.LegShear);

    internal void SetDiagnostics(bool enabled) { debug = enabled; InvalidateVisual(); }
    internal void SetHit(Dip? hit) { hitPoint = hit; InvalidateVisual(); }
    internal void SetFit(bool value) { fitArena = value; InvalidateVisual(); }
    internal void SetConstraints(Dip? joint, Contact? hit) => (target, recentHit) = (joint, hit);

    internal void SetArt(AnimationFrame idle, double pixelsToDip, BitmapSource bitmap)
    {
        (frame, scale, pixels) = (idle, pixelsToDip, bitmap);
    }

    internal void SetPose(PhysicsPose pose, PhysicsState state, WorldSnapshot world, Surface? temporary, bool debug, double time)
    {
        fold = fabric.Sample(pose, time, PointAt(pose.Center), 1);
        (this.pose, this.state, this.world, this.temporary, this.debug) = (pose, state, world, temporary, debug);
        InvalidateVisual();
    }

    internal Dip LocalPoint(Dip point) => (point - pose.Center).Rotate(-pose.Angle);

    internal bool CanGrab(Dip point)
    {
        if (frame is { } art && pixels != null)
        {
            var local = TransformFor(art).Unmap(PointAt(point));
            var x = (int)Math.Floor(local.X);
            var y = (int)Math.Floor(local.Y);
            if (x < 0 || y < 0 || x >= pixels.PixelWidth || y >= pixels.PixelHeight)
                return false;
            var pixel = new byte[4];
            pixels.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            return pixel[3] != 0;
        }
        var offset = (point - pose.Center).Rotate(-pose.Angle);
        return (offset - geometry.Head).Length <= 15 ||
            Math.Abs(offset.X) <= 14 && offset.Y is >= -42 and <= 64;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Background, null, new Rect(RenderSize));
        if (world is null)
            return;
        if (fitArena)
        {
            var bounds = world.Bounds;
            var factor = Math.Min(ActualWidth / bounds.Width, ActualHeight / bounds.Height);
            drawing.PushTransform(new MatrixTransform(factor, 0, 0, factor,
                (ActualWidth - factor * bounds.Width) / 2 - factor * bounds.Left,
                (ActualHeight - factor * bounds.Height) / 2 - factor * bounds.Top));
        }
        DrawScene(drawing);
        Probe?.Submitted();
        if (fitArena)
            drawing.Pop();
    }

    private void DrawScene(DrawingContext drawing)
    {
        if (world is not { } scene)
            return;
        DrawSurface(drawing, scene.Floor, Support);
        foreach (var platform in scene.Platforms)
            DrawSurface(drawing, platform, Support);
        if (debug && temporary is { } local)
            DrawSurface(drawing, local, Local);

        if (fold is { } cloth)
        {
            if (frame is not null && pixels is not null)
                fabric.DrawBehind(drawing, cloth, TransformFor(frame), pixels);
            else
                cloth.Draw(drawing, new FabricPalette(cloth.Dye));
        }
        var center = PointAt(pose.Center);
        drawing.PushTransform(new RotateTransform(Math.IEEERemainder(pose.Angle, Math.Tau) * 180 / Math.PI,
            center.X, center.Y));
        if (frame is not null && pixels is not null)
            TransformFor(frame).DrawBody(drawing, pixels);
        else
        {
            drawing.DrawRoundedRectangle(Proxy, null, new Rect(center.X - 14, center.Y - 42, 28, 79), 13, 13);
            drawing.DrawEllipse(Brushes.Thistle, null, PointAt(pose.Center + geometry.Head), 15, 15);
            drawing.DrawRoundedRectangle(Proxy, null, new Rect(center.X - 12, center.Y + 25, 24, 39), 8, 8);
        }
        if (debug)
        {
            drawing.DrawLine(collider, PointAt(pose.Center + geometry.Head), PointAt(pose.Center + geometry.CapsuleHeel));
            Dot(drawing, pose.Center + geometry.LeftSole, ColliderTint, geometry.FootRadius);
            Dot(drawing, pose.Center + geometry.RightSole, ColliderTint, geometry.FootRadius);
        }
        drawing.Pop();


        if (!debug)
            return;
        if (pose.Grab is { } cursor)
        {
            drawing.DrawEllipse(null, Support, PointAt(cursor), 7, 7);
            if (TetherEnd is { } tip) Dot(drawing, tip, Brushes.Cyan, 3);
            drawing.DrawLine(Local, PointAt(pose.Collar), PointAt(cursor));
        }
        else
            drawing.DrawEllipse(null, Support, PointAt(pose.Collar), 6, 6);

        Dot(drawing, pose.Collar, Brushes.Gold, 3);
        Dot(drawing, pose.Center, Brushes.White, 4);
        Dot(drawing, pose.ContactPoint, Brushes.MediumTurquoise, 3);
        if ((recentHit ?? state.Contact) is { } contact)
        {
            drawing.DrawEllipse(null, Support, PointAt(contact.Point), 7, 7);
            Arrow(drawing, contact.Point, contact.Normal * 32, Support);
        }
        if (target is { } joint)
            Dot(drawing, joint, Brushes.LawnGreen, 3);
        if (VisibleCollar is { } visible)
            Dot(drawing, visible, Brushes.OrangeRed, 2);
        if (hitPoint is { } hit)
            drawing.DrawEllipse(null, Local, PointAt(hit), 5, 5);
        Arrow(drawing, pose.Center, state.Velocity * 0.085, Speed);
        Arrow(drawing, pose.Center, state.Acceleration * 0.018, Acceleration);
        Arrow(drawing, pose.Collar, state.ClothForce * 0.010, Force);
    }

    private static void DrawSurface(DrawingContext drawing, Surface surface, Pen pen) =>
        drawing.DrawLine(pen, new Point(surface.Left, surface.Y - 1), new Point(surface.Right, surface.Y - 1));

    private static void Dot(DrawingContext drawing, Dip position, Brush color, double radius) =>
        drawing.DrawEllipse(color, null, PointAt(position), radius, radius);

    private static void Arrow(DrawingContext drawing, Dip from, Dip vector, Pen pen)
    {
        var length = vector.Length;
        if (length < 2)
            return;
        var direction = vector / length;
        var tip = from + direction * Math.Min(length, 105);
        var tail = tip - direction * Math.Min(length / 2, 8);
        drawing.DrawLine(pen, PointAt(from), PointAt(tip));
        drawing.DrawLine(pen, PointAt(tail + direction.Perpendicular() * 4), PointAt(tip));
        drawing.DrawLine(pen, PointAt(tail - direction.Perpendicular() * 4), PointAt(tip));
    }

    private static Point PointAt(Dip position) => new(position.X, position.Y);
    private static Dip ToDip(Point point) => new(point.X, point.Y);
}
