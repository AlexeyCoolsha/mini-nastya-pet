using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace MiniNastya.App;

// Wait on the output containing most of the layered window. Never block the UI thread.
internal sealed class DisplayPulse(Func<nint> window, Action paint) : IDisposable
{
    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    private readonly ManualResetEvent awake = new(false);
    private volatile bool disposed;
    private bool started, dirty;
    private int queued;
    internal bool IsEnabled { get; private set; }

    internal void Start() { IsEnabled = true; Request(); }
    internal void Stop() { IsEnabled = dirty = false; if (!disposed) awake.Reset(); }
    internal void Request()
    {
        if (disposed) return;
        dirty = true;
        awake.Set();
        if (started) return;
        started = true;
        new Thread(Loop) { IsBackground = true, Name = "Mini Nastya VBlank" }.Start();
    }

    private void Paint()
    {
        Interlocked.Exchange(ref queued, 0);
        if (disposed || (!dirty && !IsEnabled)) return;
        dirty = false;
        paint();
        if (!disposed && !IsEnabled && !dirty) awake.Reset();
    }

    private void Loop()
    {
        nint output = 0;
        Adapter adapter = default;
        long retry = 0;
        try
        {
            while (awake.WaitOne() && !disposed)
            {
                var current = MonitorFromWindow(window(), 2);
                if (current != output || (adapter.Handle == 0 && Environment.TickCount64 >= retry))
                {
                    Close(ref adapter);
                    output = current;
                    retry = Environment.TickCount64 + 1000;
                    var info = new Info { Size = 104 };
                    if (GetMonitorInfo(current, ref info))
                    {
                        var dc = CreateDC("DISPLAY", info.Name, null, 0);
                        if (dc != 0)
                        {
                            var candidate = new Adapter { DC = dc };
                            if (D3DKMTOpenAdapterFromHdc(ref candidate) == 0) adapter = candidate;
                            DeleteDC(dc);
                        }
                    }
                }
                var wait = new Wait { Handle = adapter.Handle, Source = adapter.Source };
                if (adapter.Handle == 0 || D3DKMTWaitForVerticalBlankEvent(ref wait) != 0)
                {
                    Close(ref adapter);
                    // Keep the compositor cadence when the adapter is unavailable.
                    var start = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (DwmFlush() < 0 || System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds < 0.2)
                        Thread.Sleep(8);
                }
                if (!disposed && !ui.HasShutdownStarted && Interlocked.Exchange(ref queued, 1) == 0)
                    ui.BeginInvoke(DispatcherPriority.Render, new Action(Paint));
            }
        }
        finally
        {
            Close(ref adapter);
            lock (awake) awake.Dispose();
        }
    }

    public void Dispose()
    {
        lock (awake)
        {
            if (disposed) return;
            disposed = true;
            if (started) awake.Set();
            else awake.Dispose();
        }

    }

    private static void Close(ref Adapter a)
    {
        if (a.Handle != 0) D3DKMTCloseAdapter(ref a.Handle);
        a = default;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Info
    {
        public int Size;
        public int L,T,R,B,WL,WT,WR,WB,Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Adapter { public nint DC; public uint Handle, Low, High, Source; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Wait { public uint Handle, Device, Source; }
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32", CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref Info info);
    [DllImport("gdi32", CharSet=CharSet.Unicode)] private static extern nint CreateDC(string driver, string device, string? port, nint mode);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern int D3DKMTOpenAdapterFromHdc(ref Adapter adapter);
    [DllImport("gdi32")] private static extern int D3DKMTWaitForVerticalBlankEvent(ref Wait wait);
    [DllImport("gdi32")] private static extern int D3DKMTCloseAdapter(ref uint handle);
}
