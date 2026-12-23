using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MiniNastya.Core.Physics;
using static MiniNastya.App.NativeMethods;

namespace MiniNastya.App;

internal sealed class CharacterLayer : IDisposable
{
    private const string WindowClassName = "MiniNastya.CharacterLayer";
    private readonly Action dpiChanged;
    private readonly WindowProcedure procedure;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly nint instance = GetModuleHandle(null);
    private readonly CharacterPack pack;
    private readonly AnimationPlayer player;
    private readonly AnimationClock clock;
    private readonly FramePresentation presentation;
    private readonly Action<string> resourceError;
    private readonly DisplayPulse displayPulse;
    private readonly Stopwatch time = Stopwatch.StartNew();
    private readonly PhysicsAnimation animation;

    private LayerBitmap? bitmap;
    private RenderTargetBitmap? raster;
    private readonly DrawingVisual drawing = new();
    private Rect workArea;
    private DesktopMonitors.Monitor[] monitors = [];
    private Func<DesktopMonitors.Monitor, uint>? settledDpi;
    private uint desiredDpi;
    private Point origin;
    private double screenScale;
    private string? monitor;
    private WorldSnapshot? world;
    private PhysicsEngine? physics;
    private PointerGesture? gesture;
    private bool suppressButtonUp;
    private PoseTransform? drawnPose;
    private readonly FabricGrip fabric = new();
    private FabricFold? drawnFold;
    private bool visible;
    private bool? topmost;

    private MotionProbe? probe;

    internal void Measure(MotionProbe measurement)
    {
        probe = measurement;
        displayPulse.Start();
    }

    internal nint Handle { get; private set; }

    internal CharacterLayer(CharacterPack pack, FrameCache cache, Action dpiChanged, Action<string> resourceError)
    {
        this.pack = pack;
        this.resourceError = resourceError;
        this.dpiChanged = dpiChanged;
        player = new AnimationPlayer(pack.RuntimeClips);
        animation = new PhysicsAnimation(pack, player);
        clock = new AnimationClock(player, () => Draw());
        displayPulse = new DisplayPulse(() => Handle, PresentFrame);
        clock.RequestFrame = displayPulse.Request;
        presentation = new FramePresentation(cache, resourceError);
        if (pack.IdleId is { } idle)
            player.Request(idle, "Старт приложения");
        procedure = ProcessMessage;
        var windowClass = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(),
            Procedure = procedure,
            Instance = instance,
            Cursor = LoadCursor(0, 32512), // IDC_ARROW
            ClassName = WindowClassName
        };
        if (RegisterClassEx(ref windowClass) == 0)
            throw Failure(nameof(RegisterClassEx));

