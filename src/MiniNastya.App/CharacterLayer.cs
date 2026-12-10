using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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

    private LayerBitmap? bitmap;
    private Rect workArea;
    private Rect drawnWorkArea;
    private uint dpi;
    private uint drawnDpi;
    private PoseTransform? drawnPose;
    private bool visible;
    private bool? topmost;

    internal nint Handle { get; private set; }

    internal CharacterLayer(CharacterPack pack, FrameCache cache, Action dpiChanged, Action<string> resourceError)
    {
        this.pack = pack;
        this.resourceError = resourceError;
        this.dpiChanged = dpiChanged;
        player = new AnimationPlayer(pack.RuntimeClips);
        clock = new AnimationClock(player, () => Draw());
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

    internal void Show(Rect workArea, uint dpi, bool alwaysOnTop)
    {
        this.workArea = workArea;
        this.dpi = dpi;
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
    }

    internal void Hide()
    {
        clock.Stop(preserveElapsed: true);
        presentation.Dispose();
        bitmap?.Dispose();
        bitmap = null;
        drawnPose = null;
        if (!visible)
            return;
        ShowWindow(Handle, SwHide);
        visible = false;
    }

    private bool Draw()
    {
        if (player.Frame is not { } frame)
            return false;
        var scale = dpi / 96.0 / pack.PixelsPerDip;
        var margin = Math.Round(16 * dpi / 96.0);
        var idle = pack.Clips[pack.IdleId!].Frames[0];
        var idleRight = (idle.Image.Region.Width - idle.Ground.X) * scale;
        var idleBottom = (idle.Image.Region.Height - idle.Ground.Y) * scale;
        var target = new System.Windows.Point(
            Math.Max(workArea.Left + idle.Ground.X * scale, workArea.Right - margin - idleRight),
            Math.Max(workArea.Top + idle.Ground.Y * scale, workArea.Bottom - margin - idleBottom));
        var pose = new PoseTransform(frame, target + player.GroundOffset * scale, scale);
        if (drawnPose == pose && drawnDpi == dpi && drawnWorkArea.Equals(workArea))
            return true;

        try
        {
            presentation.Present(frame.Image, pixels => DrawPose(pose, pixels));
            presentation.Prefetch(player.NextImage);
        }
        catch (Exception exception) when (CharacterPack.IsResourceError(exception))
        {
            resourceError($"{player.Clip!.Id}/{player.Index + 1}: {exception.Message}");
            return false;
        }
        drawnPose = pose;
        drawnWorkArea = workArea;
        drawnDpi = dpi;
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
        if (bounds.X == x && bounds.Y == y && bounds.Width == pixels.PixelWidth && bounds.Height == pixels.PixelHeight)
        {
            PublishPixels(pixels, new Point(x, y));
            return;
        }
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
            context.DrawImage(pixels, new System.Windows.Rect(bounds.X - x, bounds.Y - y, bounds.Width, bounds.Height));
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
            case WmLButtonUp or WmRButtonUp when visible:
                // Layered-window hit testing delivers button messages only for pixels with nonzero alpha.
                dispatcher.BeginInvoke(DispatcherPriority.Input, ReactToClick);
                return 0;
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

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

        clock.Dispose();
        presentation.Dispose();
        DestroyWindow(Handle);
        Handle = 0;
        bitmap?.Dispose();
        UnregisterClass(WindowClassName, instance);
        GC.KeepAlive(procedure);
    }
}
