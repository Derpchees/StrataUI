using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Strata.Shell.Services.Localization;

namespace Strata.Shell.Services;

/// <summary>Alineación de Inicio y las apps; "Windows" sigue la de la barra de Windows.</summary>
public enum TaskbarAlignment { Center, Left, Windows }

/// <summary>En qué barras aparece cada ventana abierta (las mismas opciones que Windows).</summary>
public enum TaskbarAppsMode { Windows, AllTaskbars, MainAndOwn, OwnOnly }

/// <summary>Borde de la pantalla donde va la barra.</summary>
public enum TaskbarPosition { Bottom, Top, Left, Right }

/// <summary>
/// Segunda barra de un monitor, en el borde opuesto, y qué lleva. Con "Apps" o "Status" las dos
/// barras se reparten el contenido; con "Full" las dos llevan todo.
/// </summary>
public enum SecondBarContent { None, Apps, Status, Full }

/// <summary>Estilo de la barra de un monitor: el del tema, sin fondo o con un color propio.</summary>
public enum BarStyle { Theme, Clear, Color }

/// <summary>
/// Cómo se ve lo que suena en la barra: carátula con título y artista, carátula con el título, solo
/// la carátula, solo el texto o solo los botones.
/// </summary>
public enum MediaStyle { Full, Compact, Cover, Text, Controls }
/// <summary>Avance de la canción en la barra: nada, un anillo alrededor de la carátula o una línea debajo.</summary>
public enum MediaProgress { None, Ring, Line }

public enum StrataTheme
{
    // Estilos: System es Mica y Transparent, Translúcido. Light y Dark son esquemas (solo claro u
    // oscuro); LiquidGlass y LiquidGlassDark ya no existen: quedan para leer ajustes de antes.
    // (Se guardan por nombre: un estilo nuevo va aquí, antes de los esquemas, sin mover nada guardado.)
    System, Light, Dark, Transparent, LiquidGlass, LiquidGlassDark, Material, Clear, Solid,
    // Esquemas de color (ver Themes/ThemeCatalog). Siempre al final: ver Settings.IsScheme.
    Midnight, Nord, Dracula, CatppuccinMocha, CatppuccinLatte, TokyoNight, RosePine, Gruvbox,
}

public enum StartMenuStyle { Windows11, List, Fullscreen, Compact, Spotlight, Icons, Profile }

public enum StartIconSize { Small, Medium, Large }

/// <summary>Sección de apps ancladas con nombre.</summary>
public sealed class PinSection
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = Loc.T("Anclado");
    public List<PinEntry> Items { get; set; } = new();
}

/// <summary>Elemento anclado: una app (<see cref="AppId"/>) o una carpeta con varias.</summary>
public sealed class PinEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string? AppId { get; set; }
    public string? FolderName { get; set; }
    public List<string>? FolderApps { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFolder => FolderApps != null;

    /// <summary>Espacio vacío que ocupa una celda (sin app ni carpeta).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsGap => FolderApps is null && AppId is null;
}

public enum StartIconKind { Strata, Windows, WindowsMono, Circle, Dot, Grid, Search }

/// <summary>
/// Lo que puede llevar una barra. Cada barra tiene su lista, en orden y con la zona de cada uno
/// (modo edición); las apps abiertas (<see cref="Apps"/>) se estiran en el espacio libre de su
/// zona. Cada monitor lleva cada elemento una sola vez.
/// </summary>
public enum BarItem { Start, Media, Tray, Network, Bluetooth, Brightness, Volume, Battery, Cpu, Gpu, Ram, Fps, FreeRam, Clock, Notifications, Apps, NetSpeed, Screenshot, Power, Clipboard, Desktops }

/// <summary>Una barra de un monitor: su borde, sus elementos en orden y la zona de cada uno.</summary>
public sealed class BarConfig
{
    public TaskbarPosition Edge { get; set; }
    public List<BarItem> Items { get; set; } = new();
    /// <summary>Zona de cada elemento a lo largo de la barra; sin entrada, al final.</summary>
    public Dictionary<BarItem, BarZone> Zones { get; set; } = new();

    public BarConfig Clone() => new() { Edge = Edge, Items = [.. Items], Zones = new(Zones) };
}

/// <summary>
/// Diseño de un monitor (modo edición): sus barras, de cero a cuatro, una por borde. Las de arriba
/// y abajo ocupan todo el ancho; las de los lados van entre ellas.
/// </summary>
public sealed class ScreenLayout
{
    public List<BarConfig> Bars { get; set; } = new();

    public ScreenLayout Clone() => new() { Bars = Bars.Select(b => b.Clone()).ToList() };
}

/// <summary>Widgets de escritorio (ver Services/Widgets).</summary>
public enum WidgetKind { Clock, Visualizer, Custom, Cpu, Gpu, Fps, NetSpeed, Ram, Battery, Media, Calendar, Disks }

/// <summary>
/// Un widget del escritorio: su monitor y su posición como fracción del espacio libre del área de
/// trabajo (0 = arriba/izquierda, 1 = abajo/derecha), así sigue en su lugar si cambia la resolución.
/// </summary>
public sealed class WidgetConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public WidgetKind Kind { get; set; }
    public string? Device { get; set; }
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.25;
    /// <summary>Tamaño: 0,75 chico, 1 mediano, 1,5 grande.</summary>
    public double Scale { get; set; } = 1;
    /// <summary>Reloj: la fecha debajo de la hora.</summary>
    public bool ShowDate { get; set; } = true;
    /// <summary>No se mueve al arrastrarlo.</summary>
    public bool Locked { get; set; }
    /// <summary>Widget importado (<see cref="WidgetKind.Custom"/>): el ID de su módulo.</summary>
    public string? Module { get; set; }

    public WidgetConfig Clone() => (WidgetConfig)MemberwiseClone();
}

