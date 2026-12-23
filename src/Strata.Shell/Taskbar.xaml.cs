using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using ManagedShell;
using ManagedShell.AppBar;
using ManagedShell.Common.Helpers;
using ManagedShell.Interop;
using ManagedShell.WindowsTasks;
using ManagedShell.WindowsTray;
using Microsoft.Win32;
using Strata.Shell.Controls;
using Strata.Shell.Services;
using Strata.Shell.Services.Themes;
using ShellNotifyIcon = ManagedShell.WindowsTray.NotifyIcon;
using Strata.Shell.Services.Localization;
using Media = Strata.Shell.Services.Media.MediaService;

namespace Strata.Shell;

/// <summary>
/// Una barra de un monitor, en un borde. Un monitor puede tener hasta cuatro; lo que lleva cada una
/// sale de su diseño (<see cref="BarLayout"/>, modo edición).
/// </summary>
public partial class Taskbar : AppBarWindow
{
    private readonly ShellManager _shell;
    private readonly bool _multiMonitor;

    private readonly ICollectionView _taskView;
    private readonly ICollectionView? _hiddenTrayView;
    private TaskbarAppsMode _appsMode;

    /// <param name="barId">Identificador de la barra en el diseño (<see cref="BarLayout.Id"/>).</param>
    /// <param name="isMainScreen">Está en el monitor principal de Strata UI.</param>
    /// <param name="hasTray">Lleva la bandeja (cambiarlo recrea las barras).</param>
    /// <param name="isTrayHost">Es la primera con bandeja: la que se informa a las apps.</param>
    public Taskbar(ShellManager shell, AppBarScreen screen, bool multiMonitor, TaskbarPosition position, string barId,
                   bool isMainScreen, bool hasTray, bool isTrayHost)
        : base(shell.AppBarManager, shell.ExplorerHelper, shell.FullScreenHelper,
               screen, EdgeOf(position), AppBarMode.Normal, ReservedSize(IsVerticalPosition(position), screen.DeviceName))
    {
        _shell = shell;
        _multiMonitor = multiMonitor;
        Position = position;
        BarId = barId;
        IsMainScreen = isMainScreen;
        HasTray = hasTray;
        IsMain = isTrayHost;
        InitializeComponent();
        if (IsVertical)
        {
            DesiredWidth = ReservedSize(vertical: true, Device);
            Width = DesiredWidth;
        }
        ApplyOrientation();
        Services.Themes.Motion.Attach(HiddenTrayPopup, () => Position);
        HiddenTrayPopup.Opened += (_, _) => TurnChevron(animate: true);
        HiddenTrayPopup.Closed += (_, _) => TurnChevron(animate: true);
        WatchItemDrag();
        WatchItemMenu();
        StartButton.ContextMenu = StartMenu.WinXMenu.Create(StartButton);

        VersionItem.Header = $"Strata UI v{App.Version}";
        _appsMode = WindowsTaskbarPrefs.AppsMode(Settings.Current);
        _combine = S.CombineTaskWindows;
        _taskView = CreateTaskView();
        WatchClosingWindows(_taskView); // antes de ItemsSource: ver Taskbar.TaskExit.cs
        WatchWindows();
        TaskList.ItemsSource = _taskView;
        WatchPins();

        // El texto del tooltip del reloj se arma al abrirlo (fecha y notificaciones pendientes).
        ClockButton.ToolTip = " ";
        ClockButton.ToolTipOpening += (_, _) => ClockButton.ToolTip = ClockToolTip();
        Services.Notifications.NotificationService.Changed += UpdateNotificationBadge;

        if (HasTray)
        {
            var tray = shell.NotificationArea;
            PinnedTray.ItemsSource = tray.PinnedIcons;
            _hiddenTrayView = TrayPromotion.CreateHiddenView(tray);
            HiddenTray.ItemsSource = _hiddenTrayView;
            TrayIcon.DragStarted += OnTrayDragStarted;
            ((INotifyCollectionChanged)tray.UnpinnedIcons).CollectionChanged += OnUnpinnedTrayChanged;
            UpdateChevron();
            if (IsMain)
            {
                LocationChanged += (_, _) => ReportTrayPosition();
                SizeChanged += (_, _) => ReportTrayPosition();
            }
        }
        else
        {
            TrayArea.Visibility = Visibility.Collapsed;
        }

        ClockTick += UpdateClock;
        StartSharedClock();
        SystemStatus.Changed += UpdateStatus;

        Settings.Changed += ApplySettings;
        ApplySettings();

        App.Current.Audio.Changed += UpdateVolume;
        UpdateVolume();
        Services.Brightness.BrightnessService.Changed += ApplySettings;
        Media.Changed += UpdateMedia;
        Services.Media.LyricsLine.Changed += UpdateLyricsLine;
        Services.Modules.OptionalModules.Changed += OnModuleChanged;
        TaskButton.DragStarted += OnTaskDragStarted;
        TaskOrder.Changed += OnTaskOrderChanged;

        SourceInitialized += (_, _) => ApplyBackdrop();
        SizeChanged += (_, _) => ApplyBackdrop();
        ThemeManager.ThemeChanged += OnThemeChanged;
    }

    /// <summary>Borde en el que está la barra (cambiarlo recrea la barra).</summary>
    public TaskbarPosition Position { get; }

    /// <summary>Monitor de la barra ("\\.\DISPLAY1").</summary>
    public string Device => Screen.DeviceName;

    /// <summary>Ajustes de su monitor (Hub › Personalización por monitor).</summary>
    private ScreenSettings S => Settings.Current.For(Device);

    /// <summary>Tema de su monitor.</summary>
    private ThemeInfo BarTheme => ThemeManager.ThemeFor(Device);

    public bool IsVertical => IsVerticalPosition(Position);

    private static bool IsVerticalPosition(TaskbarPosition position) =>
        position is TaskbarPosition.Left or TaskbarPosition.Right;

    private static AppBarEdge EdgeOf(TaskbarPosition position) => position switch
    {
        TaskbarPosition.Top => AppBarEdge.Top,
        TaskbarPosition.Left => AppBarEdge.Left,
        TaskbarPosition.Right => AppBarEdge.Right,
        _ => AppBarEdge.Bottom,
    };

    /// <summary>
    /// Cambia el grosor reservado sin destruir la barra (recrearla obligaba a Windows a
    /// reacomodar todas las ventanas maximizadas dos veces).
    /// </summary>
    public void Resize()
    {
        double size = ReservedSize(IsVertical, Device);
        if ((IsVertical ? DesiredWidth : DesiredHeight) == size)
            return;
        if (IsVertical)
        {
            DesiredWidth = size;
            Width = size;
        }
        else
        {
            DesiredHeight = size;
            Height = size;
        }
        UpdatePosition();
    }

    /// <summary>
    /// Grosor reservado en pantalla: la barra (tamaño elegido para su monitor) más el margen si
    /// flota. Las verticales son algo más anchas, para que quepan el reloj y la fecha.
    /// </summary>
    public static double ReservedSize(bool vertical, string? device) =>
        ReservedSize(vertical, Settings.Current.For(device), device);

    /// <summary>Lo mismo con otros ajustes del monitor (el borrador del modo edición).</summary>
    public static double ReservedSize(bool vertical, ScreenSettings screen, string? device) =>
        screen.TaskbarHeight + (vertical ? VerticalExtra : 0)
        + (ThemeManager.ThemeFor(device).Floating ? ThemeCatalog.FloatingMargin : 0);

    private const double VerticalExtra = 16;

