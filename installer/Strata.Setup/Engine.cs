using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace Strata.Setup;

/// <summary>Avance: fracción 0–1 y clave del texto (ver <see cref="Strings"/>).</summary>
internal delegate void Report(double fraction, string status);

/// <summary>
/// Los pasos de instalar y desinstalar. Se reparten en dos partes:
/// la de la carpeta y el equipo (archivos, registro de desinstalación, accesos directos, certificado),
/// que en una instalación para todos corre en el proceso elevado, y la del usuario (inicio con Windows,
/// menú contextual, abrir Strata UI), que siempre corre sin elevar, como el usuario que instala.
/// </summary>
internal static class Engine
{
    public const string SetupExe = "StrataUI.Setup.exe";
    private const string FileList = "StrataUI.Setup.files";
    private const string WorkDir = "~setup";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // Restos de versiones anteriores que ya no forman parte de la app (solo si la nueva no los trae).
    private static readonly Regex Obsolete = new(
        @"^([^\\]+\.pdb|LibreHardwareMonitorLib\.dll|HidSharp\.dll|DiskInfoToolkit\.dll|BlackSharp\.Core\.dll"
        + @"|RAMSPDToolkit-NDD\.dll|Microsoft\.Diagnostics\..*\.dll|Dia2Lib\.dll|TraceReloggerLib\.dll"
        + @"|(amd64|x86|arm64)\\.*|WINX\.(exe|dll|deps\.json|runtimeconfig\.json)|unins\d*\.(exe|dat|msg))$",
        RegexOptions.IgnoreCase);

    private static string Programs(Plan p) => Path.Combine(Environment.GetFolderPath(
        p.PerMachine ? Environment.SpecialFolder.CommonPrograms : Environment.SpecialFolder.Programs), "Strata UI");

    private static string Desktop(Plan p) => Environment.GetFolderPath(
        p.PerMachine ? Environment.SpecialFolder.CommonDesktopDirectory : Environment.SpecialFolder.DesktopDirectory);

    // ───────────────────────────── Instalar ─────────────────────────────

    /// <summary>Como el usuario, antes de tocar archivos: cierra Strata UI para que devuelva la barra de Windows.</summary>
    public static void CloseStrata(Plan plan)
    {
        foreach (var dir in new[] { plan.Dir, plan.LegacyDir }.Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var exe in new[] { "StrataUI.exe", "WINX.exe" })
            {
                var path = Path.Combine(dir, exe);
                if (!File.Exists(path)) continue;
                // --exit espera a que la instancia abierta termine.
                Installation.Run(path, "--exit", 30000);
                Thread.Sleep(300);
            }
    }