        Handle = CreateWindowEx(WsExLayered | WsExNoActivate | WsExToolWindow, WindowClassName,
            "Mini Nastya Character", WsPopup, 0, 0, 1, 1, 0, 0, instance, 0);
        if (Handle == 0)
        {
            var failure = Failure(nameof(CreateWindowEx));
            UnregisterClass(WindowClassName, instance);
            throw failure;
        }
    }

    internal void Show(Rect workArea, uint dpi, bool alwaysOnTop, string? display = null,
        DesktopMonitors.Monitor[]? layout = null, Func<DesktopMonitors.Monitor, uint>? onSettled = null)
    {
        monitors = layout ?? [];
        settledDpi = onSettled;
        this.workArea = workArea;
        desiredDpi = dpi;
        if (physics is null || (display != monitor && gesture?.IsPressed != true && physics.Current.Phase == BodyPhase.Supported))
        {
            monitor = display;
            ResetSpace();
        }
        else
        {
            UpdateArena();
            ResetDpiWhenSettled();
        }
        if (!visible)
            physics?.ResetClock(time.Elapsed.TotalSeconds);
        if (!Draw())
            return;
        if (topmost != alwaysOnTop)
        {
            if (!SetWindowPos(Handle, alwaysOnTop ? -1 : -2, 0, 0, 0, 0, SwpNoActivateOrMove))
                throw Failure(nameof(SetWindowPos));
            topmost = alwaysOnTop;
        }

        if (!visible)
        {
            ShowWindow(Handle, SwShowNoActivate);
            visible = true;
        }
        clock.Start();
        displayPulse.Start();
    }

    internal void Hide()
    {
        CancelGesture(CancelReason.Suspended);
        displayPulse.Stop();
        clock.Stop(preserveElapsed: true);
        presentation.Dispose();
        bitmap?.Dispose();
        bitmap = null;
        raster = null;
        drawnPose = null;
        if (!visible)
            return;
        ShowWindow(Handle, SwHide);
        visible = false;
    }

    private bool Draw()
    {
        if (player.Frame is not { } frame || physics is null)
            return false;
        var physical = physics.SamplePose(time.Elapsed.TotalSeconds);
        var pose = new PoseTransform(frame, ToScreen(physical.Center), screenScale / pack.PixelsPerDip,
            Support: "CenterOfMass", Angle: Math.IEEERemainder(physical.Angle, Math.Tau), LegShear: physical.LegShear);
        var fold = fabric.Sample(physical, time.Elapsed.TotalSeconds, pose.Target, screenScale);
        if (drawnPose == pose && drawnFold == fold)
            return true;

        try
        {
            presentation.Present(frame.Image, pixels => DrawPose(pose, pixels, fold));
            presentation.Prefetch(player.NextImage);
        }
        catch (Exception exception) when (CharacterPack.IsResourceError(exception))
        {
            resourceError($"{player.Clip!.Id}/{player.Index + 1}: {exception.Message}");
            return false;
        }
        drawnPose = pose;
        drawnFold = fold;
        return true;
    }

    private void DrawPose(PoseTransform pose, BitmapSource pixels, FabricFold? fold)
    {
        var bounds = pose.Bounds;
        if (fold is { } fabricFold)
        {
            // Clip exceptionally long cross-monitor drags to a bounded staging surface.
            var viewport = bounds;
            viewport.Inflate(768, 768);
            bounds.Union(System.Windows.Rect.Intersect(viewport, fabricFold.Bounds));
        }
        var x = (int)Math.Floor(bounds.Left);
        var y = (int)Math.Floor(bounds.Top);
        var width = (int)Math.Ceiling(bounds.Right) - x;
        var height = (int)Math.Ceiling(bounds.Bottom) - y;
        // Bound the Windows staging buffer independently of the decoded resource cache.
        if ((long)width * height > 8 * 1024 * 1024)
            throw new System.IO.InvalidDataException("Слишком большой кадр для текущего масштаба экрана.");
        if (fold == null && pose.Angle == 0 && pose.LegShear == 0 && bounds.X == x && bounds.Y == y &&
            bounds.Width == pixels.PixelWidth && bounds.Height == pixels.PixelHeight)
        {
            PublishPixels(pixels, new Point(x, y));
            return;
        }
        // Retain a single staging surface during rotation. Transparent padding stays outside
        // the hit mask. Shrink again when rendering a substantially smaller character.
        if (raster is null || raster.PixelWidth < width || raster.PixelHeight < height ||
            (long)raster.PixelWidth * raster.PixelHeight > 8L * width * height)
        {
            // Small increases in rotated bounds should not allocate a bitmap on every frame.
            var side = (Math.Max(width, height) + 15) & ~15;
            if (side <= 2 * Math.Min(width, height) && (long)side * side <= 8 * 1024 * 1024)
                width = height = side;
            raster = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        }
        else
            raster.Clear();
        using (var context = drawing.RenderOpen())
        {
            if (fold is { } cloth) fabric.DrawBehind(context, cloth, pose, pixels, x, y);
            if (pose.Angle != 0)
                context.PushTransform(new RotateTransform(pose.Angle * 180 / Math.PI, pose.Target.X - x, pose.Target.Y - y));
            pose.DrawBody(context, pixels, x, y);
            if (pose.Angle != 0)
                context.Pop();

        }
        raster.Render(drawing);
        PublishPixels(raster, new Point(x, y));
    }

    private void PublishPixels(BitmapSource pixels, Point origin)
    {
        var reused = bitmap?.Size.Width == pixels.PixelWidth && bitmap.Size.Height == pixels.PixelHeight;
        var next = reused ? bitmap! : new LayerBitmap(pixels);
        var blend = new BlendFunction { ConstantAlpha = 255, AlphaFormat = AcSrcAlpha };
        try
        {
            if (reused)
                next.CopyFrom(pixels);
            if (!UpdateLayeredWindow(Handle, 0, origin, next.Size, next.DeviceContext, new Point(0, 0),
                0, blend, UlwAlpha))
                throw Failure(nameof(UpdateLayeredWindow));
            probe?.Submitted();
        }
        catch
        {
            if (!reused)
                next.Dispose();
            throw;
        }
        if (!reused)
        {
            bitmap?.Dispose();
            bitmap = next;
        }
    }

    private nint ProcessMessage(nint hwnd, uint message, nint wParam, nint lParam)
    {
        switch (message)
        {
            case WmMouseActivate:
                return MaNoActivate;
            case WmDpiChanged:
                dpiChanged();
                return 0;
            case WmClose:
                // The tray owns application shutdown.
                return 0;
            case WmCancelMode:
            case WmCaptureChanged when gesture?.IsPressed == true && lParam != Handle:
                CancelGesture(CancelReason.LostCapture);
                return 0;
            case WmLButtonDown when visible:
                suppressButtonUp = false;
                var screen = GetMessagePos();
                PressMouse(new Point(unchecked((short)screen), unchecked((short)(screen >> 16))));
                return 0;
            case WmMouseMove when gesture?.IsPressed == true:
                ReadPointer();
                return 0;
            case WmLButtonUp when visible:
                if (suppressButtonUp)
                    suppressButtonUp = false;
                else if (gesture?.IsPressed == true)
                    FinishGesture();
                else
                    dispatcher.BeginInvoke(DispatcherPriority.Input, ReactToClick);
                return 0;
            case WmRButtonUp when visible:
                dispatcher.BeginInvoke(DispatcherPriority.Input, ReactToClick);
                return 0;
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void ResetSpace(double? footScreenX = null)
    {
        CancelGesture(CancelReason.TopologyChanged);
        physics?.Dispose();
        origin = new Point(workArea.Left, workArea.Top);
        screenScale = Math.Max(1u, desiredDpi) / 96.0;
        UpdateArena();
        var frame = pack.Clips[pack.IdleId!].Frames[0];
        var geometry = PhysicsAnimation.GeometryFor(frame, 1 / pack.PixelsPerDip);
        var arena = DisplayArea(workArea);
        var x = footScreenX is { } fx ? (fx - origin.X) / screenScale :
            arena.Right - 16 - (frame.Image.Region.Width - frame.Anchor("CenterOfMass").X) / pack.PixelsPerDip;
        physics = new PhysicsEngine(new Dip(x, arena.Bottom - geometry.Foot.Y), world!, PhysicsSettings.Interactive, geometry);
        physics.ResetClock(time.Elapsed.TotalSeconds);
        gesture = new PointerGesture(physics);
    }

    private Arena DisplayArea(Rect area)
    {
        var left = (area.Left - origin.X) / screenScale;
        var top = (area.Top - origin.Y) / screenScale;
        var right = (area.Right - origin.X) / screenScale;
        var hasNeighborBelow = monitors.Any(m => m.WorkArea.Top == area.Bottom &&
            m.WorkArea.Left < area.Right && m.WorkArea.Right > area.Left);
        var bottom = (area.Bottom - origin.Y) / screenScale - (hasNeighborBelow ? 0 : 16);
        return new(left, top, Math.Max(left + 1, right), Math.Max(top + 1, bottom));
    }

    private void UpdateArena()
    {
        world = monitors.Length > 1
            ? WorldSnapshot.Desktop(monitors.Select(m => DisplayArea(m.WorkArea)).ToArray())
            : new WorldSnapshot(DisplayArea(workArea));
    }

    private void ResetDpiWhenSettled()
    {
        if (physics?.Current.Phase != BodyPhase.Supported || gesture?.IsPressed == true) return;
        var at = ToScreen(physics.Current.Center);
        foreach (var display in monitors)
        {
            var r = display.WorkArea;
            if (display.Device == monitor || at.X < r.Left || at.X >= r.Right || at.Y < r.Top || at.Y >= r.Bottom)
                continue;
            monitor = display.Device;
            workArea = r;
            desiredDpi = settledDpi?.Invoke(display) ?? desiredDpi;
            break;
        }
        if (desiredDpi / 96.0 != screenScale) ResetSpace(at.X);
    }

    private void PresentFrame()
    {
        if (!visible) return;
        if (displayPulse.IsEnabled) TickPhysics();
        else clock.Sync();
        if (visible) Draw();
    }

    private void TickPhysics()
    {
        if (physics is null || world is null || !visible)
            return;
        if (gesture?.IsPressed == true)
        {
            // A non-activating layer may only receive captured messages over its visible area.
            // Poll an already armed gesture to observe release and absolute coordinates outside that area.
            if (!PrimaryButtonDown() && GetCursorPos(out _))
            {
                FinishGesture();
                suppressButtonUp = true;
            }
            else
                ReadPointer();
        }

        var t = time.Elapsed.TotalSeconds;
        probe?.Drive(physics, t, -180);
        physics.AdvanceTo(t, world);
        clock.Sync();
        var oldClip = player.Clip;
        animation.Update(physics);
        if (player.Clip != oldClip)
            clock.Schedule();
        if (gesture?.IsDragging == true && physics.Current.Phase != BodyPhase.Held)
            CancelGesture(CancelReason.Unreachable);
        ResetDpiWhenSettled();
        if (drawnFold is null && physics.Current is { Phase: BodyPhase.Supported, Sleeping: true, Dizziness: 0 } && gesture?.IsPressed != true)
            displayPulse.Stop();
    }

    private void PressMouse(Point input)
    {
        if (physics is null || world is null || gesture is null || drawnPose is not { } shown)
            return;
        var t = time.Elapsed.TotalSeconds;
        if (!displayPulse.IsEnabled) physics.ResetClock(t);
        else physics.AdvanceTo(t, world);
        var offset = new Dip(input.X - shown.Target.X, input.Y - shown.Target.Y) / screenScale;
        var local = offset.Rotate(-shown.Angle);
        if (!gesture.Press(ToWorld(input), local))
            return;
        fabric.Press(local, presentation.CurrentPixels, shown with { Scale = shown.Scale / screenScale });
        SetCapture(Handle);
        if (GetCapture() != Handle)
        {
            CancelGesture(CancelReason.LostCapture);
            return;
        }
        displayPulse.Start();
    }

    private void ReadPointer()
    {
        if (physics is null || world is null || gesture?.IsPressed != true)
            return;
        if (!GetCursorPos(out var input))
            return;
        var t = time.Elapsed.TotalSeconds;
        if (!gesture.IsDragging)
            physics.AdvanceTo(t, world);
        var position = ToWorld(input);
        if (gesture.IsDragging && physics.LatestPointer == position) return;
        if (gesture.Move(t, position) == GestureResult.Cancelled)
            EndCapture();
    }

    private void FinishGesture()
    {
        if (physics is null || world is null || gesture?.IsPressed != true)
            return;
        if (gesture.IsDragging)
            ReadPointer();
        physics.AdvanceTo(time.Elapsed.TotalSeconds, world);
        var result = gesture.Release();
        EndCapture();
        if (result == GestureResult.Click)
            ReactToClick();
    }

    private void CancelGesture(CancelReason reason)
    {
        if (gesture?.IsDragging == true)
            suppressButtonUp = true;
        gesture?.Cancel(reason);
        EndCapture();
    }

    private void EndCapture()
    {
        if (Handle != 0 && GetCapture() == Handle)
            ReleaseCapture();
    }

    private Dip ToWorld(Point point) => new((point.X - origin.X) / screenScale, (point.Y - origin.Y) / screenScale);
    private System.Windows.Point ToScreen(Dip point) => new(origin.X + point.X * screenScale, origin.Y + point.Y * screenScale);

    private void ReactToClick()
    {
        if (!visible || Handle == 0)
            return;

        clock.Sync();
        if (player.Request("blink", "Клик по персонажу"))
        {
            clock.Invalidate();
            clock.Schedule();
        }
    }

    public void Dispose()
    {
        if (Handle == 0)
            return;

        CancelGesture(CancelReason.Suspended);
        displayPulse.Stop();
        physics?.Dispose();
        clock.Dispose();
        displayPulse.Dispose();
        presentation.Dispose();
        DestroyWindow(Handle);
        Handle = 0;
        bitmap?.Dispose();
        UnregisterClass(WindowClassName, instance);
        GC.KeepAlive(procedure);
    }
}
