using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Strata.Setup;

/// <summary>Registro del instalador: %TEMP%\StrataUI-Setup.log (el proceso elevado escribe en el mismo).</summary>
internal static class Log
{
    public static string File { get; set; } = Path.Combine(Path.GetTempPath(), "StrataUI-Setup.log");
    private static readonly object Gate = new();

    public static void Write(string text)
    {
        try
        {
            lock (Gate)
                System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Process.GetCurrentProcess().Id}] {text}\r\n", Encoding.UTF8);
        }
        catch { }
    }
}

/// <summary>Lo que se instala y cómo: carpeta, para quién y las opciones.</summary>
internal sealed class Plan
{
    public string Dir = "";
    public bool PerMachine;
    public bool AutoStart = true;
    public bool ContextMenu = true;
    public bool DesktopIcon;
    /// <summary>Carpeta de cuando se llamaba WINX que se reemplaza por ...\StrataUI.</summary>
    public string LegacyDir = "";
    /// <summary>Desinstalar: borrar también %LOCALAPPDATA%\StrataUI.</summary>
    public bool DeleteData;
    public string User = Environment.UserName;

    public string Tasks => string.Join(",", new[] { AutoStart ? "autostart" : null, ContextMenu ? "contextmenu" : null, DesktopIcon ? "desktopicon" : null }.Where(t => t != null));

    public string Serialize() => Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join("\n",
        Dir, PerMachine ? "1" : "0", Tasks, LegacyDir, DeleteData ? "1" : "0", User)));

    public static Plan Deserialize(string text)
    {
        var f = Encoding.UTF8.GetString(Convert.FromBase64String(text)).Split('\n');
        var p = new Plan { Dir = f[0], PerMachine = f[1] == "1", LegacyDir = f[3], DeleteData = f[4] == "1", User = f[5] };
        p.SetTasks(f[2]);
        return p;
    }

    public void SetTasks(string tasks)
    {
        var t = (tasks ?? "").Split(',').Select(s => s.Trim().ToLowerInvariant()).ToList();
        AutoStart = t.Contains("autostart");
        ContextMenu = t.Contains("contextmenu");
        DesktopIcon = t.Contains("desktopicon");
    }
}

/// <summary>Una instalación existente: la de este instalador o la de Inno Setup (hasta la 1.62).</summary>
internal sealed class Installation
{
    public const string KeyName = "StrataUI";
    public const string InnoKeyName = "{8C1B9E52-4D3A-4F0B-9B7E-6A2E1D5C7F31}_is1";
    public const string UninstallRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";

    public string Dir = "";
    public bool PerMachine;
    public string Tasks = "";
    public string Version = "";
    public bool FromInno;

    public static Installation Find()
    {
        foreach (var name in new[] { KeyName, InnoKeyName })
            foreach (var machine in new[] { true, false })
            {
                using var key = (machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(UninstallRoot + name);
                if (key == null) continue;
                var dir = (key.GetValue("InstallLocation") as string ?? key.GetValue("Inno Setup: App Path") as string ?? "").TrimEnd('\\');
                if (dir.Length == 0) continue;
                return new Installation
                {
                    Dir = dir,
                    PerMachine = machine,
                    Tasks = key.GetValue(name == KeyName ? "Tasks" : "Inno Setup: Selected Tasks") as string ?? "",
                    Version = key.GetValue("DisplayVersion") as string ?? "",
                    FromInno = name == InnoKeyName,
                };
            }
        return null;
    }

    public static string DefaultDir(bool perMachine) => perMachine
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "StrataUI")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "StrataUI");

    public static bool IsAdmin
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>La carpeta se puede escribir sin pedir permiso de administrador.</summary>
    public static bool CanWrite(string dir)
    {
        try
        {
            var probe = dir;
            while (!Directory.Exists(probe))
            {
                probe = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(probe)) return false;
            }
            var file = Path.Combine(probe, ".strata-setup-" + Guid.NewGuid().ToString("N"));
            System.IO.File.WriteAllBytes(file, Array.Empty<byte>());
            System.IO.File.Delete(file);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Ejecuta un programa oculto y espera (con límite); devuelve el código de salida o -1.</summary>
    public static int Run(string file, string args, int timeoutMs = 60000, bool elevate = false)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = elevate,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            if (elevate) psi.Verb = "runas";
            using var p = Process.Start(psi);
            if (p == null) return -1;
            if (!p.WaitForExit(timeoutMs))
            {
                Log.Write($"Tardó demasiado: {Path.GetFileName(file)} {args}");
                return -1;
            }
            Log.Write($"{Path.GetFileName(file)} {args} → {p.ExitCode}");
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            Log.Write($"No se pudo ejecutar {file} {args}: {ex.Message}");
            return -1;
        }
    }

    public static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    public static int PowerShell(string script, string action) =>
        Run(System32(@"WindowsPowerShell\v1.0\powershell.exe"),
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" -Action {action}", 120000);

    public static IEnumerable<string> ReadLines(string file) =>
        System.IO.File.Exists(file) ? System.IO.File.ReadAllLines(file).Where(l => l.Length > 0) : Enumerable.Empty<string>();
}
