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

internal sealed class PhysicsPreview : UserControl, IDisposable
{
    private readonly PhysicsCanvas canvas;
    private readonly FramePresentation presentation;
    private readonly CharacterPack pack;
    private readonly AnimationPlayer player;
    private readonly AnimationClock animationClock;
    private PhysicsAnimation animation;
    private readonly double scale;
    private readonly DispatcherTimer timer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(8) };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly TextBlock metrics = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new("Consolas") };
    private readonly TextBlock note = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel parameters = new();
    private readonly CheckBox platforms = new() { Content = "Тестовые опоры" };
    private readonly CheckBox localDrop = new() { Content = "Локальная опора при отпускании" };
    private readonly CheckBox overlay = new() { Content = "Диагностика", IsChecked = true };
    private readonly List<Action<PhysicsSettings>> syncSliders = [];
    private readonly BodyGeometry geometry;
    private PhysicsSettings settings = new();
    private WorldSnapshot world = new(new Arena(0, 0, 560, 480));
    private PhysicsEngine physics;
    private PointerGesture gesture;
    private double now => clock.Elapsed.TotalSeconds;
    private double nextFrame;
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
        geometry = frame is null ? new() : PhysicsAnimation.GeometryFor(frame, scale);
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
            Text = "Зажмите воротник или бирюзовую метку над головой. Приподнимите тело, затем ведите курсор по кругу.",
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
                     ButtonFor("Вернуть персонажа", ResetBody), ButtonFor("Сбросить параметры", ResetParameters) })
        {
            control.Margin = new Thickness(0, 7, 12, 0);
            control.VerticalAlignment = VerticalAlignment.Center;
            toolbar.Children.Add(control);
        }
        header.Children.Add(toolbar);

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
        canvas.LostMouseCapture += (_, _) => StopGesture(CancelReason.LostCapture);
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && gesture.IsPressed)
            {
                StopGesture(CancelReason.LostCapture);
                args.Handled = true;
            }
        };
        overlay.Click += (_, _) =>
        {
            sidebar.Visibility = overlay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            content.ColumnDefinitions[1].Width = new GridLength(overlay.IsChecked == true ? 290 : 0);
            Present();
        };
        platforms.Click += (_, _) => ResizeWorld();
        localDrop.Click += (_, _) => ApplySettings(settings with
        {
            DropMode = localDrop.IsChecked == true ? DropMode.Local : DropMode.World
        });
        timer.Tick += (_, _) => UpdatePhysics();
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
        var active = IsLoaded && IsVisible && !closed && !suspended;
        if (running == active)
            return;
        running = active;
        if (active)
        {
            physics.ResetClock(now);
            nextFrame = now;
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
            animationClock.Stop(preserveElapsed: true);
            timer.Stop();
            CompositionTarget.Rendering -= Render;
        }
    }

    private void UpdatePhysics()
    {
        physics.AdvanceTo(now, world);
        animationClock.Sync();
        var oldClip = player.Clip;
        if (animation.Update(physics) is { } change)
            lastEvent = change.Reason == CancelReason.None ? change.Kind.ToString() : $"{change.Kind} ({change.Reason})";
        if (player.Clip != oldClip)
            animationClock.Schedule();
        if (gesture.IsDragging && physics.Current.Phase != BodyPhase.Held)
            StopGesture(CancelReason.Unreachable);
    }

    private void Render(object? sender, EventArgs args)
    {
        if (args is not RenderingEventArgs render || compositionTime == render.RenderingTime)
            return;
        compositionTime = render.RenderingTime;
        var time = now;
        // Keep the 60 Hz publication schedule across early/late composition ticks without replaying missed frames.
        const double framePeriod = 1.0 / 60;
        if (time + 0.0005 < nextFrame)
            return;
        nextFrame += Math.Max(1, Math.Floor((time - nextFrame) / framePeriod) + 1) * framePeriod;
        frameCount++;
        Present();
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

    private void Present()
    {
        if (player.Frame is { } frame && canvas.CurrentFrame != frame)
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
        canvas.SetPose(physics.SamplePose(now), physics.Current, world, physics.LocalSurface, overlay.IsChecked == true);
    }

    private void ShowMetrics()
    {
        var s = physics.Current;
        metrics.Text = $"{s.Phase} / {s.Stage}\n" +
            $"Событие: {lastEvent}\n" +
            $"Рендер {renderRate,3:0} FPS   Физика {simulationRate,3:0} Гц\n" +
            $"Угол {s.Angle * 180 / Math.PI:0.0}°   ω {s.AngularVelocity:0.0} рад/с\n" +
            $"Обороты ↻ {s.ClockwiseTurns} · ↺ {s.CounterclockwiseTurns}\n" +
            $"Головокружение {s.Dizziness:P0} · {s.Reaction}\n" +
            $"Связь {s.ClothLength:0.0} DIP · {s.Stretch:P0}\n" +
            $"Натяжение {s.ClothForce.Length:0} ед. массы·DIP/с²\n" +
            $"Скорость ({s.Velocity.X:0}, {s.Velocity.Y:0}) DIP/с\n" +
            $"Сон тела {(s.Sleeping ? "да" : "нет")}\n" +
            $"Опора {s.SupportId ?? "—"}  Удар {s.Contact?.ImpactSpeed ?? 0:0} DIP/с";
    }

    private void Press(object sender, MouseButtonEventArgs args)
    {
        var at = ToDip(args.GetPosition(canvas));
        if (!running || !canvas.CanGrab(at) || !canvas.CaptureMouse())
            return;
        if (!gesture.Press(at))
        {
            canvas.ReleaseMouseCapture();
            return;
        }
        args.Handled = true;
    }

    private void Move(object sender, MouseEventArgs args)
    {
        if (!gesture.IsPressed)
            return;
        var point = ToDip(args.GetPosition(canvas));
        var time = now;
        if (!gesture.IsDragging)
            physics.AdvanceTo(time, world);
        var result = gesture.Move(time, point);
        if (result == GestureResult.Cancelled)
            EndCapture();
    }

    private void Release(object sender, MouseButtonEventArgs args)
    {
        if (!gesture.IsPressed)
            return;
        var time = now;
        if (gesture.IsDragging)
            gesture.Move(time, ToDip(args.GetPosition(canvas)));
        physics.AdvanceTo(time, world);
        if (gesture.Release() == GestureResult.Click)
        {
            lastEvent = "Click";
            player.Request("blink", "Клик в предпросмотре");
            animationClock.Schedule();
        }
        EndCapture();
        args.Handled = true;
    }

    internal void StopGesture(CancelReason reason)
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
        var width = Math.Max(1, canvas.ActualWidth);
        var height = Math.Max(1, canvas.ActualHeight);
        Surface[] surfaces = platforms.IsChecked == true
            ? [new("левая", width * 0.07, width * 0.39, height * 0.66),
               new("правая", width * 0.64, width * 0.93, height * 0.51)]
            : [];
        world = new(new Arena(0, 0, width, height), surfaces);
    }

    private (PhysicsEngine, PointerGesture) CreateBody()
    {
        var w = world.Bounds;
        var start = new Dip(w.Width / 2, w.Bottom - geometry.Foot.Y);
        var engine = new PhysicsEngine(start, world, settings, geometry);
        engine.ResetClock(now);
        return (engine, new PointerGesture(engine));
    }

    private void ResetBody()
    {
        StopGesture(CancelReason.LostCapture);
        physics.Dispose();
        (physics, gesture) = CreateBody();
        animation = new PhysicsAnimation(pack, player);
        if (pack.IdleId is { } idle)
        {
            player.Seek(idle, 0);
            animationClock.Schedule();
        }
        stepCount = 0;
        lastEvent = "—";
        Present();
    }

    private void ResetParameters()
    {
        ApplySettings(new());
        syncing = true;
        foreach (var sync in syncSliders)
            sync(settings);
        localDrop.IsChecked = false;
        syncing = false;
    }

    private void ApplySettings(PhysicsSettings next)
    {
        physics.SetSettings(next);
        settings = next;
    }

    private void AddControls()
    {
        SliderFor("Масса", 0.4, 4, s => s.Mass, (s, v) => s with { Mass = v });
        SliderFor("Гравитация", 200, 2400, s => s.Gravity, (s, v) => s with { Gravity = v });
        SliderFor("Момент инерции", 450, 4500, s => s.Inertia, (s, v) => s with { Inertia = v });
        SliderFor("Частота пружины, Гц", 1.5, 8, s => s.DragFrequency, (s, v) => s with { DragFrequency = v });
        SliderFor("Затухание пружины", 0.2, 1.5, s => s.DragDamping, (s, v) => s with { DragDamping = v });
        SliderFor("Предел силы захвата", 2000, 45000, s => s.MaxDragForce, (s, v) => s with { MaxDragForce = v });
        SliderFor("Линейное демпфирование", 0, 3, s => s.LinearDamping, (s, v) => s with { LinearDamping = v });
        SliderFor("Угловое демпфирование", 0.15, 5, s => s.AngularDamping, (s, v) => s with { AngularDamping = v });
        SliderFor("Трение контакта", 0, 1, s => s.Friction, (s, v) => s with { Friction = v });
        SliderFor("Отскок", 0, 0.6, s => s.Restitution, (s, v) => s with { Restitution = v });
        SliderFor("Локальная глубина", 15, 50, s => s.LocalDrop, (s, v) => s with { LocalDrop = v });
        SliderFor("Предел линейной скорости", 500, 3000, s => s.LinearSpeedLimit, (s, v) => s with { LinearSpeedLimit = v });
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
    private static readonly Pen Tether = new(Brushes.Gold, 2);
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

    internal AnimationFrame? CurrentFrame => frame;

    internal void SetArt(AnimationFrame idle, double pixelsToDip, BitmapSource bitmap)
    {
        (frame, scale, pixels) = (idle, pixelsToDip, bitmap);
    }

    internal void SetPose(PhysicsPose pose, PhysicsState state, WorldSnapshot world, Surface? temporary, bool debug)
    {
        (this.pose, this.state, this.world, this.temporary, this.debug) = (pose, state, world, temporary, debug);
        InvalidateVisual();
    }

    internal bool CanGrab(Dip point)
    {
        var mark = GripMark();
        return (point - mark).Length <= 19 || (frame is { } art
            ? PhysicsAnimation.IsCollar(new PoseTransform(art, PointAt(pose.Center), scale, Support: "CenterOfMass",
                Angle: pose.Angle), PointAt(point), geometry, 1)
            : (point - pose.Collar).Length <= 19);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Background, null, new Rect(RenderSize));
        if (world is null)
            return;
        DrawSurface(drawing, world.Floor, Support);
        foreach (var platform in world.Platforms)
            DrawSurface(drawing, platform, Support);
        if (debug && temporary is { } local)
            DrawSurface(drawing, local, Local);

        var center = PointAt(pose.Center);
        drawing.PushTransform(new RotateTransform(Math.IEEERemainder(pose.Angle, Math.Tau) * 180 / Math.PI,
            center.X, center.Y));
        if (frame is not null && pixels is not null)
            drawing.DrawImage(pixels, new PoseTransform(frame, center, scale, Support: "CenterOfMass").Bounds);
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

        if (pose.Grab is { } grab)
        {
            drawing.DrawLine(Tether, PointAt(pose.Collar), PointAt(grab));
            Dot(drawing, grab, Brushes.Gold, 4);
        }
        else
            drawing.DrawEllipse(null, Support, PointAt(GripMark()), 6, 6);
        if (!debug)
            return;

        Dot(drawing, pose.Collar, Brushes.Gold, 3);
        Dot(drawing, pose.Center, Brushes.White, 4);
        Dot(drawing, pose.ContactPoint, Brushes.MediumTurquoise, 3);
        if (state.Contact is { } contact)
            drawing.DrawEllipse(null, Support, PointAt(contact.Point), 7, 7);
        Arrow(drawing, pose.Center, state.Velocity * 0.085, Speed);
        Arrow(drawing, pose.Center, state.Acceleration * 0.018, Acceleration);
        Arrow(drawing, pose.Collar, state.ClothForce * 0.010, Force);
    }

    private Dip GripMark() => pose.Center + (geometry.Head - new Dip(0, geometry.Radius + 10)).Rotate(pose.Angle);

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
}
