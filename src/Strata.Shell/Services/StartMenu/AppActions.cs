using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Strata.Shell.Services.Localization;

namespace Strata.Shell.Services.StartMenu;

/// <summary>
/// Acciones del clic derecho sobre una app de Inicio que dependen de dónde está instalada:
/// abrir su ubicación, ejecutarla como administrador y desinstalarla.
/// </summary>
public static class AppActions
{
    /// <summary>App de la Tienda (o empaquetada): su ID es "Familia_editor!App".</summary>
    public static bool IsPackaged(StartApp app) => app.Id.Contains('!') && !app.Id.Contains('\\');

    private static readonly Dictionary<string, bool> RemovableFamilies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Se puede desinstalar: las apps empaquetadas que son parte de Windows ("Introducción", que es
    /// MicrosoftWindows.Client.CBS) no se dejan quitar (0x80073CFA), así que no se ofrece.
    /// </summary>
    public static bool CanUninstall(StartApp app)
    {
        if (!IsPackaged(app))
            return true;
        string family = app.Id[..app.Id.IndexOf('!')];
        if (RemovableFamilies.TryGetValue(family, out bool removable))
            return removable;
        try
        {
            var package = new Windows.Management.Deployment.PackageManager().FindPackagesForUser("", family).FirstOrDefault();
            removable = package is not null && package.SignatureKind != Windows.ApplicationModel.PackageSignatureKind.System;
        }
        catch (Exception ex)
        {
            Log.Error($"No se pudo leer el paquete de {app.Name}", ex);
            removable = true;
        }
        return RemovableFamilies[family] = removable;
    }

    /// <summary>El comando desinstala el navegador Edge (su setup.exe, no una app web suya).</summary>
    internal static bool IsEdgeUninstaller(string command) =>
        command.Contains(@"\Microsoft\Edge\Application\", StringComparison.OrdinalIgnoreCase)
        && command.Contains("setup.exe", StringComparison.OrdinalIgnoreCase)
        && !command.Contains("--uninstall-app-id", StringComparison.OrdinalIgnoreCase);

    /// <summary>Ejecutable (o archivo) al que apunta la app; null en apps empaquetadas o direcciones web.</summary>
    public static string? TargetPath(StartApp app) => TargetFor(app.Id, app.ExtraData, app.IsFile);

    // Leer el destino pide al Shell una propiedad del acceso directo: el panel de detalles de la
    // búsqueda lo consultaba varias veces en cada tecla. Se guarda hasta que cambia el catálogo.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> Targets = new(StringComparer.OrdinalIgnoreCase);

    internal static void ForgetTargets() => Targets.Clear();

    /// <summary>Destino de la app sin tocar su ShellItem: se puede llamar desde un hilo de fondo.</summary>
    internal static string? TargetFor(string id, ExtraApp? extraData, bool isFile)
    {
        if (Targets.TryGetValue(id, out var known))
            return known;
        var target = ReadTarget(id, extraData, isFile);
        Targets[id] = target;
        return target;
    }

    private static string? ReadTarget(string id, ExtraApp? extraData, bool isFile)
    {
        if (id.Contains('!') && !id.Contains('\\'))
            return null; // app empaquetada
        // Juego de Steam, Epic o GOG: su ejecutable principal (el del ícono).
        // Acceso directo (del escritorio o una herramienta de Windows): su destino.
        if (extraData is { } shortcut && shortcut.Id.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            return ReadString(shortcut.Id, LinkTargetParsingPath) is { } target && Path.IsPathFullyQualified(target) && File.Exists(target)
                ? target
                : null;
        if (extraData is { } extra)
            return extra.IconSource.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(extra.IconSource)
                ? extra.IconSource
                : null;
        if (isFile && !id.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            return File.Exists(id) ? id : null;
        var path = ReadString(isFile ? id : "shell:AppsFolder\\" + id, LinkTargetParsingPath);
        return path != null && Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
    }

    /// <summary>Acceso directo del menú Inicio con el mismo nombre que la app (como "Abrir ubicación" de Windows).</summary>
    public static string? ShortcutPath(StartApp app)
    {
        if (app.IsFile || app.ExtraData is not null)
            return app.Id.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(app.Id) ? app.Id : null;
        return Shortcuts().TryGetValue(app.Name, out var path) && File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Archivo del ícono del acceso directo de Inicio de la app: el que fija o, si no fija uno, su .exe
    /// (null si no hay, no existe o es otro ícono del archivo que el primero).
    /// </summary>
    internal static string? ShortcutIconFile(StartApp app)
    {
        if (ShortcutPath(app) is not { } lnk)
            return null;
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic link = shell.CreateShortcut(lnk);
            string location = link.IconLocation; // "ruta,índice"
            int comma = location.LastIndexOf(',');
            if (comma >= 0 && location[(comma + 1)..].Trim() is not ("0" or ""))
                return null; // shortcut: solo se extrae el primer ícono del archivo; otro índice queda en la caché de Windows
            var file = Environment.ExpandEnvironmentVariables(comma >= 0 ? location[..comma] : location);
            string target = link.TargetPath;
            if (file.Length == 0 && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                file = target;
            return file.Length > 0 && File.Exists(file) ? file : null;
        }
        catch (Exception ex)
        {
            Log.Error($"No se pudo leer el ícono de {lnk}", ex);
            return null;
        }
    }

    private static Dictionary<string, string>? _shortcuts;
    private static DateTime _shortcutsAt;

    /// <summary>Accesos directos de Inicio por nombre; se vuelven a leer si tienen más de un minuto.</summary>
    private static readonly object ShortcutsLock = new();

    // Se lee también desde hilos de fondo (íconos de StartApp).
    // Pasado el minuto se entrega la lista que hay y se vuelve a leer en segundo plano: recorrer
    // las carpetas de Inicio en el hilo de la interfaz trababa la búsqueda.
    private static Dictionary<string, string> Shortcuts()
    {
        lock (ShortcutsLock)
        {
            if (_shortcuts is null)
                return ReadShortcuts();
            if (DateTime.UtcNow - _shortcutsAt >= TimeSpan.FromMinutes(1) && !_refreshingShortcuts)
            {
                _refreshingShortcuts = true;
                Task.Run(() =>
                {
                    lock (ShortcutsLock)
                    {
                        _refreshingShortcuts = false;
                        ReadShortcuts();
                    }
                });
            }
            return _shortcuts;
        }
    }

    private static bool _refreshingShortcuts;

    private static Dictionary<string, string> ReadShortcuts()
    {
        var map = new Dictionary<string, string>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var root in StartMenuFolders())
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                    map.TryAdd(Path.GetFileNameWithoutExtension(file), file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        _shortcutsAt = DateTime.UtcNow;
        return _shortcuts = map;
    }

    private static IEnumerable<string> StartMenuFolders() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
    ];

    /// <summary>Hay un archivo que mostrar (las apps de la Tienda no tienen: como en Windows, no la ofrecen).</summary>
    public static bool CanOpenLocation(StartApp app) => app.IsFile || TargetPath(app) != null || ShortcutPath(app) != null;

    /// <summary>Cómo abrir una ventana privada si la app es un navegador conocido.</summary>
    public static (string Label, string Argument)? PrivateWindow(StartApp app) =>
        app.IsFile && !app.Id.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? null : WebApps.WebSites.PrivateWindow(TargetPath(app));

    public static void OpenPrivateWindow(StartApp app)
    {
        if (TargetPath(app) is not { } exe || WebApps.WebSites.PrivateWindow(exe) is not { } privateWindow)
            return;
        LaunchPlacement.Remember();
        try
        {
            Process.Start(new ProcessStartInfo(exe, privateWindow.Argument) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log.Error($"No se pudo abrir la ventana privada de {app.Name}", ex);
        }
    }

    public static bool CanRunAsAdmin(StartApp app) =>
        TargetPath(app) is { } path && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    public static void OpenLocation(StartApp app)
    {
        // Un archivo o carpeta anclado se muestra seleccionado en su carpeta.
        var path = app.IsFile ? app.Id : ShortcutPath(app) ?? TargetPath(app);
        if (path is null)
            return;
        StartMenuService.OpenPath(path, select: true);
    }

    /// <summary>
    /// Abre la app pidiendo permiso de administrador (UAC). Con el acceso directo se conservan sus
    /// argumentos y carpeta de trabajo.
    /// </summary>
    public static void RunAsAdmin(StartApp app)
    {
        var path = ShortcutPath(app) is { } lnk && TargetPath(app) != null ? lnk : TargetPath(app);
        if (path is null)
            return;
        LaunchPlacement.Remember();
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas" })?.Dispose();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // El usuario canceló el diálogo de UAC.
        }
    }

    /// <summary>
    /// Desinstala: las apps empaquetadas se quitan directamente (tras confirmar); las de escritorio
    /// abren su desinstalador, o la lista de programas de Windows si no se encuentra.
    /// </summary>
    public static async Task UninstallAsync(StartApp app)
    {
        if (IsPackaged(app))
        {
            if (!await Strata.Shell.Controls.StrataDialog.ConfirmAsync(null, Loc.T("Desinstalar"),
                    Loc.F("Se desinstalará {0} y sus datos.", app.Name),
                    Loc.T("Desinstalar")))
                return;
            await RemovePackageAsync(app);
            StartMenuService.Refresh();
            return;
        }

        // App web de un navegador (Brave, Chrome, Edge): su ejecutable es el del navegador, así que
        // buscar por carpeta daba con el desinstalador del navegador entero.
        // (las apps web no se elevan: el que las quita es el navegador, que no debe correr como administrador).
        var entry = WebAppId(app) is { } webApp
            ? WebAppUninstaller(app, webApp) is { } webCommand ? new UninstallEntry(webCommand, Elevate: false) : null
            : FindUninstaller(app);
        // Edge no se deja quitar con su desinstalador a secas (ver EdgeRemover): va por el proceso elevado.
        if (entry != null && IsEdgeUninstaller(entry.Command))
        {
            await UninstallEdgeAsync();
            return;
        }
        if (entry != null)
        {
            string command = MsiUninstall(entry.Command);
            Log.Info($"Desinstalando {app.Name}{(entry.Elevate ? " (como administrador)" : "")}: {command}");
            var (file, args) = SplitCommand(command);
            try
            {
                // Como administrador de entrada: muchos desinstaladores lo piden igual y, si se relanzan
                // elevados, el proceso que se espera abajo termina antes de que quiten la app.
                var info = new ProcessStartInfo(file, args) { UseShellExecute = true };
                if (entry.Elevate)
                    info.Verb = "runas";
                using var process = Process.Start(info);
                // Al terminar el desinstalador se vuelve a leer el catálogo (no siempre se nota el cambio solo).
                if (process != null)
                    _ = process.WaitForExitAsync().ContinueWith(_ =>
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(StartMenuService.Refresh));
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
            }
            return;
        }
        Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true })?.Dispose();
    }

    private static async Task UninstallEdgeAsync()
    {
        if (!await Strata.Shell.Controls.StrataDialog.ConfirmAsync(null, Loc.T("Desinstalar Edge"),
                Loc.T("Se quitará Microsoft Edge de este equipo para todos los usuarios. Si Windows no lo permite en tu región, se desactiva: sin accesos directos ni procesos en segundo plano. Los enlaces se abrirán con tu navegador predeterminado."),
                Loc.T("Desinstalar")))
            return;
        int code = await Tweaks.Elevation.RunSelfAsync(Tweaks.EdgeRemover.Arg);
        if (code == Tweaks.Elevation.Cancelled)
            return;
        StartMenuService.Refresh();
        if (!Tweaks.EdgeRemover.IsInstalled)
        {
            Tweaks.TweakEngine.Backup.AddRemovedApps(["Microsoft Edge"]);
            return;
        }
        await Strata.Shell.Controls.StrataDialog.ShowAsync(null, Loc.T("Desinstalar Edge"),
            Tweaks.EdgeRemover.IsDisabled
                ? Loc.T("Windows no deja desinstalar Edge en tu región, así que se desactivó: ya no sale en Inicio ni corre en segundo plano. Se restaura en el Hub, en Apps preinstaladas.")
                : Loc.T("Windows no dejó quitar Edge. Puede que una actualización lo esté usando: reinicia e inténtalo de nuevo."),
            Loc.T("Cerrar"));
    }

    // ── Apps web de navegadores Chromium ────────────────────────────────────

    /// <summary>
    /// ID de la app web (32 letras a–p) si la app es una app web de un navegador Chromium: su
    /// AppUserModelID lleva "_crx_ID" y su acceso directo, "--app-id=ID".
    /// </summary>
    internal static string? WebAppId(StartApp app)
    {
        if (CrxId(app.Id) is { } fromId)
            return fromId;
        if (app.IsExtra || IsPackaged(app))
            return null;
        var lnk = ShortcutPath(app);
        string? arguments = lnk != null ? ReadString(lnk, LinkArguments) : null;
        return AppIdArgument(arguments);
    }

    internal static string? CrxId(string id)
    {
        int at = id.IndexOf("_crx_", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return null;
        var rest = id[(at + 5)..];
        return rest.Length >= 32 && rest[..32].All(c => c is >= 'a' and <= 'p') ? rest[..32] : null;
    }

    internal static string? AppIdArgument(string? arguments)
    {
        if (arguments is null)
            return null;
        var match = System.Text.RegularExpressions.Regex.Match(arguments, @"--app-id=([a-p]{32})\b");
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// La entrada de "Programas y características" que el navegador registró para la app web
    /// (UninstallString con "--uninstall-app-id=ID"). Si no hay, se le pide al navegador mismo que
    /// la quite (muestra su confirmación); nunca el desinstalador del navegador.
    /// </summary>
    private static string? WebAppUninstaller(StartApp app, string appId)
    {
        foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Default), (RegistryHive.LocalMachine, RegistryView.Registry64) })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view).OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (root is null)
                continue;
            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                if (key?.GetValue("UninstallString") is string command
                    && command.Contains("--uninstall-app-id=" + appId, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(SplitCommand(command).File))
                    return command;
            }
        }
        // El navegador del acceso directo (chrome_proxy.exe o brave_proxy.exe está junto al navegador).
        if (TargetPath(app) is not { } target || Path.GetDirectoryName(target) is not { } folder)
            return null;
        var browser = Directory.EnumerateFiles(folder, "*.exe")
            .FirstOrDefault(f => Path.GetFileName(f).ToLowerInvariant() is "brave.exe" or "chrome.exe" or "msedge.exe" or "vivaldi.exe" or "opera.exe");
        if (browser is null)
            return null;
        var lnk = ShortcutPath(app);
        string profile = (lnk != null ? ReadString(lnk, LinkArguments) : null) is { } args
                         && System.Text.RegularExpressions.Regex.Match(args, "--profile-directory=(\"[^\"]+\"|\\S+)") is { Success: true } m
            ? m.Groups[1].Value
            : "Default";
        return $"\"{browser}\" --profile-directory={profile} --uninstall-app-id={appId}";
    }

    private static async Task RemovePackageAsync(StartApp app)
    {
        string family = app.Id[..app.Id.IndexOf('!')];
        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            var package = manager.FindPackagesForUser("", family).FirstOrDefault();
            if (package is null)
                return;
            Log.Info($"Desinstalando el paquete {package.Id.FullName}");
            await manager.RemovePackageAsync(package.Id.FullName);
        }
        catch (Exception ex)
        {
            Log.Error($"No se pudo desinstalar {app.Name}", ex);
            await Strata.Shell.Controls.StrataDialog.ShowAsync(null, Loc.T("Desinstalar"),
                Loc.F("Windows no permitió desinstalar {0}.", app.Name),
                Loc.T("Cerrar"));
        }
    }

    /// <summary>
    /// Entrada de "Programas y características" de la app: por nombre, o porque su ejecutable
    /// está dentro de la carpeta de instalación o es su ícono.
    /// </summary>
    internal static UninstallEntry? FindUninstaller(StartApp app)
    {
        string? target = TargetPath(app);
        // Lanzador de apps web de un navegador: la carpeta es la del navegador y su desinstalador
        // quitaría el navegador entero.
        if (target != null && Path.GetFileName(target).EndsWith("_proxy.exe", StringComparison.OrdinalIgnoreCase))
            return null;
        string? targetDir = target != null ? Path.GetDirectoryName(target) : null;
        UninstallEntry? best = null;
        int bestScore = 0;
        foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Default), (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32) })
        {
            // Instalada para todos los usuarios: su desinstalador necesita administrador. Una de solo
            // este usuario también se abre elevada si la cuenta es administradora (con otra cuenta
            // de administrador quitaría la app del perfil de esa otra cuenta).
            bool elevate = hive == RegistryHive.LocalMachine || CanElevateAsSelf.Value;
            using var root = RegistryKey.OpenBaseKey(hive, view).OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (root is null)
                continue;
            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                if (key?.GetValue("UninstallString") is not string command || string.IsNullOrWhiteSpace(command))
                    continue;
                int score = UninstallScore(app.Name, targetDir, target,
                    key.GetValue("DisplayName") as string, key.GetValue("InstallLocation") as string, key.GetValue("DisplayIcon") as string);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new UninstallEntry(command, elevate);
                }
            }
        }
        return best;
    }

    internal static int UninstallScore(string appName, string? targetDir, string? target, string? displayName, string? installLocation, string? displayIcon)
    {
        // DisplayIcon suele ser "C:\ruta\app.exe",0: primero se separa el índice y luego las comillas.
        if (target != null && displayIcon != null && displayIcon.Split(',')[0].Trim().Trim('"').Equals(target, StringComparison.OrdinalIgnoreCase))
            return 4;
        if (targetDir != null && !string.IsNullOrWhiteSpace(installLocation)
            && targetDir.StartsWith(installLocation.Trim('"').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return 3;
        if (displayName is null)
            return 0;
        if (displayName.Equals(appName, StringComparison.CurrentCultureIgnoreCase))
            return 2;
        return displayName.StartsWith(appName + " ", StringComparison.CurrentCultureIgnoreCase) ? 1 : 0;
    }

    /// <summary>Comando de desinstalación y si se abre como administrador.</summary>
    internal sealed record UninstallEntry(string Command, bool Elevate);

    /// <summary>
    /// La cuenta es administradora (con UAC, su sesión normal es la limitada): elevar sigue siendo ella
    /// misma. Una cuenta estándar elevaría como otra cuenta.
    /// </summary>
    private static readonly Lazy<bool> CanElevateAsSelf = new(() =>
    {
        if (Tweaks.Elevation.IsAdmin)
            return true;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!GetTokenInformation(identity.Token, TokenElevationTypeClass, out int type, sizeof(int), out _))
            return false;
        return type == TokenElevationTypeLimited;
    });

    private const int TokenElevationTypeClass = 18;
    private const int TokenElevationTypeLimited = 3;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);

    /// <summary>
    /// Muchas entradas de MSI traen "MsiExec.exe /I{código}", que abre el asistente de modificar o
    /// reparar: con /X va directo a desinstalar.
    /// </summary>
    internal static string MsiUninstall(string command)
    {
        var (file, args) = SplitCommand(command);
        if (!Path.GetFileName(file).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)
            && !Path.GetFileName(file).Equals("msiexec", StringComparison.OrdinalIgnoreCase))
            return command;
        var match = System.Text.RegularExpressions.Regex.Match(args, @"^/I\s*(\{[0-9A-Fa-f-]{36}\})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? $"{file} /X{match.Groups[1].Value}" : command;
    }

    /// <summary>Separa "C:\Ruta con espacios\uninst.exe" /S en archivo y argumentos.</summary>
    internal static (string File, string Args) SplitCommand(string command)
    {
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            int end = command.IndexOf('"', 1);
            if (end > 0)
                return (command[1..end], command[(end + 1)..].Trim());
        }
        int exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe > 0)
            return (command[..(exe + 4)], command[(exe + 4)..].Trim());
        int space = command.IndexOf(' ');
        return space > 0 ? (command[..space], command[(space + 1)..]) : (command, "");
    }

    // ── Propiedades del shell ───────────────────────────────────────────────

    private static readonly PropertyKey LinkTargetParsingPath = new(new Guid("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25"), 2);
    private static readonly PropertyKey LinkArguments = new(new Guid("436F2667-14E2-4FEB-B30A-146C53B5B674"), 100);
    private static readonly PropertyKey AppUserModelId = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);

    /// <summary>Destino, argumentos y AppUserModelID de un acceso directo (null lo que no tenga).</summary>
    internal static (string? Target, string? Arguments, string? AppId) ReadShortcut(string lnk) =>
        (ReadString(lnk, LinkTargetParsingPath), ReadString(lnk, LinkArguments), ReadString(lnk, AppUserModelId));

    private static string? ReadString(string parsingName, PropertyKey key)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreFromParsingName(parsingName, IntPtr.Zero, 0, ref iid, out var store) != 0)
            return null;
        try
        {
            if (store.GetValue(ref key, out var value) != 0)
                return null;
            try
            {
                return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null; // VT_LPWSTR
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PropertyKey(Guid FormatId, uint PropertyId);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bindContext, int flags, ref Guid iid, out IPropertyStore store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
