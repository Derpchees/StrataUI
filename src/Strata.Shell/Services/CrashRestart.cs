using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Strata.Shell.Services;

/// <summary>
/// Si Strata UI se cae, vuelve a abrirse solo. Una caída de memoria o de un controlador no deja correr nada
/// aquí, así que lo relanza otro proceso: StrataUI.ContextMenu.exe con "--watch" (chico y ya instalado).
/// Windows ofrece RegisterApplicationRestart, pero en la práctica no lo relanzó. Cerrarlo o terminarlo a
/// mano no cuenta como caída. Con varias seguidas no insiste: queda la barra de Windows.
/// </summary>
internal static class CrashRestart
{
    /// <summary>La copia que se abre después de una caída (el siguiente argumento es el proceso que se cayó).</summary>
    public const string Arg = "--after-crash";

    private const int MaxCrashes = 3;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private static string HistoryPath => Path.Combine(Path.GetDirectoryName(Settings.FilePath)!, "crashes.txt");

    private static Process? _watcher;

    private static string[] RestartArgs => [AutoStart.Arg, Arg, Environment.ProcessId.ToString(CultureInfo.InvariantCulture)];

    /// <summary>Deja a alguien vigilando (sin el programa auxiliar, en desarrollo, no hay quien relance).</summary>
    public static void Watch()
    {
        string watcher = Path.Combine(AppContext.BaseDirectory, "StrataUI.ContextMenu.exe");
        if (Environment.ProcessPath is not { } exe || !File.Exists(watcher))
            return;
        try
        {
            _watcher = Process.Start(watcher, ["--watch", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), exe, .. RestartArgs]);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Error("No se pudo vigilar a Strata UI", ex);
        }
    }

    /// <summary>Al salir por las buenas, lo primero: un error mientras se cierra no debe volver a abrirlo.</summary>
    public static void Stop()
    {
        try
        {
            _watcher?.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Ya había terminado.
        }
        _watcher?.Dispose();
        _watcher = null;
    }

    /// <summary>
    /// En la copia nueva, antes de nada: espera a que termine la que se cayó y anota la caída. False si ya
    /// se cayó demasiadas veces seguidas y es mejor no abrir.
    /// </summary>
    public static bool Continue(string[] args)
    {
        int index = Array.IndexOf(args, Arg);
        if (index < 0)
            return true;
        if (index + 1 < args.Length && int.TryParse(args[index + 1], out int pid))
        {
            try
            {
                using var crashed = Process.GetProcessById(pid);
                if (crashed.ProcessName.Equals("StrataUI", StringComparison.OrdinalIgnoreCase))
                    crashed.WaitForExit(30_000);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Ya terminó.
            }
        }
        var recent = Recent(ReadHistory(), DateTime.UtcNow);
        recent.Add(DateTime.UtcNow);
        try
        {
            File.WriteAllLines(HistoryPath, recent.Select(t => t.ToString("O", CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        bool open = ShouldOpen(recent);
        Log.Info(open ? $"Strata UI se había caído: se vuelve a abrir ({recent.Count} en los últimos 10 minutos)"
                      : $"Strata UI se cayó {recent.Count} veces en 10 minutos: no se vuelve a abrir solo");
        return open;
    }

    private static IEnumerable<string> ReadHistory()
    {
        try
        {
            return File.Exists(HistoryPath) ? File.ReadAllLines(HistoryPath) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Las caídas anotadas dentro del plazo (lo ilegible o con fecha futura se ignora).</summary>
    internal static List<DateTime> Recent(IEnumerable<string> lines, DateTime now) =>
        lines.Select(l => DateTime.TryParse(l, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.MinValue)
             .Where(t => t <= now && now - t < Window).ToList();

    internal static bool ShouldOpen(IReadOnlyCollection<DateTime> recent) => recent.Count <= MaxCrashes;
}
