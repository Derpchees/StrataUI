namespace Strata.Shell.Services;

/// <summary>El diseño completo con un grupo de monitores: lo de cada uno y los widgets.</summary>
public sealed class LayoutProfile
{
    /// <summary>Por identificador de hardware (ver <see cref="MonitorKeys"/>).</summary>
    public Dictionary<string, MonitorSnapshot> Monitors { get; set; } = new();
    public List<WidgetConfig> Widgets { get; set; } = new();
}

/// <summary>
/// Un diseño por cada grupo de monitores (Hub › Barra de tareas). <see cref="MonitorKeys"/> ya recuerda lo de
/// cada monitor, pero es lo mismo esté solo o acompañado: con esto, la pantalla de la laptop puede tener una
/// barra completa cuando está sola y una mínima, u otros widgets, con los monitores de la oficina.
/// </summary>
public static class LayoutProfiles
{
    internal static string Key(IEnumerable<string> ids) => string.Join("|", ids.Where(i => i.Length > 0).Order(StringComparer.Ordinal));

    /// <summary>
    /// Lleva los ajustes a los monitores presentes, como <see cref="MonitorKeys.Reconcile"/>, y si cambió el
    /// grupo guarda el diseño del anterior y pone el de este (la primera vez sigue el que hay).
    /// </summary>
    public static (bool Changed, bool Switched) Reconcile(StrataSettings s, IReadOnlyList<(string Device, string Id)> present)
    {
        string before = Key(s.MonitorsPresent), now = Key(present.Select(p => p.Id));
        bool other = s.LayoutPerMonitorSet && before.Length > 0 && now.Length > 0 && before != now;
        if (other)
            s.LayoutProfiles[before] = Capture(s); // antes de que los nombres cambien de monitor
        bool changed = MonitorKeys.Reconcile(s, present);
        if (!other || !s.LayoutProfiles.TryGetValue(now, out var profile))
            return (changed || other, false);

        s.Widgets = profile.Widgets.Select(w => w.Clone()).ToList();
        var known = present.Where(p => profile.Monitors.ContainsKey(p.Id)).ToList();
        foreach (var (device, _) in known)
            MonitorKeys.Clear(s, device);
        foreach (var (device, id) in known)
            MonitorKeys.Put(s, device, profile.Monitors[id]);
        return (true, true);
    }

    private static LayoutProfile Capture(StrataSettings s) => new()
    {
        Monitors = s.MonitorsPresent.Where(s.MonitorNames.ContainsKey).ToDictionary(id => id, id => MonitorKeys.Take(s, s.MonitorNames[id])),
        Widgets = s.Widgets.Select(w => w.Clone()).ToList(),
    };
}
