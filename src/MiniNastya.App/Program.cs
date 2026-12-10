using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;

namespace MiniNastya.App;

internal static class Program
{
    [STAThread]
    private static int Main()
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
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            using var host = new DesktopHost(() => application.Shutdown());
            application.DispatcherUnhandledException += OnUnhandledException;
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
