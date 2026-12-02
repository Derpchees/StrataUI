using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media;
using Strata.Shell.Services.Localization;

namespace Strata.Shell.Services.StartMenu;

/// <summary>Carpeta de apps ancladas tal como se muestra en el menú.</summary>
public sealed class PinFolderView(PinEntry entry, IReadOnlyList<StartApp> apps)
{
    public PinEntry Entry { get; } = entry;
    public string Id => Entry.Id;
    public string Name => Entry.FolderName ?? Loc.T("Carpeta");
    public IReadOnlyList<StartApp> Apps { get; } = apps;
    /// <summary>Hasta cuatro íconos para la miniatura 2×2 de la carpeta.</summary>
    public IReadOnlyList<ImageSource?> Preview => Apps.Take(4).Select(a => a.Icon).ToList();
}

/// <summary>Celda vacía entre anclados (lo que deja la colocación libre).</summary>
public sealed class PinGapView(PinEntry entry)
{
    public string Id => entry.Id;
}

/// <summary>Sección de anclados tal como se muestra en el menú.</summary>
public sealed class PinSectionView(PinSection section, IEnumerable<object> tiles) : INotifyPropertyChanged
{
    public PinSection Section { get; } = section;
    public string Id => Section.Id;
    public string Name => PinLayout.DisplayName(Section.Name);
    /// <summary><see cref="StartApp"/>, <see cref="PinFolderView"/> o <see cref="PinGapView"/>, en orden.</summary>
    public ObservableCollection<object> Tiles { get; } = new(tiles);
    public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
}

/// <summary>
/// Organización de los anclados en secciones y carpetas (Settings.StartLayout). Todas las
/// operaciones guardan la configuración y reconstruyen las vistas.
/// </summary>
public static class PinLayout
{
    public static ObservableCollection<PinSectionView> Sections { get; } = new();

    /// <summary>
    /// El nombre por defecto de una sección se guardó ya traducido ("Anclado", "Pinned"…): se muestra
    /// en el idioma de ahora. Un nombre elegido por el usuario queda tal cual.
    /// </summary>
    internal static string DisplayName(string name) =>
        DefaultNames.Value.Contains(name) ? Loc.T("Anclado") : name;

    private static readonly Lazy<HashSet<string>> DefaultNames = new(() =>
    {
        var names = new HashSet<string>(StringComparer.Ordinal) { "Anclado" };
        foreach (var language in Loc.Translated)
        {
            if (Loc.Load(language).TryGetValue("Anclado", out var translated))
                names.Add(translated);
        }
        return names;
    });

    /// <summary>Cambió la organización (para refrescar las vistas abiertas).</summary>
    public static event Action? Changed;

    /// <summary>
    /// Diseño actual. Solo lectura no lo crea (si no, consultar "¿está anclada?" antes de migrar
    /// dejaba una lista vacía y la migración de los anclados antiguos nunca ocurría).
    /// </summary>
    private static List<PinSection> Model => Settings.Current.StartLayout ?? Empty;
    private static readonly List<PinSection> Empty = new();

    private static List<PinSection> Editable => Settings.Current.StartLayout ??= new();

    /// <summary>Primera ejecución o migración desde la lista plana anterior.</summary>
    internal static void EnsureLayout(Func<List<string>> defaultPins)
    {
        // Una lista vacía con anclados antiguos pendientes es la consecuencia del error anterior.
        bool pendingMigration = Settings.Current.StartLayout is { Count: 0 } && Settings.Current.PinnedStartApps != null;
        if (Settings.Current.StartLayout != null && !pendingMigration)
            return;
        var ids = Settings.Current.PinnedStartApps ?? defaultPins();
        Settings.Current.StartLayout =
        [
            new PinSection { Name = Loc.T("Anclado"), Items = ids.Select(id => new PinEntry { AppId = id }).ToList() },
        ];
        Settings.Current.PinnedStartApps = null;
        Settings.Save();
    }