/// <summary>
/// Dónde va un elemento a lo largo de su barra: al final (derecha o abajo, lo de siempre), al
/// principio (izquierda o arriba) o en el centro.
/// </summary>
public enum BarZone { End, Start, Center }

/// <summary>Esquina (o centro de un borde) de la pantalla donde aparecen los avisos.</summary>
public enum NotificationCorner { BottomRight, BottomLeft, TopRight, TopLeft, TopCenter, BottomCenter }

public static class NotificationCornerExtensions
{
    public static bool IsTop(this NotificationCorner corner) =>
        corner is NotificationCorner.TopLeft or NotificationCorner.TopRight or NotificationCorner.TopCenter;

    public static bool IsLeft(this NotificationCorner corner) =>
        corner is NotificationCorner.TopLeft or NotificationCorner.BottomLeft;

    public static bool IsCenter(this NotificationCorner corner) =>
        corner is NotificationCorner.TopCenter or NotificationCorner.BottomCenter;
}

/// <summary>Cómo aparecen y se cierran los paneles, el menú Inicio y los avisos.</summary>
public enum PanelAnimation { Slide, Fade, Zoom, Pop, Rise, None, Spring, Unfold, Expand, Drift }

/// <summary>Duración de las animaciones.</summary>
public enum AnimationSpeed { Fast, Normal, Slow }

/// <summary>Cómo se ven los archivos en el explorador de Strata UI.</summary>
public enum FilesViewMode { Details, List, Tiles, Icons, LargeIcons }

/// <summary>Criterio de orden del explorador de Strata UI.</summary>
public enum FilesSortKey { Name, Modified, Type, Size }

/// <summary>Preferencias de Strata UI, guardadas en %LOCALAPPDATA%\StrataUI\settings.json.</summary>
public sealed class StrataSettings
{
    // Barra de tareas
    public TaskbarAlignment TaskbarAlignment { get; set; } = TaskbarAlignment.Windows;
    /// <summary>Las apps abiertas quedan al centro de la barra aunque Inicio esté a la izquierda.</summary>
    public bool TaskbarCenterApps { get; set; }
    /// <summary>Monitor principal de Strata UI (bandeja, tecla Windows); null = el principal de Windows.</summary>
    public string? TaskbarMainScreen { get; set; }
    /// <summary>Red, Bluetooth, sonido, batería y reloj en todas las barras (false: solo en la principal).</summary>
    public bool StatusOnAllTaskbars { get; set; } = true;
    public TaskbarAppsMode TaskbarAppsMode { get; set; } = TaskbarAppsMode.Windows;

    /// <summary>
    /// Diseño de cada monitor (clave: nombre del dispositivo, "\\.\DISPLAY1"): qué barras tiene y
    /// qué lleva cada una. Un monitor sin entrada recibe el de siempre al abrir las barras
    /// (<see cref="BarLayout.DefaultLayout"/>); con la lista de barras vacía, no tiene barra.
    /// </summary>
    public Dictionary<string, ScreenLayout> Layouts { get; set; } = new();

    // Diseño de las versiones anteriores a la 2.6 (posición, segunda barra, monitores sin barra y
    // elementos por barra): solo se leen para pasarlos a Layouts (ver LegacyLayouts) y no se guardan.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, TaskbarPosition>? TaskbarPositions { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? TaskbarHiddenScreens { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, SecondBarContent>? SecondTaskbars { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<BarItem>>? BarItems { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Dictionary<BarItem, BarZone>>? BarItemZones { get; set; }

    /// <summary>Ya se agregó la campana de notificaciones junto al reloj de las barras de antes (una sola vez).</summary>
    public bool NotificationBellAdded { get; set; }
    /// <summary>Inicio y las apps abiertas ya tienen zona en cada barra (antes las ponía la alineación).</summary>
    public bool StartAppsZoned { get; set; }
    /// <summary>Al iniciar con Windows también se abre el Hub (por defecto, solo las barras).</summary>
    public bool HubAtStartup { get; set; }
    /// <summary>
    /// Ejecutable cuya tarea de inicio automático (creada elevada) no se pudo actualizar: no se vuelve
    /// a intentar en cada arranque; se repara con UAC desde Hub › General (<see cref="AutoStart.RepairAsync"/>).
    /// </summary>
    public string? AutoStartLockedTask { get; set; }
    /// <summary>Dónde quedó el Hub al cerrarlo (izquierda, arriba, derecha, abajo en píxeles y si estaba maximizado); null = centrado.</summary>
    public int[]? HubPlacement { get; set; }
    /// <summary>Clic en el medidor de RAM: la libera (si no, abre el Administrador de tareas). Clic derecho para cambiarlo.</summary>
    public bool RamClickFreesRam { get; set; } = true;
    /// <summary>La velocidad de internet en bits (Mb/s, como los planes de internet) en vez de bytes (MB/s).</summary>
    public bool NetSpeedInBits { get; set; }
    /// <summary>"Liberar RAM" ya es el clic del medidor de RAM: el elemento aparte pasó a ser el medidor.</summary>
    public bool FreeRamMerged { get; set; }
    /// <summary>La última prueba de velocidad (panel de la velocidad de internet).</summary>
    public SpeedTestResult? LastSpeedTest { get; set; }

    /// <summary>
    /// Valores del perfil global de NVIDIA antes de cambiarlos desde Strata UI (id → valor; null = no
    /// estaba cambiado). Ver Services/Vendors/NvidiaSettings.
    /// </summary>
    public Dictionary<uint, uint?> NvidiaOriginals { get; set; } = new();

