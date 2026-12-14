using System.IO;

namespace Strata.Shell.Services.StartMenu;

/// <summary>
/// Accesos directos de apps web de Chromium (Brave, Chrome, Edge, Vivaldi…) cuya app ya se
/// desinstaló. A veces el navegador quita la app y deja su acceso directo en Inicio o en el
/// escritorio. Entonces sigue en "Todas las apps" y Strata UI la daba por instalada (y su anclado
/// no se iba). Una app web está instalada si su perfil tiene la carpeta
/// "Web Applications\Manifest Resources\ID".
/// </summary>
internal static class OrphanWebApps
{
    // Un acceso directo recién creado puede llegar antes que la carpeta de la app (instalación en curso).
    private static readonly TimeSpan MinAge = TimeSpan.FromMinutes(2);

    private static int _sweeping;

    /// <summary>
    /// Borra los accesos directos huérfanos (en segundo plano) y quita de Inicio y de la barra los
    /// anclados de esas apps. Borrar el acceso directo hace que el catálogo se vuelva a leer.
    /// </summary>
    internal static void SweepAsync()
    {
        if (Interlocked.Exchange(ref _sweeping, 1) == 1)
            return;
        Task.Run(() =>
        {
            try
            {
                var removed = Sweep();
                if (removed.Count > 0)
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => PinCleanup.RemoveUninstalled(removed));
            }
            catch (Exception ex)
            {
                Log.Error("No se pudieron revisar los accesos directos de apps web", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _sweeping, 0);
            }
        });
    }

    /// <summary>Borra los huérfanos y devuelve el AppUserModelID de cada app quitada.</summary>
    private static List<string> Sweep()
    {
        var removed = new List<string>();
        var now = DateTime.Now;
        foreach (var root in Folders())
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var lnk in files)
            {
                try
                {
                    if (now - File.GetLastWriteTime(lnk) < MinAge)
                        continue;
                    var (target, arguments, appId) = AppActions.ReadShortcut(lnk);
                    if (!IsOrphan(target, arguments, Directory.Exists))
                        continue;
                    File.Delete(lnk);
                    Log.Info($"Acceso directo de una app web desinstalada, se borra: {lnk}");
                    if (!string.IsNullOrEmpty(appId))
                        removed.Add(appId);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Uno de todos los usuarios sin permiso de administrador: se deja.
                }
            }
        }
        return removed;
    }

    private static IEnumerable<string> Folders() =>
        new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.DesktopDirectory }
            .Select(Environment.GetFolderPath)
            .Where(f => f.Length > 0 && Directory.Exists(f));

    /// <summary>
    /// El acceso directo abre una app web (--app-id) de un navegador cuyo perfil existe pero ya no
    /// tiene esa app. Sin perfil o sin la carpeta de apps no se decide nada (no se borra).
    /// </summary>
    internal static bool IsOrphan(string? target, string? arguments, Func<string, bool> directoryExists)
    {
        if (AppActions.AppIdArgument(arguments) is not { } appId || UserDataFor(target) is not { } userData)
            return false;
        var match = System.Text.RegularExpressions.Regex.Match(arguments!, "--profile-directory=(\"[^\"]+\"|\\S+)");
        string profile = match.Success ? match.Groups[1].Value.Trim('"') : "Default";
        var resources = Path.Combine(userData, profile, "Web Applications", "Manifest Resources");
        return directoryExists(resources) && !directoryExists(Path.Combine(resources, appId));
    }

    /// <summary>
    /// Carpeta "User Data" del navegador del acceso directo: el ejecutable está en
    /// "…\Fabricante\Navegador\Application" (en Archivos de programa o en AppData\Local) y sus perfiles,
    /// en "AppData\Local\Fabricante\Navegador\User Data".
    /// </summary>
    internal static string? UserDataFor(string? target) => UserDataFor(target,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
         Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)]);

    internal static string? UserDataFor(string? target, string localAppData, IEnumerable<string> installRoots)
    {
        if (string.IsNullOrEmpty(target) || Path.GetDirectoryName(target) is not { } folder
            || !Path.GetFileName(folder).Equals("Application", StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(folder) is not { } browser)
            return null;
        foreach (var root in installRoots.Where(r => r.Length > 0))
        {
            var prefix = root.TrimEnd('\\') + "\\";
            if (browser.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && browser.Length > prefix.Length)
                return Path.Combine(localAppData, browser[prefix.Length..], "User Data");
        }
        return null;
    }

    /// <summary>Carpetas de apps web de cada perfil de los navegadores instalados (para vigilarlas).</summary>
    internal static IEnumerable<string> ResourceFolders()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var browser in new[] { @"BraveSoftware\Brave-Browser", @"Google\Chrome", @"Microsoft\Edge", "Vivaldi", "Chromium" })
        {
            var userData = Path.Combine(local, browser, "User Data");
            if (!Directory.Exists(userData))
                continue;
            string[] profiles;
            try
            {
                profiles = Directory.GetDirectories(userData);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var profile in profiles)
            {
                var resources = Path.Combine(profile, "Web Applications", "Manifest Resources");
                if (Directory.Exists(resources))
                    yield return resources;
            }
        }
    }
}
