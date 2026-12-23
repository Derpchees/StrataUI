using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Strata.ContextMenu;

/// <summary>
/// Vigila a Strata UI y lo vuelve a abrir si se cae ("--watch pid exe argumentos…"). Va aquí porque es un
/// programa chico que ya se instala: uno que se cae de golpe no puede relanzarse a sí mismo. Termina junto
/// con él; Strata UI lo cierra antes de salir por las buenas (Services/CrashRestart).
/// </summary>
internal static class Watcher
{
    internal const string Arg = "--watch";

    internal static int Run(string[] args)
    {
        if (args.Length < 3 || !int.TryParse(args[1], out int pid))
            return 1;
        const int synchronize = 0x00100000, queryLimited = 0x1000;
        IntPtr process = OpenProcess(synchronize | queryLimited, false, pid);
        if (process == IntPtr.Zero)
            return 2;
        _ = WaitForSingleObject(process, uint.MaxValue);
        bool known = GetExitCodeProcess(process, out uint code);
        CloseHandle(process);
        if (!known || !IsCrash(code))
            return 0;
        try
        {
            Process.Start(args[2], args[3..])?.Dispose();
            return 0;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return ex.NativeErrorCode;
        }
    }

    /// <summary>
    /// Los códigos de error de Windows (0xC…: memoria, pila) y de .NET (0xE0434352 sin atender; 0x8013… cuando
    /// él mismo se detiene). Cerrarlo bien es 0, y
    /// terminarlo desde el Administrador de tareas o con taskkill, 1: ahí no se vuelve a abrir.
    /// </summary>
    internal static bool IsCrash(uint exitCode) => exitCode >= 0x80000000 && exitCode != 0xC000013A; // esa es Ctrl+C

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