    /// <summary>La parte de la carpeta y del equipo (elevada en una instalación para todos).</summary>
    public static void InstallMachine(Plan plan, Payload payload, Report report, CancellationToken cancel)
    {
        Log.Write($"Instalando {payload.Version} en {plan.Dir} ({(plan.PerMachine ? "todos los usuarios" : "usuario actual")}, tareas: {plan.Tasks})");
        report(0.02, "Closing");
        KillStrata(plan);

        var dir = plan.Dir;
        Directory.CreateDirectory(dir);
        var work = Path.Combine(dir, WorkDir);
        TryDeleteTree(work);
        // Nombres propios de esta instalación: si una anterior dejó algo que no se pudo borrar (un
        // StrataUI.exe que un proceso colgado sigue usando), no choca con lo de ahora.
        var run = DateTime.Now.ToString("yyyyMMddHHmmss");
        var staging = Path.Combine(work, "new-" + run);
        var aside = Path.Combine(work, "old-" + run);

        report(0.05, "Extracting");
        double total = Math.Max(1, payload.TotalLength);
        long last = 0;
        payload.Extract(staging, done =>
        {
            // Cada ~1 MB basta para que la barra se mueva sin saturar el canal con el proceso de la ventana.
            if (done - Interlocked.Read(ref last) < (1 << 20) && done < total) return;
            Interlocked.Exchange(ref last, done);
            report(0.05 + 0.80 * done / total, "Extracting");
        }, cancel);
        cancel.ThrowIfCancellationRequested();

        report(0.86, "Replacing");
        var newSet = new HashSet<string>(payload.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase) { SetupExe, FileList };
        var previous = Installation.ReadLines(Path.Combine(dir, FileList)).ToList();
        var stale = previous.Concat(ListFiles(dir).Where(f => Obsolete.IsMatch(f)))
            .Where(f => !newSet.Contains(f) && !f.StartsWith(WorkDir + "\\", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Lo de antes se aparta (renombrar funciona aunque un archivo esté en uso) y lo nuevo se pone en
        // su lugar. Si algo falla, todo vuelve a como estaba.
        var movedAside = new List<string>();
        var placed = new List<string>();
        void MoveAside(string rel)
        {
            var from = Path.Combine(dir, rel);
            if (!File.Exists(from)) return;
            var to = Path.Combine(aside, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Move(from, to);
            movedAside.Add(rel);
        }
        try
        {
            foreach (var f in payload.Files)
            {
                MoveAside(f.Path);
                var target = Path.Combine(dir, f.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Move(Path.Combine(staging, f.Path), target);
                placed.Add(f.Path);
            }
            foreach (var rel in stale) MoveAside(rel);

            // El desinstalador: este mismo programa sin la app pegada.
            MoveAside(SetupExe);
            using (var src = new FileStream(payload.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(Path.Combine(dir, SetupExe), FileMode.CreateNew))
            {
                CopyBytes(src, dst, payload.StubLength);
            }
            placed.Add(SetupExe);
            File.WriteAllLines(Path.Combine(dir, FileList), payload.Files.Select(f => f.Path).Concat(new[] { SetupExe }));
        }
        catch (Exception ex)
        {
            Log.Write("Falló el reemplazo de archivos, se deshace: " + ex);
            foreach (var rel in placed) TryDelete(Path.Combine(dir, rel));
            foreach (var rel in Enumerable.Reverse(movedAside))
                try { File.Move(Path.Combine(aside, rel), Path.Combine(dir, rel)); } catch (Exception e) { Log.Write($"No se pudo restaurar {rel}: {e.Message}"); }
            throw;
        }
        foreach (var rel in stale) RemoveEmptyDirs(dir, Path.GetDirectoryName(rel));
        TryDeleteTree(work);

        report(0.92, "Registering");
        WriteUninstallKey(plan, payload);
        Shortcuts(plan);

        if (plan.ContextMenu && Installation.IsAdmin) TrustCertificate(plan.Dir);
        if (Installation.IsAdmin)
        {
            // La tarea de inicio automático pudo crearla un Strata UI elevado: se apunta a la carpeta nueva.
            Installation.PowerShell(Path.Combine(dir, "Integration.ps1"), "UpdateTask");
            // El permiso de administrador de Strata UI (lecturas avanzadas, acciones elevadas): sin UAC después.
            Installation.Run(Path.Combine(dir, "StrataUI.exe"), "--install-sensors-task", 60000);
        }

        if (plan.LegacyDir.Length > 0 && !plan.LegacyDir.Equals(dir, StringComparison.OrdinalIgnoreCase) && Directory.Exists(plan.LegacyDir)
            && (File.Exists(Path.Combine(plan.LegacyDir, "StrataUI.exe")) || File.Exists(Path.Combine(plan.LegacyDir, "WINX.exe"))))
        {
            TryDeleteTree(plan.LegacyDir);
            Log.Write("Carpeta anterior borrada: " + plan.LegacyDir);
        }
        report(0.95, "Registering");
    }

    /// <summary>La parte del usuario, sin elevar: inicio con Windows y menú contextual.</summary>
    public static void InstallUser(Plan plan)
    {
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            // Al abrirse, Strata UI cambia este valor por una tarea programada (Services\AutoStart.cs).
            if (plan.AutoStart) run.SetValue("StrataUI", $"\"{Path.Combine(plan.Dir, "StrataUI.exe")}\" --autostart");
            run.DeleteValue("WINX", false);
        }
        var script = Path.Combine(plan.Dir, "Integration.ps1");
        if (plan.ContextMenu)
        {
            // Windows solo acepta el paquete si su certificado está en "Personas de confianza" del equipo.
            if (!Installation.IsAdmin && !CertificateTrusted(plan.Dir))
                Installation.Run(Installation.System32("certutil.exe"),
                    $"-addstore TrustedPeople \"{Path.Combine(plan.Dir, "StrataUI.cer")}\"", 60000, elevate: true);
            Installation.PowerShell(script, "Register");
        }
        else if (plan.LegacyDir.Length > 0)
            Installation.PowerShell(script, "Remove");
    }

    // ───────────────────────────── Desinstalar ─────────────────────────────

    /// <summary>Como el usuario, antes de borrar: lo que Strata UI dejó registrado para él.</summary>
    public static void UninstallUser(Plan plan)
    {
        CloseStrata(plan);
        var exe = Path.Combine(plan.Dir, "StrataUI.exe");
        // El Bloc de notas se registra en HKCU (Abrir con, Aplicaciones predeterminadas).
        if (File.Exists(exe)) Installation.Run(exe, "--unregister-notepad", 30000);
        var script = Path.Combine(plan.Dir, "Integration.ps1");
        if (File.Exists(script)) Installation.PowerShell(script, "Remove");
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true)) run?.DeleteValue("StrataUI", false);
        foreach (var key in new[]
                 {
                     @"Software\Classes\AllFilesystemObjects\shell\StrataUI.PinToStart",
                     @"Software\Classes\Directory\shell\StrataFiles",
                     @"Software\Classes\Drive\shell\StrataFiles",
                     @"Software\StrataUI\ContextMenu",
                 })
            try { Registry.CurrentUser.DeleteSubKeyTree(key, false); } catch { }
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\StrataUI");
            if (k != null && k.SubKeyCount == 0 && k.ValueCount == 0) Registry.CurrentUser.DeleteSubKey(@"Software\StrataUI", false);
        }
        catch { }
        // Strata UI pasa la clave Run a una tarea programada (Services\AutoStart.cs).
        Installation.Run(Installation.System32("schtasks.exe"), $"/Delete /TN \"StrataUI ({plan.User})\" /F", 30000);
    }

    public static void UninstallMachine(Plan plan, Report report)
    {
        Log.Write($"Desinstalando de {plan.Dir}");
        report(0.2, "Closing");
        KillStrata(plan);
        var exe = Path.Combine(plan.Dir, "StrataUI.exe");
        if (File.Exists(exe))
        {
            // Lecturas avanzadas: su tarea y la copia en Archivos de programa piden administrador.
            if (Installation.IsAdmin)
                Installation.Run(exe, "--remove-sensors-task", 60000);
            else if (Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "StrataUI", "Lecturas")))
                Installation.Run(exe, "--remove-sensors-task", 60000, elevate: true);
        }
        if (Installation.IsAdmin)
        {
            RemoveCertificate(plan.Dir);
            Installation.Run(Installation.System32("schtasks.exe"), $"/Delete /TN \"StrataUI ({plan.User})\" /F", 30000);
        }

