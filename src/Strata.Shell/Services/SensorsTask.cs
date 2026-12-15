using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace Strata.Shell.Services;

/// <summary>
/// Permiso de administrador una sola vez para las lecturas avanzadas: la primera vez (con UAC) se
/// crea una tarea programada del usuario con privilegios elevados; después Strata UI la inicia sin
/// preguntar. La tarea no ejecuta el Strata UI instalado en la carpeta del usuario (cualquier programa
/// sin permisos podría reemplazarlo y obtener administrador): usa una copia en
/// %ProgramFiles%\StrataUI\Lecturas, donde solo escriben administradores. Al actualizar Strata UI la copia
/// vieja se sigue usando mientras hable el mismo <see cref="Protocol"/>; el instalador elevado la renueva.
/// </summary>
public static class SensorsTask
{
    public const string InstallArg = "--install-sensors-task";
    public const string RemoveArg = "--remove-sensors-task";
    public const string TaskArg = "--sensors-task";

    private static readonly Regex Sid = new(@"^S-1-5-21(-\d+){3,4}$");

    public static string UserSid => WindowsIdentity.GetCurrent().User?.Value ?? "";

    /// <summary>Nombre de la tarea (una por usuario).</summary>
    public static string TaskName(string sid) => $"StrataUI lecturas avanzadas ({ShortHash(sid)})";

    /// <summary>Tubería fija por usuario: la tarea no puede recibir argumentos nuevos cada vez.</summary>
    public static string PipeName(string sid) => "StrataUI-sensors-" + ShortHash(sid, 32);