    /// <summary>Categorías marcadas en Optimización › Limpieza (null: las que vienen marcadas).</summary>
    public List<string>? CleanupSelection { get; set; }

    /// <summary>
    /// Monitores por identificador de hardware: el último nombre ("\\.\DISPLAYn") de cada uno, los que
    /// estaban conectados y lo guardado de los que no están (ver <see cref="MonitorKeys"/>).
    /// </summary>
    public Dictionary<string, string> MonitorNames { get; set; } = new();
    public List<string> MonitorsPresent { get; set; } = new();
    public Dictionary<string, MonitorSnapshot> ParkedMonitors { get; set; } = new();
    /// <summary>Un diseño (barras y widgets) por cada grupo de monitores conectados (ver <see cref="Services.LayoutProfiles"/>).</summary>
    public bool LayoutPerMonitorSet { get; set; }
    /// <summary>Los diseños guardados, por los identificadores de sus monitores.</summary>
    public Dictionary<string, LayoutProfile> LayoutProfiles { get; set; } = new();

    /// <summary>Widgets del escritorio (reloj, visualizador de música).</summary>
    public List<WidgetConfig> Widgets { get; set; } = new();

    /// <summary>Apps ancladas a la barra, en orden (IDs del menú Inicio o rutas; ver Services/TaskbarPins).</summary>
    public List<string> TaskbarPins { get; set; } = new();

    /// <summary>Ya se trajeron los anclados de la barra de Windows (solo la primera vez).</summary>
    public bool TaskbarPinsImported { get; set; }

    /// <summary>
    /// Anclados (de Inicio o de la barra) cuya app no está instalada, y desde cuándo: se quitan si
    /// siguen sin estar pasado un tiempo (ver Services/StartMenu/PinCleanup).
    /// </summary>
    public Dictionary<string, DateTime> MissingPins { get; set; } = new();

    public int TaskbarHeight { get; set; } = 48;
    /// <summary>Un solo botón por app con todas sus ventanas (como "Combinar botones" de Windows).</summary>
    public bool CombineTaskWindows { get; set; } = true;
    /// <summary>Vista previa en vivo de la ventana al pasar el mouse por su botón.</summary>
    public bool ShowTaskPreviews { get; set; } = true;
    public bool ShowSeconds { get; set; }
    public bool ShowDate { get; set; } = true;

    // Menú Inicio
    public StartMenuStyle StartStyle { get; set; } = StartMenuStyle.Windows11;
    public bool StartShowRecent { get; set; } = true;
    public bool StartShowPinned { get; set; } = true;
    public bool StartShowAllApps { get; set; } = true;
    public bool StartShowUser { get; set; } = true;
    public bool StartShowUserPicture { get; set; } = true;
    public StartIconKind StartIcon { get; set; } = StartIconKind.Strata;
    /// <summary>Botones del pie del menú, en orden (IDs de StartFooterCatalog).</summary>
    public List<string> StartFooterButtons { get; set; } = ["Explorer", "StrataSettings", "Power"];
    public bool StartUseWinKey { get; set; } = true;
    /// <summary>Alt+Tab abre el selector de ventanas de Strata UI (Controls/AltTabWindow) en lugar del de Windows.</summary>
    public bool AltTabEnabled { get; set; } = true;
    /// <summary>Alt+Tab solo con las ventanas del monitor de la activa; Ctrl+Alt+Tab, todas.</summary>
    public bool AltTabPerMonitor { get; set; }
    /// <summary>La tecla Windows abre Inicio en el monitor donde está el mouse (si ahí hay una barra con Inicio).</summary>
    public bool StartOnMouseMonitor { get; set; } = true;
    /// <summary>Una app abierta desde Strata UI sale en el monitor desde donde se abrió (Services/LaunchPlacement).</summary>
    public bool OpenAppsOnLaunchMonitor { get; set; } = true;
    /// <summary>"Anclar a Inicio de Strata UI" en el menú contextual del Explorador (Services/StartMenu/ExplorerMenu).</summary>
    public bool StartExplorerMenu { get; set; } = true;
    /// <summary>Formato anterior de anclados (lista plana); se migra a <see cref="StartLayout"/>.</summary>
    public List<string>? PinnedStartApps { get; set; }
    /// <summary>Anclados organizados en secciones y carpetas; null = primera vez.</summary>
    public List<PinSection>? StartLayout { get; set; }
    /// <summary>Íconos elegidos para apps de Inicio: ID de la app → imagen (Services/StartMenu/CustomIcons).</summary>
    public Dictionary<string, string> StartCustomIcons { get; set; } = new();
    /// <summary>De versiones anteriores (y de los módulos): ahora el tamaño va en <see cref="StartIconPixels"/>.</summary>
    public StartIconSize StartIconSize { get; set; } = StartIconSize.Medium;
    /// <summary>Tamaño de los íconos de las apps ancladas en DIP (clic derecho en Inicio › Ver); 0 = el de <see cref="StartIconSize"/>.</summary>
    public double StartIconPixels { get; set; }
    /// <summary>Nombres debajo de las apps ancladas (sin ellos, el nombre queda en el tooltip).</summary>
    public bool StartShowPinnedLabels { get; set; } = true;
    /// <summary>Tamaño elegido por el usuario para cada estilo de menú: [ancho, alto] en DIP.</summary>
    public Dictionary<string, double[]> StartMenuSizes { get; set; } = new();

