using System.IO;
using System.Net.Http;
using System.Text.Json;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Strata.Shell.Services.Localization;
using Strata.Shell.Services.Updates;

namespace Strata.Shell.Services.Calendar;

/// <summary>Un calendario agregado con su enlace iCal (Google: "dirección secreta"; Outlook: publicar › ICS).</summary>
public sealed record CalendarFeed(string Name, string Url);

/// <summary>Un evento en un día; <see cref="Start"/> y <see cref="End"/>, en hora local.</summary>
public sealed record CalendarEntry(string Title, string Place, DateTime Start, DateTime End, bool AllDay, string Calendar)
{
    /// <summary>Cae en ese día (el final no cuenta: hasta las 0:00 es del día anterior).</summary>
    public bool IsOn(DateTime day) => Start < day.AddDays(1) && (End > day || Start >= day);
}

/// <summary>
/// Los eventos del calendario del reloj. Windows solo deja leer los suyos a las apps de la Tienda, así que se
/// leen de enlaces iCal. El enlace da acceso al calendario: se guarda cifrado y solo se acepta por https.
/// </summary>
public static class CalendarFeeds
{
    private const string FeedsFile = "calendars.dat";
    private const int MaxBytes = 20 * 1024 * 1024;
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(15);

    private static List<CalendarFeed>? _feeds;
    private static readonly Dictionary<string, (DateTime Read, Ical.Net.Calendar Calendar)> Loaded = [];

    public static IReadOnlyList<CalendarFeed> Feeds => _feeds ??= ReadFeeds();

    private static List<CalendarFeed> ReadFeeds()
    {
        try
        {
            return ProtectedFile.Read(FeedsFile) is { } json ? JsonSerializer.Deserialize<List<CalendarFeed>>(json) ?? [] : [];
        }
        catch (JsonException ex)
        {
            Log.Error("Calendario: no se pudo leer la lista de calendarios", ex);
            return [];
        }
    }

    private static void Save() => ProtectedFile.Write(FeedsFile, JsonSerializer.Serialize(_feeds));

    /// <summary>"webcal://…" y "https://…" valen; lo demás, null.</summary>
    internal static string? Normalize(string url)
    {
        url = url.Trim();
        if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url["webcal://".Length..];
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }

    /// <summary>Lo lee para comprobar que sirve y lo agrega. Devuelve el error para mostrar, o null.</summary>
    public static async Task<string?> AddAsync(string name, string url)
    {
        if (Normalize(url) is not { } address)
            return Loc.T("Pega un enlace iCal que empiece con https:// o webcal://");
        var (calendar, error) = await DownloadAsync(address);
        if (calendar is null)
            return error;
        if (name.Trim().Length == 0)
            name = calendar.Properties.FirstOrDefault(p => p.Name == "X-WR-CALNAME")?.Value?.ToString() ?? new Uri(address).Host;
        _ = Feeds;
        _feeds!.RemoveAll(f => f.Url == address);
        _feeds.Add(new CalendarFeed(name.Trim(), address));
        Loaded[address] = (DateTime.UtcNow, calendar);
        Save();
        return null;
    }

    public static void Remove(CalendarFeed feed)
    {
        _ = Feeds;
        _feeds!.Remove(feed);
        Loaded.Remove(feed.Url);
        Save();
    }

    /// <summary>Vuelve a leer los que ya no están frescos (en el hilo de la UI; no lo bloquea). True si llegó algo.</summary>
    public static async Task<bool> RefreshAsync()
    {
        var old = Feeds.Where(f => !Loaded.TryGetValue(f.Url, out var l) || DateTime.UtcNow - l.Read > Fresh).ToList();
        var results = await Task.WhenAll(old.Select(async f => (f.Url, (await DownloadAsync(f.Url)).Calendar)));
        foreach (var (url, calendar) in results)
            if (calendar != null)
                Loaded[url] = (DateTime.UtcNow, calendar);
        return results.Any(r => r.Calendar != null);
    }

