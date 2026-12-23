using System.Windows.Threading;
using Strata.Shell.Services.Localization;

namespace Strata.Shell.Services;

/// <summary>El temporizador del calendario del reloj: uno a la vez; al terminar avisa. Sigue con el panel cerrado.</summary>
public static class Countdown
{
    private static DispatcherTimer? _timer;
    private static TimeSpan _length;

    public static DateTime? End { get; private set; }
    public static TimeSpan Left => End is { } end && end > DateTime.UtcNow ? end - DateTime.UtcNow : TimeSpan.Zero;

    /// <summary>Empezó, terminó o se canceló.</summary>
    public static event Action? Changed;

    public static void Start(TimeSpan length)
    {
        _length = length;
        End = DateTime.UtcNow + length;
        if (_timer is null)
        {
            _timer = new DispatcherTimer();
            _timer.Tick += (_, _) => Check();
        }
        _timer.Stop();
        _timer.Interval = Next(Left);
        _timer.Start();
        Changed?.Invoke();
    }

    public static void Cancel()
    {
        _timer?.Stop();
        End = null;
        Changed?.Invoke();
    }

    private static void Check()
    {
        // Con la PC suspendida el reloj sigue y el temporizador no: se mira la hora, de a un minuto a lo más.
        if (Left > TimeSpan.Zero)
        {
            _timer!.Interval = Next(Left);
            return;
        }
        Cancel();
        Notifications.NotificationService.ShowLocal(Loc.T("Se acabó el tiempo"), Loc.F("Temporizador de {0}", Format(_length)));
    }

    internal static TimeSpan Next(TimeSpan left) =>
        TimeSpan.FromMilliseconds(Math.Clamp(left.TotalMilliseconds + 20, 20, 60_000));

    public static string Format(TimeSpan time)
    {
        // Hacia arriba: recién empezado se lee "5:00", no "4:59".
        var seconds = TimeSpan.FromSeconds(Math.Ceiling(time.TotalSeconds));
        return seconds.TotalHours >= 1 ? $"{(int)seconds.TotalHours}:{seconds:mm\\:ss}" : $"{seconds.Minutes}:{seconds:ss}";
    }
}
