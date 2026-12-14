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
    private readonly DispatcherTimer physicsTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(8) };
    private readonly Stopwatch time = Stopwatch.StartNew();
    private readonly PhysicsAnimation animation;

    private LayerBitmap? bitmap;
    private Rect workArea;
    private uint desiredDpi;
    private Point origin;
    private double screenScale;
    private string? monitor;
    private WorldSnapshot? world;
    private PhysicsEngine? physics;
    private PointerGesture? gesture;
    private nint foregroundAtPress;
    private bool ownedCapture;
    private bool suppressButtonUp;
    private PoseTransform? drawnPose;
    private BitmapSource? drawnPixels;
    private bool visible;
    private bool? topmost;

    internal nint Handle { get; private set; }

    internal CharacterLayer(CharacterPack pack, FrameCache cache, Action dpiChanged, Action<string> resourceError)
    {
        this.pack = pack;
        this.resourceError = resourceError;
        this.dpiChanged = dpiChanged;
        player = new AnimationPlayer(pack.RuntimeClips);
        animation = new PhysicsAnimation(pack, player);
        clock = new AnimationClock(player, () => Draw());
        physicsTimer.Tick += (_, _) => TickPhysics();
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

    internal void Show(Rect workArea, uint dpi, bool alwaysOnTop, string? display = null)
    {
        this.workArea = workArea;
        desiredDpi = dpi;
        if (physics is null || display != monitor)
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
        physicsTimer.Start();
    }

    internal void Hide()
    {
        CancelGesture(CancelReason.Suspended);
        physicsTimer.Stop();
        clock.Stop(preserveElapsed: true);
        presentation.Dispose();
        bitmap?.Dispose();
        bitmap = null;
        drawnPose = null;
        drawnPixels = null;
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
            Support: "CenterOfMass", Angle: Math.IEEERemainder(physical.Angle, Math.Tau));
        if (drawnPose == pose)
            return true;

        try
        {
            presentation.Present(frame.Image, pixels =>
            {
                DrawPose(pose, pixels);
                drawnPixels = pixels;
            });
            presentation.Prefetch(player.NextImage);
        }
        catch (Exception exception) when (CharacterPack.IsResourceError(exception))
        {
            resourceError($"{player.Clip!.Id}/{player.Index + 1}: {exception.Message}");
            return false;
        }
        drawnPose = pose;
        return true;
    }

    private void DrawPose(PoseTransform pose, BitmapSource pixels)
    {
        var bounds = pose.Bounds;
        var x = (int)Math.Floor(bounds.Left);
        var y = (int)Math.Floor(bounds.Top);
        var width = (int)Math.Ceiling(bounds.Right) - x;
        var height = (int)Math.Ceiling(bounds.Bottom) - y;
        // Bound the Windows staging buffer independently of the decoded resource cache.
        if ((long)width * height > 8 * 1024 * 1024)
            throw new System.IO.InvalidDataException("Слишком большой кадр для текущего масштаба экрана.");
        if (pose.Angle == 0 && bounds.X == x && bounds.Y == y &&
            bounds.Width == pixels.PixelWidth && bounds.Height == pixels.PixelHeight)
        {
            PublishPixels(pixels, new Point(x, y));
            return;
        }
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var source = pose.UnrotatedBounds;
            if (pose.Angle != 0)
                context.PushTransform(new RotateTransform(pose.Angle * 180 / Math.PI, pose.Target.X - x, pose.Target.Y - y));
            context.DrawImage(pixels, new System.Windows.Rect(source.X - x, source.Y - y, source.Width, source.Height));
            if (pose.Angle != 0)
                context.Pop();
        }
        var raster = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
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
            case WmLButtonDown when visible:
                suppressButtonUp = false;
                PressMouse();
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
            case WmCaptureChanged when ownedCapture:
                CancelGesture(CancelReason.LostCapture);
                return 0;
            case WmCancelMode:
                CancelGesture(CancelReason.FocusLost);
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
        var arena = world!.Bounds;
        var x = footScreenX is { } fx ? (fx - origin.X) / screenScale :
            arena.Right - 16 - (frame.Image.Region.Width - frame.Anchor("CenterOfMass").X) / pack.PixelsPerDip;
        physics = new PhysicsEngine(new Dip(x, arena.Bottom - geometry.Foot.Y), world, geometry: geometry,
            responsivePresentation: true);
        physics.ResetClock(time.Elapsed.TotalSeconds);
        gesture = new PointerGesture(physics, deduplicate: true);
    }

    private void UpdateArena()
    {
        var left = (workArea.Left - origin.X) / screenScale;
        var top = (workArea.Top - origin.Y) / screenScale;
        var right = (workArea.Right - origin.X) / screenScale;
        var bottom = (workArea.Bottom - origin.Y) / screenScale - 16;
        world = new WorldSnapshot(new Arena(left, top, Math.Max(left + 1, right), Math.Max(top + 1, bottom)));
    }

    private void ResetDpiWhenSettled()
    {
        if (desiredDpi / 96.0 != screenScale && physics?.Current.Phase == BodyPhase.Supported && gesture?.IsPressed != true)
            ResetSpace(ToScreen(physics.Current.Center).X);
    }

    private void TickPhysics()
    {
        if (physics is null || world is null || !visible)
            return;
        if (gesture?.IsPressed == true)
        {
            // A non-activating layer may only receive captured messages over its visible area.
            // Poll an already armed gesture to observe release and absolute coordinates outside that area.
            if (foregroundAtPress != GetForegroundWindow())
                CancelGesture(CancelReason.FocusLost);
            else if ((GetAsyncKeyState(GetSystemMetrics(SmSwapButton) == 0 ? VkLeftButton : VkRightButton) & 0x8000) == 0)
            {
                FinishGesture();
                suppressButtonUp = true;
            }
            else
                ReadPointer();
        }

        var t = time.Elapsed.TotalSeconds;
        var steps = physics.AdvanceTo(t, world);
        clock.Sync();
        var oldClip = player.Clip;
        animation.Update(physics);
        if (player.Clip != oldClip)
            clock.Schedule();
        if (gesture?.IsDragging == true && physics.Current.Phase != BodyPhase.Held)
            CancelGesture(CancelReason.Unreachable);
        ResetDpiWhenSettled();
        if (steps > 0)
            clock.Invalidate();
        if (physics.Current is { Phase: BodyPhase.Supported, Sleeping: true, Dizziness: 0 } && gesture?.IsPressed != true)
            physicsTimer.Stop();
    }

    private void PressMouse()
    {
        if (physics is null || gesture is null || gesture.IsPressed || drawnPose is not { } pose ||
            drawnPixels is not { } pixels || !GetCursorPos(out var input) ||
            !PhysicsAnimation.HitsSilhouette(pose, new System.Windows.Point(input.X, input.Y), pixels, screenScale))
        {
            suppressButtonUp = gesture?.IsPressed != true;
            return;
        }
        if (!physicsTimer.IsEnabled)
            physics.ResetClock(time.Elapsed.TotalSeconds);
        foregroundAtPress = GetForegroundWindow();
        SetCapture(Handle);
        ownedCapture = GetCapture() == Handle;
        if (!ownedCapture || !gesture.Press(ToWorld(input)))
        {
            suppressButtonUp = true;
            EndCapture();
            return;
        }
        physicsTimer.Start();
    }

    private void ReadPointer()
    {
        if (physics is null || world is null || gesture?.IsPressed != true)
            return;
        if (!GetCursorPos(out var input))
        {
            CancelGesture(CancelReason.LostCapture);
            return;
        }
        var t = time.Elapsed.TotalSeconds;
        if (!gesture.IsDragging)
            physics.AdvanceTo(t, world);
        if (gesture.Move(t, ToWorld(input)) == GestureResult.Cancelled)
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
        if (gesture?.IsPressed == true)
            suppressButtonUp = true;
        gesture?.Cancel(reason);
        EndCapture();
    }

    private void EndCapture()
    {
        ownedCapture = false;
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
        physicsTimer.Stop();
        physics?.Dispose();
        clock.Dispose();
        presentation.Dispose();
        DestroyWindow(Handle);
        Handle = 0;
        bitmap?.Dispose();
        UnregisterClass(WindowClassName, instance);
        GC.KeepAlive(procedure);
    }
}
