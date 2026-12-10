using System.Windows.Interop;
using System.Windows.Threading;
using static MiniNastya.App.NativeMethods;

namespace MiniNastya.App;

internal sealed class DesktopHost : IDisposable
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DesktopMonitors desktop = new();
    private readonly CharacterLayer layer;
    private readonly HwndSource messages;
    private readonly NotificationIcon tray;
    private readonly Action shutdown;
    private readonly int taskbarCreated;
    private readonly nint messageHandle;
    private readonly bool sessionRegistered;
    private DesktopMonitors.Monitor[] monitors = [];
    private string? selectedMonitor;
    private bool requestedVisible = true;
    private bool topmost = true;
    private bool locked;
    private bool suspended;
    private bool refreshPosted;
    private bool disposed;

    internal DesktopHost(Action shutdown)
    {
        this.shutdown = shutdown;
        taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        if (taskbarCreated == 0)
            throw Failure(nameof(RegisterWindowMessage));

        messages = new HwndSource(new HwndSourceParameters("Mini Nastya Notifications")
        {
            WindowStyle = WsPopup,
            ExtendedWindowStyle = WsExToolWindow,
            Width = 1,
            Height = 1
        });
        messageHandle = messages.Handle;
        tray = new NotificationIcon(messageHandle);
        try
        {
            layer = new CharacterLayer(QueueRefresh);
            messages.AddHook(ProcessMessage);
            sessionRegistered = WTSRegisterSessionNotification(messageHandle, 0);
            tray.Register();
            Refresh();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Refresh()
    {
        monitors = desktop.ReadLayout();
        var target = monitors.FirstOrDefault(monitor => monitor.Device == selectedMonitor) ??
            monitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? monitors.FirstOrDefault();
        selectedMonitor = target?.Device;
        if (!requestedVisible || locked || suspended || target is null)
        {
            layer.Hide();
            return;
        }

        layer.Show(target.WorkArea, desktop.ReadDpi(target, layer.Handle), topmost);
    }

    private void QueueRefresh()
    {
        desktop.InvalidateDpi();
        if (refreshPosted || disposed)
            return;

        refreshPosted = true;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            refreshPosted = false;
            if (!disposed)
                Refresh();
        });
    }

    private nint ProcessMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == taskbarCreated)
        {
            tray.Register();
            QueueRefresh();
            return 0;
        }

        switch (message)
        {
            case WmDisplayChange:
            case WmSettingChange when wParam == SpiSetWorkArea:
                QueueRefresh();
                break;
            case WmWtsSessionChange when wParam is 7 or 8: // WTS_SESSION_LOCK / WTS_SESSION_UNLOCK
                locked = wParam == 7;
                if (locked)
                    layer.Hide();
                else
                    QueueRefresh();
                break;
            case WmPowerBroadcast when wParam is 4 or 7 or 18: // Suspend and resume notifications.
                suspended = wParam == 4;
                if (suspended)
                    layer.Hide();
                else
                    QueueRefresh();
                break;
            case NotificationIcon.CallbackMessage:
                var notification = (int)lParam & 0xFFFF;
                if (notification is WmContextMenu or NotificationIcon.Select or NotificationIcon.KeySelect)
                {
                    var command = tray.ShowMenu(notification, wParam, requestedVisible, topmost, monitors.Length > 1);
                    Execute(command);
                }
                handled = true;
                break;
        }
        return 0;
    }

    private void Execute(NotificationIcon.Command command)
    {
        switch (command)
        {
            case NotificationIcon.Command.ToggleVisibility:
                requestedVisible = !requestedVisible;
                Refresh();
                break;
            case NotificationIcon.Command.ToggleTopmost:
                topmost = !topmost;
                Refresh();
                break;
            case NotificationIcon.Command.NextMonitor when monitors.Length > 1:
                var index = Array.FindIndex(monitors, monitor => monitor.Device == selectedMonitor);
                selectedMonitor = monitors[(index + 1) % monitors.Length].Device;
                Refresh();
                break;
            case NotificationIcon.Command.Exit:
                dispatcher.BeginInvoke(() =>
                {
                    Dispose();
                    shutdown();
                });
                break;
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        tray.Dispose();
        if (sessionRegistered)
            WTSUnRegisterSessionNotification(messageHandle);
        layer?.Dispose();
        messages.Dispose();
    }
}
