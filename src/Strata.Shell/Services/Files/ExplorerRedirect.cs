using System.IO;
using Strata.Shell.Services.Modules;

namespace Strata.Shell.Services.Files;

/// <summary>
/// Con Archivos elegido como explorador, lo que iría al Explorador de Windows desde la propia Strata UI
/// (una carpeta, "explorer.exe" con o sin carpeta, la app Explorador del menú Inicio, una carpeta
/// shell: conocida) se abre en Archivos sin pasar por Windows. Así no depende del reemplazo nativo
/// (que puede estar apagado) ni se ve el Explorador asomarse un instante.
/// </summary>
public static class ExplorerRedirect
{
    private const string ExplorerAppId = "Microsoft.Windows.Explorer";
    // "Este equipo": Archivos lo abre sin ruta.
    private const string ThisPc = "";

    /// <summary>True si lo abrió Archivos; false si hay que lanzarlo como siempre.</summary>
    /// <param name="target">Programa, carpeta o comando completo (si no se da <paramref name="arguments"/>).</param>
    public static bool TryOpen(string? target, string? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(target) || !OptionalModules.Files.ReplacesExplorer)
            return false;
        string file = target.Trim();
        if (arguments is null)
            (file, arguments) = Split(file);
        file = Environment.ExpandEnvironmentVariables(file.Trim().Trim('"'));

        string? path;
        if (IsExplorer(file) || file.Equals(ExplorerAppId, StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(@"shell:AppsFolder\" + ExplorerAppId, StringComparison.OrdinalIgnoreCase))
        {
            if (!TryFolderArgument(arguments, out path))
                return false;
        }
        else if (arguments.Length == 0 && Resolve(file) is { } folder)
            path = folder;
        else
            return false;
        if (OptionalModules.Files.Load() is null)
            return false;
        App.Current.OpenFiles(path == ThisPc ? null : path);
        return true;
    }

    private static bool IsExplorer(string file) =>
        Path.GetFileName(file) is { } name
        && (name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("explorer", StringComparison.OrdinalIgnoreCase));

    /// <summary>Argumentos de explorer.exe: nada, una carpeta, /select,archivo, /e,/n,/root… Falso si no se entiende.</summary>
    private static bool TryFolderArgument(string arguments, out string? path)
    {
        path = null;
        bool select = false;
        foreach (var raw in arguments.Split(',', StringSplitOptions.TrimEntries))
        {
            string part = raw.Trim('"').Trim();
            if (part.Length == 0 || part.Equals("/e", StringComparison.OrdinalIgnoreCase) || part.Equals("/n", StringComparison.OrdinalIgnoreCase)
                || part.Equals("/root", StringComparison.OrdinalIgnoreCase) || part.Equals("/separate", StringComparison.OrdinalIgnoreCase))
                continue;
            if (part.Equals("/select", StringComparison.OrdinalIgnoreCase))
            {
                select = true;
                continue;
            }
            if (path != null)
                return false;
            part = Environment.ExpandEnvironmentVariables(part);
            if (select && File.Exists(part))
                path = part;
            else if (Resolve(part) is { } folder)
                path = folder;
            else if (File.Exists(part))
                path = part;
            else
                return false;
        }
        return true;
    }

    /// <summary>Carpeta en disco o carpeta shell: conocida; null si no es una.</summary>
    private static string? Resolve(string text)
    {
        if (text.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            Environment.SpecialFolder? special = text[6..].ToLowerInvariant() switch
            {
                "desktop" => Environment.SpecialFolder.DesktopDirectory,
                "personal" or "documents" or "documentsfolder" => Environment.SpecialFolder.MyDocuments,
                "my pictures" or "picturesfolder" => Environment.SpecialFolder.MyPictures,
                "my music" or "musicfolder" => Environment.SpecialFolder.MyMusic,
                "my video" or "videosfolder" => Environment.SpecialFolder.MyVideos,
                "profile" => Environment.SpecialFolder.UserProfile,
                _ => null,
            };
            if (special is { } folder)
                return Environment.GetFolderPath(folder);
            return text[6..].ToLowerInvariant() switch
            {
                "downloads" => Places.Downloads,
                "mycomputerfolder" => ThisPc,
                "recyclebinfolder" => Places.RecycleBin,
                _ => null,
            };
        }
        if (text.Equals("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", StringComparison.OrdinalIgnoreCase))
            return ThisPc;
        try
        {
            return Path.IsPathFullyQualified(text) && Directory.Exists(text) ? text : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Programa y argumentos de un comando ("explorer C:\x", "\"C:\a b\" /s").</summary>
    private static (string File, string Arguments) Split(string command)
    {
        // Una carpeta con espacios escrita sin comillas es la carpeta entera, no un comando.
        if (Resolve(command.Trim('"')) != null)
            return (command, "");
        if (command.StartsWith('"'))
        {
            int end = command.IndexOf('"', 1);
            return end < 0 ? (command, "") : (command[1..end], command[(end + 1)..].Trim());
        }
        int space = command.IndexOf(' ');
        return space < 0 ? (command, "") : (command[..space], command[(space + 1)..].Trim());
    }
}
