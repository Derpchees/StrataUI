using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Strata.Shell.Services;

/// <summary>
/// Una app abierta desde Strata UI (barra, Inicio, escritorio) aparece en el monitor desde donde se
/// abrió. Al abrirla se recuerda ese monitor; la primera ventana de app que se muestra en los
/// segundos siguientes, si salió en otro, se pasa a ese en el mismo lugar relativo (maximizada
/// sigue maximizada). Muchas apps vuelven al monitor donde se cerraron, o al principal.
/// </summary>
public static class LaunchPlacement
{
    private const uint EventObjectShow = 0x8002;
    private const uint WinEventOutOfContext = 0;

    /// <summary>Lo que tarda una app lenta en mostrar su ventana.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static WinEventProc? _callback;
    private static IntPtr _hook;
    private static DispatcherTimer? _timer;
    private static IntPtr _monitor;

    /// <summary>
    /// Se va a abrir una app: su ventana debe salir en el monitor del mouse (donde se hizo clic en la
    /// barra, Inicio o el escritorio; Inicio abierto con el teclado también sale en ese). No se usa la
    /// ventana activa: las barras no se activan al hacer clic y la activa podía ser otra app en el
    /// otro monitor. Llamar en el hilo de la interfaz.
    /// </summary>
    public static void Remember()
    {
        if (!Settings.Current.OpenAppsOnLaunchMonitor || System.Windows.Forms.Screen.AllScreens.Length < 2)
            return;
        _monitor = GetCursorPos(out var point) ? MonitorFromPoint(point, MonitorDefaultToNearest) : IntPtr.Zero;
        if (_monitor == IntPtr.Zero)
            return;
        if (_callback == null)
        {
            _callback = OnShow;
            _hook = SetWinEventHook(EventObjectShow, EventObjectShow, IntPtr.Zero, _callback, 0, 0, WinEventOutOfContext);
        }
        _timer ??= new DispatcherTimer { Interval = Wait };
        _timer.Tick -= OnTimeout;
        _timer.Tick += OnTimeout;
        _timer.Stop();
        _timer.Start();
    }

    private static void OnTimeout(object? sender, EventArgs e)
    {
        Log.Info("Abrir en su monitor: la app no mostró una ventana nueva a tiempo");
        Forget();
    }

    /// <summary>Deja de esperar ventanas (se movió una o pasó el tiempo).</summary>
    private static void Forget()
    {
        _timer?.Stop();
        if (_hook != IntPtr.Zero)
            UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
        _callback = null;
        _monitor = IntPtr.Zero;
    }

    private static void OnShow(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero || _monitor == IntPtr.Zero || !IsAppWindow(hwnd))
            return;
        var target = _monitor;
        Forget();
        try
        {
            MoveTo(hwnd, target);
            // Algunas apps (Chrome y las hechas con él) se colocan solas en su último lugar después de
            // mostrarse: se revisa unas veces más en los primeros segundos.
            int[] checks = { 150, 400, 900, 1800, 3000 };
            int next = 0;
            var again = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(checks[0]) };
            again.Tick += (_, _) =>
            {
                if (IsWindow(hwnd))
                    MoveTo(hwnd, target);
                if (++next >= checks.Length || !IsWindow(hwnd))
                {
                    again.Stop();
                    return;
                }
                again.Interval = TimeSpan.FromMilliseconds(checks[next] - checks[next - 1]);
            };
            again.Start();
        }
        catch (Exception ex)
        {
            Log.Error("No se pudo pasar la ventana al monitor desde donde se abrió", ex);
        }
    }

    /// <summary>Ventana principal de una app: visible, con barra de título, sin dueña y de otro proceso.</summary>
    private static bool IsAppWindow(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd) || GetAncestor(hwnd, GaRoot) != hwnd || GetWindow(hwnd, GwOwner) != IntPtr.Zero)
            return false;
        int style = GetWindowLong(hwnd, GwlStyle);
        int exStyle = GetWindowLong(hwnd, GwlExStyle);
        if ((style & WsCaption) != WsCaption || (exStyle & WsExToolWindow) != 0)
            return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid != Environment.ProcessId;
    }

    /// <summary>Pasa la ventana al monitor, al mismo lugar respecto del área de trabajo, sin salirse de ella.</summary>
    private static void MoveTo(IntPtr hwnd, IntPtr target)
    {
        var source = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (source == target || IsIconic(hwnd))
            return;
        var from = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var to = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetMonitorInfo(source, ref from) || !GetMonitorInfo(target, ref to) || !GetWindowPlacement(hwnd, ref placement))
            return;
        if (placement.ShowCmd is ShowMinimized or ShowShowMinimized)
            return;
        // La posición normal va en coordenadas del área de trabajo (las de la pantalla menos el
        // borde ocupado del monitor principal): se pasa a las de la pantalla y se vuelve.
        var primary = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        int dx = 0, dy = 0;
        if (GetMonitorInfo(MonitorFromPoint(default, MonitorDefaultToPrimary), ref primary))
        {
            dx = primary.Work.Left - primary.Monitor.Left;
            dy = primary.Work.Top - primary.Monitor.Top;
        }
        var normal = placement.NormalPosition;
        int width = Math.Min(normal.Right - normal.Left, to.Work.Right - to.Work.Left);
        int height = Math.Min(normal.Bottom - normal.Top, to.Work.Bottom - to.Work.Top);
        int left = Math.Clamp(to.Work.Left + (normal.Left + dx - from.Work.Left), to.Work.Left, to.Work.Right - width) - dx;
        int top = Math.Clamp(to.Work.Top + (normal.Top + dy - from.Work.Top), to.Work.Top, to.Work.Bottom - height) - dy;
        placement.NormalPosition = new Rect { Left = left, Top = top, Right = left + width, Bottom = top + height };
        placement.Flags = 0;
        // Maximizada: Windows no la cambia de monitor si sigue maximizada; se restaura en su lugar
        // nuevo y se vuelve a maximizar ahí.
        bool zoomed = IsZoomed(hwnd);
        placement.ShowCmd = IsWindowActive(hwnd) || zoomed ? ShowNormal : ShowNoActivate;
        SetWindowPlacement(hwnd, ref placement);
        if (zoomed)
            ShowWindow(hwnd, ShowMaximized);
        bool moved = MonitorFromWindow(hwnd, MonitorDefaultToNearest) == target;
        Log.Info($"Ventana nueva pasada al monitor desde donde se abrió ({ClassName(hwnd)}{(zoomed ? ", maximizada" : "")}): "
                 + $"{from.Monitor.Left},{from.Monitor.Top} → {to.Monitor.Left},{to.Monitor.Top}{(moved ? "" : "; no se movió")}");
    }

    private static bool IsWindowActive(IntPtr hwnd) => GetForegroundWindow() == hwnd;

    private static string ClassName(IntPtr hwnd)
    {
        var name = new System.Text.StringBuilder(64);
        GetClassName(hwnd, name, name.Capacity);
        return name.ToString();
    }

    // ── Win32 ────────────────────────────────────────────────────────────────

    private const int GwlStyle = -16, GwlExStyle = -20;
    private const int WsCaption = 0x00C00000, WsExToolWindow = 0x00000080;
    private const uint GaRoot = 2, GwOwner = 4, MonitorDefaultToPrimary = 1, MonitorDefaultToNearest = 2;
    private const int ShowNormal = 1, ShowShowMinimized = 2, ShowMaximized = 3, ShowNoActivate = 4, ShowMinimized = 6;

    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public Point MinPosition;
        public Point MaxPosition;
        public Rect NormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc callback, uint pid, uint thread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int capacity);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);
}