    /// <summary>
    /// La barra se diseña horizontal; en los bordes izquierdo y derecho sus partes se apilan:
    /// Inicio y ventanas arriba, bandeja, estado y reloj abajo.
    /// </summary>
    private void ApplyOrientation()
    {
        HiddenTrayPopup.Placement = MenuPlacement(Position);
        HiddenTrayPopup.VerticalOffset = Position switch { TaskbarPosition.Top => 8, TaskbarPosition.Bottom => -8, _ => 0 };
        HiddenTrayPopup.HorizontalOffset = Position switch { TaskbarPosition.Left => 8, TaskbarPosition.Right => -8, _ => 0 };
        TurnChevron(animate: false);
        if (!IsVertical)
            return;

        MainGrid.Orientation = Orientation.Vertical;
        StartZonePanel.Orientation = Orientation.Vertical;
        CenterZonePanel.Orientation = Orientation.Vertical;
        AppsBeforePanel.Orientation = Orientation.Vertical;
        AppsAfterPanel.Orientation = Orientation.Vertical;

        TaskArea.HorizontalAlignment = HorizontalAlignment.Stretch;
        DockPanel.SetDock(AppsBeforePanel, Dock.Top);
        DockPanel.SetDock(AppsAfterPanel, Dock.Bottom);
        StartButton.Width = double.NaN;
        StartButton.Height = 44;
        TaskScroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        TaskScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        TaskList.ItemsPanel = Panel(typeof(StackPanel));
        PinnedList.ItemsPanel = Panel(typeof(StackPanel));
        AppsStack.Orientation = Orientation.Vertical;

        StatusPanel.Orientation = Orientation.Vertical;
        TrayArea.Orientation = Orientation.Vertical;
        PinnedTray.ItemsPanel = Panel(typeof(WrapPanel));
        PinnedTray.HorizontalAlignment = HorizontalAlignment.Center;
        // Multimedia en vertical: la carátula y debajo los controles, en columna.
        MediaText.Visibility = Visibility.Collapsed;
        MediaButton.Padding = new Thickness(0, 4, 0, 4);
        MediaModule.Orientation = Orientation.Vertical;
        MediaControls.Orientation = Orientation.Vertical;
        MediaControls.Margin = new Thickness(0, 0, 0, 4);
        MediaControls.HorizontalAlignment = HorizontalAlignment.Center;
        foreach (var control in new FrameworkElement[] { MediaPrevious, MediaPlay, MediaNext, MediaLyrics })
            control.Height = 28;
        MediaLyrics.HorizontalAlignment = HorizontalAlignment.Center;
        MediaLyrics.Margin = new Thickness(0, 0, 0, 4);
        MediaButton.HorizontalAlignment = HorizontalAlignment.Center;
        MediaButton.Height = 36;
        // Los módulos de estado van juntos también en vertical: más anchos que altos y sin separación.
        BatteryContent.Orientation = Orientation.Vertical;
        foreach (var button in new FrameworkElement[] { ChevronButton, NetworkButton, BluetoothButton, BrightnessButton, VolumeButton, BatteryButton, FreeRamButton })
        {
            button.HorizontalAlignment = HorizontalAlignment.Center;
            button.Width = 36;
            button.Height = 30;
            button.Margin = new Thickness(4, 0, 4, 0);
        }
        // Medidores: dos líneas centradas, del ancho de la barra.
        foreach (var meter in new Control[] { CpuButton, GpuButton, RamButton, FpsButton, NetSpeedButton })
        {
            meter.HorizontalAlignment = HorizontalAlignment.Stretch;
            meter.Margin = new Thickness(4, 1, 4, 1);
            meter.Padding = new Thickness(2, 4, 2, 4);
        }
        ClockButton.Padding = new Thickness(2, 6, 2, 6);
        ClockContent.Orientation = Orientation.Vertical;
        TimeText.HorizontalAlignment = DateText.HorizontalAlignment = HorizontalAlignment.Center;
        TimeText.FontSize = DateText.FontSize = 11;

        ShowDesktopArea.Width = double.NaN;
        ShowDesktopArea.Height = 12;
        ShowDesktopLine.Width = 16;
        ShowDesktopLine.Height = 1;
        ShowDesktopLine.HorizontalAlignment = HorizontalAlignment.Center;
        ShowDesktopLine.VerticalAlignment = VerticalAlignment.Bottom;

        static ItemsPanelTemplate Panel(Type type)
        {
            var factory = new FrameworkElementFactory(type);
            if (type == typeof(StackPanel))
                factory.SetValue(StackPanel.OrientationProperty, Orientation.Vertical);
            return new ItemsPanelTemplate(factory);
        }
    }

    /// <summary>En temas flotantes, separación de los tres lados que no tocan el borde de la pantalla.</summary>
    private Thickness FloatingMargin()
    {
        if (!BarTheme.Floating)
            return new Thickness(0);
        double m = ThemeCatalog.FloatingMargin;
        return Position switch
        {
            TaskbarPosition.Top => new Thickness(m, m, m, 0),
            TaskbarPosition.Left => new Thickness(m, m, 0, m),
            TaskbarPosition.Right => new Thickness(0, m, m, m),
            _ => new Thickness(m, 0, m, m),
        };
    }

    /// <summary>
    /// Desenfoque detrás de la barra (Acrylic o vidrio limpio) y, si flota, recorte a la cápsula
    /// para que ni el desenfoque ni los clics ocupen el margen alrededor.
    /// </summary>
    private void ApplyBackdrop()
    {
        if (ApplyTransparency())
            return;
        var theme = BarTheme;
        WindowEffects.SetBlur(this, theme.Backdrop);
        var margin = FloatingMargin();
        BarBorder.Margin = margin;
        // Línea hacia el interior de la pantalla, o cápsula con radio de la mitad del grosor.
        double thickness = IsVertical ? ActualWidth - margin.Left - margin.Right : ActualHeight - margin.Top - margin.Bottom;
        Resources["StrataTaskbarCornerRadius"] = new CornerRadius(theme.Floating && thickness > 0 ? thickness / 2 : 0);
        Resources["StrataTaskbarBorderThickness"] = theme.Floating ? new Thickness(1) : Position switch
        {
            TaskbarPosition.Top => new Thickness(0, 0, 0, 1),
            TaskbarPosition.Left => new Thickness(0, 0, 1, 0),
            TaskbarPosition.Right => new Thickness(1, 0, 0, 0),
            _ => new Thickness(0, 1, 0, 0),
        };
        if (!theme.Floating || ActualWidth <= 0)
        {
            WindowEffects.SetRoundedRegion(this, null, 0);
            return;
        }
        double scale = DpiScale;
        int left = (int)Math.Round(margin.Left * scale), top = (int)Math.Round(margin.Top * scale);
        int width = (int)Math.Round((ActualWidth - margin.Left - margin.Right) * scale);
        int height = (int)Math.Round((ActualHeight - margin.Top - margin.Bottom) * scale);
        WindowEffects.SetRoundedRegion(this, new Int32Rect(left, top, width, height), Math.Min(width, height) / 2);
    }

    // WPF-UI termina de aplicar su tema de forma asíncrona sobre la ventana principal (la barra)
    // y deshace el efecto: se reaplica cuando la app queda inactiva.
    private void OnThemeChanged()
    {
        ApplyScreenPalette();
        Dispatcher.BeginInvoke(ApplyBackdrop, DispatcherPriority.ApplicationIdle);
    }

    private ResourceDictionary? _screenPalette;
    private (string?, bool, int, BarStyle, string?) _appliedLook;

    /// <summary>
    /// Si su monitor tiene otro tema (o tamaño) que el general, la barra usa sus propios colores;
    /// si cambió el tema, también su material de fondo.
    /// </summary>
    private void ApplyScreenPalette()
    {
        var look = (BarTheme.Key, ThemeManager.IsLightFor(Device), S.TaskbarHeight, S.BarStyle, S.BarColor);
        var palette = ThemeManager.PaletteFor(Device);
        if (_screenPalette != null)
            Resources.MergedDictionaries.Remove(_screenPalette);
        _screenPalette = palette;
        if (palette != null)
            Resources.MergedDictionaries.Add(palette);
        // Con un color propio de barra, su texto (claro u oscuro) va solo en la barra, no en sus paneles.
        if (ThemeManager.BarColorFor(Device) != null
            && ((palette ?? Application.Current.Resources)["StrataBarForegroundBrush"]) is System.Windows.Media.Brush barText)
            Resources["StrataForegroundBrush"] = barText;
        else
            Resources.Remove("StrataForegroundBrush");
        if (look != _appliedLook && _appliedLook != default)
            Dispatcher.BeginInvoke(ApplyBackdrop, DispatcherPriority.ApplicationIdle);
        _appliedLook = look;
    }

    private void ApplySettings()
    {
        var s = Settings.Current;
        if (StartButton.Tag is not StartIconKind current || current != s.StartIcon)
        {
            StartButton.Content = StartIcons.Create(s.StartIcon);
            StartButton.Tag = s.StartIcon;
        }
        var appsMode = WindowsTaskbarPrefs.AppsMode(s);
        if (appsMode != _appsMode)
        {
            _appsMode = appsMode;
            _taskView.Refresh();
            RefreshPinLeaders();
        }
        ApplyCombine(S.CombineTaskWindows);
        ApplyScreenPalette();
        Resize();
        ApplyLayout();
        DateText.Visibility = S.ShowDate ? Visibility.Visible : Visibility.Collapsed;
        // Siempre (si está entre los elementos de la barra): el panel también tiene la luz nocturna, y
        // en una PC de escritorio sin DDC/CI (o mientras se detectan los monitores) quedaba sin botón.
        BrightnessButton.Visibility = Visibility.Visible;
        RescheduleClock();
        UpdateClock();
        UpdateStatus();
        UpdateNotificationBadge();
        UpdateMedia();
        ApplyFullscreenOption();
    }

