using System.Diagnostics;
using System.Reflection;
using System.Windows.Threading;

namespace Strata.Shell.Services;

/// <summary>
/// Anota en el registro lo que traba la interfaz: una tarea del hilo que dibuja que tarda más de
/// <see cref="Limit"/> deja la barra sin responder. Usa los avisos del propio Dispatcher, sin
/// temporizadores. No ve los mensajes de Windows que no pasan por él (los paneles lentos ya se anotan aparte).
/// </summary>
internal sealed class UiStalls
{
    public static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(10);
    private static UiStalls? _instance;

    private readonly Action<TimeSpan, string> _report;
    // Una tarea que abre un menú o un diálogo corre otras adentro mientras espera: esa no está trabada.
    private readonly Stack<(long Start, bool Nested)> _running = new();

    internal UiStalls(Dispatcher dispatcher, Action<TimeSpan, string> report)
    {
        _report = report;
        dispatcher.Hooks.OperationStarted += (_, _) =>
        {
            if (_running.TryPop(out var outer))
                _running.Push((outer.Start, true));
            _running.Push((Awake(), false));
        };
        dispatcher.Hooks.OperationCompleted += (_, e) =>
        {
            if (!_running.TryPop(out var done) || done.Nested)
                return;
            var elapsed = TimeSpan.FromTicks(Awake() - done.Start);
            if (elapsed >= Limit)
                _report(elapsed, Describe(e.Operation));
        };
    }

    /// <summary>Tiempo con la PC despierta, en ticks: una suspensión a mitad de una tarea no es una pausa.</summary>
    private static long Awake()
    {
        QueryUnbiasedInterruptTimePrecise(out ulong time);
        return (long)time;
    }

    [System.Runtime.InteropServices.DllImport("kernelbase.dll")]
    private static extern void QueryUnbiasedInterruptTimePrecise(out ulong time);

    /// <summary>Empieza a vigilar (cuando ya terminó de arrancar: abrir las barras tarda y no es una falla).</summary>
    public static void Start(Dispatcher dispatcher)
    {
        long last = 0;
        _instance ??= new UiStalls(dispatcher, (elapsed, what) =>
        {
            // Una falla que se repite no debe llenar el registro.
            if (_stopped || last != 0 && Stopwatch.GetElapsedTime(last) < Quiet)
                return;
            last = Stopwatch.GetTimestamp();
            Log.Info($"Interfaz trabada {elapsed.TotalMilliseconds:0} ms en {what}");
        });
    }

    /// <summary>Al cerrar no se anota: devolver todo a Windows tarda y no es una falla.</summary>
    public static void Stop() => _stopped = true;

    private static bool _stopped;

    private static readonly FieldInfo? Method = typeof(DispatcherOperation).GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? Args = typeof(DispatcherOperation).GetField("_args", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Qué método era. WPF no lo publica: si cambia por dentro, queda solo la prioridad.</summary>
    private static string Describe(DispatcherOperation operation)
    {
        var method = Method?.GetValue(operation) as Delegate;
        // La continuación de un await viene envuelta: interesa lo de adentro.
        if (Args?.GetValue(operation) is Delegate inner)
            method = inner;
        string name = method is null ? "?" : $"{method.Method.DeclaringType?.FullName}.{method.Method.Name}";
        return $"{name} ({operation.Priority})";
    }
}
