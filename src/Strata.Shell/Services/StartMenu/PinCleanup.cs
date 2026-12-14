using System.IO;
using System.Windows.Threading;

namespace Strata.Shell.Services.StartMenu;

/// <summary>
/// Quita de Inicio y de la barra los anclados de apps desinstaladas.
/// <list type="bullet">
/// <item>Una app que estaba en el catálogo durante esta sesión y desaparece se quita en cuanto el
/// catálogo se asienta, o pasa al ID nuevo si quedó otra con el mismo nombre (se reinstaló, o su
/// acceso directo de Inicio reemplazó al del escritorio): así conserva su lugar.</item>
/// <item>Las que ya faltaban al abrir Strata UI se quitan si siguen sin estar pasado
/// <see cref="Grace"/>: al iniciar Windows el catálogo puede llegar incompleto un rato.</item>
/// </list>
/// Un anclado de un disco que no está conectado no cuenta como desinstalado.
/// </summary>
internal static class PinCleanup
{
    internal static readonly TimeSpan Grace = TimeSpan.FromDays(2);

    // El catálogo llega en tandas (la carpeta de apps avisa de a poco): se revisa cuando deja de cambiar.
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(15);

    /// <summary>Apps vistas en el catálogo durante esta sesión (ID → nombre).</summary>
    private static readonly Dictionary<string, string> Seen = new(StringComparer.OrdinalIgnoreCase);

    private static int _largest;
    private static DispatcherTimer? _timer;

    /// <summary>Cambió el catálogo: se revisan los anclados cuando deje de cambiar.</summary>
    internal static void Schedule()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = Settle };
            _timer.Tick += (_, _) =>
            {
                _timer.Stop();
                try
                {
                    Run();
                }
                catch (Exception ex)
                {
                    Log.Error("No se pudieron revisar los anclados de apps desinstaladas", ex);
                }
            };
        }
        _timer.Stop();
        _timer.Start();
    }

    private static void Run()
    {
        var apps = StartMenuService.Apps;
        _largest = Math.Max(_largest, apps.Count);
        // Catálogo a medio leer (al iniciar, o una lectura que falló): no se decide nada con él.
        if (!StartMenuService.ExtrasLoaded || apps.Count <= 20 || apps.Count < _largest * 0.7)
            return;

        var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
            current.TryAdd(app.Id, app.Name);

        var pinned = PinLayout.AllAppIds().Concat(TaskbarPins.Ids).ToList();
        var missing = Settings.Current.MissingPins;
        string before = string.Join("|", missing.Keys);
        var decisions = Decide(pinned, Seen, current, IsAvailable, missing, DateTime.Now);
        // Después de decidir: lo de esta lectura sirve para notar qué falta en la próxima.
        foreach (var (id, name) in current)
            Seen[id] = name;

        foreach (var (id, replacement) in decisions)
        {
            Seen.Remove(id);
            if (replacement is null)
            {
                Log.Info($"Anclado de una app desinstalada, se quita: {id}");
                if (PinLayout.Contains(id))
                    PinLayout.Unpin(id);
                TaskbarPins.Unpin(id);
            }
            else
            {
                Log.Info($"Anclado de una app que cambió de ID: {id} → {replacement}");
                PinLayout.Replace(id, replacement);
                TaskbarPins.Replace(id, replacement);
            }
        }
        // Las quitas ya guardan; si solo cambió la lista de ausentes, se guarda aquí.
        if (decisions.Count == 0 && before != string.Join("|", missing.Keys))
            Settings.Save();
    }

    /// <summary>
    /// Apps que se sabe que se desinstalaron (ver <see cref="OrphanWebApps"/>): sus anclados se quitan
    /// ya, sin esperar a que falten del catálogo ni el plazo de <see cref="Grace"/>.
    /// </summary>
    internal static void RemoveUninstalled(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            Seen.Remove(id);
            Settings.Current.MissingPins.Remove(id);
            bool inStart = PinLayout.Contains(id);
            bool inTaskbar = TaskbarPins.Ids.Contains(id, StringComparer.OrdinalIgnoreCase);
            if (!inStart && !inTaskbar)
                continue;
            Log.Info($"Anclado de una app desinstalada, se quita: {id}");
            if (inStart)
                PinLayout.Unpin(id);
            if (inTaskbar)
                TaskbarPins.Unpin(id);
        }
    }

    /// <summary>En el catálogo, el archivo anclado existe o está en un disco que no está conectado.</summary>
    private static bool IsAvailable(string id)
    {
        if (PinLayout.IsAvailable(id))
            return true;
        if (!StartMenuService.IsPathId(id))
            return false;
        try
        {
            return Path.GetPathRoot(id) is not { Length: > 0 } root || !Directory.Exists(root);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// Qué hacer con cada anclado ausente: un ID nuevo (la misma app con otro ID), null (quitarlo) o
    /// nada (todavía se espera). Actualiza <paramref name="missingSince"/> (desde cuándo falta cada uno).
    /// </summary>
    /// <param name="seen">Apps que estuvieron en el catálogo en esta sesión (ID → nombre).</param>
    /// <param name="current">Catálogo actual (ID → nombre).</param>
    internal static Dictionary<string, string?> Decide(
        IEnumerable<string> pinned,
        IReadOnlyDictionary<string, string> seen,
        IReadOnlyDictionary<string, string> current,
        Func<string, bool> isAvailable,
        IDictionary<string, DateTime> missingSince,
        DateTime now)
    {
        var decisions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var ids = pinned.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var byName = new Dictionary<string, string>();
        foreach (var (id, name) in current)
            byName.TryAdd(ExtraApps.NameKey(name), id);

        foreach (var id in ids)
        {
            if (current.ContainsKey(id) || isAvailable(id))
            {
                missingSince.Remove(id);
                continue;
            }
            if (seen.TryGetValue(id, out var name))
            {
                // Estaba instalada hace un momento: se desinstaló (o se reinstaló con otro ID).
                missingSince.Remove(id);
                decisions[id] = byName.TryGetValue(ExtraApps.NameKey(name), out var other) ? other : null;
                continue;
            }
            if (!missingSince.TryGetValue(id, out var since))
                missingSince[id] = now;
            else if (now - since >= Grace)
            {
                missingSince.Remove(id);
                decisions[id] = null;
            }
        }
        // Lo que ya no está anclado no se sigue.
        foreach (var key in missingSince.Keys.Where(k => !ids.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
            missingSince.Remove(key);
        return decisions;
    }
}