    // Archivos (explorador de Strata UI)
    /// <summary>Vista de antes (lista o cuadrícula); solo se lee si todavía no se eligió <see cref="FilesView"/>.</summary>
    public bool FilesGridView { get; set; }
    /// <summary>Vista del explorador: detalles, lista, mosaicos, íconos o íconos grandes.</summary>
    public FilesViewMode? FilesView { get; set; }
    [JsonIgnore]
    public FilesViewMode FilesViewEffective => FilesView ?? (FilesGridView ? FilesViewMode.Icons : FilesViewMode.Details);
    /// <summary>Criterio de orden del explorador, el mismo en todas las carpetas.</summary>
    public FilesSortKey FilesSort { get; set; }
    /// <summary>El explorador ordena de mayor a menor (o de la Z a la A).</summary>
    public bool FilesSortDescending { get; set; }
    /// <summary>El explorador muestra los archivos y carpetas ocultos.</summary>
    public bool FilesShowHidden { get; set; }
    /// <summary>Panel de vista previa a la derecha de cada carpeta (Alt+P).</summary>
    public bool FilesPreviewPane { get; set; }
    /// <summary>Carpetas ancladas a la barra lateral de Archivos, en orden.</summary>
    public List<string> FilesPinnedFolders { get; set; } = [];
    /// <summary>Nombres propios de carpetas ancladas (clave: <see cref="Files.Places.PinnedKey"/>): solo en la barra lateral.</summary>
    public Dictionary<string, string> FilesPinnedNames { get; set; } = [];
    /// <summary>Ancho de la barra lateral de Archivos (se arrastra su borde; doble clic vuelve al de fábrica).</summary>
    public double FilesSidebarWidth { get; set; } = 236;
    /// <summary>Secciones plegadas de la barra lateral de Archivos ("pinned", "cloud", "drives", "network", "servers").</summary>
    public List<string> FilesCollapsedSections { get; set; } = [];
    /// <summary>Carpetas del usuario (Escritorio, Música…) que no se ven en la barra lateral de Archivos (sí en Este equipo).</summary>
    public List<string> FilesHiddenFolders { get; set; } = [];
    /// <summary>El explorador muestra las extensiones (".pdf") en los nombres.</summary>
    public bool FilesShowExtensions { get; set; } = true;
    /// <summary>Este equipo muestra los archivos recientes.</summary>
    public bool FilesShowRecent { get; set; } = true;
    /// <summary>Archivos usa pestañas; apagado, "abrir en una pestaña nueva" abre otra ventana.</summary>
    public bool FilesTabs { get; set; } = true;
    /// <summary>
    /// Win+E, el botón Explorador y las carpetas de Inicio y Win+X abren Archivos en lugar del
    /// Explorador de Windows (fuera de Strata UI, Windows sigue usando el suyo).
    /// </summary>
    public bool FilesReplaceExplorer { get; set; } = true;

    /// <summary>
    /// Reemplazo nativo: las carpetas que abre cualquier app (o el propio Windows) también se abren
    /// en Archivos. Requiere <see cref="FilesReplaceExplorer"/>.
    /// </summary>
    public bool FilesTakeOverExplorer { get; set; } = true;

    /// <summary>
    /// Los cuadros Abrir, Guardar como y Elegir carpeta de las apps se muestran en Archivos. Requiere
    /// <see cref="FilesReplaceExplorer"/>.
    /// </summary>
    public bool FilesReplaceDialogs { get; set; } = true;

    /// <summary>
    /// Ahorro de memoria: Strata UI se dibuja con el procesador en lugar de la tarjeta gráfica (ahorra
    /// la memoria que el controlador de video reserva por proceso y por ventana). Se aplica al reiniciar.
    /// </summary>
    public bool SoftwareRendering { get; set; }
    /// <summary>Carpetas de red visitadas (\\servidor\recurso), para la barra lateral de Archivos.</summary>
    public List<string> FilesNetworkPlaces { get; set; } = [];
    /// <summary>Servidores FTP guardados (sin contraseñas: esas van al Administrador de credenciales).</summary>
    public List<Files.Remote.RemoteSite> FilesRemoteSites { get; set; } = [];

    // Bloc de notas (módulo opcional, Services/Notepad)
    /// <summary>
    /// Los archivos de texto que se abren desde Strata UI (Archivos, escritorio, Inicio) y el Bloc de
    /// notas de Inicio usan el de Strata UI. También lo registra en Windows para elegirlo como predeterminado.
    /// </summary>
    public bool NotepadReplace { get; set; } = true;
    public bool NotepadWordWrap { get; set; } = true;
    public bool NotepadStatusBar { get; set; } = true;
    /// <summary>Tamaño de letra del editor, en puntos (con el zoom en 100 %).</summary>
    public double NotepadFontSize { get; set; } = 14;
    public string NotepadFont { get; set; } = "Cascadia Mono, Consolas";

    // Escritorio de Strata UI (íconos, menú contextual y dueño de los widgets)
    /// <summary>Strata UI dibuja el escritorio (íconos y menú contextual); apagado, queda el de Windows.</summary>
    public bool DesktopEnabled { get; set; } = true;
    /// <summary>Se ven los íconos del escritorio; null = la primera vez se copia lo que tenía Windows.</summary>
    public bool? DesktopShowIcons { get; set; }
    public StartIconSize DesktopIconSize { get; set; } = StartIconSize.Medium;
    /// <summary>Los íconos se acomodan solos en orden (si no, quedan donde se arrastraron).</summary>
    public bool DesktopAutoArrange { get; set; } = true;
    /// <summary>Orden de los íconos acomodados solos: Name, Modified, Type o Size.</summary>
    public string DesktopSort { get; set; } = "Name";
    /// <summary>Dónde se dejó cada ícono (ruta → "columna,fila"), cuando no se acomodan solos.</summary>
    public Dictionary<string, string> DesktopIconSlots { get; set; } = new();
    /// <summary>Windows mostraba sus íconos antes de que Strata UI los ocultara: se devuelven al salir.</summary>
    public bool DesktopRestoreWindowsIcons { get; set; }

