using System.Globalization;
using System.IO;
using System.Text;
using Strata.Shell.Services.Localization;

namespace Strata.Shell.Services.Files;

/// <summary>Cómo cambiar varios nombres: uno nuevo con número, o buscar y reemplazar dentro del que tienen.</summary>
public sealed record BatchRenameRule
{
    /// <summary>
    /// Nombre nuevo: "#" es el número (tantas cifras como "#" seguidas) y "*", el nombre que tenía. Sin
    /// ninguno de los dos se agrega el número al final. Null: buscar y reemplazar.
    /// </summary>
    public string? Pattern { get; init; }
    public int Start { get; init; } = 1;
    public string Find { get; init; } = "";
    public string Replace { get; init; } = "";
}

/// <summary>Lo que va a pasar con un archivo o carpeta; <see cref="Error"/> null si se puede.</summary>
public sealed record BatchRenameItem(string Path, bool IsFolder, string NewName, string? Error)
{
    public string OldName => System.IO.Path.GetFileName(Path);
    public string NewPath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, NewName);
    public bool Changes => NewName != OldName;
}

/// <summary>Cambiar el nombre de varios archivos a la vez (Archivos › F2 con varios elegidos). La extensión no se toca.</summary>
public static class BatchRename
{
    /// <summary>Los nombres nuevos, en el orden en que llegan; <paramref name="exists"/> dice si una ruta ya está ocupada.</summary>
    public static List<BatchRenameItem> Plan(IReadOnlyList<(string Path, bool IsFolder)> items, BatchRenameRule rule, Func<string, bool>? exists = null)
    {
        exists ??= p => File.Exists(p) || Directory.Exists(p);
        var planned = items.Select((item, i) => new BatchRenameItem(item.Path, item.IsFolder, NewName(item.Path, item.IsFolder, rule, rule.Start + i), null)).ToList();
        var sources = new HashSet<string>(items.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
        var repeated = planned.GroupBy(p => p.NewPath, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return planned.Select(p => p with
        {
            Error = p.NewName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? Loc.T("El nombre no puede llevar \\ / : * ? \" < > |")
                : StemOf(p.NewName, p.IsFolder).Trim().Length == 0 || p.NewName.EndsWith('.') || p.NewName.EndsWith(' ')
                    ? Loc.T("El nombre no puede estar vacío ni terminar en punto o espacio.")
                : repeated.Contains(p.NewPath) ? Loc.T("Nombre repetido")
                // Ocupado por uno que también se renombra no es problema: Apply los cambia en dos pasos.
                : p.Changes && !sources.Contains(p.NewPath) && exists(p.NewPath) ? Loc.T("Ya existe")
                : null,
        }).ToList();
    }

    private static string StemOf(string name, bool folder) => folder ? name : Path.GetFileNameWithoutExtension(name);

    private static string NewName(string path, bool folder, BatchRenameRule rule, int number)
    {
        string name = Path.GetFileName(path), stem = StemOf(name, folder);
        // Un archivo como ".gitignore" es todo extensión: se trata como nombre.
        if (stem.Length == 0)
            stem = name;
        string extension = name[stem.Length..];
        if (rule.Pattern is null)
            return (rule.Find.Length == 0 ? stem : stem.Replace(rule.Find, rule.Replace, StringComparison.CurrentCultureIgnoreCase)) + extension;

        string pattern = rule.Pattern.Trim();
        if (pattern.Length == 0)
            return name;
        if (!pattern.Contains('#') && !pattern.Contains('*'))
            pattern += " #";
        var result = new StringBuilder();
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '*')
                result.Append(stem);
            else if (pattern[i] == '#')
            {
                int digits = 1;
                while (i + 1 < pattern.Length && pattern[i + 1] == '#')
                    (digits, i) = (digits + 1, i + 1);
                result.Append(number.ToString("D" + digits, CultureInfo.InvariantCulture));
            }
            else
                result.Append(pattern[i]);
        }
        return result + extension;
    }

    /// <summary>
    /// Renombra. Los que ocupan un nombre que necesita otro del grupo (a→b, b→a, 1→2→3) pasan primero a uno
    /// temporal. Lo que falla queda como estaba. Devuelve lo hecho (de, a) y el primer error.
    /// </summary>
    public static (List<(string From, string To, bool IsFolder)> Done, string? Error) Apply(IReadOnlyList<BatchRenameItem> plan)
    {
        var changes = plan.Where(p => p.Error is null && p.Changes).ToList();
        var targets = changes.Select(p => p.NewPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = new List<(BatchRenameItem Item, string Now)>();
        var done = new List<(string, string, bool)>();
        string? error = null;
        foreach (var item in changes)
        {
            // Ocupa el nombre que necesita otro (cambiar solo mayúsculas no cuenta: es el suyo).
            bool inTheWay = targets.Contains(item.Path) && !item.NewPath.Equals(item.Path, StringComparison.OrdinalIgnoreCase);
            string now = item.Path;
            if (inTheWay)
            {
                string temporary = "~strata-" + Guid.NewGuid().ToString("N")[..12];
                if (FileOperations.Rename(item.Path, temporary, item.IsFolder) is { } failed)
                {
                    error ??= $"{item.OldName}: {failed}";
                    continue;
                }
                now = Path.Combine(Path.GetDirectoryName(item.Path)!, temporary);
            }
            pending.Add((item, now));
        }
        foreach (var (item, now) in pending)
        {
            if (FileOperations.Rename(now, item.NewName, item.IsFolder) is not { } failed)
            {
                done.Add((item.Path, item.NewPath, item.IsFolder));
                continue;
            }
            error ??= $"{item.OldName}: {failed}";
            // De vuelta a su nombre; si justo lo ocupó otro del grupo, a uno libre, nunca el temporal.
            if (now != item.Path && FileOperations.Rename(now, item.OldName, item.IsFolder) is not null)
            {
                string free = Path.GetFileName(FreeName(item.Path, item.IsFolder));
                if (FileOperations.Rename(now, free, item.IsFolder) is null)
                    done.Add((item.Path, Path.Combine(Path.GetDirectoryName(item.Path)!, free), item.IsFolder));
            }
        }
        return (done, error);
    }

    private static string FreeName(string path, bool folder)
    {
        string name = Path.GetFileName(path), stem = StemOf(name, folder), extension = name[stem.Length..], parent = Path.GetDirectoryName(path)!;
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(parent, $"{stem} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }
}
