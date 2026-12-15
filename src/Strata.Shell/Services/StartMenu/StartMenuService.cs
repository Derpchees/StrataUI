using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Strata.Shell.Services.Files;
using Strata.Shell.Services.Localization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using ManagedShell.Common.Helpers;
using ManagedShell.ShellFolders;

namespace Strata.Shell.Services.StartMenu;

/// <summary>Una app del menú Inicio (entrada de shell:AppsFolder) o un archivo o carpeta anclado.</summary>
public sealed class StartApp : INotifyPropertyChanged
{
    private ShellItem _item;
    private readonly string? _path;
    private readonly ExtraApp? _extra;

    /// <summary>App de fuera de shell:AppsFolder (juego de Steam, Epic, GOG o acceso directo del escritorio).</summary>
    internal StartApp(ShellItem iconItem, ExtraApp extra) : this(iconItem)
    {
        _extra = extra;
    }

    /// <param name="path">Ruta del archivo, acceso directo o carpeta anclado (null en las apps del catálogo).</param>
    internal StartApp(ShellItem item, string? path = null)
    {
        _item = item;
        _path = path;
        Listen(item);
    }

    private void Listen(ShellItem item)
    {
        if (item is INotifyPropertyChanged notifier)
            notifier.PropertyChanged += OnItemChanged;
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender != _item)
            return;
        if (e.PropertyName == nameof(ShellItem.LargeIcon))
            RaiseLater(nameof(Icon));
        else if (e.PropertyName == nameof(ShellItem.DisplayName))
            RaiseLater(nameof(Name));
    }

    /// <summary>Si es una app del catálogo (no un archivo anclado ni un juego o acceso de fuera).</summary>
    internal bool IsCatalogItem => _path is null && _extra is null;

    /// <summary>
    /// Pasa la misma app a la lectura nueva del catálogo. Volver a crearlas todas al releerlo (cada
    /// medio minuto al abrir el menú) recargaba cada ícono y rehacía la lista mientras se escribía.
    /// </summary>
    internal void Rebind(ShellItem item)
    {
        if (ReferenceEquals(item, _item))
            return;
        if (_item is INotifyPropertyChanged old)
            old.PropertyChanged -= OnItemChanged;
        var name = Name;
        _item = item;
        Listen(item);
        _iconRetries = 0;
        if (Name != name)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        // Ícono del Shell: el de la lectura nueva (si ya estaba en el archivo no cambia nada).
        if (_fileIcon is null)
            RaiseLater(nameof(Icon));
    }

    // ManagedShell carga el ícono en segundo plano y avisa ANTES de congelarlo: si la lista lo leía
    // en ese instante, WPF fallaba con "Must create DependencySource on same Thread as the
    // DependencyObject". El aviso se pasa al hilo de la interfaz y el ícono solo se entrega congelado.
    private void RaiseLater(string property)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;
        dispatcher.BeginInvoke(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property)),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>El ícono de Windows, solo si ya se puede usar desde este hilo (congelado).</summary>
    private ImageSource? ShellIcon
    {
        get
        {
            var icon = _item.LargeIcon;
            if (icon is null || icon.CheckAccess())
                return icon;
            // Todavía sin congelar: se vuelve a pedir en un momento.
            if (_iconRetries++ < 20)
                RaiseLater(nameof(Icon));
            return null;
        }
    }
    private int _iconRetries;

    /// <summary>Identificador estable: AppUserModelID, ruta del acceso directo o del archivo anclado.</summary>
    public string Id => _extra?.Id ?? _path ?? _item.FileName ?? _item.Path;
    // Las herramientas de Windows no traen nombre: el del Shell ya viene traducido (desktop.ini).
    public string Name => _extra is { Name.Length: > 0 } extra ? extra.Name : _item.DisplayName ?? Id;
    /// <summary>El ícono elegido con "Cambiar ícono" o, si no hay, el de Windows.</summary>
    public ImageSource? Icon => CustomIcons.Get(Id) ?? FileIcon ?? ShellIcon;

    // La caché de íconos de Windows se queda con el ícono que vio cuando el archivo faltaba o era
    // provisional (una app dañada y reinstalada, el cubo gris de las apps web de Chromium): las apps
    // de escritorio lo leen directo del archivo, en segundo plano, y se guarda por fecha del archivo
    // (al reinstalar cambia y se vuelve a leer).
    private ImageSource? FileIcon
    {
        get
        {
            if (!_fileIconRead && !IsFile && _extra is null && !AppActions.IsPackaged(this))
            {
                _fileIconRead = true;
                Task.Run(() =>
                {
                    if (AppActions.ShortcutIconFile(this) is not { } file)
                        return;
                    var key = file + "|" + File.GetLastWriteTimeUtc(file).Ticks;
                    ImageSource? icon;
                    lock (FileIcons)
                        FileIcons.TryGetValue(key, out icon);
                    icon ??= CustomIcons.FromFile(file);
                    if (icon is null)
                        return;
                    lock (FileIcons)
                        FileIcons[key] = icon;
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        _fileIcon = icon;
                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
                    });
                });
            }
            return _fileIcon;
        }
    }
    private static readonly Dictionary<string, ImageSource> FileIcons = new(StringComparer.OrdinalIgnoreCase);
    private ImageSource? _fileIcon;
    private bool _fileIconRead;
    public string Group => GroupOf(Name);

    /// <summary>Archivo, acceso directo o carpeta anclado (no está en el catálogo de apps).</summary>
    public bool IsFile => _path != null;

    public bool IsPinned => StartMenuService.IsPinned(Id);

    // Para el menú contextual (se consultan al abrirlo).
    public bool CanOpenLocation => AppActions.CanOpenLocation(this);
    public bool CanRunAsAdmin => AppActions.CanRunAsAdmin(this);
    public bool CanUninstall => !IsFile && _extra is null && !IsWindowsTool && AppActions.CanUninstall(this);
    /// <summary>"Nueva ventana de incógnito/privada/InPrivate" si es un navegador (null si no).</summary>
    public string? PrivateWindowLabel => AppActions.PrivateWindow(this)?.Label;
    public bool CanOpenPrivateWindow => PrivateWindowLabel != null;

    /// <summary>Herramienta de Windows (Servicios, Desfragmentar…): no va en "Todas las apps", sí en la búsqueda.</summary>
    public bool IsSystemTool => _systemTool ??= !IsFile && _extra is null && SystemTools.IsTool(Id);
    private bool? _systemTool;

    /// <summary>No viene de shell:AppsFolder (ver <see cref="ExtraApps"/>).</summary>
    public bool IsExtra => _extra != null;
    internal ExtraApp? ExtraData => _extra;

    /// <summary>Qué es, para la búsqueda: aplicación, herramienta de Windows, archivo o carpeta.</summary>
    /// <summary>Ejecutable encontrado por lo escrito (como en Ejecutar), no por su nombre.</summary>
    public bool IsCommand { get; internal set; }

    public string Kind => IsCommand ? Loc.T("Comando") : IsFile ? (Directory.Exists(Id) ? Loc.T("Carpeta") : Loc.T("Archivo"))
        : IsWindowsTool ? Loc.T("Herramienta de Windows") : Loc.T("Aplicación");

    internal bool IsWindowsTool => _extra?.Tool == true || IsSystemTool || _extra is null && StartMenuService.IsToolName(Name);

    private bool _selected;

    /// <summary>Resultado elegido en la búsqueda: el que abre Enter y muestra el panel de detalles.</summary>
    public bool IsSelected
    {
        get => _selected;
        internal set
        {
            if (_selected == value)
                return;
            _selected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
    public bool HasCustomIcon => CustomIcons.Has(Id);

    internal void NotifyPinned() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPinned)));

    public bool IsPinnedToTaskbar => TaskbarPins.IsPinned(Id);

    internal void NotifyTaskbarPinned() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPinnedToTaskbar)));

    internal void NotifyIcon()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasCustomIcon)));
    }

    /// <summary>ShellItem del archivo anclado (para liberarlo al desanclarlo).</summary>
    internal ShellItem Item => _item;

    public void Launch()
    {
        // Un anclado cuyo archivo ya no está (se borró o se movió): avisar en vez de fallar en silencio.
        if (_extra is null && IsFile && !File.Exists(Id) && !Directory.Exists(Id))
        {
            Log.Info($"No se pudo abrir {Name}: ya no existe {Id}");
            Notifications.NotificationService.ShowLocal(Loc.F("No se encontró {0}", Name),
                Loc.T("Se movió o se borró. Quítalo y vuelve a anclarlo."));
            StartMenuService.Refresh();
            return;
        }
        if (_extra is null && IsFile && Directory.Exists(Id))
        {
            // Una carpeta va a Archivos o al Explorador, según la opción.
            StartMenuService.OpenPath(Id);
            return;
        }
        // El Bloc de notas de Windows (o un texto anclado) abre el de Strata UI, si se eligió.
        if (_extra is null && (IsFile ? Notepad.WindowsNotepad.TryOpenInStrata(Id)
                : Notepad.WindowsNotepad.IsWindowsNotepad(Id) && Notepad.WindowsNotepad.TryOpenInStrata([])))
            return;
        // El Explorador de Windows (la app o explorer.exe anclado) abre Archivos, si se eligió.
        if (_extra is null && Files.ExplorerRedirect.TryOpen(Id, ""))
            return;
        LaunchPlacement.Remember();
        try
        {
            // Sin carpeta de trabajo, el programa abría en la de Strata UI (C:\Program Files\StrataUI);
            // un acceso directo usa la suya de todas formas.
            Process.Start(_extra is { } extra
                ? new ProcessStartInfo(extra.Launch) { UseShellExecute = true, WorkingDirectory = extra.WorkingDirectory ?? "" }
                : IsFile
                ? new ProcessStartInfo(Id) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(Id) ?? "" }
                : new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{Id}") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            LogLaunchError(Name, ex);
        }
    }

    /// <summary>
    /// Registra que no se pudo abrir algo. Cancelar el permiso de administrador (o el aviso de
    /// Windows de un acceso directo roto) no es un error.
    /// </summary>
    internal static void LogLaunchError(string name, Exception ex)
    {
        if (ex is System.ComponentModel.Win32Exception { NativeErrorCode: Tweaks.Elevation.Cancelled })
            Log.Info($"Abrir {name}: cancelado por el usuario");
        else
            Log.Error($"No se pudo abrir {name}", ex);
    }

    private static string GroupOf(string name)
    {
        char c = string.IsNullOrEmpty(name) ? '#' : char.ToUpperInvariant(name.Normalize(System.Text.NormalizationForm.FormD)[0]);
        return char.IsLetter(c) ? c.ToString() : "#";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Archivo reciente (acceso directo de la carpeta Recent).</summary>
public sealed record RecentItem(string Name, string Path, DateTime When, ImageSource? Icon)
{
    public string WhenText => (DateTime.Now - When).TotalHours < 24 ? When.ToString("t") : When.ToString("d");

    public void Open()
    {
        if (Files.ExplorerRedirect.TryOpen(Path, ""))
            return;
        LaunchPlacement.Remember();
        try
        {
            Process.Start(new ProcessStartInfo(Path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            StartApp.LogLaunchError(Name, ex);
        }
    }
}

/// <summary>
/// Datos del menú Inicio: catálogo de apps (el mismo que usa Windows), anclados, recientes,
/// usuario y acciones de energía. Es único para toda la app y se carga en segundo plano.
/// </summary>
public static partial class StartMenuService
{
    private static ShellFolder? _appsFolder;

    // Apps comunes que se anclan la primera vez si están instaladas (por fragmento del ID o nombre).
    private static readonly string[] DefaultPins =
    [
        "Microsoft.Windows.Explorer", "windows.immersivecontrolpanel", "Brave", "Chrome", "MSEdge", "Firefox",
        "Microsoft.WindowsStore", "Microsoft.WindowsTerminal", "Microsoft.WindowsNotepad", "Microsoft.WindowsCalculator",
        "Microsoft.Windows.Photos", "Microsoft.Paint", "Steam", "Discord", "Spotify", "Code",
    ];

    public static ObservableCollection<StartApp> Apps { get; } = new();
    public static ObservableCollection<StartApp> Pinned { get; } = new();

    public static string UserName { get; } = GetUserDisplayName();

    private static readonly Lazy<ImageSource?> Picture = new(LoadUserPicture);

    /// <summary>Foto de la cuenta de Windows (null si no tiene).</summary>
    public static ImageSource? UserPicture => Picture.Value;

    /// <summary>Windows guarda la ruta de la foto, en varios tamaños, por SID del usuario.</summary>
    private static ImageSource? LoadUserPicture()
    {
        try
        {
            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows\CurrentVersion\AccountPicture\Users\{sid}");
            var path = new[] { "Image192", "Image240", "Image96", "Image448" }
                .Select(name => key?.GetValue(name) as string)
                .FirstOrDefault(p => p != null && File.Exists(p));
            if (path is null)
                return null;
            var image = new System.Windows.Media.Imaging.BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path);
            image.DecodePixelWidth = 96;
            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex)
        {
            Log.Error("No se pudo cargar la foto de la cuenta", ex);
            return null;
        }
    }
    public static string UserInitials => string.Concat(UserName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                                              .Take(2).Select(w => char.ToUpperInvariant(w[0])));

    private static System.Windows.Threading.DispatcherTimer? _rebuildTimer;

    public static void Initialize()
    {
        ApplyIconSizes();
        Settings.Changed += ApplyIconSizes;
        // La carpeta se llena de forma asíncrona (cientos de eventos): se reconstruye la lista
        // cuando deja de cambiar durante un momento.
        _rebuildTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _rebuildTimer.Tick += (_, _) =>
        {
            _rebuildTimer.Stop();
            Rebuild(onlyIfChanged: true);
        };
        _appsFolder = OpenAppsFolder(() =>
        {
            _rebuildTimer.Stop();
            _rebuildTimer.Start();
        });
        _rebuildTimer.Start();
        CustomIcons.Changed += id =>
        {
            foreach (var app in Apps.Concat(_files.Values).Where(a => a.Id == id))
                app.NotifyIcon();
        };
        WatchStartFolders();
        WatchUninstallKeys();
        ScanExtras();
        OrphanWebApps.SweepAsync();
    }

    public static void Shutdown()
    {
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _appsFolder?.Dispose();
        _pendingFolder?.Dispose();
    }

    private static ShellFolder OpenAppsFolder(Action changed)
    {
        var folder = new ShellFolder("shell:AppsFolder", IntPtr.Zero, loadAsync: true, watchChanges: true);
        folder.Files.CollectionChanged += (_, _) => Application.Current.Dispatcher.BeginInvoke(changed);
        return folder;
    }

    // ── Volver a leer el catálogo ───────────────────────────────────────────
    // El aviso de cambios de shell:AppsFolder no siempre llega al desinstalar (ni al instalar una
    // app web): se vigilan las carpetas del menú Inicio y, si cambian, se lee el catálogo de nuevo.

    private static readonly List<FileSystemWatcher> _watchers = new();
    private static ShellFolder? _pendingFolder;
    private static System.Windows.Threading.DispatcherTimer? _refreshTimer, _swapTimer;
    private static bool _secondPass;

    private static void WatchStartFolders()
    {
        // También las bibliotecas de Steam y Epic y el escritorio: instalar o quitar un juego, o un
        // acceso directo de programa, cambia la lista.
        var desktops = new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory }
            .Select(Environment.GetFolderPath).Where(Directory.Exists).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extra = ExtraApps.WatchedFolders().Where(Directory.Exists).Concat(desktops).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms }
                     .Select(Environment.GetFolderPath).Where(Directory.Exists).Concat(extra))
        {
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = !extra.Contains(root),
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                };
                // Del escritorio solo cuentan los accesos directos (una descarga o un temporal ahí
                // volvía a leer el catálogo entero, dos veces).
                bool onlyShortcuts = desktops.Contains(root);
                bool Counts(string? path) => !onlyShortcuts || path is not null
                    && (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".url", StringComparison.OrdinalIgnoreCase));
                FileSystemEventHandler changed = (_, e) =>
                {
                    if (Counts(e.FullPath))
                        Application.Current?.Dispatcher.BeginInvoke(Refresh);
                };
                watcher.Created += changed;
                watcher.Deleted += changed;
                watcher.Renamed += (_, e) =>
                {
                    if (Counts(e.FullPath) || Counts(e.OldFullPath))
                        Application.Current?.Dispatcher.BeginInvoke(Refresh);
                };
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Log.Error($"No se pudo vigilar {root}", ex);
            }
        }

        // Quitar una app web desde el navegador borra su carpeta del perfil, aunque a veces deje el
        // acceso directo (ver OrphanWebApps): eso también vuelve a leer el catálogo.
        foreach (var resources in OrphanWebApps.ResourceFolders())
        {
            try
            {
                var watcher = new FileSystemWatcher(resources) { NotifyFilter = NotifyFilters.DirectoryName };
                watcher.Deleted += (_, _) => Application.Current?.Dispatcher.BeginInvoke(Refresh);
                watcher.Renamed += (_, _) => Application.Current?.Dispatcher.BeginInvoke(Refresh);
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Log.Error($"No se pudo vigilar {resources}", ex);
            }
        }
    }

    /// <summary>
    /// Vuelve a leer el catálogo de apps (después de instalar o desinstalar). La lista nueva se
    /// carga aparte y reemplaza a la actual cuando termina, así el menú no queda vacío a medias.
    /// </summary>
    public static void Refresh()
    {
        if (_appsFolder is null)
            return;
        // Un desinstalador borra varios accesos directos seguidos, y Windows tarda unos 3 s en
        // reflejarlos en shell:AppsFolder: se lee 4 s después del último cambio y otra vez por si acaso.
        if (_refreshTimer is null)
        {
            _refreshTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _refreshTimer.Tick += OnRefreshTick;
        }
        _secondPass = true;
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    private static DateTime _lastRead = DateTime.UtcNow;

    /// <summary>
    /// Al abrir el menú: si el catálogo se leyó hace más de medio minuto, se vuelve a leer ya (las
    /// apps de la Tienda se instalan sin tocar las carpetas que se vigilan).
    /// </summary>
    public static void RefreshIfStale()
    {
        if (_appsFolder is null || DateTime.UtcNow - _lastRead < TimeSpan.FromSeconds(30) || _refreshTimer?.IsEnabled == true)
            return;
        _secondPass = false;
        OnRefreshTick(null, EventArgs.Empty);
    }

    /// <summary>
    /// La lista de programas instalados del registro (la de "Aplicaciones instaladas"): la escribe
    /// cualquier instalador o desinstalador, también los que no ponen accesos directos en Inicio.
    /// </summary>
    private static void WatchUninstallKeys()
    {
        var thread = new Thread(() =>
        {
            const string path = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
            var keys = new List<Microsoft.Win32.RegistryKey>();
            foreach (var (hive, view) in new[] { (Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default),
                                                 (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64),
                                                 (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32) })
            {
                try
                {
                    if (Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view).OpenSubKey(path) is { } key)
                        keys.Add(key);
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                }
            }
            if (keys.Count == 0)
                return;
            var events = keys.Select(_ => new AutoResetEvent(false)).ToArray();
            while (true)
            {
                for (int i = 0; i < keys.Count; i++)
                    RegNotifyChangeKeyValue(keys[i].Handle.DangerousGetHandle(), true, RegNotifyName | RegNotifyLastSet,
                                            events[i].SafeWaitHandle.DangerousGetHandle(), true);
                WaitHandle.WaitAny(events);
                Application.Current?.Dispatcher.BeginInvoke(Refresh);
            }
        }) { IsBackground = true, Name = "Strata: programas instalados" };
        thread.Start();
    }

    private const int RegNotifyName = 0x1, RegNotifyLastSet = 0x4;

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(IntPtr key, bool watchSubtree, int filter, IntPtr eventHandle, bool asynchronous);

    private static void OnRefreshTick(object? sender, EventArgs e)
    {
        _refreshTimer?.Stop();
        _lastRead = DateTime.UtcNow;
        ScanExtras();
        OrphanWebApps.SweepAsync();
        _pendingFolder?.Dispose();
        _swapTimer ??= CreateSwapTimer();
        _pendingFolder = OpenAppsFolder(() =>
        {
            _swapTimer.Stop();
            _swapTimer.Start();
        });
        // Si la carpeta nueva carga sin avisar cambios, igual se cambia (hasta ~5 s de espera).
        _swapTries = 0;
        _swapTimer.Start();
    }

    private static int _swapTries;

    private static System.Windows.Threading.DispatcherTimer CreateSwapTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_pendingFolder is not { } fresh)
                return;
            if (fresh.Files.Count == 0)
            {
                if (++_swapTries < 10)
                    timer.Start(); // todavía cargando
                return;
            }
            var old = _appsFolder;
            _pendingFolder = null;
            _appsFolder = fresh;
            // Los cambios posteriores de la carpeta nueva van al reconstruir de siempre.
            fresh.Files.CollectionChanged += (_, _) => Application.Current.Dispatcher.BeginInvoke(() =>
            {
                _rebuildTimer!.Stop();
                _rebuildTimer.Start();
            });
            Rebuild();
            old?.Dispose();
            if (_secondPass)
            {
                _secondPass = false;
                _refreshTimer!.Start();
            }
        };
        return timer;
    }

    // ── Archivos y carpetas anclados ────────────────────────────────────────

    private static readonly Dictionary<string, StartApp> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Anclado que es una ruta (archivo, acceso directo o carpeta) en lugar de una app.</summary>
    internal static bool IsPathId(string id) => Path.IsPathFullyQualified(id);

    /// <summary>El archivo o carpeta anclado como app del menú (null si ya no existe).</summary>
    internal static StartApp? FileApp(string path)
    {
        if (_files.TryGetValue(path, out var app))
            return app;
        if (!File.Exists(path) && !Directory.Exists(path))
            return null;
        try
        {
            return _files[path] = new StartApp(new ShellItem(path), path);
        }
        catch (Exception ex)
        {
            Log.Error($"No se pudo leer {path}", ex);
            return null;
        }
    }

    /// <summary>Libera los archivos que ya no están anclados.</summary>
    internal static void ForgetFiles(ICollection<string> pinned)
    {
        foreach (var path in _files.Keys.Where(p => !pinned.Contains(p)).ToList())
        {
            _files[path].Item.Dispose();
            _files.Remove(path);
        }
    }

    /// <summary>Desancla de Inicio un archivo, acceso directo o carpeta.</summary>
    public static void UnpinPath(string path)
    {
        if (IsPathId(path) && FileApp(path) is { } app)
            SetPinned(app, false);
    }

    /// <summary>Ancla archivos, accesos directos o carpetas en Inicio.</summary>
    public static void PinPaths(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(IsPathId))
            if (FileApp(path) is { } app)
                SetPinned(app, true);
    }

    /// <summary>
    /// Tamaños de íconos del menú Inicio como recursos dinámicos: las plantillas los leen con
    /// DynamicResource, así que cambiar la opción en el Hub se refleja sin reabrir nada.
    /// </summary>
    public static void ApplyIconSizes() => ApplyIconSizes(IconPixels(Settings.Current));

    /// <summary>Límites del tamaño de los íconos (clic derecho en Inicio › Ver).</summary>
    public const double MinIconPixels = 20, MaxIconPixels = 96;

    /// <summary>Lo que medían chico, mediano y grande (antes de poder elegir cualquier tamaño).</summary>
    internal static double PixelsOf(StartIconSize size) => size switch
    {
        StartIconSize.Small => 26,
        StartIconSize.Large => 44,
        _ => 32,
    };

    public static double IconPixels(StrataSettings s) =>
        s.StartIconPixels > 0 ? Math.Clamp(s.StartIconPixels, MinIconPixels, MaxIconPixels) : PixelsOf(s.StartIconSize);

    /// <summary>Aplica un tamaño sin guardarlo (mientras se mueve el deslizador).</summary>
    public static void ApplyIconSizes(double tile)
    {
        // Las listas y cuadrículas crecen menos que los anclados, como con los tamaños fijos de antes.
        double row = Math.Round(Math.Clamp(tile * 0.75, 16, 48));
        double grid = Math.Round(tile * 1.18);
        double large = Math.Round(tile * 1.5);
        bool labels = Settings.Current.StartShowPinnedLabels;
        var resources = Application.Current.Resources;
        resources["StartTileIconSize"] = tile;
        // Sin nombres, el mosaico solo necesita el ícono y su margen.
        resources["StartTileWidth"] = labels ? Math.Max(tile + 64, Math.Round(tile * 1.6)) : tile + 32;
        resources["StartTileLabelVisibility"] = labels ? Visibility.Visible : Visibility.Collapsed;
        resources["StartTileIconMargin"] = new Thickness(0, 0, 0, labels ? 6 : 0);
        resources["StartRowIconSize"] = row;
        resources["StartGridIconSize"] = grid;
        resources["StartGridButtonSize"] = grid + 26;
        resources["StartLargeIconSize"] = large;
        resources["StartLargeTileWidth"] = large * 2.6;
    }

    // ── Apps de fuera del catálogo de Windows (ver ExtraApps) ───────────────

    private static List<ExtraApp> _extraFound = new();
    private static List<ExtraApp> _toolsFound = new();
    // Herramientas de Windows que no están en el catálogo: solo salen al buscar.
    private static List<StartApp> _tools = new();
    private static HashSet<string> _toolNames = new();

    /// <summary>Si hay una herramienta de Windows con ese nombre (el catálogo trae algunas con un ID propio, como el Administrador de tareas).</summary>
    internal static bool IsToolName(string name) => _toolNames.Contains(ExtraApps.NameKey(name));
    private static readonly Dictionary<string, StartApp> _extraApps = new(StringComparer.OrdinalIgnoreCase);
    private static bool _scanning;

    /// <summary>Ya se buscaron una vez los juegos y accesos directos (sin ellos el catálogo está incompleto).</summary>
    internal static bool ExtrasLoaded { get; private set; }

    /// <summary>Busca juegos y accesos directos en segundo plano y vuelve a armar la lista con ellos.</summary>
    private static async void ScanExtras()
    {
        if (_scanning)
            return;
        _scanning = true;
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            (_extraFound, _toolsFound) = await Task.Run(() => (ExtraApps.Scan(), SystemTools.Shortcuts()));
            Log.Info($"Apps de fuera del catálogo ({watch.ElapsedMilliseconds} ms): " + string.Join(" | ", _extraFound.Select(a => a.Name)));
            ExtrasLoaded = true;
            // Con una lectura nueva del catálogo en camino, ella arma la lista (ya con estos juegos).
            if (_pendingFolder is null)
                Rebuild();
            PinCleanup.Schedule();
        }
        finally
        {
            _scanning = false;
        }
    }

    /// <summary>La misma entrada mientras no cambie (así no se vuelve a leer su ícono).</summary>
    private static StartApp? ExtraStartApp(ExtraApp extra)
    {
        if (_extraApps.TryGetValue(extra.Id, out var known) && known.ExtraData == extra)
            return known;
        try
        {
            return _extraApps[extra.Id] = new StartApp(new ShellItem(extra.IconSource), extra);
        }
        catch (Exception ex)
        {
            Log.Error($"No se pudo leer el ícono de {extra.Name}", ex);
            return null;
        }
    }

    /// <param name="onlyIfChanged">Por avisos de la carpeta: si quedan las mismas apps no se toca la lista
    /// (la carpeta avisa en tandas y cada una volvía a armar el menú entero).</param>
    private static void Rebuild(bool onlyIfChanged = false)
    {
        if (_appsFolder is null)
            return;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (!RebuildCore(onlyIfChanged))
            return;
        Log.Info($"Catálogo de apps: {Apps.Count} apps en {watch.ElapsedMilliseconds} ms");
    }

    private static bool RebuildCore(bool onlyIfChanged)
    {
        if (_appsFolder is null)
            return false;
        // Las que ya estaban se conservan (con su ícono cargado): solo cambia el ShellItem de debajo.
        var known = new Dictionary<string, StartApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var old in Apps)
            if (old.IsCatalogItem)
                known.TryAdd(old.Id, old);
        var catalog = _appsFolder.Files.ToList()
            .Select(f =>
            {
                if ((f.FileName ?? f.Path) is { } id && known.Remove(id, out var same))
                {
                    same.Rebind(f);
                    return same;
                }
                return new StartApp(f);
            })
            .Where(a => !IsNoise(a.Name, a.Id))
            .ToList();
        // Lo que no está en el catálogo de Windows (juegos de Steam, Epic y GOG, accesos directos del
        // escritorio), salvo que ya haya una app con ese nombre (sin contar la puntuación).
        var names = catalog.Select(a => ExtraApps.NameKey(a.Name)).ToHashSet();
        foreach (var extra in _extraFound)
            if (names.Add(ExtraApps.NameKey(extra.Name)) && ExtraStartApp(extra) is { } app)
                catalog.Add(app);
        var tools = _toolsFound.Select(ExtraStartApp).OfType<StartApp>().ToList();
        _toolNames = tools.Select(t => ExtraApps.NameKey(t.Name)).ToHashSet();
        _tools = tools.Where(t => names.Add(ExtraApps.NameKey(t.Name))).ToList();
        _toolTargets = null;
        var items = catalog.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        // Las mismas apps (las mismas instancias, en el mismo orden): la lista no se toca.
        if (items.SequenceEqual(Apps) || onlyIfChanged && items.Count == Apps.Count
            && items.Zip(Apps).All(pair => pair.First.Id == pair.Second.Id && pair.First.Name == pair.Second.Name))
        {
            WarmToolTargets();
            return false;
        }

        Apps.Clear();
        foreach (var app in items)
            Apps.Add(app);
        AppActions.ForgetTargets();
        CommandPaths.Clear();
        WarmToolTargets();

        // Con pocas apps el catálogo todavía se está cargando: no decidir los anclados por defecto aún.
        if (items.Count > 20)
            PinLayout.EnsureLayout(() => DefaultPinIds(items));
        PinLayout.RebuildViews();
        if (items.Count > 20)
            TaskbarPins.OnCatalogLoaded();
        PinCleanup.Schedule();
        return true;
    }

    /// <summary>
    /// Apps comunes instaladas, en el orden de la lista. Se ignoran los accesos tipo URL
    /// (steam://rungameid/…), que son juegos y no la app que se busca.
    /// </summary>
    private static List<string> DefaultPinIds(IReadOnlyList<StartApp> items)
    {
        var candidates = items.Where(a => !a.Id.Contains("://", StringComparison.Ordinal)).ToList();
        return DefaultPins
            .Select(pin => candidates.FirstOrDefault(a => a.Name.Equals(pin, StringComparison.OrdinalIgnoreCase))
                           ?? candidates.FirstOrDefault(a => a.Id.Contains(pin, StringComparison.OrdinalIgnoreCase)))
            .Where(a => a != null)
            .Select(a => a!.Id)
            .Distinct()
            .Take(18)
            .ToList();
    }

    /// <summary>
    /// Lo que no es una app y algunos instaladores ponen en Inicio: desinstaladores, documentos
    /// (manuales en PDF, léame, licencias, notas de versión), enlaces a sitios web y ayudas.
    /// "Todas las apps" de Windows los muestra; Inicio de Strata UI solo lista apps.
    /// </summary>
    /// <param name="id">AppUserModelID, ruta ("{carpeta conocida}\…\archivo.ext") o dirección.</param>
    internal static bool IsNoise(string name, string id)
    {
        if (NoiseName().IsMatch(name.Trim()))
            return true;
        // Enlaces a sitios web (los de juegos, como steam://rungameid/…, sí abren una app).
        if (id.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || id.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return true;
        // Los AppUserModelID no llevan barra invertida: solo una ruta dice qué archivo abre.
        if (!id.Contains('\\') || id.Contains("://", StringComparison.Ordinal))
            return false;
        string file = id[(id.LastIndexOf('\\') + 1)..];
        int dot = file.LastIndexOf('.');
        if (dot < 0)
            return false;
        string ext = file[dot..];
        return NoiseExtensions.Contains(ext)
               || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && UninstallerExe().IsMatch(file[..dot]);
    }

    private static readonly HashSet<string> NoiseExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".txt", ".rtf", ".doc", ".docx", ".odt", ".xps", ".md", ".log", ".ini", ".xml", ".nfo",
        ".chm", ".hlp", ".htm", ".html", ".mht", ".mhtml", ".url", ".website",
    };

    // Nombres de accesos directos que no son la app: "Uninstall X", "X Uninstaller", "Desinstalar X",
    // "Readme", "X User Manual", "X Help", "X Website", "Release Notes", "License"…
    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(uninstall|un-install|desinstalar|désinstaller|deinstallieren|desinstalação)\b"
        + @"|\b(uninstall|uninstaller|desinstalador|deinstallation)$"
        + @"|\b(read ?me|l[ée]ame|leia-me|lisez-moi|liesmich)\b"
        + @"|\b(user'?s?|owner'?s?|reference) (manual|guide)\b|\bmanual del usuario\b|\b(manual|handbuch|documentation|documentación)$"
        + @"|\b(release notes|what'?s new|changelog|change log|notas de la versión)\b"
        + @"|\b(license|licence|eula|licencia)( agreement)?$"
        + @"|\b(web ?site|home ?page|on the web|sitio web|página web)$"
        // "Help" o "X Help File", pero no la app "Get Help" (Obtener ayuda) de Windows.
        + @"|^(help|ayuda)$|\b(help|ayuda) (file|topics)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex NoiseName();

    // Ejecutables de desinstaladores (Inno Setup unins000, NSIS uninst/uninstall, "uninstaller", "Uninstall X").
    [System.Text.RegularExpressions.GeneratedRegex(@"^(unins\d*|uninst(all)?(er)?|uninstall.*|.*[-_ ]uninstall(er)?)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex UninstallerExe();

    public static bool IsPinned(string id) => PinLayout.Contains(id);

    public static void SetPinned(StartApp app, bool pinned)
    {
        if (pinned)
            PinLayout.Pin(app.Id);
        else
            PinLayout.Unpin(app.Id);
        app.NotifyPinned();
    }

    /// <summary>Vuelve a los anclados por defecto (borra secciones y carpetas).</summary>
    public static void ResetPinned()
    {
        Settings.Current.StartLayout = null;
        Settings.Current.PinnedStartApps = null;
        Rebuild();
    }

    public static IReadOnlyList<StartApp> Search(string query)
    {
        query = query.Trim();
        if (query.Length == 0)
            return [];
        var scored = Apps.Concat(_tools)
            .Select(a => (App: a, Score: Score(a.Name, query)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.App.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(30)
            .ToList();
        var found = scored.Select(x => x.App).ToList();
        if (CommandResult(query) is { } command)
        {
            found.Remove(command);
            // La herramienta que abre el comando va primero; el ejecutable suelto, después de las apps con ese nombre.
            found.Insert(command.IsCommand ? scored.Count(x => x.Score == 3 && x.App != command) : 0, command);
        }
        return found;
    }

    // Ruta de cada comando ya buscado (null: no existe). Buscarlo recorre System32 y cada carpeta del
    // PATH (~100 ms): se hace en segundo plano (ResolveCommandAsync) y Search solo usa lo ya sabido.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> CommandPaths = new(StringComparer.OrdinalIgnoreCase);

    private static bool LooksLikeCommand(string query) =>
        query.Length >= 2 && query.IndexOfAny([' ', '"', '\\', '/', ':', '*', '?']) < 0;

    /// <summary>Si lo escrito puede ser un comando que todavía no se buscó en disco.</summary>
    public static bool NeedsCommandLookup(string query)
    {
        query = query.Trim();
        return LooksLikeCommand(query) && !CommandPaths.ContainsKey(query);
    }

    /// <summary>Busca el comando fuera del hilo de la interfaz; después Search ya lo incluye.</summary>
    public static Task ResolveCommandAsync(string query)
    {
        query = query.Trim();
        return Task.Run(() =>
        {
            if (CommandPaths.Count > 500)
                CommandPaths.Clear();
            string? path = null;
            try { path = ResolveCommand(query); }
            catch (Exception) { } // registro o carpeta inaccesible: no es un comando
            CommandPaths[query] = path;
        });
    }

    private static Dictionary<string, StartApp>? _toolTargets;
    private static int _toolTargetsVersion;

    /// <summary>
    /// Arma en segundo plano el mapa destino → herramienta de Windows (pide al Shell el destino de
    /// cada acceso directo): hacerlo al escribir el primer comando trababa la búsqueda.
    /// </summary>
    private static void WarmToolTargets()
    {
        var version = ++_toolTargetsVersion;
        var tools = Apps.Where(a => a.IsWindowsTool).Concat(_tools)
            .Select(t => (Tool: t, t.Id, t.ExtraData, t.IsFile))
            .ToList();
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        Task.Run(() =>
        {
            var map = tools.Select(t => (t.Tool, Target: AppActions.TargetFor(t.Id, t.ExtraData, t.IsFile)))
                .Where(x => x.Target != null)
                .GroupBy(x => x.Target!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Tool, StringComparer.OrdinalIgnoreCase);
            if (dispatcher is null)
                return;
            dispatcher.BeginInvoke(() =>
            {
                if (version == _toolTargetsVersion)
                    _toolTargets = map;
            }, System.Windows.Threading.DispatcherPriority.Background);
        });
    }

    /// <summary>
    /// Lo escrito como comando ("cmd", "regedit", "devmgmt.msc"): la herramienta de Windows que abre ese
    /// ejecutable o, si no hay, el ejecutable del PATH o de App Paths. Solo una palabra sin ruta.
    /// </summary>
    private static StartApp? CommandResult(string query)
    {
        if (!LooksLikeCommand(query) || !CommandPaths.TryGetValue(query, out var path) || path is null)
            return null;
        _toolTargets ??= Apps.Where(a => a.IsWindowsTool).Concat(_tools).Select(t => (Tool: t, Target: AppActions.TargetPath(t)))
            .Where(x => x.Target != null)
            .GroupBy(x => x.Target!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Tool, StringComparer.OrdinalIgnoreCase);
        if (_toolTargets.TryGetValue(path, out var tool))
            return tool;
        var file = FileResult(path);
        if (file != null)
            file.IsCommand = true;
        return file;
    }

    /// <summary>Ruta completa de un comando como lo encuentra Ejecutar: System32, el PATH y App Paths.</summary>
    internal static string? ResolveCommand(string name)
    {
        string[] extensions = Path.HasExtension(name) ? [""] : [".exe", ".msc", ".cpl", ".bat", ".cmd"];
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Prepend(Environment.SystemDirectory);
        foreach (var folder in folders)
            foreach (var extension in extensions)
            {
                try
                {
                    var path = Path.Combine(Environment.ExpandEnvironmentVariables(folder.Trim('"')), name + extension);
                    if (Path.IsPathFullyQualified(path) && File.Exists(path))
                        return Path.GetFullPath(path);
                }
                catch (Exception) { } // carpeta inválida en el PATH
            }
        var key = Path.HasExtension(name) ? name : name + ".exe";
        foreach (var root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            using var appPath = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + key);
            if (appPath?.GetValue(null) is string value
                && Environment.ExpandEnvironmentVariables(value.Trim().Trim('"')) is var target
                && Path.IsPathFullyQualified(target) && File.Exists(target))
                return target;
        }
        return null;
    }

    // Prioriza: empieza con la búsqueda > alguna palabra empieza con ella > la contiene.
    private static int Score(string name, string query)
    {
        if (name.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
            return 3;
        if (name.Split(' ', '-', '.').Any(w => w.StartsWith(query, StringComparison.CurrentCultureIgnoreCase)))
            return 2;
        return name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ? 1 : 0;
    }

    /// <summary>Un archivo o carpeta encontrado al buscar (ver <see cref="FileSearch"/>).</summary>
    public static StartApp? FileResult(string path)
    {
        try
        {
            return new StartApp(new ShellItem(path), path);
        }
        catch (Exception ex)
        {
            Log.Error($"No se pudo leer {path}", ex);
            return null;
        }
    }

    public static IReadOnlyList<RecentItem> GetRecent(int count)
    {
        try
        {
            var folder = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            return new DirectoryInfo(folder).EnumerateFiles("*.lnk")
                .OrderByDescending(f => f.LastWriteTime)
                .Take(count)
                .Select(f => new RecentItem(Path.GetFileNameWithoutExtension(f.Name), f.FullName, f.LastWriteTime,
                                            FileIcon(f.FullName)))
                .ToList();
        }
        catch (IOException)
        {
            return [];
        }
    }

    /// <summary>Ícono del archivo (el del destino, en accesos directos) obtenido de forma síncrona.</summary>
    private static ImageSource? FileIcon(string path)
    {
        var info = new ShFileInfo();
        if (SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiIcon | ShgfiSmallIcon) == IntPtr.Zero
            || info.Icon == IntPtr.Zero)
            return null;
        try
        {
            var image = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                info.Icon, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally
        {
            DestroyIcon(info.Icon);
        }
    }

    private const uint ShgfiIcon = 0x100, ShgfiSmallIcon = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShFileInfo info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    /// <summary>Ejecuta un comando escrito en el buscador (como Win+R) si no hay apps que coincidan.</summary>
    public static bool RunCommand(string command)
    {
        if (Notepad.WindowsNotepad.IsWindowsNotepad(command.Trim()) && Notepad.WindowsNotepad.TryOpenInStrata([]))
            return true;
        if (Notepad.WindowsNotepad.TryOpenInStrata(command.Trim().Trim('"')))
            return true;
        if (Files.ExplorerRedirect.TryOpen(command))
            return true;
        LaunchPlacement.Remember();
        try
        {
            Process.Start(new ProcessStartInfo(command.Trim()) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void OpenFolder(Environment.SpecialFolder folder) => OpenPath(Environment.GetFolderPath(folder));

    public static void OpenDownloads() => OpenPath("shell:Downloads");

    /// <summary>
    /// Abre una carpeta (o muestra un archivo seleccionado en la suya) en Archivos de Strata UI o, si
    /// se eligió el de Windows (o es una ruta shell: que Archivos no lee), en el Explorador.
    /// </summary>
    public static void OpenPath(string? path, bool select = false)
    {
        if (path is "shell:Downloads" && Modules.OptionalModules.Files.ReplacesExplorer)
            path = Places.Downloads;
        if (Modules.OptionalModules.Files.ReplacesExplorer && (path is null || !path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)))
        {
            App.Current.OpenFiles(path);
            return;
        }
        if (path is null)
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true })?.Dispose();
        else if (select)
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();
        else
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }

    // ── Energía ─────────────────────────────────────────────────────────────

    public static void Lock() => ShellHelper.Lock();
    public static void SignOut() => ShellHelper.Logoff();
    public static void Sleep() => SetSuspendState(false, false, false);
    public static void Restart() => Shutdown("/r /t 0");
    public static void PowerOff() => Shutdown("/s /t 0");

    private static void Shutdown(string args) =>
        Process.Start(new ProcessStartInfo("shutdown.exe", args) { CreateNoWindow = true, UseShellExecute = false })?.Dispose();

    /// <summary>
    /// Hay actualizaciones de Windows esperando un reinicio: el menú de energía ofrece "Actualizar y
    /// apagar" y "Actualizar y reiniciar", como el de Windows (que lee las mismas marcas).
    /// </summary>
    public static bool UpdatesPending
    {
        get
        {
            try
            {
                using var orchestrator = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\Orchestrator");
                if (orchestrator?.GetValue("ShutdownFlyoutOptions") is int options && options != 0)
                    return true;
                using var required = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
                using var pending = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
                return required != null || pending != null;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>Instala las actualizaciones pendientes y apaga (como "Actualizar y apagar" de Windows).</summary>
    public static void UpdateAndPowerOff() => InstallUpdatesAnd(ShutdownPowerOff);

    /// <summary>Instala las actualizaciones pendientes y reinicia.</summary>
    public static void UpdateAndRestart() => InstallUpdatesAnd(ShutdownRestart);

    /// <summary>
    /// InitiateShutdown con SHUTDOWN_INSTALL_UPDATES: Windows instala lo pendiente antes de apagar o
    /// reiniciar. Necesita el privilegio de apagado del proceso, que se activa antes.
    /// </summary>
    private static void InstallUpdatesAnd(uint action)
    {
        EnableShutdownPrivilege();
        uint error = InitiateShutdown(null, null, 0, action | ShutdownInstallUpdates | ShutdownForceOthers,
                                      ReasonMajorOperatingSystem | ReasonMinorUpgrade | ReasonFlagPlanned);
        if (error != 0)
        {
            Log.Info($"InitiateShutdown con actualizaciones falló ({error}); se apaga sin ellas");
            Shutdown(action == ShutdownRestart ? "/r /t 0" : "/s /t 0");
        }
    }

    private static void EnableShutdownPrivilege()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TokenAdjustPrivileges | TokenQuery, out var token))
            return;
        try
        {
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out long luid))
                return;
            var privileges = new TokenPrivileges { Count = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private const uint ShutdownForceOthers = 0x1, ShutdownRestart = 0x4, ShutdownPowerOff = 0x8, ShutdownInstallUpdates = 0x40;
    private const uint ReasonMajorOperatingSystem = 0x00020000, ReasonMinorUpgrade = 0x3, ReasonFlagPlanned = 0x80000000;
    private const uint TokenAdjustPrivileges = 0x20, TokenQuery = 0x8, SePrivilegeEnabled = 0x2;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint InitiateShutdown(string? machine, string? message, uint grace, uint flags, uint reason);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, uint length,
                                                     IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("powrprof.dll")]
    private static extern bool SetSuspendState(bool hibernate, bool force, bool disableWakeEvent);

    private static string GetUserDisplayName()
    {
        try
        {
            var size = 256u;
            var buffer = new System.Text.StringBuilder((int)size);
            // NameDisplay = 3: nombre completo de la cuenta (Microsoft o local), si existe.
            if (GetUserNameEx(3, buffer, ref size) && buffer.Length > 0)
                return buffer.ToString();
        }
        catch (Exception)
        {
        }
        return Environment.UserName;
    }

    [DllImport("secur32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserNameEx(int format, System.Text.StringBuilder name, ref uint size);
}