    // Sonido
    /// <summary>"Sonar también en": la segunda salida que repite lo que suena (ID de Windows); null = apagado.</summary>
    public string? AudioMirrorDevice { get; set; }
    /// <summary>Retraso de la segunda salida en ms (si suena antes que la principal, por ejemplo con Bluetooth).</summary>
    public int AudioMirrorDelay { get; set; }

    // Módulos del área de estado
    public bool ShowNetworkModule { get; set; } = true;
    public bool ShowBluetoothModule { get; set; } = true;
    public bool ShowVolumeModule { get; set; } = true;
    public bool ShowBatteryModule { get; set; } = true;
    /// <summary>Solo aparece si algún monitor permite cambiar el brillo (DDC/CI o pantalla integrada).</summary>
    public bool ShowBrightnessModule { get; set; } = true;
    /// <summary>Lo que suena ahora (carátula, título y artista); solo aparece si hay algo reproduciéndose.</summary>
    public bool ShowMediaModule { get; set; } = true;
    /// <summary>Aviso en pantalla al cambiar volumen o brillo y al pulsar Bloq Mayús, Bloq Num o Bloq Despl.</summary>
    public bool ShowOsd { get; set; } = true;
    /// <summary>Porcentaje dentro del ícono de la batería.</summary>
    public bool ShowBatteryPercent { get; set; }
    /// <summary>Botones anterior, reproducir/pausar y siguiente junto a la canción.</summary>
    public bool ShowMediaControls { get; set; } = true;
    /// <summary>Temperatura junto al uso de la CPU y de la GPU (necesita las lecturas avanzadas).</summary>
    public bool ShowTemperatures { get; set; } = true;
    /// <summary>Monitor cuyo juego o app se mide en el contador de FPS (nombre de dispositivo); null = el principal de Strata UI.</summary>
    public string? FpsScreen { get; set; }
    /// <summary>
    /// Lecturas avanzadas (temperaturas y FPS, con administrador) al abrir Strata UI; si no, empiezan al
    /// hacer clic en el contador de FPS.
    /// </summary>
    public bool SensorsAtStartup { get; set; }

    // Notificaciones
    /// <summary>Centro de notificaciones de Strata UI (desactivado: el reloj abre el de Windows).</summary>
    public bool NotificationsEnabled { get; set; } = true;
    /// <summary>Avisos emergentes cuando llega una notificación.</summary>
    public bool NotificationBanners { get; set; } = true;
    /// <summary>Sonido de notificación de Windows con cada aviso emergente.</summary>
    public bool NotificationSounds { get; set; } = true;
    /// <summary>Apaga el sonido que Windows pone a las notificaciones de cada app: suena solo el de Strata UI.</summary>
    public bool MuteWindowsNotificationSounds { get; set; } = true;
    /// <summary>Sonido importado para las notificaciones (nombre en Modules\Sounds); null = el de Strata UI.</summary>
    public string? NotificationSoundFile { get; set; }
    /// <summary>Monitor de los avisos (nombre de dispositivo); null = el principal de Strata UI.</summary>
    public string? NotificationScreen { get; set; }
    public NotificationCorner NotificationCorner { get; set; } = NotificationCorner.BottomRight;
    /// <summary>Segundos que se ve cada aviso.</summary>
    public int NotificationSeconds { get; set; } = 6;
    /// <summary>No molestar: las notificaciones llegan al centro, pero sin avisos.</summary>
    public bool NotificationDoNotDisturb { get; set; }
    /// <summary>
    /// Valor original de "ShowBanner" de cada app en Windows (null: no existía) antes de que Strata UI
    /// apagara sus avisos emergentes; se devuelve al salir o al desactivar el centro de Strata UI.
    /// </summary>
    public Dictionary<string, int?> WindowsBannerBackup { get; set; } = new();
    /// <summary>Valor original de "SoundFile" de cada app (null: no existía) antes de silenciarla.</summary>
    public Dictionary<string, string?> WindowsSoundBackup { get; set; } = new();
    /// <summary>Sonido propio de Strata UI al conectar o desconectar algo por USB (el de Windows se silencia mientras tanto).</summary>
    public bool DeviceSounds { get; set; } = true;
    /// <summary>
    /// Sonido original de Windows para "DeviceConnect" y "DeviceDisconnect" (HKCU\AppEvents) antes de
    /// silenciarlo; se devuelve al salir, al desactivar <see cref="DeviceSounds"/> o con --restore-taskbar.
    /// </summary>
    public Dictionary<string, string?> WindowsDeviceSoundBackup { get; set; } = new();
    /// <summary>Aviso y cuadro propios al conectar una unidad o un celular, en lugar de la Reproducción automática de Windows.</summary>
    public bool DevicePrompt { get; set; } = true;
    /// <summary>
    /// "DisableAutoplay" de Windows (HKCU) antes de apagarlo (-1: no existía); null si no se tocó. Se
    /// devuelve al salir, al desactivar <see cref="DevicePrompt"/> o con --restore-taskbar.
    /// </summary>
    public int? WindowsAutoplayBackup { get; set; }

    // Actualizaciones
    public bool AutoCheckUpdates { get; set; } = true;
    public DateTime? LastUpdateCheck { get; set; }