    /// <summary>
    /// Las ventanas (con lo de su zona antes y después) al principio, al centro o al final del
    /// espacio libre, según la zona de las apps abiertas.
    /// </summary>
    private void ApplyAppsZone(BarZone zone)
    {
        MainGrid.AppsZone = zone;
        if (IsVertical)
            TaskArea.VerticalAlignment = zone switch { BarZone.Start => VerticalAlignment.Top, BarZone.Center => VerticalAlignment.Center, _ => VerticalAlignment.Bottom };
        else
            TaskArea.HorizontalAlignment = zone switch { BarZone.Start => HorizontalAlignment.Left, BarZone.Center => HorizontalAlignment.Center, _ => HorizontalAlignment.Right };
    }

    /// <summary>Re-lee las preferencias de Windows que se siguen (alineación, apps por monitor).</summary>
    public void RefreshFromWindows()
    {
        ApplySettings();
        ScheduleContrast(); // puede haber cambiado el fondo de pantalla
    }

    private ICollectionView CreateTaskView()
    {
        var view = _shell.Tasks.CreateGroupedWindowsCollection();
        // Orden elegido arrastrando: las que ya estaban conservan el orden en que llegaron.
        if (view is ListCollectionView list)
        {
            TaskOrder.Instance.Seed(_shell.Tasks.GroupedWindows.OfType<ApplicationWindow>());
            list.CustomSort = TaskOrder.Instance;
        }
        view.Filter = item => item is ApplicationWindow window && ShowsWindow(window) && !InPinnedButton(window) && LeadsGroup(window);
        // Sin filtro ni grupos en vivo de WPF (ManagedShell los activa): al cambiar de monitor, el filtro
        // lee ShowInTaskbar/HMonitor de otras ventanas, que avisan de cambios mientras la vista recorre
        // su lista ("Collection was modified" en RestoreLiveShaping). Esos cambios rearman la vista en
        // ScheduleGroupRefresh.
        if (view is ICollectionViewLiveShaping live)
        {
            if (live.CanChangeLiveFiltering)
                live.IsLiveFiltering = false;
            if (live.CanChangeLiveGrouping)
                live.IsLiveGrouping = false;
        }
        return view;
    }

    public void RefreshTasks()
    {
        _taskView.Refresh();
        RefreshPinLeaders();
    }

    /// <summary>
    /// Si esta barra muestra la ventana, según el modo (como en Windows): en todas, en la principal y
    /// en la de su monitor, o solo en la de su monitor. Las ventanas de un monitor sin apps abiertas
    /// van a la principal (<see cref="App.AppsHostDevice"/>).
    /// </summary>
    private bool Shows(ApplicationWindow window)
    {
        if (!_multiMonitor || _appsMode == TaskbarAppsMode.AllTaskbars || window.HMonitor == Screen.HMonitor)
            return true;
        return Device == App.Current.AppsHostDevice
               && (_appsMode == TaskbarAppsMode.MainAndOwn || !App.Current.HasTaskbarOn(window.HMonitor));
    }

    /// <summary>
    /// La flecha de los íconos ocultos apunta hacia donde se abre su panel cuando está abierto
    /// (hacia dentro de la pantalla desde la barra) y al lado contrario cuando está cerrado.
    /// El glifo apunta hacia arriba sin girar.
    /// </summary>
    private void TurnChevron(bool animate)
    {
        double open = Position switch
        {
            TaskbarPosition.Top => 180,
            TaskbarPosition.Left => 90,
            TaskbarPosition.Right => -90,
            _ => 0,
        };
        double angle = HiddenTrayPopup.IsOpen ? open : open + 180;
        if (ChevronGlyph.RenderTransform is System.Windows.Media.RotateTransform rotate)
            Services.Themes.Motion.Turn(rotate, angle, animate);
    }

    private void OnUnpinnedTrayChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateChevron();

    private void UpdateChevron() =>
        ChevronButton.Visibility = _shell.NotificationArea.UnpinnedIcons
            .OfType<ShellNotifyIcon>().Any(icon => !TrayIcon.IsReplacedByStrata(icon))
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>Algunas apps preguntan dónde está la bandeja para colocar sus menús.</summary>
    private void ReportTrayPosition()
    {
        var rect = WindowRect;
        _shell.NotificationArea.SetTrayHostSizeData(new TrayHostSizeData
        {
            edge = Position switch
            {
                TaskbarPosition.Top => NativeMethods.ABEdge.ABE_TOP,
                TaskbarPosition.Left => NativeMethods.ABEdge.ABE_LEFT,
                TaskbarPosition.Right => NativeMethods.ABEdge.ABE_RIGHT,
                _ => NativeMethods.ABEdge.ABE_BOTTOM,
            },
            rc = new NativeMethods.Rect
            {
                Left = (int)(rect.Left * DpiScale),
                Top = (int)(rect.Top * DpiScale),
                Right = (int)(rect.Right * DpiScale),
                Bottom = (int)(rect.Bottom * DpiScale),
            },
        });
    }

    // ── Reloj compartido ────────────────────────────────────────────────────
    // Un solo temporizador para todas las barras, alineado al cambio de minuto (o de segundo si se
    // muestran): sin segundos, Strata UI despierta una vez por minuto en lugar de cada segundo.

    private static DispatcherTimer? _sharedClock;
    private static DateTime _zoneRead = DateTime.UtcNow;
    /// <summary>Cambio de minuto (o de segundo): también lo usan los widgets de reloj.</summary>
    internal static event Action? ClockTick;