    private static string ShortHash(string text, int length = 8) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..length];

    /// <summary>Carpeta de la copia protegida (solo se usa si Strata UI está instalado en la carpeta del usuario).</summary>
    public static string CopyFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "StrataUI", "Lecturas");

    // Cuando se llamaba WINX (hasta la 1.3): su tarea y su copia protegida se quitan al renovar.
    private static string LegacyTaskName(string sid) => $"WINX lecturas avanzadas ({ShortHash(sid)})";

    private static string LegacyCopyFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WINX", "Lecturas");

    /// <summary>
    /// Strata UI ya está en Archivos de programa (instalado para todos los usuarios): esa carpeta solo la
    /// cambian administradores, así que la tarea puede usarlo tal cual.
    /// </summary>
    internal static bool InstalledProtected =>
        IsUnder(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))
        && !IsUnder(AppContext.BaseDirectory, CopyFolder);

    private static bool IsUnder(string path, string folder) =>
        Path.GetFullPath(path).TrimEnd('\\').StartsWith(Path.GetFullPath(folder).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lo que ejecuta la tarea: Strata UI mismo si está protegido; si no, su copia.</summary>
    private static string ProtectedExe => InstalledProtected
        ? Path.Combine(AppContext.BaseDirectory, "StrataUI.exe")
        : Path.Combine(CopyFolder, "StrataUI.exe");

    /// <summary>La tarea existe y su copia es de esta versión de Strata UI (si no, hay que renovarla con UAC).</summary>
    public static bool IsReady()
    {
        try
        {
            // Misma versión completa (incluye el commit) y el mismo StrataUI.dll: una copia de otra
            // compilación se renueva (dos compilaciones del mismo commit tienen la misma versión).
            if (!File.Exists(ProtectedExe)
                || AppVersionIn(Path.GetDirectoryName(ProtectedExe)!) != AppVersionIn(AppContext.BaseDirectory)
                || !SameFile(Path.Combine(Path.GetDirectoryName(ProtectedExe)!, "StrataUI.dll"),
                             Path.Combine(AppContext.BaseDirectory, "StrataUI.dll")))
                return false;
            // El módulo de lecturas en la copia protegida: el mismo que el instalado, o ninguno si se quitó.
            string protectedModule = Path.Combine(Modules.SensorsModule.ProtectedFolder, Modules.SensorsModule.DllName);
            if (Modules.OptionalModules.Sensors.SourceFolder is { } source
                    ? !SameFile(protectedModule, Path.Combine(source, Modules.SensorsModule.DllName))
                    : File.Exists(protectedModule))
                return false;
            // La tarea tiene que ejecutar ese mismo archivo: si Strata UI cambió de carpeta (por
            // ejemplo de Archivos de programa\WINX a ...\StrataUI), apunta a uno que ya no existe.
            return TaskCommand(UserSid) is { } command
                   && Path.GetFullPath(command).Equals(Path.GetFullPath(ProtectedExe), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Versión de lo que hablan Strata UI y el proceso de lecturas por la tubería. Mientras no cambie,
    /// una copia protegida de otra versión sirve igual y no hace falta pedir UAC tras actualizar o
    /// compilar. Subirla solo si el proceso elevado viejo ya no entendería al Strata UI nuevo.
    /// </summary>
    internal const int Protocol = 1;

    private const string ProtocolFile = "sensors-protocol.txt";

    /// <summary>
    /// La tarea sirve aunque sea de otra versión: ejecuta un Strata UI de una carpeta que solo cambian
    /// administradores, que habla el mismo protocolo y (si se usa el módulo) tiene su módulo protegido.
    /// Solo se renueva con UAC si falta algo de eso; el instalador elevado la deja al día igual.
    /// </summary>
    public static bool IsUsable()
    {
        try
        {
            if (IsReady())
                return true;
            if (TaskCommand(UserSid) is not { } command || !File.Exists(command)
                || !IsUnder(command, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)))
                return false;
            // Sin el archivo: copias de antes de que existiera, que hablan el protocolo 1.
            string file = Path.Combine(Path.GetDirectoryName(command)!, ProtocolFile);
            int protocol = File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), out int p) ? p : 1;
            if (protocol != Protocol)
                return false;
            if (Modules.OptionalModules.Sensors.SourceFolder != null
                && !File.Exists(Path.Combine(Modules.SensorsModule.ProtectedFolder, Modules.SensorsModule.DllName)))
                return false;
            if (!_loggedOther)
            {
                _loggedOther = true;
                Log.Info($"Lecturas avanzadas: se usa la copia protegida de la versión {AppVersionIn(Path.GetDirectoryName(command)!)} (sin pedir permiso)");
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool _loggedOther;

    /// <summary>
    /// Versión completa de Strata UI en esa carpeta, de StrataUI.dll: el StrataUI.exe publicado
    /// (self-contained) sale sin versión, y compararla con la del módulo nunca coincidía.
    /// </summary>
    private static string? AppVersionIn(string folder)
    {
        string dll = Path.Combine(folder, "StrataUI.dll");
        return File.Exists(dll) ? FileVersionInfo.GetVersionInfo(dll).ProductVersion : null;
    }

    /// <summary>Mismo tamaño y fecha (la copia conserva la fecha del original).</summary>
    private static bool SameFile(string a, string b)
    {
        var x = new FileInfo(a);
        var y = new FileInfo(b);
        return x.Exists && y.Exists && x.Length == y.Length && x.LastWriteTimeUtc == y.LastWriteTimeUtc;
    }

    /// <summary>Crea o renueva la tarea (pide UAC). Devuelve false si se canceló o falló.</summary>
    public static async Task<bool> InstallAsync()
    {
        // La carpeta del módulo Lecturas avanzadas (si está): el proceso elevado la copia a la protegida.
        int code = Modules.OptionalModules.Sensors.SourceFolder is { } module
            ? await Tweaks.Elevation.RunSelfAsync(InstallArg, UserSid, module)
            : await Tweaks.Elevation.RunSelfAsync(InstallArg, UserSid);
        if (code != 0)
            Log.Info($"No se creó la tarea de lecturas avanzadas (código {code})");
        return code == 0;
    }

    /// <summary>Inicia el proceso de lecturas con la tarea (sin UAC).</summary>
    public static bool Run() => RunSchtasks($"/Run /TN \"{TaskName(UserSid)}\"") == 0;

    /// <summary>Quita la tarea y la copia (pide UAC).</summary>
    public static Task<int> RemoveAsync() => Tweaks.Elevation.RunSelfAsync(RemoveArg, UserSid);

    // ── Proceso elevado ─────────────────────────────────────────────────────

    /// <summary>
    /// StrataUI.exe --install-sensors-task &lt;SID&gt; [módulo]: copia Strata UI a la carpeta protegida y crea
    /// la tarea para ese usuario (con su SID: si quien acepta UAC es otra cuenta de administrador, la
    /// tarea igual queda para el usuario de Strata UI). Con la carpeta del módulo Lecturas avanzadas,
    /// también lo copia ahí (si no, quita el que hubiera).
    /// </summary>
    public static int RunInstall(string[] args)
    {
        // Sin SID, el usuario que ejecuta (el instalador, elevado con la misma cuenta, la deja lista).
        bool fromInstaller = args.Length == 1;
        if (fromInstaller)
            args = [args[0], UserSid];
        if (args.Length is not (2 or 3) || !Sid.IsMatch(args[1]))
            return 2;
        string sid = args[1];
        RemoveLegacy(sid);
        try
        {
            // El instalador no trae el módulo Lecturas avanzadas: si se usaba, se baja el de esta
            // versión directo a la carpeta protegida (así tras actualizar no hace falta otro UAC).
            bool hadModule = fromInstaller && (Directory.Exists(Modules.SensorsModule.ProtectedFolder)
                                               || Directory.Exists(Modules.SensorsModule.UserFolder));
            if (!InstalledProtected)
                CopyApp(AppContext.BaseDirectory, CopyFolder);
            if (!hadModule || !Modules.SensorsModule.DownloadToProtected())
                CopyModule(args.Length == 3 ? args[2] : null);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(ProtectedExe)!, ProtocolFile), Protocol.ToString());
            string xml = TaskXml(sid, ProtectedExe);
            string file = Path.Combine(Path.GetTempPath(), $"strataui-task-{Guid.NewGuid():N}.xml");
            File.WriteAllText(file, xml, Encoding.Unicode);
            try
            {
                return RunSchtasks($"/Create /TN \"{TaskName(sid)}\" /XML \"{file}\" /F") == 0 ? 0 : 3;
            }
            finally
            {
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 4;
        }
    }

    /// <summary>
    /// StrataUI.exe --remove-sensors-task [SID]: borra la tarea (la de ese usuario o, sin SID, todas las
    /// de Strata UI: así lo usa el desinstalador) y la copia protegida.
    /// </summary>
    public static int RunRemove(string[] args)
    {
        if (args.Length == 2 && Sid.IsMatch(args[1]))
        {
            RunSchtasks($"/Delete /TN \"{TaskName(args[1])}\" /F");
            RemoveLegacy(args[1]);
        }
        else if (args.Length == 1)
        {
            foreach (var name in AllTasks())
                RunSchtasks($"/Delete /TN \"{name}\" /F");
            RemoveLegacy(null);
        }
        else
        {
            return 2;
        }
        try
        {
            // Solo la copia; nunca la carpeta donde está instalado Strata UI.
            if (Directory.Exists(CopyFolder) && !IsUnder(AppContext.BaseDirectory, CopyFolder))
                Directory.Delete(CopyFolder, recursive: true);
            var parent = Path.GetDirectoryName(CopyFolder)!;
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 4;
        }
        return 0;
    }

    /// <summary>
    /// Quita lo de cuando se llamaba WINX: la tarea (de ese usuario; con null, las que listó
    /// <see cref="AllTasks"/>) y la copia protegida, cerrando antes su proceso de lecturas.
    /// Nunca la carpeta donde está instalada la app.
    /// </summary>
    private static void RemoveLegacy(string? sid)
    {
        if (sid != null)
            RunSchtasks($"/Delete /TN \"{LegacyTaskName(sid)}\" /F");
        var folder = LegacyCopyFolder;
        if (!Directory.Exists(folder) || IsUnder(AppContext.BaseDirectory, folder))
            return;
        foreach (var process in Process.GetProcessesByName("WINX"))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is { } exe && IsUnder(exe, folder))
                    {
                        process.Kill();
                        process.WaitForExit(5000);
                    }
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                }
            }
        }
        try
        {
            Directory.Delete(folder, recursive: true);
            var parent = Path.GetDirectoryName(folder)!;
            if (!Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// El módulo Lecturas avanzadas en la carpeta protegida: copia el de <paramref name="from"/> (si es
    /// de esta versión) o, sin él, borra el que hubiera.
    /// </summary>
    private static void CopyModule(string? from)
    {
        string to = Modules.SensorsModule.ProtectedFolder;
        bool valid = from != null && Directory.Exists(from)
                     && File.Exists(Path.Combine(from, Modules.SensorsModule.DllName))
                     && FileVersionInfo.GetVersionInfo(Path.Combine(from, Modules.SensorsModule.DllName)).ProductVersion
                        == AppVersionIn(AppContext.BaseDirectory);
        if (from != null && Path.GetFullPath(from).TrimEnd('\\').Equals(Path.GetFullPath(to).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return;
        if (Directory.Exists(to))
            Directory.Delete(to, recursive: true);
        if (!valid)
            return;
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from!, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from!, dir)));
        foreach (var file in Directory.EnumerateFiles(from!, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from!, file)), overwrite: true);
    }

    /// <summary>Copia la app (reemplaza la copia anterior). Si Strata UI ya está ahí, no hace nada.</summary>
    private static void CopyApp(string from, string to)
    {
        from = Path.GetFullPath(from).TrimEnd('\\');
        to = Path.GetFullPath(to).TrimEnd('\\');
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            return;
        if (Directory.Exists(to))
            Directory.Delete(to, recursive: true);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), overwrite: true);
    }

    /// <summary>
    /// Tarea a pedido (sin desencadenador), del usuario y con sus privilegios más altos, solo con
    /// la sesión iniciada, sin límite de tiempo y aunque el equipo esté con batería.
    /// </summary>
    internal static string TaskXml(string sid, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo>
            <Description>Temperaturas, FPS y liberar RAM para Strata UI (las inicia Strata UI).</Description>
          </RegistrationInfo>
          <Principals>
            <Principal id="Author">
              <UserId>{sid}</UserId>
              <LogonType>InteractiveToken</LogonType>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <Priority>7</Priority>
            <AllowStartOnDemand>true</AllowStartOnDemand>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>"{System.Security.SecurityElement.Escape(exe)}"</Command>
              <Arguments>{TaskArg}</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    /// <summary>Tareas de lecturas de cualquier usuario ("\StrataUI lecturas avanzadas (…)", o "\WINX …" de antes).</summary>
    private static IEnumerable<string> AllTasks()
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), "/Query /FO CSV /NH")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        using var process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(15000);
        return Regex.Matches(output, @"^""\\((?:StrataUI|WINX) lecturas avanzadas \([0-9a-f]{8}\))""", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .ToList();
    }

    /// <summary>El ejecutable de la tarea del usuario, o null si no existe (leerla no pide administrador).</summary>
    private static string? TaskCommand(string sid)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                                        $"/Query /TN \"{TaskName(sid)}\" /XML")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit(15000);
        if (!process.HasExited || process.ExitCode != 0)
            return null;
        try
        {
            return System.Xml.Linq.XDocument.Parse(output).Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Command")?.Value.Trim().Trim('"');
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static int RunSchtasks(string arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit(15000);
        return process.HasExited ? process.ExitCode : -1;
    }
}