    /// <summary>Idioma de la interfaz: "auto" (el de Windows), "es", "en"…</summary>
    public string Language { get; set; } = "auto";

    // Apariencia
    public StrataTheme Theme { get; set; } = StrataTheme.System;
    /// <summary>Esquema de color (Nord, Dracula…) que tiñe el estilo de todos los monitores; null = sus colores.</summary>
    public StrataTheme? ColorScheme { get; set; }
    /// <summary>Tema importado (ID del módulo); tiene prioridad sobre <see cref="Theme"/>.</summary>
    public string? ThemeModule { get; set; }
    /// <summary>Esquema de punteros elegido en el Hub ("Strata White" o uno instalado en Windows); null = los del tema importado o los de Windows.</summary>
    public string? CursorScheme { get; set; }
    /// <summary>Color "#RRGGBB"; null = usar el acento de Windows.</summary>
    public string? AccentColor { get; set; }
    /// <summary>Acento sacado del fondo de pantalla (tiene prioridad sobre <see cref="AccentColor"/>).</summary>
    public bool AccentFromWallpaper { get; set; }
    /// <summary>Color propio de la barra con su opacidad ("#AARRGGBB"); null = el del tema.</summary>
    public string? CustomBarColor { get; set; }
    /// <summary>Color propio de los paneles y el menú Inicio ("#AARRGGBB"); null = el del tema.</summary>
    public string? CustomPanelColor { get; set; }

    /// <summary>
    /// Acento de Windows antes de que Strata UI le pusiera el suyo ("Aplicar el tema a Windows"):
    /// [color de Inicio, color de acento] en ABGR; se devuelve al desactivarlo. Null: no lo cambió.
    /// </summary>
    public uint[]? WindowsAccentBackup { get; set; }
    /// <summary>
    /// Animaciones de Windows antes de que Strata UI las siguiera (ver Themes.WindowsAnimations):
    /// [ventanas, menús, minimizar y maximizar]. Null: no las cambió.
    /// </summary>
    public bool[]? WindowsAnimationBackup { get; set; }
    /// <summary>Punteros de Windows (HKCU, Control Panel › Cursors) antes del esquema de un tema (ver Themes.WindowsCursors). Null: no los cambió.</summary>
    public Dictionary<string, string?>? WindowsCursorBackup { get; set; }
    /// <summary>Llevar el tema a Windows: modo claro/oscuro y fondo de las ventanas del Explorador.</summary>
    public bool ApplyThemeToWindows { get; set; }
    /// <summary>De versiones anteriores: ahora es el tema Transparente total (ver Settings.Migrate).</summary>
    public bool TaskbarFullyTransparent { get; set; }
    public PanelAnimation PanelAnimation { get; set; } = PanelAnimation.Slide;
    public AnimationSpeed AnimationSpeed { get; set; } = AnimationSpeed.Normal;
    /// <summary>Animación importada (ID del módulo); tiene prioridad sobre <see cref="PanelAnimation"/>.</summary>
    public string? AnimationModule { get; set; }
    /// <summary>Fondo que había antes de que Strata UI lo cambiara por primera vez.</summary>
    public string? OriginalWallpaper { get; set; }

    // Bandeja: null = primera ejecución (se importan los íconos promovidos en Windows).
    public string[]? PinnedTrayIcons { get; set; }
    public List<string> KnownTrayIcons { get; set; } = new();
    /// <summary>Orden de los íconos ocultos (identificadores); los que no están van al final.</summary>
    public List<string> HiddenTrayOrder { get; set; } = new();

    // Por monitor
    /// <summary>
    /// Ajustes de cada monitor (clave: nombre del dispositivo). Un monitor sin entrada usa los
    /// generales de arriba (<see cref="DefaultScreen"/>), que también son la plantilla de los nuevos.
    /// </summary>
    public Dictionary<string, ScreenSettings> Screens { get; set; } = new();

    /// <summary>Ajustes efectivos de un monitor (no los guarda: para cambiarlos, <see cref="Settings.UpdateScreen"/>).</summary>
    public ScreenSettings For(string? device) =>
        device != null && Screens.TryGetValue(device, out var screen) ? screen : DefaultScreen();

    /// <summary>Los ajustes generales como ajustes de un monitor (lo que tenía Strata UI antes de poder elegir por monitor).</summary>
    public ScreenSettings DefaultScreen() => new()
    {
        TaskbarAlignment = TaskbarAlignment,
        TaskbarCenterApps = TaskbarCenterApps,
        ShowTaskPreviews = ShowTaskPreviews,
        CombineTaskWindows = CombineTaskWindows,
        TaskbarHeight = TaskbarHeight,
        TaskbarFullyTransparent = TaskbarFullyTransparent,
        Theme = Theme,
        ThemeModule = ThemeModule,
        ShowSeconds = ShowSeconds,
        ShowDate = ShowDate,
        ShowTemperatures = ShowTemperatures,
        ShowBatteryPercent = ShowBatteryPercent,
        ShowMediaControls = ShowMediaControls,
        OsdVolume = ShowOsd,
        OsdMute = ShowOsd,
        OsdBrightness = ShowOsd,
        OsdCapsLock = ShowOsd,
        OsdNumLock = ShowOsd,
        OsdScrollLock = ShowOsd,
        OsdMicrophone = ShowOsd,
        OsdCamera = ShowOsd,
        NotificationCorner = NotificationCorner,
    };
}