    internal static void StartSharedClock()
    {
        if (_sharedClock != null)
            return;
        _sharedClock = new DispatcherTimer(DispatcherPriority.Normal);
        _sharedClock.Tick += (_, _) =>
        {
            // Por si un cambio de zona no avisa (TimeChanged): se relee una vez por minuto.
            if (DateTime.UtcNow - _zoneRead >= TimeSpan.FromMinutes(1))
            {
                _zoneRead = DateTime.UtcNow;
                TimeZoneInfo.ClearCachedData();
            }
            ScheduleNextTick();
            ClockTick?.Invoke();
        };
        ScheduleNextTick();
        _sharedClock.Start();
        // .NET guarda la zona horaria la primera vez: si Windows la cambia (zona automática al
        // viajar, cambio de horario) o ajusta la hora, DateTime.Now seguiría con la vieja.
        SystemEvents.TimeChanged += (_, _) => App.Current.Dispatcher.BeginInvoke(RefreshClock);
        // Al volver de la suspensión el temporizador puede ir tarde: se alinea de nuevo.
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Resume)
                App.Current.Dispatcher.BeginInvoke(RefreshClock);
        };
    }

    /// <summary>Relee la zona horaria y el formato y vuelve a marcar la hora en todas las barras y widgets.</summary>
    private static void RefreshClock()
    {
        TimeZoneInfo.ClearCachedData();
        System.Globalization.CultureInfo.CurrentCulture.ClearCachedData();
        RescheduleClock();
        ClockTick?.Invoke();
        // Windows avisa varias veces seguidas por un mismo ajuste: se registra una vez (o si cambia la zona).
        string zone = TimeZoneInfo.Local.Id;
        if (zone != _loggedZone || DateTime.UtcNow - _loggedClockAt > TimeSpan.FromSeconds(30))
            Log.Info($"Hora del sistema cambiada: {DateTime.Now:G} ({zone})");
        _loggedZone = zone;
        _loggedClockAt = DateTime.UtcNow;
    }

    private static string? _loggedZone;
    private static DateTime _loggedClockAt;

    private static void ScheduleNextTick()
    {
        var now = DateTime.Now;
        var next = AnyShowsSeconds()
            ? now.AddTicks(TimeSpan.TicksPerSecond - now.Ticks % TimeSpan.TicksPerSecond)
            : now.AddTicks(TimeSpan.TicksPerMinute - now.Ticks % TimeSpan.TicksPerMinute);
        // Unos milisegundos de margen para no caer justo antes del cambio.
        _sharedClock!.Interval = next - now + TimeSpan.FromMilliseconds(30);
    }

    /// <summary>El reloj compartido marca segundos si alguna barra los muestra.</summary>
    private static bool AnyShowsSeconds() =>
        // Al cerrarse Strata UI el reloj puede dar un último tic sin la app.
        // (y una barra que se cierra ya no tiene monitor).
        System.Windows.Application.Current is App app
        && app.Taskbars?.Any(bar => bar.Screen != null && Settings.Current.For(bar.Device).ShowSeconds) == true;

    /// <summary>Al mostrar u ocultar los segundos cambia el ritmo del reloj.</summary>
    private static void RescheduleClock()
    {
        if (_sharedClock is null)
            return;
        _sharedClock.Stop();
        ScheduleNextTick();
        _sharedClock.Start();
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        TimeText.Text = now.ToString(S.ShowSeconds ? "T" : "t");
        DateText.Text = IsVertical ? now.ToString(ShortDateWithoutYear()) : now.ToString("d");
    }

    /// <summary>
    /// Fecha corta del sistema sin el año ("10/11", "11/10"…): en una barra vertical no cabe entera.
    /// </summary>
    internal static string ShortDateWithoutYear(System.Globalization.CultureInfo? culture = null)
    {
        string pattern = (culture ?? System.Globalization.CultureInfo.CurrentCulture).DateTimeFormat.ShortDatePattern;
        // Se pide en cada tic del reloj: el resultado se guarda mientras el formato no cambie.
        var cached = _withoutYear;
        if (cached?.Pattern == pattern)
            return cached.Value.Result;
        // Quita el año y el separador que lo une al resto ("dd/MM/yyyy", "yyyy-MM-dd", "M/d/yyyy").
        string withoutYear = System.Text.RegularExpressions.Regex.Replace(pattern, @"[^dMy]*y+[^dMy]*", "");
        string result = withoutYear.Length > 0 ? withoutYear : pattern;
        _withoutYear = (pattern, result);
        return result;
    }

    private static (string Pattern, string Result)? _withoutYear;

    private void UpdateStatus()
    {
        var network = SystemStatus.GetNetwork();
        NetworkGlyph.Text = network.Glyph.ToString();
        NetworkGlyph.Opacity = network.Connected ? 1 : 0.4;
        NetworkButton.ToolTip = network.Description;

        var battery = Has(BarItem.Battery) ? SystemStatus.GetBattery() : null;
        BatteryButton.Visibility = battery is null ? Visibility.Collapsed : Visibility.Visible;
        if (battery != null)
        {
            // Con porcentaje: el número dentro del contorno y un rayo si carga. Sin él: el ícono
            // de Windows con su nivel (y el rayo incluido si carga).
            bool percent = S.ShowBatteryPercent;
            BatteryGlyph.Visibility = percent ? Visibility.Collapsed : Visibility.Visible;
            BatteryPercentIcon.Visibility = percent ? Visibility.Visible : Visibility.Collapsed;
            BatteryBolt.Visibility = percent && battery.Charging ? Visibility.Visible : Visibility.Collapsed;
            BatteryGlyph.Text = battery.Glyph.ToString();
            BatteryPercentText.Text = battery.Percent.ToString();
            if (percent)
                PaintBatteryLevel(battery);
            BatteryButton.ToolTip = BatteryText(battery);
        }
    }

    protected override void CustomClosing()
    {
        StopContrast();
        UnwatchWindows();
        UnwatchPins();
        Settings.Changed -= ApplySettings;
        App.Current.Audio.Changed -= UpdateVolume;
        Services.Brightness.BrightnessService.Changed -= ApplySettings;
        Media.Changed -= UpdateMedia;
        _progressTimer?.Stop();
        _progressTimer = null;
        Services.Media.LyricsLine.Changed -= UpdateLyricsLine;
        Services.Modules.OptionalModules.Changed -= OnModuleChanged;
        Services.Notifications.NotificationService.Changed -= UpdateNotificationBadge;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        TrayIcon.DragStarted -= OnTrayDragStarted;
        if (HasTray)
            ((INotifyCollectionChanged)_shell.NotificationArea.UnpinnedIcons).CollectionChanged -= OnUnpinnedTrayChanged;
        TaskButton.DragStarted -= OnTaskDragStarted;
        TaskOrder.Changed -= OnTaskOrderChanged;
        if (_hiddenTrayView != null)
            TrayPromotion.ReleaseHiddenView(_hiddenTrayView);
        ClockTick -= UpdateClock;
        SystemStatus.Changed -= UpdateStatus;
        ListenDesktops(false);
        if (_netSpeedOn)
        {
            _netSpeedOn = false;
            NetSpeed.Unsubscribe();
            NetSpeed.Changed -= UpdateNetSpeed;
        }
        if (_metersOn)
        {
            _metersOn = false;
            SystemMonitor.Unsubscribe();
            SystemMonitor.Changed -= UpdateMeters;
            Sensors.Changed -= UpdateMeters;
        }
        base.CustomClosing();
    }

    private static void OpenUri(string uri) =>
        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();

    // Mientras no existan los paneles propios (próximas versiones), se abren los de Windows.

    /// <summary>Botón Inicio (lo usa también la tecla Windows para anclar el menú).</summary>
    public FrameworkElement StartAnchor => StartButton;

    /// <summary>Menú del clic derecho en Inicio, abierto con el teclado (Win+X).</summary>
    public void ShowWinXMenu()
    {
        if (StartButton.ContextMenu is { } menu)
            StartMenu.WinXMenu.ShowAt(menu, StartButton, Position);
    }

    /// <summary>
    /// La primera barra con la bandeja (la del monitor principal, si la lleva): la que se informa a
    /// las apps que preguntan dónde está la bandeja.
    /// </summary>
    public bool IsMain { get; }

    /// <summary>Lleva la bandeja del sistema (la misma en todas las barras que la lleven).</summary>
    public bool HasTray { get; }

    /// <summary>Está en el monitor principal de Strata UI.</summary>
    public bool IsMainScreen { get; }

    /// <summary>Identificador de la barra en el diseño (<see cref="BarLayout.Id"/>).</summary>
    public string BarId { get; }

    private List<BarItem> _items = new();
    private List<BarZone> _zones = new();
    private bool _layoutApplied;

    /// <summary>
    /// Paneles de la barra que llevan elementos: las zonas (inicio, centro y final, donde va
    /// "mostrar escritorio") y, en la zona de las apps abiertas, lo que va antes y después de ellas.
    /// </summary>
    private IEnumerable<StackPanel> ZonePanels => [StartZonePanel, AppsBeforePanel, CenterZonePanel, AppsAfterPanel, StatusPanel];

    private StackPanel ZonePanel(BarZone zone) => zone switch
    {
        BarZone.Start => StartZonePanel,
        BarZone.Center => CenterZonePanel,
        _ => StatusPanel,
    };

    /// <summary>Zona de las apps abiertas en esta barra (null si no las lleva).</summary>
    private BarZone? AppsZone => _items.IndexOf(BarItem.Apps) is var i and >= 0 ? _zones[i] : null;

    /// <summary>Lo que ocupa una zona en la barra: la de las apps es su área (con lo de antes y después).</summary>
    private FrameworkElement ZoneArea(BarZone zone) => AppsZone == zone ? TaskArea : ZonePanel(zone);

    /// <summary>Zona en que está un elemento de esta barra.</summary>
    public BarZone ZoneOf(BarItem item) => _items.IndexOf(item) is var i and >= 0 ? _zones[i] : BarZone.End;
    private bool _metersOn;

    /// <summary>Elementos que lleva esta barra, en orden.</summary>
    public IReadOnlyList<BarItem> Items => _items;

    public bool Has(BarItem item) => _items.Contains(item);

    /// <summary>
    /// Pone en sus zonas los elementos elegidos para esta barra, en su orden (los demás salen del
    /// panel). Las apps abiertas ocupan el espacio libre de su zona y lo de esa zona va antes o
    /// después de ellas según el orden. La bandeja solo puede ir en las barras que la recibieron
    /// al crearse (<see cref="HasTray"/>).
    /// </summary>
    private void ApplyLayout()
    {
        var items = BarLayout.ItemsFor(BarId, Settings.Current);
        if (!HasTray)
            items.Remove(BarItem.Tray);
        var zones = items.Select(item => BarLayout.ZoneOf(BarId, item, Settings.Current)).ToList();
        if (_items.SequenceEqual(items) && _zones.SequenceEqual(zones) && _layoutApplied)
            return;
        bool appsChanged = _layoutApplied && Has(BarItem.Apps) != items.Contains(BarItem.Apps);
        _layoutApplied = true;
        _items = items;
        _zones = zones;

        TaskArea.Visibility = Has(BarItem.Apps) ? Visibility.Visible : Visibility.Collapsed;
        if (appsChanged)
            RefreshTasks(); // los anclados y las ventanas dependen de que la barra lleve las apps
        int apps = items.IndexOf(BarItem.Apps);
        ApplyAppsZone(apps >= 0 ? zones[apps] : BarZone.End);

        // Cada elemento en su zona, en el orden de la lista; "mostrar escritorio" siempre al final.
        foreach (var panel in ZonePanels)
            panel.Children.Clear();
        for (int i = 0; i < items.Count; i++)
        {
            if (Element(items[i]) is not { } element)
                continue;
            var panel = apps >= 0 && zones[i] == zones[apps]
                ? i < apps ? AppsBeforePanel : AppsAfterPanel
                : ZonePanel(zones[i]);
            panel.Children.Add(element);
        }
        bool any = ZonePanels.Any(panel => panel.Children.Count > 0);
        if (any)
            StatusPanel.Children.Add(ShowDesktopArea);
        foreach (var panel in ZonePanels)
            panel.Visibility = panel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_showingDropZones)
            ShowDropZones(true); // se está arrastrando un elemento: las zonas vacías siguen a la vista

        bool meters = Has(BarItem.Cpu) || Has(BarItem.Gpu) || Has(BarItem.Ram) || Has(BarItem.Fps);
        // Temperaturas y FPS: con el permiso ya dado, las lecturas empiezan solas (sin preguntar).
        if (Has(BarItem.Cpu) || Has(BarItem.Gpu) || Has(BarItem.Fps))
            Sensors.StartQuietly();
        if (meters != _metersOn)
        {
            _metersOn = meters;
            if (meters)
            {
                SystemMonitor.Subscribe();
                SystemMonitor.Changed += UpdateMeters;
                Sensors.Changed += UpdateMeters;
            }
            else
            {
                SystemMonitor.Unsubscribe();
                SystemMonitor.Changed -= UpdateMeters;
                Sensors.Changed -= UpdateMeters;
            }
        }
        UpdateMeters();
        ListenDesktops(Has(BarItem.Desktops));
        if (Has(BarItem.NetSpeed) != _netSpeedOn)
        {
            _netSpeedOn = !_netSpeedOn;
            if (_netSpeedOn)
            {
                NetSpeed.Subscribe();
                NetSpeed.Changed += UpdateNetSpeed;
            }
            else
            {
                NetSpeed.Unsubscribe();
                NetSpeed.Changed -= UpdateNetSpeed;
            }
        }
        UpdateNetSpeed();
        ScheduleContrast();
    }

    private bool _netSpeedOn;
    private string? _lastFreed;

    /// <summary>Velocidad de internet: en vertical, corta ("1.2M") para que quepa.</summary>
    private void UpdateNetSpeed()
    {
        if (!_netSpeedOn)
            return;
        NetDownText.Text = "↓ " + NetSpeed.Format(NetSpeed.DownBytesPerSecond, compact: IsVertical);
        NetUpText.Text = "↑ " + NetSpeed.Format(NetSpeed.UpBytesPerSecond, compact: IsVertical);
        NetSpeedButton.ToolTip = NetSpeed.Description() + "\n" + Loc.T("Clic para la prueba de velocidad");
    }

    private FrameworkElement? Element(BarItem item) => item switch
    {
        BarItem.Start => StartButton,
        BarItem.Media => MediaModule,
        BarItem.Tray => TrayArea,
        BarItem.Network => NetworkButton,
        BarItem.Bluetooth => BluetoothButton,
        BarItem.Brightness => BrightnessButton,
        BarItem.Volume => VolumeButton,
        BarItem.Battery => BatteryButton,
        BarItem.Cpu => CpuButton,
        BarItem.Gpu => GpuButton,
        BarItem.Ram => RamButton,
        BarItem.Fps => FpsButton,
        BarItem.FreeRam => FreeRamButton,
        BarItem.NetSpeed => NetSpeedButton,
        BarItem.Clock => ClockButton,
        BarItem.Notifications => NotificationsButton,
        BarItem.Screenshot => ScreenshotButton,
        BarItem.Power => PowerButton,
        BarItem.Clipboard => ClipboardButton,
        BarItem.Desktops => DesktopsButton,
        _ => null, // las apps abiertas son el área de las ventanas (TaskArea)
    };

    /// <summary>Recortes de Windows (lo mismo que Win+Mayús+S).</summary>
    private void ScreenshotButton_Click(object sender, RoutedEventArgs e) =>
        OpenUri("ms-screenclip:");

    /// <summary>Bloquear, suspender, cerrar sesión, reiniciar o apagar, junto al botón.</summary>
    private void PowerButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = PowerButton, Placement = MenuPlacement(Position) };
        void Add(string text, Action action)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add(Loc.T("Bloquear"), Services.StartMenu.StartMenuService.Lock);
        Add(Loc.T("Suspender"), Services.StartMenu.StartMenuService.Sleep);
        Add(Loc.T("Cerrar sesión"), Services.StartMenu.StartMenuService.SignOut);
        menu.Items.Add(new Separator());
        Add(Loc.T("Reiniciar"), Services.StartMenu.StartMenuService.Restart);
        Add(Loc.T("Apagar"), Services.StartMenu.StartMenuService.PowerOff);
        menu.IsOpen = true;
    }

    /// <summary>El menú sale hacia el escritorio: arriba de una barra de abajo, a la derecha de una de la izquierda…</summary>
    private static PlacementMode MenuPlacement(TaskbarPosition edge) => edge switch
    {
        TaskbarPosition.Top => PlacementMode.Bottom,
        TaskbarPosition.Left => PlacementMode.Right,
        TaskbarPosition.Right => PlacementMode.Left,
        _ => PlacementMode.Top,
    };

    // ── Medidores ───────────────────────────────────────────────────────────

    private void UpdateMeters()
    {
        if (!_metersOn)
            return;
        bool temps = S.ShowTemperatures;
        // Sin dato, "-- °C" (con la temperatura activada siempre se ve, también en vertical) y el
        // tooltip dice por qué: lecturas detenidas o, en la CPU, falta PawnIO.
        string why = !Sensors.Running ? "\n" + Loc.T("Clic en el contador de FPS (o Hub › Barra de tareas) para activar temperaturas y FPS.")
            : Sensors.MissingPawnIo ? "\n" + Loc.T("La temperatura de la CPU necesita PawnIO: instálalo desde Hub › Barra de tareas.")
            : Sensors.SlowParts.Count > 0 ? "\n" + Loc.F("Se dejó de leer porque tardaba demasiado y frenaba al equipo ({0}).", string.Join(", ", Sensors.SlowParts))
            : "\n" + Loc.T("Este equipo no informa esa temperatura.");
        const string NoTemp = "-- °C";

        // En vertical no cabe "RAM 87%" en una línea: nombre arriba y el número abajo.
        string Value(string name, double? percent) =>
            IsVertical ? percent is { } p ? $"{Math.Round(p)}%" : "—"
            : percent is { } q ? Loc.F("{0} {1}%", name, Math.Round(q)) : name;
        CpuLabel.Text = GpuLabel.Text = RamLabel.Text = "";
        if (IsVertical)
        {
            CpuLabel.Text = "CPU";
            GpuLabel.Text = "GPU";
            RamLabel.Text = "RAM";
        }

        CpuValue.Text = Value("CPU", SystemMonitor.CpuPercent);
        CpuDetail.Text = !temps ? "" : Sensors.CpuTemperature is { } cpuTemp ? $"{cpuTemp:0} °C" : NoTemp;
        // El modelo arriba ("AMD Ryzen 7 7840HS…"); con dos gráficas, las dos (el medidor toma la más ocupada).
        CpuButton.ToolTip = (HardwareInfo.CpuName is { } cpuName ? cpuName + "\n" : "")
                            + Loc.T("Uso de la CPU") + (temps && Sensors.CpuTemperature is null ? why : "");

        GpuValue.Text = Value("GPU", SystemMonitor.GpuPercent);
        GpuDetail.Text = !temps ? "" : Sensors.GpuTemperature is { } gpuTemp ? $"{gpuTemp:0} °C" : NoTemp;
        GpuButton.ToolTip = string.Concat(HardwareInfo.GpuNames.Select(name => name + "\n"))
                            + Loc.T("Uso de la GPU") + (temps && Sensors.GpuTemperature is null ? why : "");

        RamValue.Text = Value("RAM", SystemMonitor.RamTotal > 0 ? SystemMonitor.RamPercent : null);
        // En uso / total ("9.2/32 GB"): el total redondeado, como se anuncia la memoria instalada.
        RamDetail.Text = SystemMonitor.RamTotal > 0
            ? string.Create(System.Globalization.CultureInfo.CurrentCulture,
                $"{SystemMonitor.RamUsed / 1073741824.0:0.0}/{Math.Round(SystemMonitor.RamTotal / 1073741824.0):0} GB")
            : "";
        RamButton.ToolTip = (SystemMonitor.RamTotal > 0
            ? Loc.F("Memoria en uso: {0:0.0} de {1:0.0} GB", SystemMonitor.RamUsed / 1073741824.0, SystemMonitor.RamTotal / 1073741824.0)
            : Loc.T("Memoria RAM"))
            + "\n" + (Settings.Current.RamClickFreesRam ? Loc.T("Clic para liberar RAM") : Loc.T("Clic para abrir el Administrador de tareas"))
            + (_lastFreed is { } last ? "\n" + last : "");

        if (Has(BarItem.Fps))
        {
            var target = Sensors.TargetProcess(Settings.Current.FpsScreen);
            var fps = target is { } pid ? Sensors.FpsOf(pid) : null;
            // Con generación de cuadros: arriba los que llegan a la pantalla y abajo los reales.
            FpsValue.Text = Sensors.Starting ? "…" : fps?.Shown.ToString() ?? "—";
            FpsDetail.Text = fps is { Generated: true } generated ? Loc.F("{0} reales", generated.Real) : "FPS";
            FpsButton.ToolTip = !Sensors.Running ? Loc.T("Clic para empezar a contar los FPS (pide permiso de administrador).")
                : fps is null ? Loc.T("La app de ese monitor no está dibujando con la GPU.")
                : fps.Value.Generated
                    ? Loc.F("FPS de {0}", Sensors.ProcessName(target!.Value)) + "\n"
                      + Loc.F("Con generación de cuadros ({0}): {1} FPS", fps.Value.FrameGeneration ?? Loc.T("tipo desconocido"), fps.Value.Shown) + "\n"
                      + Loc.F("Sin generación de cuadros: {0} FPS", fps.Value.Real)
                    : Loc.F("FPS de {0}", Sensors.ProcessName(target!.Value));
        }
    }

    private void Meter_Click(object sender, RoutedEventArgs e) => ShellHelper.StartTaskManager();

    /// <summary>La velocidad de internet abre su panel (con la prueba de velocidad).</summary>
    private void NetSpeed_Click(object sender, RoutedEventArgs e) => Flyouts.FlyoutManager.Toggle<Flyouts.NetSpeedFlyout>(NetSpeedButton);

    private async void Fps_Click(object sender, RoutedEventArgs e)
    {
        if (!Sensors.Running)
            await Sensors.StartAsync();
    }

    /// <summary>
    /// Libera la RAM y lo dice junto a la barra (aviso en pantalla, como el volumen): al empezar,
    /// mientras Windows pide permiso, y al terminar con cuánto se liberó.
    /// </summary>
    private void FreeRam_Click(object sender, RoutedEventArgs e) => FreeRam((Button)sender);

    /// <summary>Clic en el medidor de RAM: la libera o abre el Administrador de tareas (clic derecho para elegir).</summary>
    private void Ram_Click(object sender, RoutedEventArgs e)
    {
        if (Settings.Current.RamClickFreesRam)
            FreeRam(RamButton);
        else
            ShellHelper.StartTaskManager();
    }

    private async void FreeRam(Button button)
    {
        string working = ((char)0xE895).ToString(); // Sync
        string done = ((char)0xE73E).ToString();    // CheckMark
        button.IsEnabled = false;
        button.Opacity = 0.5;
        Notifications.OsdWindow.ShowMessage(working, Loc.T("Liberando RAM…"), Device);
        try
        {
            ulong before = SystemMonitor.AvailableRam();
            bool ok = await Sensors.FreeRamAsync();
            if (!ok)
            {
                Notifications.OsdWindow.ShowMessage(((char)0xE711).ToString(), Loc.T("No se liberó la RAM"), Device); // Cancel
                return;
            }
            ulong after = SystemMonitor.AvailableRam();
            double freed = after > before ? (after - before) / 1073741824.0 : 0;
            Log.Info($"RAM liberada: {freed:0.00} GB");
            Notifications.OsdWindow.ShowMessage(done,
                freed >= 0.05 ? Loc.F("RAM liberada: {0:0.0} GB", freed) : Loc.T("La memoria ya estaba libre"), Device);
            _lastFreed = Loc.F("Última vez: {0:0.0} GB liberados", freed);
            FreeRamButton.ToolTip = _lastFreed;
        }
        finally
        {
            button.IsEnabled = true;
            button.Opacity = 1;
        }
    }

    private void StartButton_Click(object sender, RoutedEventArgs e) =>
        StartMenu.StartMenuLauncher.Toggle(StartButton);

    /// <summary>El reloj abre el calendario; las notificaciones van en la campana.</summary>
    private void ClockButton_Click(object sender, RoutedEventArgs e) =>
        Flyouts.FlyoutManager.Toggle<Flyouts.CalendarFlyout>(ClockButton);

    private void NotificationsButton_Click(object sender, RoutedEventArgs e) => ToggleNotificationCenter();

    /// <summary>
    /// Centro de notificaciones de Strata UI junto a la campana (o al reloj, si esta barra no la lleva),
    /// o el de Windows si está desactivado.
    /// </summary>
    public void ToggleNotificationCenter()
    {
        if (Settings.Current.NotificationsEnabled)
            Flyouts.FlyoutManager.Toggle<Flyouts.NotificationFlyout>(Has(BarItem.Notifications) ? NotificationsButton : ClockButton);
        else
            ShellHelper.ShowNotificationCenter();
    }

    private void UpdateNotificationBadge()
    {
        int count = Services.Notifications.NotificationService.Items.Count;
        NotificationBadge.Visibility = count > 0 && Settings.Current.NotificationsEnabled ? Visibility.Visible : Visibility.Collapsed;
        NotificationCount.Text = count > 99 ? "99+" : count.ToString();
        NotificationsButton.ToolTip = count > 0 ? Loc.F("{0} notificaciones", count) : Loc.T("Notificaciones");
    }

    private static string ClockToolTip()
    {
        int count = Services.Notifications.NotificationService.Items.Count;
        string date = DateTime.Now.ToString("D");
        return count > 0 ? date + "\n" + Loc.F("{0} notificaciones", count) : date;
    }

    private void NetworkButton_Click(object sender, RoutedEventArgs e) =>
        Flyouts.FlyoutManager.Toggle<Flyouts.NetworkFlyout>(NetworkButton);

    private void BluetoothButton_Click(object sender, RoutedEventArgs e) =>
        Flyouts.FlyoutManager.Toggle<Flyouts.BluetoothFlyout>(BluetoothButton);

    private void VolumeButton_Click(object sender, RoutedEventArgs e) =>
        Flyouts.FlyoutManager.Toggle<Flyouts.VolumeFlyout>(VolumeButton);

    // ── Multimedia ──────────────────────────────────────────────────────────

    private void UpdateMedia()
    {
        var s = S;
        bool show = Has(BarItem.Media) && Media.HasSession;
        MediaModule.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
            return;
        // El módulo Letras (si está instalado) empieza a buscar la letra al cargarse.
        var lyrics = Services.Modules.OptionalModules.Lyrics.IsInstalled ? Services.Modules.OptionalModules.Lyrics.Load() : null;
        var style = s.MediaStyle;
        if (IsVertical && style == MediaStyle.Text)
            style = MediaStyle.Cover; // en vertical no cabe el texto: queda la carátula
        bool cover = style is MediaStyle.Full or MediaStyle.Compact or MediaStyle.Cover;
        bool text = !IsVertical && style is MediaStyle.Full or MediaStyle.Compact or MediaStyle.Text;
        MediaButton.Visibility = style == MediaStyle.Controls ? Visibility.Collapsed : Visibility.Visible;
        MediaCoverBox.Visibility = cover ? Visibility.Visible : Visibility.Collapsed;
        MediaText.Visibility = text ? Visibility.Visible : Visibility.Collapsed;
        MediaText.Margin = cover ? new Thickness(8, 0, 2, 0) : new Thickness(2, 0, 2, 0);
        // Avance: el anillo necesita la carátula; sin ella (solo texto) queda la línea.
        var progress = s.MediaProgress;
        if (progress == MediaProgress.Ring && !cover)
            progress = MediaProgress.Line;
        if (style == MediaStyle.Controls)
            progress = MediaProgress.None;
        _mediaProgress = progress;
        bool ring = progress == MediaProgress.Ring;
        if (ring && MediaRing.Data is null)
            MediaRing.Data = MediaRingTrack.Data = RingFrame;
        MediaRingBox.Visibility = ring ? Visibility.Visible : Visibility.Collapsed;
        MediaLine.Visibility = progress == MediaProgress.Line ? Visibility.Visible : Visibility.Collapsed;
        UpdateMediaProgress();
        MediaCover.ImageSource = Media.Cover;
        MediaAppBadge.Source = Media.AppIcon;
        MediaTitle.Text = Media.Title;
        // Segunda línea: sólo el artista (el álbum queda en la información emergente; la letra, en su botón).
        string details = Media.Artist;
        MediaArtist.Text = details;
        MediaArtist.Visibility = details.Length > 0 && style != MediaStyle.Compact ? Visibility.Visible : Visibility.Collapsed;
        MediaButton.ToolTip = string.Join("\n", new[] { Media.Title, Media.Artist, Media.Album, Media.AppName }.Where(t => t.Length > 0));
        MediaButton.Opacity = Media.IsPlaying ? 1 : 0.6;
        bool controls = s.ShowMediaControls || style == MediaStyle.Controls;
        MediaControls.Visibility = controls ? Visibility.Visible : Visibility.Collapsed;
        MediaPlayGlyph.Text = Media.IsPlaying ? "" : ""; // pausa / reproducir
        MediaPlay.ToolTip = Media.IsPlaying ? Loc.T("Pausar") : Loc.T("Reproducir");
        MediaPrevious.IsEnabled = Media.CanPrevious;
        MediaNext.IsEnabled = Media.CanNext;
        // Botón de letra: con «Letra en la barra» (en horizontal) se alarga a un ancho fijo con la línea
        // que se canta; el ancho no cambia entre líneas ni en los silencios.
        bool lyricsLine = _lyricsLine = lyrics != null && s.ShowLyricsLine && !IsVertical;
        MediaLyrics.Visibility = lyrics != null && (controls || lyricsLine) ? Visibility.Visible : Visibility.Collapsed;
        MediaLyrics.Width = lyricsLine ? LyricsButtonWidth : 28;
        MediaLyricsPill.Padding = lyricsLine ? new Thickness(10, 0, 10, 0) : new Thickness(0);
        // El estilo del botón centra su contenido: el ancho va en la píldora para que ocupe todo el botón.
        MediaLyricsPill.Width = lyricsLine ? LyricsButtonWidth : double.NaN;
        if (lyricsLine)
        {
            MediaLyricsPill.SetResourceReference(Border.BackgroundProperty, "StrataSurfaceBrush");
            MediaLyricsGlyph.SetResourceReference(TextBlock.ForegroundProperty, "StrataAccentBrush");
        }
        else
        {
            MediaLyricsPill.Background = System.Windows.Media.Brushes.Transparent;
            MediaLyricsGlyph.SetResourceReference(TextBlock.ForegroundProperty, "StrataForegroundBrush");
        }
        MediaLyricsText.Visibility = lyricsLine ? Visibility.Visible : Visibility.Collapsed;
        UpdateLyricsLine();
        // Sin hueco doble entre los controles y el botón de letra.
        if (!IsVertical)
            MediaControls.Margin = MediaLyrics.Visibility == Visibility.Visible ? new Thickness(0) : new Thickness(0, 0, 4, 0);
    }

    /// <summary>La barra muestra la línea que se canta en el botón de letra (horizontal, con el módulo).</summary>
    private bool _lyricsLine;

    // ── Avance de la canción (anillo o línea) ──────────────────────────────

    private MediaProgress _mediaProgress;
    private DispatcherTimer? _progressTimer;

    /// <summary>
    /// Pinta cuánto va de la canción; mientras suena, se repite cada segundo (el temporizador solo
    /// existe con el avance a la vista y algo sonando).
    /// </summary>
    private void UpdateMediaProgress()
    {
        bool visible = _mediaProgress != MediaProgress.None && MediaModule.Visibility == Visibility.Visible;
        double fraction = 0;
        bool known = false;
        if (visible)
        {
            var (position, duration) = Media.Timeline();
            known = duration > TimeSpan.Zero;
            if (known)
                fraction = Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0, 1);
        }
        // Las transmisiones en vivo no tienen duración: sin avance que mostrar.
        double shown = known ? 1 : 0;
        MediaRingBox.Opacity = MediaLine.Opacity = shown;
        if (_mediaProgress == MediaProgress.Ring)
        {
            // El trazo es el marco entero; el guion lo recorta hasta donde va la canción
            // (el largo del guion se mide en grosores del trazo).
            double length = fraction * RingFramePerimeter / MediaRing.StrokeThickness;
            MediaRing.StrokeDashArray = [length, RingFramePerimeter];
            MediaRing.Visibility = fraction > 0.001 ? Visibility.Visible : Visibility.Hidden;
        }
        else if (_mediaProgress == MediaProgress.Line)
            MediaLineFill.ScaleX = fraction;

        bool tick = visible && known && Media.IsPlaying;
        if (tick && _progressTimer is null)
        {
            _progressTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _progressTimer.Tick += (_, _) => UpdateMediaProgress();
            _progressTimer.Start();
        }
        else if (!tick && _progressTimer is { } timer)
        {
            timer.Stop();
            _progressTimer = null;
        }
    }

    // Marco de 32 px (el cuadro de 34 menos medio trazo por lado) a 2 px de la carátula de 28,
    // con las esquinas de la carátula agrandadas en esa distancia para que vaya paralelo.
    private const double RingSize = 32, RingInset = 1, RingRadius = 8;
    private static readonly double RingFramePerimeter = 4 * (RingSize - 2 * RingRadius) + 2 * Math.PI * RingRadius;

    /// <summary>Marco redondeado que empieza arriba al centro y va en el sentido del reloj.</summary>
    private static readonly System.Windows.Media.Geometry RingFrame = CreateRingFrame();

    private static System.Windows.Media.Geometry CreateRingFrame()
    {
        double l = RingInset, t = RingInset, r = RingInset + RingSize, b = RingInset + RingSize, k = RingRadius;
        var corner = new Size(k, k);
        var figure = new System.Windows.Media.PathFigure
        {
            StartPoint = new Point((l + r) / 2, t), IsClosed = false, IsFilled = false,
        };
        void Line(double x, double y) => figure.Segments.Add(new System.Windows.Media.LineSegment(new Point(x, y), true));
        void Arc(double x, double y) => figure.Segments.Add(new System.Windows.Media.ArcSegment(
            new Point(x, y), corner, 0, false, System.Windows.Media.SweepDirection.Clockwise, true));
        Line(r - k, t); Arc(r, t + k);
        Line(r, b - k); Arc(r - k, b);
        Line(l + k, b); Arc(l, b - k);
        Line(l, t + k); Arc(l + k, t);
        Line((l + r) / 2, t);
        var geometry = new System.Windows.Media.PathGeometry([figure]);
        geometry.Freeze();
        return geometry;
    }

    // ── Pantalla completa ───────────────────────────────────────────────────

    /// <summary>La app en pantalla completa de este monitor (aunque la barra siga encima).</summary>
    private FullScreenApp? _fullScreenApp;
    private bool _overFullscreen;

    /// <summary>Con «Visible en pantalla completa», la barra no se esconde detrás del juego o el video.</summary>
    protected override void OnFullScreenEnter(FullScreenApp app)
    {
        _fullScreenApp = app;
        if (!S.ShowOverFullscreen)
            base.OnFullScreenEnter(app);
        UpdateFullscreenScrim();
    }

    protected override void OnFullScreenLeave()
    {
        _fullScreenApp = null;
        base.OnFullScreenLeave();
        UpdateFullscreenScrim();
    }

    /// <summary>Si la opción cambia con algo en pantalla completa, la barra sube o baja en el momento.</summary>
    private void ApplyFullscreenOption()
    {
        bool over = S.ShowOverFullscreen;
        if (over == _overFullscreen)
            return;
        _overFullscreen = over;
        UpdateFullscreenScrim();
        if (_fullScreenApp is not { } app)
            return;
        if (over)
            base.OnFullScreenLeave();
        else
            base.OnFullScreenEnter(app);
    }

    /// <summary>
    /// Cada línea nueva solo cambia la píldora: el resto del módulo multimedia (carátula, título,
    /// controles) no se toca varias veces por minuto.
    /// </summary>
    private void UpdateLyricsLine()
    {
        if (MediaModule.Visibility != Visibility.Visible)
            return;
        bool lyricsLine = _lyricsLine;
        string line = lyricsLine ? Services.Media.LyricsLine.Current : "";
        // En los silencios (entre líneas o sin letra sincronizada) quedan unas notas, más tenues.
        string shown = line.Length > 0 ? line : "♪ ♪ ♪";
        if (MediaLyricsText.Text != shown)
        {
            bool first = MediaLyricsText.Text.Length == 0;
            MediaLyricsText.Text = shown;
            FitLyricsLine(shown);
            ShowLyricsLine(line.Length > 0 ? 1 : 0.55, animate: lyricsLine && !first);
        }
        MediaLyrics.ToolTip = line.Length > 0 ? line : Loc.T("Letra");
    }

    /// <summary>Ancho del botón de letra cuando muestra la línea («Letra en la barra»).</summary>
    private const double LyricsButtonWidth = 240;

    /// <summary>
    /// Para que la línea se lea entera sin que el botón cambie de ancho: si no cabe, la letra se achica
    /// un poco y, si aún no cabe, pasa a dos renglones dentro de la misma píldora.
    /// </summary>
    private void FitLyricsLine(string text)
    {
        // Lo que queda del botón tras el relleno de la píldora, el ícono y los márgenes del texto.
        double room = LyricsButtonWidth - 20 - 14 - 10;
        double dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var face = new System.Windows.Media.Typeface(MediaLyricsText.FontFamily, FontStyles.Normal,
                                                      FontWeights.SemiBold, FontStretches.Normal);
        double Width(double size) => new System.Windows.Media.FormattedText(
            text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size,
            System.Windows.Media.Brushes.White, dpi).WidthIncludingTrailingWhitespace;

        foreach (double size in new[] { 12.0, 11.0, 10.5 })
        {
            if (Width(size) <= room)
            {
                MediaLyricsText.FontSize = size;
                MediaLyricsText.TextWrapping = TextWrapping.NoWrap;
                MediaLyricsText.ClearValue(TextBlock.LineHeightProperty);
                MediaLyricsText.MaxHeight = double.PositiveInfinity;
                return;
            }
        }
        // Dos renglones apretados caben en los 28 px de la píldora; lo que sobre aún, termina en «…».
        MediaLyricsText.FontSize = 10.5;
        MediaLyricsText.TextWrapping = TextWrapping.Wrap;
        MediaLyricsText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        MediaLyricsText.LineHeight = 12.5;
        MediaLyricsText.MaxHeight = 25;
    }

    /// <summary>
    /// La línea nueva entra con un fundido y subiendo un poco (con la velocidad de las animaciones;
    /// apagadas, cambia de una vez). <paramref name="opacity"/> es la final: los silencios quedan tenues.
    /// </summary>
    private void ShowLyricsLine(double opacity, bool animate)
    {
        if (!animate)
        {
            MediaLyricsText.BeginAnimation(OpacityProperty, null);
            MediaLyricsText.Opacity = opacity;
            MediaLyricsShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
            MediaLyricsShift.Y = 0;
            return;
        }
        Services.Themes.Motion.Fade(MediaLyricsText, 0, opacity);
        if (Services.Settings.Current.PanelAnimation != Services.PanelAnimation.None)
            MediaLyricsShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                new System.Windows.Media.Animation.DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
                });
    }

    private void OnModuleChanged(Services.Modules.OptionalModule module)
    {
        if (module == Services.Modules.OptionalModules.Lyrics)
            Dispatcher.BeginInvoke(UpdateMedia);
    }

    private void MediaLyrics_Click(object sender, RoutedEventArgs e) =>
        Services.Modules.OptionalModules.Lyrics.Load()?.Toggle(MediaLyrics);

    private void MediaPrevious_Click(object sender, RoutedEventArgs e) => Media.Previous();

    private void MediaPlay_Click(object sender, RoutedEventArgs e) => Media.PlayPause();

    private void MediaNext_Click(object sender, RoutedEventArgs e) => Media.Next();

    private void MediaButton_Click(object sender, RoutedEventArgs e) => Media.ShowSourceApp();

    private void MediaButton_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            Media.PlayPause();
            e.Handled = true;
        }
    }

    private void BrightnessButton_Click(object sender, RoutedEventArgs e) =>
        Flyouts.FlyoutManager.Toggle<Flyouts.BrightnessFlyout>(BrightnessButton);

    /// <summary>La rueda sobre el botón cambia el brillo del monitor de esta barra.</summary>
    private void BrightnessButton_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var center = BrightnessButton.PointToScreen(new Point(BrightnessButton.ActualWidth / 2, BrightnessButton.ActualHeight / 2));
        if (Services.Brightness.BrightnessService.MonitorAt(new System.Drawing.Point((int)center.X, (int)center.Y)) is { } monitor)
        {
            monitor.Percent += e.Delta > 0 ? 5 : -5;
            BrightnessButton.ToolTip = Loc.F("Brillo: {0}%", monitor.Percent);
        }
        e.Handled = true;
    }

    private void TaskScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (IsVertical)
        {
            if (TaskScroller.ScrollableHeight <= 0)
                return;
            TaskScroller.ScrollToVerticalOffset(TaskScroller.VerticalOffset - e.Delta / 2.0);
        }
        else
        {
            if (TaskScroller.ScrollableWidth <= 0)
                return;
            TaskScroller.ScrollToHorizontalOffset(TaskScroller.HorizontalOffset - e.Delta / 2.0);
        }
        e.Handled = true;
    }

    private void VolumeButton_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var audio = App.Current.Audio;
        audio.Volume += e.Delta > 0 ? 0.02f : -0.02f;
        if (audio.Mute && e.Delta > 0)
            audio.Mute = false;
        e.Handled = true;
    }

    private void UpdateVolume()
    {
        var audio = App.Current.Audio;
        int percent = (int)Math.Round(audio.Volume * 100);
        VolumeGlyph.Text = !audio.HasDevice || audio.Mute ? ""   // silenciado
            : percent == 0 ? ""
            : percent < 33 ? ""
            : percent < 66 ? ""
            : "";
        VolumeButton.ToolTip = !audio.HasDevice ? Loc.T("Sin dispositivo de audio")
            : audio.Mute ? Loc.F("Volumen: silenciado ({0}%)", percent)
            : Loc.F("Volumen: {0}%", percent);
    }

    /// <summary>Relleno tenue del nivel, del color del texto como el resto de los íconos.</summary>
    private void PaintBatteryLevel(SystemStatus.BatteryInfo battery)
    {
        const double inner = 25 - 4; // ancho del cuerpo menos el margen del relleno
        BatteryLevelFill.Width = Math.Max(1, inner * Math.Clamp(battery.Percent, 0, 100) / 100.0);
    }

    private void BatteryButton_Click(object sender, RoutedEventArgs e) =>
        Flyouts.FlyoutManager.Toggle<Flyouts.BatteryFlyout>(BatteryButton);

    /// <summary>"Batería: 80 % (cargando)", "Batería: 45 %, quedan 2 h 10 min"…</summary>
    internal static string BatteryText(SystemStatus.BatteryInfo battery) =>
        battery.Charging ? Loc.F("Batería: {0}% (cargando)", battery.Percent)
        : battery.PluggedIn ? Loc.F("Batería: {0}% (conectada)", battery.Percent)
        : battery.Remaining is { } left ? Loc.F("Batería: {0}%, quedan {1}", battery.Percent, Duration(left))
        : Loc.F("Batería: {0}%", battery.Percent);

    internal static string Duration(TimeSpan time) =>
        time.TotalHours >= 1 ? Loc.F("{0} h {1} min", (int)time.TotalHours, time.Minutes) : Loc.F("{0} min", Math.Max(1, time.Minutes));

    private void ShowDesktop_Click(object sender, MouseButtonEventArgs e)
    {
        var type = Type.GetTypeFromProgID("Shell.Application");
        if (type is null)
            return;
        dynamic shellApp = Activator.CreateInstance(type)!;
        shellApp.ToggleDesktop();
    }

    private void OpenHub_Click(object sender, RoutedEventArgs e) => App.Current.OpenHub();

    private void EditLayout_Click(object sender, RoutedEventArgs e) => EditMode.EditSession.Start();

    private void TaskManager_Click(object sender, RoutedEventArgs e) => ShellHelper.StartTaskManager();

    private void WindowsSettings_Click(object sender, RoutedEventArgs e) => OpenUri("ms-settings:");

    private void RestartStrata_Click(object sender, RoutedEventArgs e) => App.Current.ExitShell(restart: true);

    private void ExitStrata_Click(object sender, RoutedEventArgs e) => App.Current.ExitShell();
}
