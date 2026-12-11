using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Strata.Shell.Services;

/// <summary>
/// Lo que se conecta y se desconecta: los dispositivos USB suenan con el sonido de Strata UI (el de
/// Windows, "Windows Hardware Insert", se silencia mientras tanto) y las unidades y los celulares
/// avisan a Archivos para que actualice su barra lateral al momento.
/// </summary>
/// <remarks>
/// Una ventana solo de mensajes registrada con <c>RegisterDeviceNotification</c> para todas las clases
/// de interfaz: Windows le manda <c>WM_DEVICECHANGE</c> con la clase de cada interfaz que llega o se va.
/// Un aparato trae varias de golpe (un celular: USB, MTP y a veces almacenamiento): cada tanda suena una vez.
/// </remarks>
public static class DeviceEvents
{
    private static readonly Guid UsbDevice = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");
    private static readonly Guid Volume = new("53F5630D-B6BF-11D0-94F2-00A0C91EFB8B");
    /// <summary>Dispositivos portátiles (WPD): celulares y cámaras por MTP, y también las unidades USB.</summary>
    public static readonly Guid PortableDevice = new("6AC27878-A6FA-4155-BA85-F98F491D4F33");

    /// <summary>Se conectó o se fue una unidad o un celular (una vez por tanda, en el hilo de la interfaz).</summary>
    public static event Action? StorageChanged;

    private static HwndSource? _window;
    private static IntPtr _registration;
    private static DispatcherTimer? _soundTimer, _storageTimer;
    private static bool? _connected;

    public static void Start()
    {
        if (_window != null)
            return;
        try
        {
            _window = new HwndSource(new HwndSourceParameters("Strata: dispositivos") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
            _window.AddHook(Hook);
            var filter = new DevBroadcastInterface { Size = Marshal.SizeOf<DevBroadcastInterface>(), DeviceType = DeviceTypeInterface };
            _registration = RegisterDeviceNotification(_window.Handle, ref filter, NotifyWindowHandle | NotifyAllInterfaceClasses);
            if (_registration == IntPtr.Zero)
                Log.Info($"Dispositivos: no se pudo registrar el aviso de conexiones ({Marshal.GetLastWin32Error()})");
        }
        catch (Exception ex)
        {
            Log.Error("Dispositivos: no se pudo crear la ventana de avisos", ex);
        }
        _soundTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _soundTimer.Tick += (_, _) =>
        {
            _soundTimer.Stop();
            if (_connected is { } connected && Settings.Current.DeviceSounds)
                Notifications.NotificationSound.PlayDevice(connected);
            _connected = null;
        };
        // Las unidades tardan un poco más que el aviso en estar listas (DriveInfo.IsReady).
        _storageTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _storageTimer.Tick += (_, _) =>
        {
            _storageTimer.Stop();
            StorageChanged?.Invoke();
        };
        DevicePrompt.Start();
        Update();
    }

    public static void Stop()
    {
        if (_registration != IntPtr.Zero)
            UnregisterDeviceNotification(_registration);
        _registration = IntPtr.Zero;
        _window?.Dispose();
        _window = null;
        _soundTimer?.Stop();
        _storageTimer?.Stop();
        RestoreWindowsSound();
        DevicePrompt.Stop();
    }

    /// <summary>Silencia o devuelve el sonido de Windows según <see cref="StrataSettings.DeviceSounds"/>.</summary>
    public static void Update()
    {
        if (_window != null && Settings.Current.DeviceSounds)
            SilenceWindowsSound();
        else
            RestoreWindowsSound();
        DevicePrompt.Update();
    }

    private static IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmDeviceChange || lParam == IntPtr.Zero)
            return IntPtr.Zero;
        long kind = wParam.ToInt64();
        if (kind is not (DbtDeviceArrival or DbtDeviceRemoveComplete))
            return IntPtr.Zero;
        try
        {
            if (Marshal.ReadInt32(lParam, 4) != DeviceTypeInterface)
                return IntPtr.Zero;
            var type = Marshal.PtrToStructure<Guid>(lParam + 12);
            if (type == UsbDevice)
            {
                // El primero de la tanda decide si suena el de conectar o el de desconectar.
                _connected ??= kind == DbtDeviceArrival;
                _soundTimer?.Stop();
                _soundTimer?.Start();
            }
            if (type == Volume || type == PortableDevice)
            {
                _storageTimer?.Stop();
                _storageTimer?.Start();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Dispositivos: no se pudo leer un aviso de conexión", ex);
        }
        return IntPtr.Zero;
    }

    // ── El sonido de Windows ────────────────────────────────────────────────

    private const string Events = @"AppEvents\Schemes\Apps\.Default";
    private static readonly string[] WindowsEvents = ["DeviceConnect", "DeviceDisconnect"];

    /// <summary>Deja sin archivo los sonidos de conectar y desconectar de Windows (guarda antes los originales).</summary>
    private static void SilenceWindowsSound()
    {
        var backup = Settings.Current.WindowsDeviceSoundBackup;
        bool changed = false;
        foreach (var name in WindowsEvents)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey($@"{Events}\{name}\.Current", writable: true);
                var value = key.GetValue("") as string;
                if (!backup.ContainsKey(name))
                {
                    backup[name] = value;
                    changed = true;
                }
                if (value != "")
                    key.SetValue("", "", RegistryValueKind.String);
            }
            catch (Exception ex)
            {
                Log.Error($"Dispositivos: no se pudo silenciar el sonido {name} de Windows", ex);
            }
        }
        if (changed)
            Settings.Save();
    }

    /// <summary>Devuelve los sonidos de conectar y desconectar que tenía Windows.</summary>
    public static void RestoreWindowsSound()
    {
        var backup = Settings.Current.WindowsDeviceSoundBackup;
        if (backup.Count == 0)
            return;
        foreach (var (name, original) in backup)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey($@"{Events}\{name}\.Current", writable: true);
                if (original is null)
                    key.DeleteValue("", throwOnMissingValue: false);
                else
                    key.SetValue("", original, RegistryValueKind.String);
            }
            catch (Exception ex)
            {
                Log.Error($"Dispositivos: no se pudo devolver el sonido {name} de Windows", ex);
            }
        }
        Log.Info("Sonidos de conectar y desconectar de Windows devueltos");
        backup.Clear();
        Settings.Save();
    }

    // ── Win32 ───────────────────────────────────────────────────────────────

    private const int WmDeviceChange = 0x0219;
    private const long DbtDeviceArrival = 0x8000, DbtDeviceRemoveComplete = 0x8004;
    private const int DeviceTypeInterface = 5;
    private const int NotifyWindowHandle = 0, NotifyAllInterfaceClasses = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevBroadcastInterface
    {
        public int Size;
        public int DeviceType;
        public int Reserved;
        public Guid ClassGuid;
        public char Name;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterDeviceNotification(IntPtr recipient, ref DevBroadcastInterface filter, int flags);

    [DllImport("user32.dll")]
    private static extern bool UnregisterDeviceNotification(IntPtr handle);
}
