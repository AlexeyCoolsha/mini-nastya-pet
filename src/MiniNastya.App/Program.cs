using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;

namespace MiniNastya.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var instance = new Mutex(false, $@"Local\MiniNastya.App.{identity.User!.Value}");
        try
        {
            if (!instance.WaitOne(0))
                return 0;
        }
        catch (AbandonedMutexException)
        {
            // The previous process ended without releasing the mutex. This thread now owns it.
        }

        try
        {
            string? packPath = null;
            var preview = false;
            var physics = false;
            for (var index = 0; index < args.Length; index++)
            {
                if (args[index] == "--preview")
                    preview = true;
                else if (args[index] == "--physics")
                    physics = true;
                else if (args[index] == "--pack" && index + 1 < args.Length)
                    packPath = args[++index];
                else
                    throw new ArgumentException("Поддерживаются параметры --preview, --physics и --pack <каталог пакета>.");
            }
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            using var host = new DesktopHost(CharacterPack.Load(packPath), () => application.Shutdown());
            application.DispatcherUnhandledException += OnUnhandledException;
            if (preview)
                host.ShowPreview();
            if (physics)
                host.ShowPhysics();
            return application.Run();
        }
        catch (Exception exception)
        {
            ShowError(exception);
            return 1;
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        args.Handled = true;
        Application.Current.Shutdown(1);
        ShowError(args.Exception);
    }

    private static void ShowError(Exception exception) =>
        MessageBox.Show(exception.Message, "Mini Nastya", MessageBoxButton.OK, MessageBoxImage.Error);
}
