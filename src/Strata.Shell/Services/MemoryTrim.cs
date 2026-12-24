using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Strata.Shell.Services;

/// <summary>
/// Devuelve a Windows la memoria que Strata UI ya no usa: después de arrancar (íconos, catálogo de
/// apps) y al cerrar paneles o el Hub, que crean muchos objetos de una vez. Se agrupan las
/// peticiones y se hace en reposo.
/// A fondo solo la primera vez, al arrancar. Antes era siempre así: sacaba de la memoria activa todo
/// Strata UI, ahorraba unos 5 MB reales y lo siguiente que se usaba (otro panel, la carátula) tenía que
/// volver a cargarse, con pausas de hasta dos segundos después de horas abierto.
/// </summary>
public static class MemoryTrim
{
    private static DispatcherTimer? _timer;
    private static bool _deepDone;

    /// <summary>Programa una limpieza dentro de <paramref name="delay"/> (si ya había una, se pospone).</summary>
    public static void Schedule(TimeSpan delay)
    {
        _timer ??= new DispatcherTimer(DispatcherPriority.ApplicationIdle);
        _timer.Stop();
        _timer.Interval = delay;
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    private static void OnTick(object? sender, EventArgs e)
    {
        _timer?.Stop();
        Run();
    }

    private static void Run()
    {
        if (_deepDone)
        {
            // El recolector decide si vale la pena.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            return;
        }
        _deepDone = true;
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            // Saca del conjunto de trabajo las páginas que no se están usando; vuelven solas si hacen falta.
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            SetProcessWorkingSetSize(process.Handle, -1, -1);
        }
        catch (Exception ex)
        {
            Log.Error("No se pudo liberar memoria", ex);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);
}
