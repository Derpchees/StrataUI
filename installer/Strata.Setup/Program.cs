using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Strata.Setup;

/// <summary>
/// Modos (también acepta los de Inno Setup que mandan las versiones anteriores de Strata UI al actualizar):
///   (sin nada)                      asistente para instalar o actualizar
///   /SILENT o --update              actualizar con una ventanita de progreso, sin preguntas; abre Strata UI al terminar
///   /VERYSILENT o --quiet           sin ventana
///   /DIR="..." /ALLUSERS /CURRENTUSER /TASKS="autostart,contextmenu,desktopicon"
///   --uninstall [--quiet]           desinstalar (lo que corre "Quitar" en Configuración de Windows)
///   --worker PIPE OP PLAN --log=F   uso interno: la parte elevada; manda el avance por la tubería PIPE
/// </summary>
internal static class Program
{
    public static string Self { get; } = Process.GetCurrentProcess().MainModule.FileName;
    public static string[] Args { get; private set; } = Array.Empty<string>();

    public static bool Has(params string[] names) =>
        Args.Any(a => names.Any(n => a.Equals(n, StringComparison.OrdinalIgnoreCase)));

    public static string Value(string name)
    {
        var a = Args.FirstOrDefault(x => x.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
        return a?.Substring(name.Length + 1).Trim('"');
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Args = args;
        if (Value("--log") is { } log) Log.File = log;

        if (args.Length >= 4 && args[0] == "--worker")
            return Worker(args[1], args[2], Plan.Deserialize(args[3]));

        if (Has("--uninstall") && !Has("--temp-copy") && RunningFromInstall())
        {
            // El desinstalador está dentro de la carpeta que va a borrar: corre desde una copia en %TEMP%.
            var copy = Path.Combine(Path.GetTempPath(), "StrataUI-Uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
            File.Copy(Self, copy, true);
            Process.Start(new ProcessStartInfo(copy, string.Join(" ", args.Select(Quote)) + " --temp-copy") { UseShellExecute = false });
            return 0;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var window = new MainWindow();
        int code = 0;
        window.Finished += c => code = c;
        if (Has("/VERYSILENT", "--quiet"))
        {
            // Sin ventana: se corre el trabajo y se sale.
            app.Startup += async (_, _) =>
            {
                code = await window.RunHeadlessAsync();
                app.Shutdown(code);
            };
            app.Run();
        }
        else app.Run(window);
        if (Has("--temp-copy")) DeleteSelfLater();
        return code;
    }

    private static string Quote(string a) => a.Contains(' ') && !a.StartsWith("\"") ? $"\"{a}\"" : a;

    private static bool RunningFromInstall()
    {
        var inst = Installation.Find();
        return inst != null && Path.GetDirectoryName(Self).TrimEnd('\\').Equals(inst.Dir, StringComparison.OrdinalIgnoreCase);
    }

    private static void DeleteSelfLater()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Installation.System32("cmd.exe"),
                $"/d /c ping -n 3 127.0.0.1 >nul & del /f /q \"{Self}\"")
            { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
        }
        catch { }
    }

    /// <summary>La parte elevada: corre los pasos de la carpeta y del equipo y avisa el avance.</summary>
    private static int Worker(string pipe, string op, Plan plan)
    {
        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out);
        client.Connect(15000);
        using var writer = new StreamWriter(client) { AutoFlush = true };
        void Send(string line)
        {
            lock (writer) writer.WriteLine(line);
        }
        try
        {
            Report report = (f, s) => Send("p " + f.ToString("0.###", CultureInfo.InvariantCulture) + " " + s);
            if (op == "install")
            {
                var payload = Payload.TryOpen(Self) ?? throw new InvalidDataException("El instalador no trae la app");
                Engine.InstallMachine(plan, payload, report, CancellationToken.None);
            }
            else Engine.UninstallMachine(plan, report);
            Send("ok");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("Error en el proceso elevado: " + ex);
            Send("err " + ex.Message.Replace('\r', ' ').Replace('\n', ' '));
            return 1;
        }
    }
}

/// <summary>Corre la parte de la carpeta y del equipo en un proceso elevado (UAC) y recibe su avance.</summary>
internal static class Elevated
{
    public static Task Run(string op, Plan plan, Report report) => Task.Run(() =>
    {
        var name = "StrataUI.Setup." + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Process process;
        try
        {
            process = Process.Start(new ProcessStartInfo(Program.Self, $"--worker {name} {op} {plan.Serialize()} \"--log={Log.File}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Se canceló el permiso de administrador");
        }
        using (process)
        {
            var connect = server.WaitForConnectionAsync();
            while (!connect.Wait(200))
                if (process.HasExited) throw new InvalidOperationException($"El proceso elevado terminó sin conectarse ({process.ExitCode})");

            using var reader = new StreamReader(server);
            bool ok = false;
            string error = null;
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line == "ok") ok = true;
                else if (line.StartsWith("err ")) error = line.Substring(4);
                else if (line.StartsWith("p "))
                {
                    var parts = line.Split(new[] { ' ' }, 3);
                    report(double.Parse(parts[1], CultureInfo.InvariantCulture), parts.Length > 2 ? parts[2] : "");
                }
            }
            process.WaitForExit();
            if (!ok) throw new InvalidOperationException(error ?? $"El proceso elevado terminó con código {process.ExitCode}");
        }
    });
}
