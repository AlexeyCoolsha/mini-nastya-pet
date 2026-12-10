using System.Runtime.InteropServices;
using System.Windows.Interop;
using static MiniNastya.App.NativeMethods;

namespace MiniNastya.App;

internal sealed class DesktopMonitors
{
    private readonly Dictionary<nint, uint> dpiByMonitor = [];

    internal sealed record Monitor(nint Handle, string Device, Rect WorkArea, bool IsPrimary);

    internal Monitor[] ReadLayout()
    {
        var displays = new List<Monitor>();
        if (!EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
            {
                var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref info))
                {
                    displays.Add(new Monitor(monitor, info.Device, info.WorkArea, (info.Flags & 1) != 0));
                }
                return true;
            }, 0))
        {
            throw Failure(nameof(EnumDisplayMonitors));
        }

        return displays.OrderBy(display => display.WorkArea.Left)
            .ThenBy(display => display.WorkArea.Top).ToArray();
    }

    internal void InvalidateDpi() => dpiByMonitor.Clear();

    internal uint ReadDpi(Monitor monitor, nint layer)
    {
        if (MonitorFromWindow(layer, 2) == monitor.Handle)
            return ReadWindowDpi(layer);

        if (dpiByMonitor.TryGetValue(monitor.Handle, out var cachedDpi))
            return cachedDpi;

        // A PMv2 window on the destination gives the destination's effective DPI.
        var center = monitor.WorkArea.Center;
        using var probe = new HwndSource(new HwndSourceParameters("Mini Nastya DPI probe")
        {
            WindowStyle = WsPopup,
            ExtendedWindowStyle = WsExNoActivate | WsExToolWindow,
            PositionX = center.X,
            PositionY = center.Y,
            Width = 1,
            Height = 1
        });
        var dpi = ReadWindowDpi(probe.Handle);
        dpiByMonitor[monitor.Handle] = dpi;
        return dpi;
    }

    private static uint ReadWindowDpi(nint window)
    {
        var dpi = GetDpiForWindow(window);
        return dpi != 0 ? dpi : throw new InvalidOperationException("Не удалось определить DPI окна.");
    }
}