        report(0.5, "Removing");
        TryDeleteTree(Programs(plan));
        TryDelete(Path.Combine(Desktop(plan), "Strata UI.lnk"));
        DeleteFiles(plan.Dir);
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            foreach (var name in new[] { Installation.KeyName, Installation.InnoKeyName })
                if (root == Registry.CurrentUser || plan.PerMachine)
                    try { root.DeleteSubKeyTree(Installation.UninstallRoot + name, false); } catch { }
        report(0.9, "Removing");
    }

    public static void DeleteData()
    {
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StrataUI");
        TryDeleteTree(data);
        Log.Write("Datos de Strata UI borrados: " + data);
    }

    /// <summary>Borra la carpeta de la app: entera solo si de verdad es la de Strata UI.</summary>
    private static void DeleteFiles(string dir)
    {
        if (!Directory.Exists(dir)) return;
        var name = Path.GetFileName(dir);
        if (!File.Exists(Path.Combine(dir, "StrataUI.exe")) && !File.Exists(Path.Combine(dir, FileList))) return;
        if (name.Equals("StrataUI", StringComparison.OrdinalIgnoreCase) || name.Equals("WINX", StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteTree(dir);
            return;
        }
        // Carpeta elegida a mano con otras cosas dentro: solo lo que se instaló.
        foreach (var rel in Installation.ReadLines(Path.Combine(dir, FileList)).ToList())
        {
            TryDelete(Path.Combine(dir, rel));
            RemoveEmptyDirs(dir, Path.GetDirectoryName(rel));
        }
        TryDelete(Path.Combine(dir, FileList));
        TryDeleteTree(Path.Combine(dir, WorkDir));
        try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
    }

    // ───────────────────────────── Piezas ─────────────────────────────

    /// <summary>
    /// El proceso elevado de las lecturas avanzadas se cierra poco después que Strata UI; si quedó trabado,
    /// se termina. Luego se espera a que Windows suelte los archivos.
    /// </summary>
    private static void KillStrata(Plan plan)
    {
        var filter = Installation.IsAdmin ? "" : $" /FI \"USERNAME eq {plan.User}\"";
        Installation.Run(Installation.System32("taskkill.exe"), "/F /IM StrataUI.exe" + filter, 15000);
        var exe = Path.Combine(plan.Dir, "StrataUI.exe");
        for (int waited = 0; IsLocked(exe) && waited < 5000; waited += 250) Thread.Sleep(250);
    }

    private static bool IsLocked(string file)
    {
        if (!File.Exists(file)) return false;
        try
        {
            using (new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None)) return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void WriteUninstallKey(Plan plan, Payload payload)
    {
        var root = plan.PerMachine ? Registry.LocalMachine : Registry.CurrentUser;
        var setup = Path.Combine(plan.Dir, SetupExe);
        using (var key = root.CreateSubKey(Installation.UninstallRoot + Installation.KeyName))
        {
            key.SetValue("DisplayName", "Strata UI");
            key.SetValue("DisplayVersion", payload.Version);
            key.SetValue("Publisher", "Derpchees");
            key.SetValue("DisplayIcon", Path.Combine(plan.Dir, "StrataUI.exe"));
            key.SetValue("InstallLocation", plan.Dir);
            key.SetValue("UninstallString", $"\"{setup}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{setup}\" --uninstall --quiet");
            key.SetValue("URLInfoAbout", "https://github.com/Derpchees/StrataUI");
            key.SetValue("HelpLink", "https://github.com/Derpchees/StrataUI/issues");
            key.SetValue("URLUpdateInfo", "https://github.com/Derpchees/StrataUI/releases");
            key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            key.SetValue("EstimatedSize", (int)(payload.TotalLength / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("Tasks", plan.Tasks);
        }
        // La de Inno Setup (hasta la 1.62) y la de la otra modalidad, si la hubiera.
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try { hive.DeleteSubKeyTree(Installation.UninstallRoot + Installation.InnoKeyName, false); } catch { }
            if (hive != root)
                try { hive.DeleteSubKeyTree(Installation.UninstallRoot + Installation.KeyName, false); } catch { }
        }
    }

    private static void Shortcuts(Plan plan)
    {
        var exe = Path.Combine(plan.Dir, "StrataUI.exe");
        var folder = Programs(plan);
        Directory.CreateDirectory(folder);
        // Solo el de la app: el de "Desinstalar" de Inno ya no va (se desinstala desde Configuración o el Hub).
        foreach (var lnk in Directory.GetFiles(folder, "*.lnk"))
            if (!Path.GetFileName(lnk).Equals("Strata UI.lnk", StringComparison.OrdinalIgnoreCase)) TryDelete(lnk);
        CreateShortcut(Path.Combine(folder, "Strata UI.lnk"), exe);
        var desktop = Path.Combine(Desktop(plan), "Strata UI.lnk");
        if (plan.DesktopIcon) CreateShortcut(desktop, exe);
        else if (File.Exists(desktop)) TryDelete(desktop);
        // Cuando se llamaba WINX.
        var programs = Environment.GetFolderPath(plan.PerMachine ? Environment.SpecialFolder.CommonPrograms : Environment.SpecialFolder.Programs);
        TryDelete(Path.Combine(programs, "WINX.lnk"));
        TryDeleteTree(Path.Combine(programs, "WINX"));
        TryDelete(Path.Combine(Desktop(plan), "WINX.lnk"));
    }

    private static string CertFile(string dir) => Path.Combine(dir, "StrataUI.cer");

    private static bool CertificateTrusted(string dir)
    {
        try
        {
            using var cert = new X509Certificate2(CertFile(dir));
            using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false).Count > 0;
        }
        catch { return false; }
    }

    private static void TrustCertificate(string dir)
    {
        if (!File.Exists(CertFile(dir)) || CertificateTrusted(dir)) return;
        try
        {
            using var cert = new X509Certificate2(CertFile(dir));
            using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            store.Add(cert);
            Log.Write("Certificado del menú contextual agregado a Personas de confianza");
        }
        catch (Exception ex) { Log.Write("No se pudo agregar el certificado: " + ex.Message); }
    }

    private static void RemoveCertificate(string dir)
    {
        if (!File.Exists(CertFile(dir))) return;
        try
        {
            using var cert = new X509Certificate2(CertFile(dir));
            using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            foreach (var c in store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false)) store.Remove(c);
        }
        catch (Exception ex) { Log.Write("No se pudo quitar el certificado: " + ex.Message); }
    }

    private static IEnumerable<string> ListFiles(string dir) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => f.Substring(dir.Length).TrimStart('\\'))
            : Enumerable.Empty<string>();

    private static void CopyBytes(Stream src, Stream dst, long count)
    {
        var buffer = new byte[1 << 16];
        while (count > 0)
        {
            int n = src.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (n <= 0) throw new EndOfStreamException();
            dst.Write(buffer, 0, n);
            count -= n;
        }
    }

    private static void RemoveEmptyDirs(string root, string rel)
    {
        while (!string.IsNullOrEmpty(rel))
        {
            var path = Path.Combine(root, rel);
            try
            {
                if (!Directory.Exists(path) || Directory.EnumerateFileSystemEntries(path).Any()) return;
                Directory.Delete(path);
            }
            catch { return; }
            rel = Path.GetDirectoryName(rel);
        }
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); }
        catch (Exception ex) { DeleteLater(file, ex); }
    }

    /// <summary>Borra una carpeta; lo que esté en uso se borra al reiniciar (con administrador).</summary>
    public static void TryDeleteTree(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try
        {
            Directory.Delete(dir, true);
            return;
        }
        catch { }
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
            try
            {
                File.SetAttributes(f, FileAttributes.Normal);
                File.Delete(f);
            }
            catch (Exception ex) { DeleteLater(f, ex); }
        foreach (var d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).Append(dir))
            try { Directory.Delete(d); } catch { DeleteLater(d, null); }
    }

    private static void DeleteLater(string path, Exception ex)
    {
        // MOVEFILE_DELAY_UNTIL_REBOOT: solo con administrador; si no, lo limpia la siguiente instalación.
        bool ok = MoveFileEx(path, null, 4);
        Log.Write($"No se pudo borrar {path}{(ex != null ? ": " + ex.Message : "")}{(ok ? " (se borra al reiniciar)" : "")}");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string existing, string newName, int flags);

    // ── Accesos directos (IShellLink) ──

    private static void CreateShortcut(string lnk, string target)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(target);
            link.SetWorkingDirectory(Path.GetDirectoryName(target));
            link.SetIconLocation(target, 0);
            link.SetDescription("Strata UI");
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(lnk, true);
        }
        catch (Exception ex) { Log.Write($"No se pudo crear el acceso directo {lnk}: {ex.Message}"); }
        finally { Marshal.ReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath(IntPtr file, int max, IntPtr data, int flags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription(IntPtr name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory(IntPtr dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments(IntPtr args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int cmd);
        void SetShowCmd(int cmd);
        void GetIconLocation(IntPtr path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, int reserved);
        void Resolve(IntPtr hwnd, int flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