    private static async Task<(Ical.Net.Calendar? Calendar, string? Error)> DownloadAsync(string url)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var response = await UpdateService.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxBytes)
                return (null, Loc.T("Ese calendario es demasiado grande."));
            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var text = new MemoryStream();
            var buffer = new byte[81920];
            for (int n; (n = await source.ReadAsync(buffer, timeout.Token)) > 0;)
            {
                if (text.Length + n > MaxBytes)
                    return (null, Loc.T("Ese calendario es demasiado grande."));
                text.Write(buffer, 0, n);
            }
            return await Task.Run(() => Parse(System.Text.Encoding.UTF8.GetString(text.ToArray()))) is { } calendar
                ? (calendar, null) : (null, Loc.T("Ese enlace no es de un calendario iCal."));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            // Sin el enlace en el registro: quien lo tenga puede leer el calendario.
            Log.Info($"Calendario: no se pudo leer uno ({ex.GetType().Name})");
            return (null, Loc.T("No se pudo leer el calendario. Revisa el enlace y la conexión."));
        }
    }

    internal static Ical.Net.Calendar? Parse(string text)
    {
        if (!text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            return Ical.Net.Calendar.Load(text);
        }
        catch (Exception ex) // el lector lanza de todo con un archivo mal hecho
        {
            Log.Info($"Calendario: archivo iCal ilegible ({ex.GetType().Name})");
            return null;
        }
    }

    /// <summary>Los eventos entre dos días (el segundo no cuenta), con los que se repiten, en orden.</summary>
    public static Task<List<CalendarEntry>> EntriesAsync(DateTime from, DateTime to)
    {
        var calendars = Feeds.Where(f => Loaded.ContainsKey(f.Url)).Select(f => (f.Name, Loaded[f.Url].Calendar)).ToList();
        return Task.Run(() => calendars.SelectMany(c => Entries(c.Calendar, c.Name, from, to))
            .OrderBy(e => e.Start).ThenByDescending(e => e.AllDay).ToList());
    }

    internal static List<CalendarEntry> Entries(Ical.Net.Calendar calendar, string name, DateTime from, DateTime to)
    {
        var entries = new List<CalendarEntry>();
        // Una repetición que se movió o canceló viene como otro evento con el mismo identificador: la
        // original no se muestra.
        var moved = calendar.Events.Where(e => e.RecurrenceIdentifier != null)
            .Select(e => (e.Uid, Local(e.RecurrenceIdentifier!.StartTime))).ToHashSet();
        foreach (var item in calendar.Events)
        {
            // Uno por uno: un evento con una repetición mal escrita no debe esconder los demás.
            try
            {
                if (string.Equals(item.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var occurrence in item.GetOccurrences(new CalDateTime(from.AddDays(-1).ToUniversalTime(), "UTC")).Take(1000))
                {
                    var period = occurrence.Period;
                    bool allDay = !period.StartTime.HasTime;
                    var start = Local(period.StartTime);
                    if (start >= to)
                        break;
                    if (item.RecurrenceIdentifier is null && moved.Contains((item.Uid, start)))
                        continue;
                    var end = period.EffectiveEndTime is { } e ? Local(e) : allDay ? start.AddDays(1) : start;
                    if (end > from || start >= from)
                        entries.Add(new CalendarEntry(item.Summary ?? "", item.Location ?? "", start, end, allDay, name));
                }
            }
            catch (Exception ex)
            {
                Log.Info($"Calendario: se ignora un evento ilegible ({ex.GetType().Name})");
            }
        }
        return entries;
    }

    /// <summary>Un día completo es ese día en cualquier parte; sin zona horaria, la hora ya es la local.</summary>
    private static DateTime Local(CalDateTime time) =>
        time.HasTime && !time.IsFloating ? time.AsUtc.ToLocalTime() : DateTime.SpecifyKind(time.Value, DateTimeKind.Local);
}
