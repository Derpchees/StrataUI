using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using Strata.Shell.Services.Localization;
using Strata.Shell.Services.Notifications;

namespace Strata.Shell.Services;

/// <summary>
/// "¿Quieres examinar y corregir la unidad?" de Strata UI. Si una USB o tarjeta llega marcada como
/// dañada (se quitó a medio copiar), Strata UI lo pregunta con su propio cuadro y cierra el de Windows,
/// que sale unos segundos después. "Examinar y corregir" corre chkdsk /f como administrador.
/// </summary>
public static class DriveRepair
{
    /// <summary>Lo que se espera el cuadro de Windows tras conectar la unidad.</summary>
    private static readonly TimeSpan WatchFor = TimeSpan.FromSeconds(20);

    private static readonly HashSet<string> Asking = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Al conectar una unidad (root "E:\"): revisa su marca y vigila el cuadro de Windows.</summary>
    public static async Task WatchAsync(string name, string root)
    {
        string letter = root.TrimEnd('\\');
        try
        {
            if (await Task.Run(() => IsDirty(letter)))
                Ask(name, letter);
            var until = DateTime.UtcNow + WatchFor;
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(400);
                var prompt = await Task.Run(() => FindWindowsPrompt(letter));
                if (prompt == IntPtr.Zero)
                    continue;
                // Cerrarlo es "Continuar sin examinar": la decisión queda en el cuadro de Strata UI.
                PostMessage(prompt, WmClose, IntPtr.Zero, IntPtr.Zero);
                Log.Info($"Dispositivos: se reemplazó el cuadro de Windows para examinar {letter}");
                Ask(name, letter);
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Dispositivos: no se pudo revisar si {letter} necesita corregirse", ex);
        }
    }

    private static void Ask(string name, string letter)
    {
        if (!Asking.Add(letter))
            return;
        _ = AskAsync(name, letter);
    }

    private static async Task AskAsync(string name, string letter)
    {
        try
        {
            int choice = await Controls.StrataDialog.ShowAsync(null,
                Loc.F("¿Quieres examinar y corregir {0}?", name),
                Loc.T("Puede haber un problema con algunos archivos de esta unidad. Pasa cuando se quita antes de que se terminen de copiar los archivos."),
                null, true,
                Loc.T("Examinar y corregir (recomendado)"), Loc.T("Continuar sin examinar"));
            if (choice == 0)
                await RepairAsync(name, letter);
        }
        finally
        {
            Asking.Remove(letter);
        }
    }

    /// <summary>chkdsk /f /x como administrador (pide permiso), sin ventana; el resultado sale en un aviso.</summary>
    private static async Task RepairAsync(string name, string letter)
    {
        Process? process;
        try
        {
            process = Process.Start(new ProcessStartInfo("chkdsk.exe", $"{letter} /f /x")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch (Win32Exception)
        {
            return; // no se dio el permiso
        }
        if (process is null)
            return;
        Banner(name, Loc.T("Examinando y corrigiendo la unidad. No la desconectes."));
        using (process)
        {
            await process.WaitForExitAsync();
            int code = process.ExitCode;
            Log.Info($"Dispositivos: chkdsk {letter} terminó con {code}");
            Banner(name, code switch
            {
                0 => Loc.T("La unidad está bien: no se encontraron problemas."),
                1 or 2 => Loc.T("Se corrigieron los problemas de la unidad."),
                _ => Loc.T("No se pudo corregir la unidad. Cierra los archivos que tengas abiertos en ella y vuelve a conectarla."),
            });
        }
    }

    private static void Banner(string title, string body) =>
        Strata.Shell.Notifications.NotificationBannerWindow.ShowBanner(new StrataNotification
        {
            IsLocal = true,
            AppName = "Strata UI",
            AppId = DevicePrompt.BannerId,
            Title = title,
            Body = body,
            Time = DateTimeOffset.Now,
            Icon = Controls.Logo.Image,
        });

    /// <summary>La marca de "hay que revisarla" del volumen. En USB y tarjetas se lee sin ser administrador.</summary>
    private static bool IsDirty(string letter)
    {
        using var handle = CreateFile($@"\\.\{letter}", FileReadData, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return false;
        return DeviceIoControl(handle, FsctlIsVolumeDirty, IntPtr.Zero, 0, out uint flags, sizeof(uint), out _, IntPtr.Zero)
               && (flags & VolumeIsDirty) != 0;
    }

    /// <summary>El cuadro "¿Quieres examinar y corregir…?" de Windows que nombra esa unidad.</summary>
    private static IntPtr FindWindowsPrompt(string letter)
    {
        var candidates = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;
            var text = new StringBuilder(64);
            GetClassName(hwnd, text, text.Capacity);
            if (text.ToString() != "#32770")
                return true;
            text.Clear();
            GetWindowText(hwnd, text, text.Capacity);
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (text.ToString() == "Microsoft Windows" && pid != Environment.ProcessId)
                candidates.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        string mark = $"({letter})";
        foreach (var hwnd in candidates)
        {
            try
            {
                var all = AutomationElement.FromHandle(hwnd).FindAll(TreeScope.Descendants, Condition.TrueCondition);
                foreach (AutomationElement element in all)
                {
                    if (element.Current.Name?.Contains(mark, StringComparison.OrdinalIgnoreCase) == true)
                        return hwnd;
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            {
            }
        }
        return IntPtr.Zero;
    }

    private const uint FileReadData = 0x0001, FileShareReadWrite = 0x0003, OpenExisting = 3;
    private const uint FsctlIsVolumeDirty = 0x00090078, VolumeIsDirty = 0x0001;
    private const uint WmClose = 0x0010;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, out uint output, int outputSize, out int returned, IntPtr overlapped);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
