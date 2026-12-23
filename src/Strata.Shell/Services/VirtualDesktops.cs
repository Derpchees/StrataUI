using System.Runtime.InteropServices;
using Microsoft.Win32;
using Strata.Shell.Services.Localization;

namespace Strata.Shell.Services;

/// <summary>Los escritorios virtuales de Windows y cuál se ve.</summary>
public sealed record DesktopList(IReadOnlyList<string> Names, int Current);

/// <summary>
/// Escritorios virtuales. Windows no da una forma pública de listarlos ni de cambiar entre ellos (la
/// interna cambia con cada compilación): se leen de donde los guarda el Explorador y se cambia con sus
/// propios atajos de teclado. Mover ventanas de otras apps no se puede así.
/// </summary>
public static class VirtualDesktops
{
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";

    private static int _users;
    private static RegistryKey? _key;
    private static AutoResetEvent? _signal;
    private static RegisteredWaitHandle? _wait;

    public static DesktopList Current { get; private set; } = new([Loc.F("Escritorio {0}", 1)], 0);

    /// <summary>Se cambió de escritorio, o se creó, cerró o renombró uno (en el hilo de la UI).</summary>
    public static event Action? Changed;

    public static void Subscribe()
    {
        if (_users++ > 0)
            return;
        Current = Read();
        try
        {
            _key = Registry.CurrentUser.OpenSubKey(Root);
            if (_key is null)
                return; // nunca se usó más de uno
            _signal = new AutoResetEvent(false);
            Watch();
            _wait = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) =>
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (_key is null)
                        return;
                    Watch(); // el aviso vale una vez
                    var fresh = Read();
                    if (fresh.Current == Current.Current && fresh.Names.SequenceEqual(Current.Names))
                        return;
                    Current = fresh;
                    Changed?.Invoke();
                }), null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            Log.Error("Escritorios virtuales: no se pueden vigilar", ex);
        }
    }

    public static void Unsubscribe()
    {
        if (_users == 0 || --_users > 0)
            return;
        _wait?.Unregister(null);
        _key?.Dispose();
        _signal?.Dispose();
        (_wait, _key, _signal) = (null, null, null);
    }

    private static void Watch()
    {
        const int nameChanged = 1, valueChanged = 4, anyThread = 0x10000000;
        _ = RegNotifyChangeKeyValue(_key!.Handle, true, nameChanged | valueChanged | anyThread, _signal!.SafeWaitHandle, true);
    }

    private static DesktopList Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Root);
            return Parse(key?.GetValue("VirtualDesktopIDs") as byte[], key?.GetValue("CurrentVirtualDesktop") as byte[], id =>
            {
                using var desktop = key?.OpenSubKey($@"Desktops\{id:B}");
                return desktop?.GetValue("Name") as string;
            });
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return Parse(null, null, _ => null);
        }
    }

    /// <summary>Los identificadores van seguidos, de 16 bytes. Sin datos hay uno solo.</summary>
    internal static DesktopList Parse(byte[]? ids, byte[]? current, Func<Guid, string?> nameOf)
    {
        var desktops = (ids ?? []).Chunk(16).Where(c => c.Length == 16).Select(c => new Guid(c)).ToList();
        if (desktops.Count == 0)
            return new DesktopList([Loc.F("Escritorio {0}", 1)], 0);
        int index = current is { Length: 16 } ? desktops.IndexOf(new Guid(current)) : -1;
        return new DesktopList(desktops.Select((d, i) => nameOf(d) is { Length: > 0 } name ? name : Loc.F("Escritorio {0}", i + 1)).ToList(), Math.Max(0, index));
    }

    private const ushort Win = 0x5B, Control = 0x11, Left = 0x25, Right = 0x27, Tab = 0x09, D = 0x44, F4 = 0x73;

    public static void SwitchTo(int index)
    {
        int steps = Math.Clamp(index, 0, Current.Names.Count - 1) - Current.Current;
        if (steps == 0)
            return;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < Math.Abs(steps); i++)
            {
                Press(steps > 0 ? Right : Left, Win, Control);
                await Task.Delay(60);
            }
        });
    }

    public static void Create() => Press(D, Win, Control);

    /// <summary>Cierra el que se ve; Windows pasa sus ventanas al de al lado.</summary>
    public static void CloseCurrent() => Press(F4, Win, Control);

    /// <summary>Vista de tareas (Win+Tab): ahí sí se arrastran ventanas de un escritorio a otro.</summary>
    public static void ShowTaskView() => Press(Tab, Win);

    private static void Press(ushort key, params ushort[] modifiers)
    {
        var inputs = modifiers.Select(m => Key(m, false)).Append(Key(key, false)).Append(Key(key, true))
            .Concat(modifiers.Reverse().Select(m => Key(m, true))).ToArray();
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            Log.Info($"Escritorios virtuales: Windows no aceptó el atajo (error {Marshal.GetLastWin32Error()})");
    }

    private static Input Key(ushort vk, bool up)
    {
        const uint extended = 1, keyUp = 2;
        return new Input { Type = 1, Vk = vk, Flags = (vk is Win or Left or Right ? extended : 0) | (up ? keyUp : 0) };
    }

    // INPUT con la parte de teclado; el relleno llega al tamaño de la de mouse (40 bytes en 64 bits).
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Vk;
        [FieldOffset(12)] public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(Microsoft.Win32.SafeHandles.SafeRegistryHandle key, bool subtree, int filter,
                                                      Microsoft.Win32.SafeHandles.SafeWaitHandle signal, bool asynchronous);
}
