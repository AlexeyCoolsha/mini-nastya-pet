using System.Runtime.InteropServices;
using static MiniNastya.App.NativeMethods;

namespace MiniNastya.App;

internal sealed class NotificationIcon(nint owner) : IDisposable
{
    internal const int CallbackMessage = 0x8001;
    internal const int Select = 0x0400;
    internal const int KeySelect = 0x0401;

    private const uint Add = 0;
    private const uint Modify = 1;
    private const uint Delete = 2;
    private const uint SetFocus = 3;
    private const uint SetVersion = 4;
    private const uint IconId = 1;
    private const uint PopupFlags = 0x0182; // RETURN CMD | NONOTIFY | RIGHTBUTTON
    private const uint MenuSeparator = 0x0800;
    private const uint MenuChecked = 0x0008;
    private const uint MenuDisabled = 0x0001;
    private NotifyIconData data;
    private bool registered;

    internal enum Command : uint
    {
        ToggleVisibility = 1,
        ToggleTopmost,
        NextMonitor,
        Exit,
        Preview,
        Physics
    }

    internal void Register()
    {
        var icon = LoadIcon(0, 32512); // Shared system application icon.
        if (icon == 0)
            throw Failure(nameof(LoadIcon));

        data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(),
            Window = owner,
            Id = IconId,
            Flags = 0x0087, // SHOWTIP | TIP | ICON | MESSAGE
            CallbackMessage = CallbackMessage,
            Icon = icon,
            Tip = "Mini Nastya",
            Info = "",
            InfoTitle = ""
        };
        registered = ShellNotifyIcon(Add, ref data) || ShellNotifyIcon(Modify, ref data);
        if (!registered)
            throw new InvalidOperationException("Не удалось добавить значок Mini Nastya в системный трей.");

        data.Version = 4;
        if (!ShellNotifyIcon(SetVersion, ref data))
            throw new InvalidOperationException("Не удалось включить меню значка Mini Nastya.");
    }

    internal Command ShowMenu(int notification, nint wParam, bool shown, bool topmost, bool multipleMonitors, bool ready)
    {
        var position = MenuPosition(notification, wParam);
        var menu = CreatePopupMenu();
        if (menu == 0)
            throw Failure(nameof(CreatePopupMenu));

        try
        {
            AddItem(menu, Command.ToggleVisibility, shown ? "Скрыть Настю" : "Показать Настю", ready ? 0 : MenuDisabled);
            AddItem(menu, Command.ToggleTopmost, "Поверх окон", topmost ? MenuChecked : 0);
            AddItem(menu, Command.NextMonitor, "Следующий монитор", multipleMonitors ? 0 : MenuDisabled);
            AddItem(menu, Command.Preview, ready ? "Предпросмотр анимаций" : "Предпросмотр и ошибки ресурсов");
            AddItem(menu, Command.Physics, "Стенд физики");
            AddItem(menu, 0, null, MenuSeparator);
            AddItem(menu, Command.Exit, "Выход");

            SetForegroundWindow(owner);
            var command = TrackPopupMenuEx(menu, PopupFlags, position.X, position.Y, owner, 0);
            PostMessage(owner, 0, 0, 0);
            if (command == 0)
                ShellNotifyIcon(SetFocus, ref data);
            return (Command)command;
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private Point MenuPosition(int notification, nint wParam)
    {
        if (notification != WmContextMenu)
        {
            var packedPosition = (int)wParam;
            return new Point((short)packedPosition, (short)(packedPosition >> 16));
        }

        // Shell v4 does not define wParam for WM_CONTEXTMENU.
        var id = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = owner, Id = IconId };
        if (ShellNotifyIconGetRect(id, out var bounds) == 0)
            return bounds.Center;
        if (GetCursorPos(out var cursor))
            return cursor;
        throw Failure(nameof(GetCursorPos));
    }

    private static void AddItem(nint menu, Command command, string? text, uint flags = 0)
    {
        if (!AppendMenu(menu, flags, (uint)command, text))
            throw Failure(nameof(AppendMenu));
    }

    public void Dispose()
    {
        if (registered)
        {
            ShellNotifyIcon(Delete, ref data);
            registered = false;
        }
    }
}