/// <summary>
/// Lo que se elige por monitor en Hub › Personalización por monitor: su barra, su apariencia, sus
/// avisos, multimedia y avisos en pantalla. El menú Inicio, el acento, el fondo y las animaciones
/// son de todos los monitores.
/// </summary>
public sealed class ScreenSettings
{
    // Barra
    public TaskbarAlignment TaskbarAlignment { get; set; } = TaskbarAlignment.Windows;
    public bool TaskbarCenterApps { get; set; }
    public bool ShowTaskPreviews { get; set; } = true;
    public bool CombineTaskWindows { get; set; } = true;
    public int TaskbarHeight { get; set; } = 48;
    public bool TaskbarFullyTransparent { get; set; }
    public bool ShowSeconds { get; set; }
    public bool ShowDate { get; set; } = true;
    public bool ShowTemperatures { get; set; } = true;
    public bool ShowBatteryPercent { get; set; }

    // Tema: ya no es por monitor (son los generales); quedan para leer los ajustes de antes.
    public StrataTheme Theme { get; set; } = StrataTheme.System;
    /// <summary>Tema importado (ID del módulo); tiene prioridad sobre <see cref="Theme"/>.</summary>
    public string? ThemeModule { get; set; }

    // Estilo de la barra de este monitor, sobre el tema de todos
    public BarStyle BarStyle { get; set; } = BarStyle.Theme;
    /// <summary>Color de la barra con <see cref="BarStyle.Color"/> ("#AARRGGBB").</summary>
    public string? BarColor { get; set; }

    // Multimedia
    public bool ShowMediaControls { get; set; } = true;
    public MediaStyle MediaStyle { get; set; } = MediaStyle.Full;
    /// <summary>Con el módulo Letras: la línea que se canta en lugar del artista.</summary>
    public bool ShowLyricsLine { get; set; }
    public MediaProgress MediaProgress { get; set; } = MediaProgress.None;

    /// <summary>Las barras de este monitor siguen encima de los juegos y videos en pantalla completa.</summary>
    public bool ShowOverFullscreen { get; set; }

    // Avisos en pantalla (OSD) junto a la barra de este monitor
    public bool OsdVolume { get; set; } = true;
    public bool OsdMute { get; set; } = true;
    public bool OsdBrightness { get; set; } = true;
    public bool OsdCapsLock { get; set; } = true;
    public bool OsdNumLock { get; set; } = true;
    public bool OsdScrollLock { get; set; } = true;
    public bool OsdMicrophone { get; set; } = true;
    public bool OsdCamera { get; set; } = true;

    /// <summary>Algún aviso en pantalla activo (el gancho de teclado se queda con las teclas de volumen).</summary>
    /// <summary>Dónde salen los avisos en pantalla (modo edición); null: junto a la barra.</summary>
    public NotificationCorner? OsdCorner { get; set; }

    public bool AnyOsd => OsdVolume || OsdMute || OsdBrightness || OsdCapsLock || OsdNumLock || OsdScrollLock || OsdMicrophone || OsdCamera;

    // Notificaciones
    public NotificationCorner NotificationCorner { get; set; } = NotificationCorner.BottomRight;

    public ScreenSettings Clone() => (ScreenSettings)MemberwiseClone();
}

