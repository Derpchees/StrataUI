using System.IO;
using Microsoft.Win32;
using Strata.Shell.Services.Files;
using Strata.Shell.Services.Files.Remote;
using Strata.Shell.Services.Localization;
using Strata.Shell.Services.Notifications;

namespace Strata.Shell.Services;

/// <summary>
/// "Elige qué hacer con este dispositivo" de Strata UI: al conectar una USB, una tarjeta o un celular
/// sale un aviso propio y, al tocarlo, un cuadro que abre el dispositivo (o sus fotos) en Archivos.
/// La Reproducción automática de Windows (su aviso y su cuadro) se apaga mientras tanto y se devuelve
/// al salir, como el sonido de conectar.
/// </summary>
public static class DevicePrompt
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers";
    private const string Value = "DisableAutoplay";
    // Marca de "no existía el valor" en la copia de seguridad.
    private const int Missing = -1;
    /// <summary>AppId del aviso: no suena (ya sonó el de conectar).</summary>
    public const string BannerId = "Strata.DevicePrompt";

    private static HashSet<string> _drives = [];
    private static HashSet<string> _phones = new(StringComparer.OrdinalIgnoreCase);
    private static bool _started;

    /// <summary>Encendido: elegido en el Hub y con Archivos instalado (sin él no hay dónde abrir).</summary>
    public static bool Active => Settings.Current.DevicePrompt && Modules.OptionalModules.Files.IsInstalled;

    public static void Start()
    {
        if (_started)
            return;
        _started = true;
        _drives = ReadyDrives().Select(d => d.Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _ = Task.Run(async () =>
        {
            try
            {
                var phones = await PhoneFiles.DevicesAsync();
                _phones = phones.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Log.Error("Dispositivos: no se pudo leer los celulares conectados", ex);
            }
        });
        DeviceEvents.StorageChanged += OnStorageChanged;
    }

    public static void Stop()
    {
        if (_started)
            DeviceEvents.StorageChanged -= OnStorageChanged;
        _started = false;
        Restore();
    }

    /// <summary>Apaga o devuelve la Reproducción automática de Windows según los ajustes.</summary>
    public static void Update()
    {
        if (_started && Active)
            SilenceWindows();
        else
            Restore();
    }

    private static async void OnStorageChanged()
    {
        try
        {
            var drives = ReadyDrives();
            var added = drives.Where(d => !_drives.Contains(d.Root)).ToList();
            _drives = drives.Select(d => d.Root).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var phones = await PhoneFiles.DevicesAsync();
            var newPhones = phones.Where(p => !_phones.Contains(p.Id)).ToList();
            _phones = phones.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (!Active)
                return;
            foreach (var drive in added)
            {
                Announce(drive.Name, drive.Root);
                _ = DriveRepair.WatchAsync(drive.Name, drive.Root);
            }
            foreach (var phone in newPhones)
                Announce(phone.Name, PhoneFiles.RootOf(phone));
        }
        catch (Exception ex)
        {
            Log.Error("Dispositivos: no se pudo revisar lo conectado", ex);
        }
    }

    private static List<(string Name, string Root)> ReadyDrives()
    {
        var list = new List<(string, string)>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is DriveType.Network or DriveType.Ram)
                    continue;
                string letter = drive.Name.TrimEnd('\\');
                string name = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? $"{(drive.DriveType == DriveType.Removable ? Loc.T("Unidad USB") : Loc.T("Disco local"))} ({letter})"
                    : $"{drive.VolumeLabel} ({letter})";
                list.Add((name, drive.Name));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return list;
    }

    private static void Announce(string name, string root)
    {
        Log.Info($"Dispositivo conectado: {name}");
        Strata.Shell.Notifications.NotificationBannerWindow.ShowBanner(new StrataNotification
        {
            IsLocal = true,
            AppName = "Strata UI",
            AppId = BannerId,
            Title = name,
            Body = Loc.T("Selecciona para elegir qué hacer con este dispositivo."),
            Time = DateTimeOffset.Now,
            Icon = Controls.Logo.Image,
            OnClick = () => _ = ChooseAsync(name, root),
        });
    }

    private static async Task ChooseAsync(string name, string root)
    {
        string? photos = await PhotosFolderAsync(root);
        var buttons = new List<string> { Loc.T("Abrir en Archivos") };
        if (photos != null)
            buttons.Add(Loc.T("Ver fotos y videos"));
        buttons.Add(Loc.T("No hacer nada"));
        int choice = await Controls.StrataDialog.ShowAsync(null, name, Loc.T("Elige qué hacer con este dispositivo."), [.. buttons]);
        if (choice == 0)
            App.Current.OpenFiles(root);
        else if (choice == 1 && photos != null)
            App.Current.OpenFiles(photos);
    }

    /// <summary>La carpeta DCIM (fotos de cámara y celular), si la hay.</summary>
    private static async Task<string?> PhotosFolderAsync(string root)
    {
        try
        {
            if (!PhoneFiles.IsPhone(root))
            {
                string dcim = Path.Combine(root, "DCIM");
                return Directory.Exists(dcim) ? dcim : null;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            // Un celular tiene sus almacenamientos (interno, tarjeta) en la raíz; la DCIM está en uno de ellos.
            foreach (var storage in (await PhoneFiles.ListAsync(root, timeout.Token)).Where(e => e.IsFolder))
            {
                var dcim = (await PhoneFiles.ListAsync(storage.FullPath, timeout.Token))
                    .FirstOrDefault(e => e.IsFolder && e.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase));
                if (dcim != null)
                    return dcim.FullPath;
            }
        }
        catch (Exception ex)
        {
            Log.Info($"Dispositivos: no se encontró la carpeta de fotos de {root}: {ex.Message}");
        }
        return null;
    }

    // ── La Reproducción automática de Windows ──────────────────────────────

    private static void SilenceWindows()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
            var current = key.GetValue(Value) is int value ? value : Missing;
            if (Settings.Current.WindowsAutoplayBackup is null)
            {
                Settings.Current.WindowsAutoplayBackup = current;
                Settings.Save();
            }
            if (current != 1)
                key.SetValue(Value, 1, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            Log.Error("Dispositivos: no se pudo apagar la Reproducción automática de Windows", ex);
        }
    }

    /// <summary>Devuelve la Reproducción automática como estaba antes de Strata UI.</summary>
    public static void Restore()
    {
        if (Settings.Current.WindowsAutoplayBackup is not { } original)
            return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
            if (original == Missing)
                key.DeleteValue(Value, throwOnMissingValue: false);
            else
                key.SetValue(Value, original, RegistryValueKind.DWord);
            Log.Info("Reproducción automática de Windows devuelta");
        }
        catch (Exception ex)
        {
            Log.Error("Dispositivos: no se pudo devolver la Reproducción automática de Windows", ex);
            return;
        }
        Settings.Current.WindowsAutoplayBackup = null;
        Settings.Save();
    }
}