    /// <summary>Reconstruye las vistas a partir del modelo y del catálogo de apps.</summary>
    internal static void RebuildViews()
    {
        var byId = StartMenuService.Apps.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        StartApp? Find(string? id) => id is null ? null
            : byId.TryGetValue(id, out var app) ? app
            : StartMenuService.IsPathId(id) ? StartMenuService.FileApp(id) : null;

        Sections.Clear();
        foreach (var section in Model)
        {
            var tiles = new List<object>();
            foreach (var entry in section.Items)
            {
                if (entry.IsGap)
                    tiles.Add(new PinGapView(entry));
                else if (entry.IsFolder)
                {
                    // Una carpeta recién creada (vacía) también se ve: se le arrastran apps.
                    var apps = entry.FolderApps!.Select(Find).Where(a => a != null).Select(a => a!).ToList();
                    if (apps.Count > 0 || entry.FolderApps!.Count == 0)
                        tiles.Add(new PinFolderView(entry, apps));
                }
                else if (Find(entry.AppId) is { } app)
                {
                    tiles.Add(app);
                }
            }
            Sections.Add(new PinSectionView(section, tiles));
        }

        // Lista plana (para los estilos sin secciones y para saber qué está anclado).
        StartMenuService.Pinned.Clear();
        foreach (var id in AllAppIds())
            if (Find(id) is { } app)
                StartMenuService.Pinned.Add(app);
        StartMenuService.ForgetFiles(AllAppIds().ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Si una app anclada está en el catálogo (o el archivo anclado existe). Las pruebas lo reemplazan.</summary>
    internal static Func<string, bool> IsAvailable = id =>
        StartMenuService.Apps.Any(a => a.Id == id) || StartMenuService.IsPathId(id) && StartMenuService.FileApp(id) != null;

    /// <summary>Si el elemento ocupa una celda en el menú (lo mismo que decide <see cref="RebuildViews"/>).</summary>
    private static bool IsShown(PinEntry entry) =>
        entry.IsGap
        || (entry.IsFolder ? entry.FolderApps!.Count == 0 || entry.FolderApps.Any(IsAvailable) : IsAvailable(entry.AppId!));

    public static IEnumerable<string> AllAppIds() =>
        Model.SelectMany(s => s.Items).SelectMany(e => e.IsFolder ? e.FolderApps! : [e.AppId!]).Where(id => id != null);

    public static bool Contains(string appId) => AllAppIds().Contains(appId);

    // ── Operaciones ─────────────────────────────────────────────────────────

    /// <summary>Ancla una app: ocupa el primer hueco que haya (en orden de secciones); si no hay, va al final de la primera.</summary>
    public static void Pin(string appId)
    {
        if (Contains(appId))
            return;
        if (Editable.Count == 0)
            Editable.Add(new PinSection());
        var entry = new PinEntry { AppId = appId };
        foreach (var section in Editable)
        {
            int gap = section.Items.FindIndex(e => e.IsGap);
            if (gap >= 0)
            {
                section.Items[gap] = entry;
                Commit();
                return;
            }
        }
        Editable[0].Items.Add(entry);
        Commit();
    }

    /// <summary>Crea una carpeta vacía en el primer hueco (o al final de la sección indicada o de la primera).</summary>
    public static string AddFolder(string? sectionId = null)
    {
        if (Editable.Count == 0)
            Editable.Add(new PinSection());
        var folder = new PinEntry { FolderName = Loc.T("Carpeta"), FolderApps = [] };
        var section = (sectionId != null ? FindSection(sectionId) : null) ?? Editable[0];
        int gap = section.Items.FindIndex(e => e.IsGap);
        if (gap >= 0)
            section.Items[gap] = folder;
        else
            section.Items.Add(folder);
        Commit();
        return folder.Id;
    }

    /// <summary>
    /// Coloca un elemento (o una app que sale de una carpeta) en una celda de la cuadrícula de una
    /// sección, como en la pantalla de inicio de un teléfono: si la celda es un hueco lo ocupa; si
    /// está después del último elemento, se rellena con huecos hasta ella. El lugar que deja el
    /// elemento queda como hueco, así nada se corre.
    /// </summary>
    /// <remarks>
    /// <paramref name="cell"/> es la celda de la vista: las apps ancladas que no están instaladas
    /// (siguen en el diseño por si vuelven) no se ven, así que la celda se cuenta desde el final
    /// de lo visible y no es un índice de <see cref="PinSection.Items"/>.
    /// </remarks>
    public static void PlaceAtCell(string sectionId, int cell, string? entryId, string? fromFolderId = null, string? appId = null)
    {
        if (FindSection(sectionId) is not { } target || cell < 0)
            return;
        var shown = target.Items.Where(IsShown).ToList();
        if (cell < shown.Count)
        {
            if (shown[cell].IsGap)
                DropOnGap(shown[cell].Id, entryId, fromFolderId, appId);
            return;
        }
        // Celdas vacías entre lo último visible y la elegida (se cuentan antes de quitar el elemento).
        int padding = cell - shown.Count;

        PinEntry entry;
        if (entryId != null)
        {
            var (section, found) = FindEntryWithSection(entryId);
            if (section is null || found is null)
                return;
            section.Items[section.Items.IndexOf(found)] = new PinEntry(); // su lugar queda vacío
            entry = found;
        }
        else if (fromFolderId != null && appId != null)
        {
            var (folderSection, folder) = FindEntryWithSection(fromFolderId);
            if (folderSection is null || folder?.FolderApps is null)
                return;
            folder.FolderApps.Remove(appId);
            NormalizeFolder(folderSection, folder);
            entry = new PinEntry { AppId = appId };
        }
        else
        {
            return;
        }
        for (int i = 0; i < padding; i++)
            target.Items.Add(new PinEntry());
        target.Items.Add(entry);
        Commit();
    }

    /// <summary>Desancla una app: su celda queda vacía (como al moverla, nada se corre).</summary>
    public static void Unpin(string appId)
    {
        foreach (var section in Model)
        {
            for (int i = 0; i < section.Items.Count; i++)
            {
                if (section.Items[i].AppId == appId)
                    section.Items[i] = new PinEntry();
            }
            foreach (var folder in section.Items.Where(e => e.IsFolder).ToList())
            {
                folder.FolderApps!.Remove(appId);
                NormalizeFolder(section, folder);
            }
        }
        Commit();
    }

    /// <summary>La app anclada cambió de ID (ver <see cref="PinCleanup"/>): la nueva queda en su lugar.</summary>
    internal static void Replace(string oldId, string newId)
    {
        if (!Contains(oldId))
            return;
        if (Contains(newId))
        {
            Unpin(oldId);
            return;
        }
        foreach (var entry in Model.SelectMany(s => s.Items))
        {
            if (entry.AppId == oldId)
                entry.AppId = newId;
            else if (entry.FolderApps is { } apps && apps.IndexOf(oldId) is >= 0 and var index)
                apps[index] = newId;
        }
        Commit();
    }

    /// <summary>Dos elementos cambian de lugar (también entre secciones); los demás no se mueven.</summary>
    public static void Swap(string firstId, string secondId)
    {
        var (firstSection, first) = FindEntryWithSection(firstId);
        var (secondSection, second) = FindEntryWithSection(secondId);
        if (firstSection is null || first is null || secondSection is null || second is null || ReferenceEquals(first, second))
            return;
        int a = firstSection.Items.IndexOf(first), b = secondSection.Items.IndexOf(second);
        firstSection.Items[a] = second;
        secondSection.Items[b] = first;
        Commit();
    }

    /// <summary>Mueve un elemento a otra posición (de la misma u otra sección).</summary>
    public static void Move(string entryId, string sectionId, int index)
    {
        if (Detach(entryId) is not { } entry || FindSection(sectionId) is not { } target)
            return;
        target.Items.Insert(Math.Clamp(index, 0, target.Items.Count), entry);
        Commit();
    }

    /// <summary>
    /// Suelta un elemento sobre otro: si el destino es una app se crea una carpeta con ambas;
    /// si es una carpeta, la app entra en ella. Una carpeta no se mete dentro de otra.
    /// </summary>
    public static void Merge(string draggedEntryId, string targetEntryId)
    {
        if (draggedEntryId == targetEntryId)
            return;
        var dragged = FindEntry(draggedEntryId);
        var (section, target) = FindEntryWithSection(targetEntryId);
        if (dragged is null || target is null || section is null || dragged.IsFolder || dragged.IsGap || target.IsGap)
            return;

        Detach(draggedEntryId);
        if (target.IsFolder)
        {
            target.FolderApps!.Add(dragged.AppId!);
        }
        else
        {
            int index = section.Items.IndexOf(target);
            section.Items[index] = new PinEntry
            {
                FolderName = Loc.T("Carpeta"),
                FolderApps = [target.AppId!, dragged.AppId!],
            };
        }
        Commit();
    }

    /// <summary>Saca una app de una carpeta y la deja en la sección indicada. Devuelve el ID del nuevo elemento.</summary>
    public static string? TakeOutOfFolder(string folderId, string appId, string sectionId, int index)
    {
        var (folderSection, folder) = FindEntryWithSection(folderId);
        if (folder?.FolderApps is null || folderSection is null || FindSection(sectionId) is not { } target)
            return null;
        folder.FolderApps.Remove(appId);
        var entry = new PinEntry { AppId = appId };
        target.Items.Insert(Math.Clamp(index, 0, target.Items.Count), entry);
        NormalizeFolder(folderSection, folder);
        Commit();
        return entry.Id;
    }

    /// <summary>
    /// Suelta sobre un hueco: el elemento ocupa esa celda y el hueco pasa a donde estaba (así se
    /// puede colocar una app en cualquier celda sin correr las demás). Una app que sale de una
    /// carpeta simplemente ocupa el hueco.
    /// </summary>
    public static void DropOnGap(string gapId, string? entryId, string? fromFolderId = null, string? appId = null)
    {
        var (gapSection, gap) = FindEntryWithSection(gapId);
        if (gapSection is null || gap is not { IsGap: true } || gapId == entryId)
            return;
        int gapIndex = gapSection.Items.IndexOf(gap);

        if (entryId != null)
        {
            var (section, entry) = FindEntryWithSection(entryId);
            if (section is null || entry is null)
                return;
            int index = section.Items.IndexOf(entry);
            section.Items[index] = gap;
            gapSection.Items[gapIndex] = entry;
        }
        else if (fromFolderId != null && appId != null)
        {
            var (folderSection, folder) = FindEntryWithSection(fromFolderId);
            if (folderSection is null || folder?.FolderApps is null)
                return;
            folder.FolderApps.Remove(appId);
            gapSection.Items[gapIndex] = new PinEntry { AppId = appId };
            NormalizeFolder(folderSection, folder);
        }
        Commit();
    }

    public static void RenameFolder(string folderId, string name)
    {
        if (FindEntry(folderId) is { IsFolder: true } folder && !string.IsNullOrWhiteSpace(name))
        {
            folder.FolderName = name.Trim();
            Commit();
        }
    }

    /// <summary>Deshace una carpeta: sus apps quedan sueltas en el mismo lugar.</summary>
    public static void Ungroup(string folderId)
    {
        var (section, folder) = FindEntryWithSection(folderId);
        if (section is null || folder?.FolderApps is null)
            return;
        int index = section.Items.IndexOf(folder);
        section.Items.RemoveAt(index);
        section.Items.InsertRange(index, folder.FolderApps.Select(id => new PinEntry { AppId = id }));
        Commit();
    }

    public static void AddSection(string name, string? afterSectionId = null)
    {
        int index = afterSectionId is null ? Editable.Count : Editable.FindIndex(s => s.Id == afterSectionId) + 1;
        Editable.Insert(Math.Clamp(index, 0, Editable.Count), new PinSection { Name = string.IsNullOrWhiteSpace(name) ? Loc.T("Sección") : name.Trim() });
        Commit();
    }

    public static void RenameSection(string sectionId, string name)
    {
        if (FindSection(sectionId) is { } section && !string.IsNullOrWhiteSpace(name))
        {
            section.Name = name.Trim();
            Commit();
        }
    }

    /// <summary>Elimina una sección; sus elementos pasan a la sección anterior (o a la primera).</summary>
    public static void DeleteSection(string sectionId)
    {
        int index = Model.FindIndex(s => s.Id == sectionId);
        if (index < 0 || Model.Count == 1)
            return;
        var removed = Model[index];
        Model.RemoveAt(index);
        Model[Math.Max(0, index - 1)].Items.AddRange(removed.Items);
        Commit();
    }

    // ── Auxiliares ──────────────────────────────────────────────────────────

    private static void Commit()
    {
        // Las celdas vacías al final de una sección no separan nada.
        foreach (var section in Model)
            while (section.Items.Count > 0 && section.Items[^1].IsGap)
                section.Items.RemoveAt(section.Items.Count - 1);
        Settings.Save();
        RebuildViews();
        Changed?.Invoke();
    }

    /// <summary>Una carpeta con una sola app vuelve a ser una app suelta; vacía, desaparece.</summary>
    private static void NormalizeFolder(PinSection section, PinEntry folder)
    {
        int index = section.Items.IndexOf(folder);
        if (index < 0 || folder.FolderApps is null)
            return;
        if (folder.FolderApps.Count == 0)
            section.Items.RemoveAt(index);
        else if (folder.FolderApps.Count == 1)
            section.Items[index] = new PinEntry { AppId = folder.FolderApps[0] };
    }

    private static PinEntry? Detach(string entryId)
    {
        foreach (var section in Model)
        {
            int index = section.Items.FindIndex(e => e.Id == entryId);
            if (index >= 0)
            {
                var entry = section.Items[index];
                section.Items.RemoveAt(index);
                return entry;
            }
        }
        return null;
    }

    private static PinSection? FindSection(string id) => Model.FirstOrDefault(s => s.Id == id);

    private static PinEntry? FindEntry(string id) => FindEntryWithSection(id).Entry;

    private static (PinSection? Section, PinEntry? Entry) FindEntryWithSection(string id)
    {
        foreach (var section in Model)
            if (section.Items.FirstOrDefault(e => e.Id == id) is { } entry)
                return (section, entry);
        return (null, null);
    }

    /// <summary>ID del elemento que corresponde a una app suelta en el diseño (para arrastrarla).</summary>
    public static string? EntryIdOf(string appId) =>
        Model.SelectMany(s => s.Items).FirstOrDefault(e => e.AppId == appId)?.Id;

    /// <summary>Posición de un elemento dentro de su sección.</summary>
    public static (string SectionId, int Index)? PositionOf(string entryId)
    {
        foreach (var section in Model)
        {
            int index = section.Items.FindIndex(e => e.Id == entryId);
            if (index >= 0)
                return (section.Id, index);
        }
        return null;
    }
}