public static class Settings
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new BarItemListConverter(), new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Listas de elementos de barra que se saltan los que esta versión no conoce (de una versión más nueva
    /// o ya quitados): uno solo hacía descartar toda la configuración y empezar de cero.
    /// </summary>
    private sealed class BarItemListConverter : JsonConverter<List<BarItem>>
    {
        public override List<BarItem> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new JsonException("Se esperaba una lista de elementos de barra");
            var items = new List<BarItem>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.String
                    && Enum.TryParse(reader.GetString(), ignoreCase: true, out BarItem item)
                    && Enum.IsDefined(item))
                    items.Add(item);
                else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int n)
                    && Enum.IsDefined((BarItem)n))
                    items.Add((BarItem)n);
                else
                {
                    Log.Info($"Configuración: se ignora un elemento de barra desconocido ({reader.TokenType})");
                    reader.Skip();
                }
            }
            return items;
        }

        public override void Write(Utf8JsonWriter writer, List<BarItem> value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var item in value)
                writer.WriteStringValue(item.ToString());
            writer.WriteEndArray();
        }
    }

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StrataUI", "settings.json");

    public static StrataSettings Current { get; private set; } = Load();

    /// <summary>Se dispara tras cada <see cref="Update"/>; la UI se sincroniza escuchándolo.</summary>
    public static event Action? Changed;

    public static void Update(Action<StrataSettings> change)
    {
        change(Current);
        Save();
        Changed?.Invoke();
    }

    /// <summary>Cambia los ajustes de un monitor (los crea a partir de los generales la primera vez).</summary>
    public static void UpdateScreen(string device, Action<ScreenSettings> change) => Update(s =>
    {
        if (!s.Screens.TryGetValue(device, out var screen))
            s.Screens[device] = screen = s.DefaultScreen();
        change(screen);
    });

    /// <summary>Solo pruebas: evita escribir el settings.json real del usuario.</summary>
    internal static bool SuppressSave { get; set; }

    /// <summary>Solo pruebas: guardar en este archivo en vez del settings.json real.</summary>
    internal static string? SavePath { get; set; }

    /// <summary>Guarda sin notificar (para datos internos como los íconos conocidos).</summary>
    public static void Save()
    {
        if (SuppressSave)
            return;
        try
        {
            // Hasta el disco y con copia: un apagón al guardar dejaba el archivo vacío y el
            // siguiente arranque empezaba de cero (y guardaba encima).
            SafeFile.Write(SavePath ?? FilePath, JsonSerializer.Serialize(Current, Json));
        }
        // InvalidOperationException: otro hilo cambió una lista mientras se serializaba (desde un hilo de
        // fondo, sin esto, cerraba Strata UI); el siguiente guardado la escribe completa.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Error("No se pudo guardar la configuración", ex);
        }
    }

    /// <summary>
    /// Ajustes de versiones anteriores: "Barra totalmente transparente" era un interruptor (ahora es el
    /// tema Transparente total), los esquemas de color eran temas (ahora tiñen el estilo), el tema era
    /// por monitor (ahora es uno) y el color propio de la barra era uno (ahora es de cada barra).
    /// </summary>
    internal static StrataSettings Migrate(StrataSettings s)
    {
        if (s.TaskbarFullyTransparent)
            (s.Theme, s.TaskbarFullyTransparent) = (StrataTheme.Clear, false);
        foreach (var screen in s.Screens.Values.Where(sc => sc.TaskbarFullyTransparent))
            (screen.Theme, screen.TaskbarFullyTransparent) = (StrataTheme.Clear, false);
        // Claro, Oscuro y los Liquid Glass eran estilos: ahora claro/oscuro es un esquema (se mantiene
        // al cambiar de estilo) y Liquid Glass ya no está (pasa a Translúcido, lo más parecido). Un
        // esquema de color ya elegido manda sobre el claro/oscuro del estilo, como antes.
        s.Theme = SplitMode(s, s.Theme);
        foreach (var screen in s.Screens.Values)
            screen.Theme = SplitMode(s, screen.Theme);
        // Los esquemas de color eran temas: ahora tiñen un estilo. Sus colores son opacos, así que
        // sobre Sistema se ven igual que antes.
        // (Sin ThemeCatalog: esto corre al cargar la configuración y sus textos ya la leen.)
        if (IsScheme(s.Theme))
            (s.ColorScheme, s.Theme) = (s.Theme, StrataTheme.System);
        foreach (var screen in s.Screens.Values.Where(sc => IsScheme(sc.Theme)))
            (s.ColorScheme, screen.Theme) = (screen.Theme, StrataTheme.System);
        // El tema era por monitor y ahora es uno solo (los generales): si los generales quedaron en el
        // de fábrica, se toma el del primer monitor que tenía uno elegido.
        if (s.Theme == StrataTheme.System && s.ThemeModule is null
            && s.Screens.OrderBy(p => p.Key).Select(p => p.Value)
                .FirstOrDefault(sc => sc.Theme != StrataTheme.System || sc.ThemeModule != null) is { } chosen)
            (s.Theme, s.ThemeModule) = (chosen.Theme, chosen.ThemeModule);
        foreach (var screen in s.Screens.Values)
            (screen.Theme, screen.ThemeModule) = (s.Theme, s.ThemeModule);
        // El color propio de la barra era uno para todas: ahora es el estilo de cada barra.
        if (s.CustomBarColor is { } barColor && s.Screens.Count > 0)
        {
            foreach (var screen in s.Screens.Values.Where(sc => sc.BarStyle == BarStyle.Theme))
                (screen.BarStyle, screen.BarColor) = (BarStyle.Color, barColor);
            s.CustomBarColor = null;
        }
        // Posición, segunda barra y elementos por barra eran ajustes sueltos: ahora un diseño por monitor.
        LegacyLayouts.Convert(s, LegacyLayouts.CurrentMainDevice(s));
        // Inicio y las apps abiertas iban donde decía la alineación: ahora tienen zona como lo demás.
        BarLayout.ZoneStartAndApps(s);
        // "Liberar RAM" era un botón aparte: ahora es el clic del medidor de RAM.
        BarLayout.MergeFreeRam(s);
        // El tamaño de los íconos de Inicio era chico, mediano o grande: ahora es libre.
        if (s.StartIconPixels <= 0)
            s.StartIconPixels = StartMenu.StartMenuService.PixelsOf(s.StartIconSize);
        return s;
    }

    /// <summary>Los esquemas de color van al final de <see cref="StrataTheme"/>, desde Medianoche.</summary>
    private static bool IsScheme(StrataTheme theme) => theme >= StrataTheme.Midnight;

    /// <summary>El estilo que queda de un tema de antes que traía claro u oscuro (el esquema va a <see cref="StrataSettings.ColorScheme"/>).</summary>
    private static StrataTheme SplitMode(StrataSettings s, StrataTheme theme)
    {
        var (style, mode) = theme switch
        {
            StrataTheme.Light => (StrataTheme.System, StrataTheme.Light),
            StrataTheme.Dark => (StrataTheme.System, StrataTheme.Dark),
            StrataTheme.LiquidGlass => (StrataTheme.Transparent, StrataTheme.Light),
            StrataTheme.LiquidGlassDark => (StrataTheme.Transparent, StrataTheme.Dark),
            _ => (theme, (StrataTheme?)null),
        };
        if (mode != null)
            s.ColorScheme ??= mode;
        return style;
    }

    internal static string Serialize(StrataSettings settings) => JsonSerializer.Serialize(settings, Json);

    /// <summary>Lee un settings.json (lanza JsonException si no es válido).</summary>
    internal static StrataSettings Deserialize(string json) =>
        Migrate(JsonSerializer.Deserialize<StrataSettings>(json, Json) ?? throw new JsonException("settings.json vacío"));

    /// <summary>Cambia toda la configuración (importar) y la guarda; quien llama reinicia Strata UI.</summary>
    internal static void Replace(StrataSettings settings)
    {
        Current = settings;
        Save();
    }

    // Dañado: se aparta (el próximo guardado lo pisaría) y se lee la copia anterior.
    private static StrataSettings Load() => SafeFile.Read(FilePath, Deserialize, "Configuración") ?? new();
}
