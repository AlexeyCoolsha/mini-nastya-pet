using System.Runtime.InteropServices;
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

    private LayerBitmap? bitmap;
    private Point position;
    private uint drawnDpi;
    private bool smiling;
    private bool visible;
    private bool? topmost;

    internal nint Handle { get; private set; }

    internal CharacterLayer(Action dpiChanged)
    {
        this.dpiChanged = dpiChanged;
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
        var changed = bitmap is null || dpi != drawnDpi;
        if (changed)
        {
            var newBitmap = new LayerBitmap(TestCharacter.Render(dpi, smiling));
            bitmap?.Dispose();
            bitmap = newBitmap;
            drawnDpi = dpi;
        }

        var size = bitmap!.Size;
        var margin = (int)Math.Round(16 * dpi / 96.0);
        var origin = new Point(
            Math.Max(workArea.Left, workArea.Right - margin - size.Width),
            Math.Max(workArea.Top, workArea.Bottom - margin - size.Height));

        if (!visible || changed || position != origin)
        {
            Publish(origin);
            position = origin;
        }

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
    }

    internal void Hide()
    {
        if (!visible)
            return;
        ShowWindow(Handle, SwHide);
        visible = false;
    }

    private void Publish(Point origin)
    {
        var blend = new BlendFunction { ConstantAlpha = 255, AlphaFormat = AcSrcAlpha };
        if (!UpdateLayeredWindow(Handle, 0, origin, bitmap!.Size, bitmap.DeviceContext, new Point(0, 0),
            0, blend, UlwAlpha))
        {
            throw Failure(nameof(UpdateLayeredWindow));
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

        smiling = !smiling;
        bitmap!.CopyFrom(TestCharacter.Render(drawnDpi, smiling));
        Publish(position);
    }

    public void Dispose()
    {
        if (Handle == 0)
            return;

        DestroyWindow(Handle);
        Handle = 0;
        bitmap?.Dispose();
        UnregisterClass(WindowClassName, instance);
        GC.KeepAlive(procedure);
    }
}
