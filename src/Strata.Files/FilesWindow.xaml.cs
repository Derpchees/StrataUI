using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Strata.Shell.Services;
using Strata.Shell.Services.Files;
using Strata.Shell.Services.Files.Remote;
using Strata.Shell.Services.Localization;
using Strata.Shell.Services.Themes;
using Wpf.Ui.Controls;

namespace Strata.Shell.Files;

/// <summary>
/// Explorador de archivos de Strata UI: barra lateral (Este equipo, carpetas, nube, unidades y red),
/// pestañas en la barra de título y, en cada pestaña, una carpeta o dos lado a lado (vista doble).
/// Los comandos de arriba actúan sobre el panel activo (<see cref="FolderPane"/>).
/// Se abre con <c>StrataUI.exe --files [ruta]</c>, Win+E, desde el pie del menú Inicio o la bandeja.
/// </summary>
public partial class FilesWindow : FluentWindow
{
    /// <summary>Una pestaña: su panel y, en la vista doble, el de la derecha.</summary>
    private sealed class FilesTab : INotifyPropertyChanged
    {
        public FilesTab(FolderPane left)
        {
            Left = left;
            Active = left;
            Host = new Grid();
            Host.Children.Add(left);
        }

        public FolderPane Left { get; }
        public FolderPane? Right { get; set; }
        public FolderPane Active { get; set; }
        public Grid Host { get; }
        public IEnumerable<FolderPane> Panes => Right is null ? [Left] : [Left, Right];

        public string Title => Right is null ? Left.Title : $"{Left.Title} | {Right.Title}";
        public string Path => Active.CurrentPath ?? Active.Title;

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                _isSelected = value;
                Changed();
            }
        }

        public void TitleChanged()
        {
            Changed(nameof(Title));
            Changed(nameof(Path));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Changed([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly ObservableCollection<FilesTab> _tabs = [];
    private FilesTab? _tab;
    private readonly Place _home;
    /// <summary>Todas las carpetas del usuario (Este equipo) y las que se ven en la barra lateral.</summary>
    private readonly List<Place> _allFolders;
    private List<Place> _folders = [];
    private readonly Place _recycleBin;
    private List<Place> _pinned = [], _drives = [], _cloud = [], _network = [], _servers = [];
    private DateTime _drivesRead;

    public FilesWindow(string? path = null) : this(path, null) { }

    private FilesWindow(string? path, Services.Modules.FilePickRequest? pick)
    {
        _pick = pick;
        InitializeComponent();
        FluentBackdrop.Follow(this);
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            FilesIcon.ApplyAppId(handle);
            // Copiar archivos en otra app con esta ventana abierta: Pegar se habilita al momento.
            AddClipboardFormatListener(handle);
            HwndSource.FromHwnd(handle)?.AddHook((IntPtr _, int message, IntPtr _, IntPtr _, ref bool _) =>
            {
                if (message == WmClipboardUpdate)
                    UpdateCommands();
                return IntPtr.Zero;
            });
            // En la lista de ventanas del shell: "Mostrar en la carpeta" de otras apps la encuentra y marca
            // el archivo. El selector de archivos no (es un cuadro de diálogo, no una carpeta abierta).
            // Se anota cuando ya tiene carpeta (UpdateCommands).
            _shellHandle = _pick == null ? handle : IntPtr.Zero;
            UpdateCommands();
        };
        Activated += (_, _) => _shell?.Activated(true);
        Deactivated += (_, _) => _shell?.Activated(false);
        Closed += (_, _) =>
        {
            _shell?.Dispose();
            _shell = null;
        };
        _home = new Place(Loc.T("Este equipo"), null, SymbolRegular.Home24);
        _allFolders = Places.Folders();
        _recycleBin = new Place(Loc.T("Papelera de reciclaje"), Places.RecycleBin, SymbolRegular.Delete24);
        UpdateFolders();
        SideBottom.ItemsSource = new[] { _recycleBin };
        UpdatePinned();
        SideColumn.Width = new GridLength(Math.Clamp(Settings.Current.FilesSidebarWidth, SideColumn.MinWidth, SideColumn.MaxWidth));
        TabStrip.ItemsSource = _tabs;
        _tabs.CollectionChanged += (_, _) => UpdateTabBar();
        TransfersList.ItemsSource = FileTransfers.Active;
        FileTransfers.Viewers++;
        Closed += (_, _) => FileTransfers.Viewers--;

        HiddenToggle.IsChecked = Settings.Current.FilesShowHidden;
        PreviewToggle.IsChecked = Settings.Current.FilesPreviewPane;
        FileEntry.ShowExtensions = Settings.Current.FilesShowExtensions;
        ExtensionsToggle.IsChecked = FileEntry.ShowExtensions;
        ApplyViewToggles();

        PreviewKeyDown += Window_PreviewKeyDown;
        PreviewMouseDown += (_, e) =>
        {
            // Botones laterales del mouse: atrás y adelante.
            if (e.ChangedButton == MouseButton.XButton1)
                Pane.GoBack();
            else if (e.ChangedButton == MouseButton.XButton2)
                Pane.GoForward();
        };
        Activated += (_, _) =>
        {
            // La Papelera no avisa cambios: se vuelve a leer al volver a la ventana.
            if (_tab != null && Pane.InRecycleBin)
                Pane.Reload();
            UpdateCommands();
            if (DateTime.UtcNow - _drivesRead > TimeSpan.FromSeconds(10))
                _ = LoadPlacesAsync();
        };
        // Una USB o un celular que se conecta (o se va) aparece en la barra lateral al momento.
        DeviceEvents.StorageChanged += OnStorageChanged;
        Closed += (_, _) =>
        {
            DeviceEvents.StorageChanged -= OnStorageChanged;
            foreach (var pane in _tabs.SelectMany(t => t.Panes))
                pane.Close();
            MemoryTrim.Schedule(TimeSpan.FromSeconds(3));
        };
        Loaded += (_, _) => Motion.In(Root, Root, TaskbarPosition.Bottom, 0.8);
        if (_pick != null)
            SetUpPicker();
        AddTab(path);
        _ = LoadPlacesAsync();
    }

    private ShellWindowRegistration? _shell;
    private IntPtr _shellHandle;

    /// <summary>"Mostrar en la carpeta" desde otra app: al frente y con el archivo marcado.</summary>
    private void Reveal(string file)
    {
        if (_tab is null)
            return;
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Topmost = true;
        Activate();
        Topmost = false;
        Pane.Navigate(file);
    }

    /// <summary>El panel activo de la pestaña elegida (al que van los comandos).</summary>
    private FolderPane Pane => _tab!.Active;

    // ── Pestañas ────────────────────────────────────────────────────────────

    /// <summary>Abre una pestaña en esa carpeta (null: Este equipo) y la elige.</summary>
    public void AddTab(string? path)
    {
        // Sin pestañas, abrir aparte es otra ventana (en el selector de archivos, la misma).
        if (!Settings.Current.FilesTabs && _tabs.Count > 0)
        {
            if (_pick != null)
                Pane.Navigate(path);
            else
                new FilesWindow(path).Show();
            return;
        }
        var tab = new FilesTab(CreatePane());
        _tabs.Add(tab);
        SelectTab(tab);
        tab.Left.Navigate(path);
    }

    private FolderPane CreatePane()
    {
        var pane = new FolderPane();
        if (_drivesRead != default)
            pane.SetPlaces(CurrentPlaces());
        pane.StateChanged += () => OnPaneChanged(pane);
        pane.Activated += () => ActivatePane(pane);
        pane.PlacesRefreshRequested += () =>
        {
            if (DateTime.UtcNow - _drivesRead > TimeSpan.FromSeconds(2))
                _ = LoadPlacesAsync();
        };
        pane.OpenInNewTabRequested += AddTab;
        if (_pick != null)
            WirePicker(pane);
        pane.PinsChanged += () =>
        {
            foreach (var window in Application.Current.Windows.OfType<FilesWindow>())
                window.UpdatePinned();
        };
        return pane;
    }

    private void SelectTab(FilesTab tab)
    {
        foreach (var other in _tabs)
            other.IsSelected = other == tab;
        // Lo que suena en la pestaña que se deja de ver se pausa.
        if (_tab != null && _tab != tab)
            foreach (var pane in _tab.Panes)
                pane.PauseViewer();
        _tab = tab;
        TabHost.Content = tab.Host;
        SplitToggle.IsChecked = tab.Right != null;
        UpdateCommands();
        Dispatcher.BeginInvoke(() => tab.Active.FocusList(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void CloseTab(FilesTab tab)
    {
        foreach (var pane in tab.Panes)
            pane.Close();
        int index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        if (_tabs.Count == 0)
        {
            Close();
            return;
        }
        if (tab == _tab)
            SelectTab(_tabs[Math.Min(index, _tabs.Count - 1)]);
    }

    private void CycleTab(int step)
    {
        if (_tab is null || _tabs.Count < 2)
            return;
        int index = (_tabs.IndexOf(_tab) + step + _tabs.Count) % _tabs.Count;
        SelectTab(_tabs[index]);
    }

    // ── Vista doble ─────────────────────────────────────────────────────────

    /// <summary>Parte la pestaña en dos carpetas lado a lado (la nueva abre donde está la activa) o vuelve a una.</summary>
    private void SetSplit(bool split)
    {
        if (_tab is not { } tab || (tab.Right != null) == split)
            return;
        var host = tab.Host;
        if (split)
        {
            var right = CreatePane();
            tab.Right = right;
            host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 280 });
            host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 280 });
            var splitter = new GridSplitter
            {
                Width = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = System.Windows.Media.Brushes.Transparent,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Cursor = Cursors.SizeWE,
            };
            Grid.SetColumn(splitter, 1);
            Grid.SetColumn(right, 2);
            host.Children.Add(splitter);
            host.Children.Add(right);
            right.Navigate(tab.Left.CurrentPath);
            ActivatePane(right);
        }
        else
        {
            tab.Right!.Close();
            host.Children.Clear();
            host.ColumnDefinitions.Clear();
            host.Children.Add(tab.Left);
            Grid.SetColumn(tab.Left, 0);
            tab.Right = null;
            ActivatePane(tab.Left);
        }
        SplitToggle.IsChecked = split;
        tab.TitleChanged();
    }

    private void ActivatePane(FolderPane pane)
    {
        if (_tab is not { } tab || !tab.Panes.Contains(pane))
            return;
        tab.Active = pane;
        // El borde de acento solo tiene sentido con dos paneles.
        foreach (var other in tab.Panes)
            other.IsActivePane = tab.Right != null && other == pane;
        tab.TitleChanged();
        UpdateCommands();
        UpdateCurrentPlace();
    }

    // ── Lo que se ve ────────────────────────────────────────────────────────

    private void OnPaneChanged(FolderPane pane)
    {
        var tab = _tabs.FirstOrDefault(t => t.Panes.Contains(pane));
        tab?.TitleChanged();
        if (tab == _tab && pane == _tab?.Active)
        {
            UpdateCommands();
            UpdateCurrentPlace();
        }
    }

    private void UpdateCommands()
    {
        if (_tab is null)
            return;
        var pane = Pane;
        if (_shell != null)
            _shell.Navigated(pane.CurrentPath);
        else if (_shellHandle != IntPtr.Zero && pane.CurrentPath != null)
        {
            _shell = ShellWindowRegistration.Register(_shellHandle, pane.CurrentPath, Dispatcher, Reveal);
            _shellHandle = IntPtr.Zero;
        }
        Title = pane.Title;
        WindowTitleBar.Title = pane.Title;
        bool inFolder = pane.InFolder, canModify = pane.CanModify;
        int selected = pane.SelectedCount;
        NewFolderButton.IsEnabled = canModify;
        NewFolderButton.Visibility = pane.InArchive ? Visibility.Collapsed : Visibility.Visible;
        ExtractAllButton.Visibility = pane.InArchive ? Visibility.Visible : Visibility.Collapsed;
        PasteButton.IsEnabled = canModify && FileOperations.ClipboardHasFiles();
        CutButton.IsEnabled = canModify && !pane.InRemote && selected > 0;
        CopyButton.IsEnabled = (canModify || pane.InArchive) && selected > 0;
        DeleteButton.IsEnabled = selected > 0 && !pane.InArchive;
        RenameButton.IsEnabled = canModify && selected == 1 || Pane.CanRenameMany;
        // En Este equipo no hay orden ni vista que cambiar.
        ViewControls.Visibility = inFolder ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Las carpetas ancladas, debajo de las del usuario.</summary>
    private void UpdatePinned()
    {
        _pinned = Expandable(Places.Pinned(), _pinned);
        SidePinned.ItemsSource = _pinned;
        SidePinnedTitle.Visibility = _pinned.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplySections();
        UpdateCurrentPlace();
    }

    private void UpdateCurrentPlace()
    {
        if (_tab is null)
            return;
        string? path = Pane.CurrentPath;
        var all = _folders.Append(_home).Append(_recycleBin).Concat(_pinned).Concat(_drives).Concat(_cloud).Concat(_network)
                          .SelectMany(p => p.Visible()).ToList();
        foreach (var place in all)
            place.IsCurrent = false;
        // En una subcarpeta queda marcado el lugar más cercano que la contiene (Documentos\Facturas → Documentos).
        if (CurrentPlaceFor(all, path) is { } current)
            current.IsCurrent = true;
        // Un servidor queda marcado mientras se ve cualquier carpeta suya.
        var remote = RemoteFiles.Locate(path);
        foreach (var place in _servers)
            place.IsCurrent = remote is { } at && RemoteFiles.Locate(place.Path)?.Site.Id == at.Site.Id;
    }

    private void ApplyViewToggles()
    {
        var mode = Settings.Current.FilesViewEffective;
        var (_, text, icon, _) = FolderPane.ViewModes().First(v => v.Mode == mode);
        ViewIcon.Symbol = icon;
        ViewButton.ToolTip = Loc.F("Vista: {0}", text);
    }

    private PlacesData CurrentPlaces() => new(_home, _allFolders, _drives, _cloud, _network);

    // ── Carpetas del usuario en la barra lateral ────────────────────────────

    /// <summary>Es una de las carpetas del usuario (Escritorio, Descargas, Documentos…).</summary>
    internal static bool IsUserFolder(string? path) =>
        path is not null && Places.Folders().Any(f => FolderPane.SamePath(f.Path, path));

    internal static bool InSidebar(string path) =>
        !Settings.Current.FilesHiddenFolders.Any(p => FolderPane.SamePath(p, path));

    /// <summary>Muestra u oculta una carpeta del usuario en la barra lateral de todas las ventanas.</summary>
    internal static void SetInSidebar(string path, bool show)
    {
        Settings.Update(s => s.FilesHiddenFolders = show
            ? s.FilesHiddenFolders.Where(p => !FolderPane.SamePath(p, path)).ToList()
            : [.. s.FilesHiddenFolders.Where(p => !FolderPane.SamePath(p, path)), path]);
        foreach (var window in Application.Current.Windows.OfType<FilesWindow>())
            window.UpdateFolders();
    }

    private void UpdateFolders()
    {
        _folders = Expandable(_allFolders.Where(f => InSidebar(f.Path!)).ToList(), _folders);
        SideFolders.ItemsSource = new[] { _home }.Concat(_folders).ToList();
        UpdateCurrentPlace();
    }

    private void OnStorageChanged()
    {
        _ = LoadPlacesAsync();
        // Un panel que estaba en un celular que se desconectó vuelve a la portada.
        foreach (var pane in AllPanes.Where(p => PhoneFiles.IsPhone(p.CurrentPath)).ToList())
            _ = LeaveIfGoneAsync(pane);
    }

    private static async Task LeaveIfGoneAsync(FolderPane pane)
    {
        var phones = await PhoneFiles.DevicesAsync();
        string? path = pane.CurrentPath;
        if (path is not null && PhoneFiles.IsPhone(path)
            && !phones.Any(p => path.StartsWith(PhoneFiles.RootOf(p), StringComparison.OrdinalIgnoreCase)))
            pane.Navigate(null);
    }

    /// <summary>Unidades, nube y red (fuera de la interfaz) para la barra lateral y la portada de cada panel.</summary>
    private async Task LoadPlacesAsync()
    {
        _drivesRead = DateTime.UtcNow;
        var remembered = Settings.Current.FilesNetworkPlaces.ToList();
        StorageView storage;
        try
        {
            storage = await FileIcons.RunAsync(() => Places.Storage(remembered));
        }
        catch (Exception ex)
        {
            Log.Error("Archivos: no se pudieron leer las unidades", ex);
            return;
        }
        // Los celulares por USB (MTP) no tienen letra: van después de las unidades.
        var phones = await PhoneFiles.DevicesAsync();
        storage.Drives.AddRange(phones.Select(p => new Place(p.Name, PhoneFiles.RootOf(p), SymbolRegular.Phone24) { Detail = Loc.T("Celular") }));
        (_drives, _cloud, _network) = (Expandable(storage.Drives, _drives), Expandable(storage.Cloud, _cloud), Expandable(storage.Network, _network));
        SideDrives.ItemsSource = _drives;
        SideCloud.ItemsSource = _cloud;
        SideNetwork.ItemsSource = _network;
        RefreshServers();
        SideCloudTitle.Visibility = _cloud.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplySections();
        var places = CurrentPlaces();
        foreach (var pane in _tabs.SelectMany(t => t.Panes))
            pane.SetPlaces(places);
        UpdateCurrentPlace();
    }

    // ── Opciones de todas las ventanas ──────────────────────────────────────

    private static IEnumerable<FolderPane> AllPanes =>
        Application.Current.Windows.OfType<FilesWindow>().SelectMany(w => w._tabs).SelectMany(t => t.Panes);

    /// <summary>La vista (detalles, lista, mosaicos o íconos), para todas las ventanas y pestañas.</summary>
    internal static void SetView(FilesViewMode mode)
    {
        if (Settings.Current.FilesView != mode)
            Settings.Update(s => s.FilesView = mode);
        foreach (var window in Application.Current.Windows.OfType<FilesWindow>())
            window.ApplyViewToggles();
        foreach (var pane in AllPanes)
            pane.ViewChanged();
    }

    /// <summary>El orden (criterio y sentido), para todas las ventanas y pestañas; se conserva al cerrar.</summary>
    internal static void SetSort(FilesSortKey key, bool descending)
    {
        if (Settings.Current.FilesSort != key || Settings.Current.FilesSortDescending != descending)
            Settings.Update(s => (s.FilesSort, s.FilesSortDescending) = (key, descending));
        foreach (var pane in AllPanes)
            pane.SortChanged();
    }

    internal static void SetShowHidden(bool show)
    {
        Settings.Update(s => s.FilesShowHidden = show);
        foreach (var window in Application.Current.Windows.OfType<FilesWindow>())
        {
            window.HiddenToggle.IsChecked = show;
            _ = window.ReloadTreesAsync();
        }
        foreach (var pane in AllPanes)
            pane.Reload();
    }

    /// <summary>Muestra u oculta las extensiones en todas las ventanas abiertas de Archivos.</summary>
    internal static void SetShowExtensions(bool show)
    {
        FileEntry.ShowExtensions = show;
        Settings.Update(s => s.FilesShowExtensions = show);
        foreach (var window in Application.Current.Windows.OfType<FilesWindow>())
            window.ExtensionsToggle.IsChecked = show;
        foreach (var pane in AllPanes)
            pane.RefreshNames();
    }

    // ── Teclado ─────────────────────────────────────────────────────────────

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool handled = true;
        switch (key)
        {
            case Key.T when mods == ModifierKeys.Control:
                AddTab(Pane.CurrentPath);
                break;
            case Key.W when mods == ModifierKeys.Control:
                CloseTab(_tab!);
                break;
            case Key.Tab when mods == ModifierKeys.Control:
                CycleTab(1);
                break;
            case Key.Tab when mods == (ModifierKeys.Control | ModifierKeys.Shift):
                CycleTab(-1);
                break;
            case >= Key.D1 and <= Key.D9 when mods == ModifierKeys.Control:
                int index = key == Key.D9 ? _tabs.Count - 1 : key - Key.D1;
                if (index < _tabs.Count)
                    SelectTab(_tabs[index]);
                break;
            case Key.D when mods == (ModifierKeys.Control | ModifierKeys.Shift):
                SetSplit(_tab?.Right is null);
                break;
            case Key.P when mods == ModifierKeys.Alt:
                SetPreview(!Settings.Current.FilesPreviewPane);
                break;
            // Vistas con los números del Explorador (Ctrl+Shift+2, 3, 5, 6 y 7).
            case Key.D2 or Key.NumPad2 when mods == (ModifierKeys.Control | ModifierKeys.Shift):
                SetView(FilesViewMode.LargeIcons);
                break;
            case Key.D3 or Key.NumPad3 when mods == (ModifierKeys.Control | ModifierKeys.Shift):
                SetView(FilesViewMode.Icons);
                break;
            case Key.D5 or Key.NumPad5 when mods == (ModifierKeys.Control | ModifierKeys.Shift):
                SetView(FilesViewMode.List);
                break;
            case Key.D6 or Key.NumPad6 when mods == (ModifierKeys.Control | ModifierKeys.Shift):
                SetView(FilesViewMode.Details);
                break;
            case Key.D7 or Key.NumPad7 when mods == (ModifierKeys.Control | ModifierKeys.Shift):
                SetView(FilesViewMode.Tiles);
                break;
            default:
                handled = Pane.HandleKey(e);
                break;
        }
        if (handled)
            e.Handled = true;
    }

    // ── Controles ───────────────────────────────────────────────────────────

    private void NewTab_Click(object sender, RoutedEventArgs e) => AddTab(null);

    /// <summary>La tira de pestañas se ve con pestañas activadas o si la ventana todavía tiene varias.</summary>
    private void UpdateTabBar() =>
        TabBar.Visibility = Settings.Current.FilesTabs || _tabs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Todo lo que se ajusta de Archivos, en un menú.</summary>
    private void Options_Click(object sender, RoutedEventArgs e)
    {
        var s = Settings.Current;
        var menu = new ContextMenu { PlacementTarget = OptionsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Check(string text, bool value, Action<bool> set, bool enabled = true)
        {
            var item = new System.Windows.Controls.MenuItem { Header = text, IsCheckable = true, IsChecked = value, IsEnabled = enabled, StaysOpenOnClick = true };
            item.Checked += (_, _) => set(true);
            item.Unchecked += (_, _) => set(false);
            menu.Items.Add(item);
        }
        Check(Loc.T("Mostrar las extensiones de los archivos"), s.FilesShowExtensions, SetShowExtensions);
        Check(Loc.T("Mostrar archivos ocultos"), s.FilesShowHidden, SetShowHidden);
        Check(Loc.T("Vista previa (Alt+P)"), s.FilesPreviewPane, SetPreview);
        Check(Loc.T("Archivos recientes en Este equipo"), s.FilesShowRecent, show =>
        {
            Settings.Update(x => x.FilesShowRecent = show);
            foreach (var pane in AllPanes)
                pane.RefreshRecent();
        });
        Check(Loc.T("Usar pestañas"), s.FilesTabs, on =>
        {
            Settings.Update(x => x.FilesTabs = on);
            foreach (var window in Application.Current.Windows.OfType<FilesWindow>())
                window.UpdateTabBar();
        });
        menu.Items.Add(new Separator());
        menu.Items.Add(FolderPane.Item(Loc.T("Vista"), SymbolRegular.Grid24, () => FolderPane.ShowViewMenu(ViewButton)));
        menu.Items.Add(new Separator());
        Check(Loc.T("Usar Archivos de Strata UI como explorador"), s.FilesReplaceExplorer, on => Settings.Update(x => x.FilesReplaceExplorer = on));
        Check(Loc.T("Reemplazar el Explorador en todo Windows"), s.FilesTakeOverExplorer, on => Settings.Update(x => x.FilesTakeOverExplorer = on), s.FilesReplaceExplorer);
        Check(Loc.T("Cuadros Abrir y Guardar en Archivos"), s.FilesReplaceDialogs, on => Settings.Update(x => x.FilesReplaceDialogs = on), s.FilesReplaceExplorer);
        menu.IsOpen = true;
    }

    // ── Arrastrar pestañas: reordenarlas o sacarlas a su propia ventana ──────

    private FilesTab? _dragTab;
    private System.Windows.Point _dragStart;
    private bool _tabDragging;

    private void Tab_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not FilesTab tab)
            return;
        if (tab != _tab)
            SelectTab(tab);
        // La captura va en la tira (no en la pestaña): al reordenar, la pestaña se vuelve a crear.
        _dragTab = tab;
        _dragStart = e.GetPosition(TabStrip);
        _tabDragging = false;
        TabStrip.CaptureMouse();
        e.Handled = true;
    }

    private void TabStrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTab is not { } tab || !TabStrip.IsMouseCaptured)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            TabStrip.ReleaseMouseCapture();
            return;
        }
        var point = e.GetPosition(TabStrip);
        if (!_tabDragging && Math.Abs(point.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
                          && Math.Abs(point.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _tabDragging = true;
        // Lejos de la tira, hacia arriba o abajo: sale a su ventana (si es la única, se mueve la ventana).
        if (point.Y < -30 || point.Y > TabStrip.ActualHeight + 30)
        {
            TabStrip.ReleaseMouseCapture();
            TearOut(tab);
            return;
        }
        // Su lugar: después de las pestañas cuyo centro ya pasó el puntero.
        int from = _tabs.IndexOf(tab), to = 0;
        for (int i = 0; i < _tabs.Count; i++)
        {
            if (i == from || TabStrip.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement other)
                continue;
            double center = other.TranslatePoint(new System.Windows.Point(other.ActualWidth / 2, 0), TabStrip).X;
            if (point.X > center)
                to++;
        }
        if (to != from)
            _tabs.Move(from, to);
    }

    private void TabStrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (TabStrip.IsMouseCaptured)
            TabStrip.ReleaseMouseCapture();
    }

    private void TabStrip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragTab = null;
        _tabDragging = false;
    }

    /// <summary>
    /// Abre la pestaña en una ventana nueva bajo el puntero y la sigue moviendo mientras el botón
    /// siga apretado, como en un navegador.
    /// </summary>
    private void TearOut(FilesTab tab)
    {
        if (_tabs.Count == 1)
        {
            MoveWithMouse(this);
            return;
        }
        string? left = tab.Left.CurrentPath, right = tab.Right?.CurrentPath;
        bool split = tab.Right != null;
        var size = WindowState == WindowState.Normal ? new Size(ActualWidth, ActualHeight) : RestoreBounds.Size;
        CloseTab(tab);
        var cursor = PointToScreen(Mouse.GetPosition(this));
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            cursor = target.TransformFromDevice.Transform(cursor);
        var window = new FilesWindow(left)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Width = size.Width,
            Height = size.Height,
            Left = cursor.X - 140,
            Top = cursor.Y - 20,
        };
        if (split)
            window.OpenSplit(right);
        window.Show();
        window.Activate();
        MoveWithMouse(window);
    }

    private void OpenSplit(string? path)
    {
        SetSplit(true);
        _tab?.Right?.Navigate(path);
    }

    /// <summary>Arrastre de la ventana por su barra de título con el botón ya apretado.</summary>
    private static void MoveWithMouse(Window window)
    {
        if (Mouse.LeftButton != MouseButtonState.Pressed)
            return;
        var handle = new WindowInteropHelper(window).Handle;
        if (window.WindowState == WindowState.Maximized)
            return;
        ReleaseCapture();
        SendMessage(handle, WmNcLButtonDown, HtCaption, IntPtr.Zero);
    }

    private const int WmNcLButtonDown = 0xA1;
    private static readonly IntPtr HtCaption = new(2);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>Clic con la rueda en una pestaña: se cierra, como en un navegador.</summary>
    private void Tab_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && ((FrameworkElement)sender).DataContext is FilesTab tab)
        {
            CloseTab(tab);
            e.Handled = true;
        }
    }

    private void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is FilesTab tab)
            CloseTab(tab);
        e.Handled = true;
    }

    private void Split_Click(object sender, RoutedEventArgs e) => SetSplit(SplitToggle.IsChecked == true);
    private void Preview_Click(object sender, RoutedEventArgs e) => SetPreview(PreviewToggle.IsChecked == true);

    /// <summary>Muestra u oculta la vista previa en todas las carpetas abiertas (se recuerda).</summary>
    private void SetPreview(bool show)
    {
        PreviewToggle.IsChecked = show;
        Settings.Update(s => s.FilesPreviewPane = show);
        foreach (var pane in _tabs.SelectMany(t => t.Panes))
            pane.PreviewChanged();
    }
    private void NewFolder_Click(object sender, RoutedEventArgs e) => Pane.NewFolder();
    private void Cut_Click(object sender, RoutedEventArgs e) => Pane.CopySelection(cut: true);
    private void Copy_Click(object sender, RoutedEventArgs e) => Pane.CopySelection(cut: false);
    private void Paste_Click(object sender, RoutedEventArgs e) => _ = Pane.PasteAsync();
    private void Rename_Click(object sender, RoutedEventArgs e) => Pane.RenameSelected();
    private void Delete_Click(object sender, RoutedEventArgs e) => _ = Pane.RecycleSelectionAsync();
    private void ExtractAll_Click(object sender, RoutedEventArgs e) => Pane.ExtractAll();
    private void Sort_Click(object sender, RoutedEventArgs e) => Pane.ShowSortMenu(SortButton);
    private void View_Click(object sender, RoutedEventArgs e) => FolderPane.ShowViewMenu(ViewButton);
    private void Hidden_Click(object sender, RoutedEventArgs e) => SetShowHidden(HiddenToggle.IsChecked == true);
    private void Extensions_Click(object sender, RoutedEventArgs e) => SetShowExtensions(ExtensionsToggle.IsChecked == true);

    private void Place_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Place place)
            return;
        Pane.Navigate(place.Path);
    }

    /// <summary>Clic con la rueda en un lugar de la barra lateral: en una pestaña nueva.</summary>
    private void Place_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && ((FrameworkElement)sender).DataContext is Place place)
        {
            AddTab(place.Path);
            e.Handled = true;
        }
    }

    // ── Árbol, secciones y ancho de la barra lateral ────────────────────────

    /// <summary>Las carpetas que se pueden desplegar (no Este equipo, la Papelera ni los servidores).</summary>
    private static bool CanTree(string? path) =>
        path is not null && !path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
        && !Places.IsServer(path) && !RemoteFiles.IsRemote(path);

    /// <summary>Marca qué lugares se despliegan y conserva lo que ya estaba desplegado en <paramref name="old"/>.</summary>
    private static List<Place> Expandable(List<Place> places, List<Place> old)
    {
        foreach (var place in places)
        {
            if (!CanTree(place.Path))
                continue;
            place.CanExpand = true;
            if (old.FirstOrDefault(o => o.Path is not null && FolderPane.SamePath(o.Path, place.Path)) is { } before)
                place.KeepTreeOf(before);
        }
        return places;
    }

    /// <summary>El lugar más cercano que contiene <paramref name="path"/> (la misma carpeta, si está).</summary>
    private static Place? CurrentPlaceFor(IEnumerable<Place> places, string? path)
    {
        Place? best = null;
        int length = -1;
        foreach (var place in places)
        {
            if (FolderPane.SamePath(place.Path, path))
                return place;
            // Un celular queda marcado mientras se ve cualquier carpeta suya.
            if (path is not null && PhoneFiles.IsPhone(place.Path) && path.StartsWith(place.Path + "/", StringComparison.OrdinalIgnoreCase))
                return place;
            if (path is null || !CanTree(place.Path))
                continue;
            var root = place.Path!.TrimEnd('\\', '/');
            if (root.Length > length && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                (best, length) = (place, root.Length);
        }
        return best;
    }

    private async void PlaceExpand_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is not Place { Path: { } path } place)
            return;
        if (place.IsExpanded)
        {
            place.IsExpanded = false;
            UpdateCurrentPlace();
            return;
        }
        await LoadChildrenAsync(place, path);
        place.IsExpanded = place.CanExpand;
        UpdateCurrentPlace();
    }

    /// <summary>Lee las subcarpetas (fuera de la interfaz: una unidad de red puede tardar); sin ninguna, ya no se despliega.</summary>
    private static async Task LoadChildrenAsync(Place place, string path)
    {
        bool hidden = Settings.Current.FilesShowHidden;
        List<string> folders;
        try
        {
            folders = await Task.Run(() => Place.Subfolders(path, hidden));
        }
        catch (Exception ex)
        {
            Log.Info($"Archivos: no se pudieron leer las subcarpetas de {path}: {ex.Message}");
            folders = [];
        }
        var old = place.Children.ToList();
        place.Children.Clear();
        foreach (var folder in folders)
        {
            var child = new Place(System.IO.Path.GetFileName(folder), folder, SymbolRegular.Folder24) { CanExpand = true };
            if (old.FirstOrDefault(o => FolderPane.SamePath(o.Path, folder)) is { } before)
                child.KeepTreeOf(before);
            place.Children.Add(child);
        }
        place.CanExpand = folders.Count > 0;
    }

    /// <summary>Vuelve a leer lo desplegado (se mostraron u ocultaron los ocultos).</summary>
    private async Task ReloadTreesAsync()
    {
        var expanded = _folders.Concat(_pinned).Concat(_drives).Concat(_cloud).Concat(_network)
                               .SelectMany(p => p.Visible()).Where(p => p.IsExpanded && p.Path is not null).ToList();
        foreach (var place in expanded)
        {
            await LoadChildrenAsync(place, place.Path!);
            if (!place.CanExpand)
                place.IsExpanded = false;
        }
        UpdateCurrentPlace();
    }

    /// <summary>Cada sección plegable de la barra lateral: su título y lo que pliega.</summary>
    private IEnumerable<(System.Windows.Controls.Primitives.ToggleButton Title, FrameworkElement Body)> Sections() =>
    [
        (SidePinnedTitle, SidePinned),
        (SideCloudTitle, SideCloud),
        (SideDrivesTitle, SideDrives),
        (SideNetworkTitle, SideNetworkBody),
        (SideServersTitle, SideServersBody),
    ];

    private void ApplySections()
    {
        var collapsed = Settings.Current.FilesCollapsedSections;
        foreach (var (title, body) in Sections())
        {
            bool open = !collapsed.Contains((string)title.Tag);
            title.IsChecked = open;
            body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void SideSection_Click(object sender, RoutedEventArgs e)
    {
        var key = (string)((FrameworkElement)sender).Tag;
        Settings.Update(s => s.FilesCollapsedSections = s.FilesCollapsedSections.Contains(key)
            ? s.FilesCollapsedSections.Where(k => k != key).ToList()
            : [.. s.FilesCollapsedSections, key]);
        foreach (var window in Application.Current.Windows.OfType<FilesWindow>())
            window.ApplySections();
    }

    private void SideSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        double width = Math.Round(SideColumn.ActualWidth);
        Settings.Update(s => s.FilesSidebarWidth = width);
    }

    private void SideSplitter_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        SideColumn.Width = new GridLength(236);
        Settings.Update(s => s.FilesSidebarWidth = 236);
        e.Handled = true;
    }

    /// <summary>Los sitios FTP del administrador de sitios, en la barra lateral.</summary>
    private void RefreshServers()
    {
        _servers = RemoteFiles.Sites
            .Select(site => new Place(site.Name, RemoteFiles.StartOf(site), SymbolRegular.Server24) { Detail = site.Host })
            .ToList();
        SideServers.ItemsSource = _servers;
        UpdateCurrentPlace();
    }

    /// <summary>Después de agregar, editar o quitar un sitio: todas las ventanas de Archivos.</summary>
    private static void RefreshAllServers()
    {
        foreach (var window in Application.Current.Windows.OfType<FilesWindow>())
            window.RefreshServers();
    }

    private async void AddServer_Click(object sender, RoutedEventArgs e)
    {
        if (await RemoteSiteDialog.EditAsync(this, null) is not { } site)
            return;
        RefreshAllServers();
        Pane.Navigate(RemoteFiles.StartOf(site));
    }

    /// <summary>Clic derecho en un lugar: abrirlo en una pestaña nueva o, si es una carpeta de red recordada, quitarla.</summary>
    private void Place_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var button = (FrameworkElement)sender;
        if (button.DataContext is not Place place)
        {
            e.Handled = true;
            return;
        }
        var menu = button.ContextMenu!;
        menu.Items.Clear();
        if (place.Path == Places.RecycleBin)
        {
            menu.Items.Add(FolderPane.Item(Loc.T("Vaciar la Papelera"), SymbolRegular.DeleteDismiss24, async () =>
            {
                if (!await FileOperations.EmptyRecycleBinAsync(new WindowInteropHelper(this).Handle))
                    return;
                foreach (var pane in _tabs.SelectMany(t => t.Panes).Where(p => p.InRecycleBin))
                    pane.Reload();
            }));
            return;
        }
        menu.Items.Add(FolderPane.Item(FolderPane.NewTabText, SymbolRegular.TabAdd24, () => AddTab(place.Path)));
        if (place == _home)
        {
            // Las carpetas del usuario que se quitaron de la barra lateral vuelven desde aquí (o desde Este equipo).
            foreach (var hidden in _allFolders.Where(f => !InSidebar(f.Path!)))
                menu.Items.Add(FolderPane.Item(Loc.F("Mostrar {0} en la barra lateral", hidden.Name), SymbolRegular.Eye24,
                    () => SetInSidebar(hidden.Path!, true)));
            return;
        }
        if (_allFolders.Contains(place))
            menu.Items.Add(FolderPane.Item(Loc.T("Quitar de la barra lateral"), SymbolRegular.EyeOff24, () => SetInSidebar(place.Path!, false)));
        if (RemoteFiles.Locate(place.Path) is { } remote)
        {
            var site = remote.Site;
            menu.Items.Add(FolderPane.Item(Loc.T("Editar sitio…"), SymbolRegular.Settings24, async () =>
            {
                if (await RemoteSiteDialog.EditAsync(this, site) is not { } saved)
                    return;
                RefreshAllServers();
                // Las pestañas que estaban en ese servidor pasan a la carpeta inicial (pudo cambiar el nombre).
                foreach (var pane in AllPanes.Where(p => RemoteFiles.Locate(p.CurrentPath) is null && RemoteFiles.IsFtp(p.CurrentPath)))
                    pane.Navigate(RemoteFiles.StartOf(saved));
            }));
            menu.Items.Add(FolderPane.Item(Loc.T("Ir a la raíz del servidor"), SymbolRegular.ArrowUp24, () => Pane.Navigate(RemoteFiles.RootOf(site))));
            menu.Items.Add(FolderPane.Item(Loc.T("Quitar servidor"), SymbolRegular.Dismiss24, async () =>
            {
                if (await RemoteSiteDialog.RemoveAsync(this, site))
                    RefreshAllServers();
            }));
            return;
        }
        // Formatear: nunca la unidad de Windows (ni la de Strata UI o la de los datos del usuario).
        if (place.IsDrive && place.Path is { } drive && DriveFormat.CanFormat(drive))
            menu.Items.Add(FolderPane.Item(Loc.T("Formatear…"), SymbolRegular.HardDrive20, () => _ = FormatAsync(drive)));
        if (place.CanUnpin)
        {
            // Solo el nombre que se ve aquí (por ejemplo, dos carpetas que se llaman igual): la carpeta no cambia.
            menu.Items.Add(FolderPane.Item(Loc.T("Cambiar el nombre en la barra lateral"), SymbolRegular.Rename24, () => place.IsRenaming = true));
            if (place.HasCustomName)
                menu.Items.Add(FolderPane.Item(Loc.T("Volver al nombre de la carpeta"), SymbolRegular.ArrowUndo24, () =>
                {
                    Places.SetPinnedName(place.Path!, null);
                    RefreshPinned();
                }));
            menu.Items.Add(FolderPane.Item(Loc.T("Desanclar de la barra lateral"), SymbolRegular.PinOff24, () =>
            {
                Places.SetPinned(place.Path!, false);
                RefreshPinned();
            }));
        }
        if (place.CanForget)
        {
            menu.Items.Add(FolderPane.Item(Loc.T("Quitar de la lista"), SymbolRegular.Dismiss24, () =>
            {
                Settings.Update(s => s.FilesNetworkPlaces = s.FilesNetworkPlaces.Where(p => !FolderPane.SamePath(p, place.Path)).ToList());
                _ = LoadPlacesAsync();
            }));
        }
    }

    /// <summary>Formatea una unidad (pregunta antes) y al terminar vuelve a leer las unidades.</summary>
    internal async Task FormatAsync(string drive)
    {
        if (await DriveFormat.AskAndFormatAsync(drive, new WindowInteropHelper(this).Handle) is not { } transfer)
            return;
        await transfer.Finished.Task;
        _ = LoadPlacesAsync();
        foreach (var pane in _tabs.SelectMany(t => t.Panes).Where(p => FolderPane.SamePath(System.IO.Path.GetPathRoot(p.CurrentPath ?? ""), drive)))
            pane.Reload();
    }

    // ── Nombre propio de una carpeta anclada ────────────────────────────────

    private void PlaceName_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not System.Windows.Controls.TextBox { DataContext: Place place } box)
            return;
        box.Text = place.Name;
        box.Dispatcher.BeginInvoke(() =>
        {
            box.Focus();
            box.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void PlaceName_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox { DataContext: Place place } box)
            return;
        if (e.Key == Key.Enter)
        {
            CommitPlaceName(place, box.Text);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            place.IsRenaming = false;
            e.Handled = true;
        }
    }

    private void PlaceName_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox { DataContext: Place { IsRenaming: true } place } box)
            CommitPlaceName(place, box.Text);
    }

    private static void CommitPlaceName(Place place, string text)
    {
        if (!place.IsRenaming)
            return;
        place.IsRenaming = false;
        if (place.Path is null || text.Trim() == place.Name)
            return;
        Places.SetPinnedName(place.Path, text);
        RefreshPinned();
    }

    // ── Arrastrar y soltar en la barra lateral ──────────────────────────────

    /// <summary>Formato de una carpeta anclada que se arrastra para cambiarla de lugar.</summary>
    private const string PinnedFormat = "StrataUI.PinnedPlace";

    private Point? _placeDragStart;

    private void Place_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _placeDragStart = ((FrameworkElement)sender).DataContext is Place { CanUnpin: true, IsRenaming: false } ? e.GetPosition(this) : null;

    /// <summary>Una carpeta anclada se arrastra para ordenarla entre las demás.</summary>
    private void Place_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_placeDragStart is not { } start || e.LeftButton != MouseButtonState.Pressed
            || ((FrameworkElement)sender).DataContext is not Place { CanUnpin: true, Path: { } path })
            return;
        var delta = e.GetPosition(this) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _placeDragStart = null;
        ((UIElement)sender).ReleaseMouseCapture(); // si no, el botón queda presionado
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(PinnedFormat, path), DragDropEffects.Move);
    }

    /// <summary>Qué pasa al soltar sobre un lugar: ordenar las ancladas, mandar a la Papelera, o mover/copiar dentro.</summary>
    private static DragDropEffects PlaceDropEffect(DragEventArgs e, Place place)
    {
        if (e.Data.GetData(PinnedFormat) is string pinned)
            return place.CanUnpin && !FolderPane.SamePath(pinned, place.Path) ? DragDropEffects.Move : DragDropEffects.None;
        if (place.Path is not { } target || Places.IsServer(target) || e.Data.GetData(DataFormats.FileDrop) is not string[] files)
            return DragDropEffects.None;
        if (target == Places.RecycleBin)
            return DragDropEffects.Move;
        return FolderPane.DropEffect(e, target, files);
    }

    private void Place_DragOver(object sender, DragEventArgs e)
    {
        var button = (FrameworkElement)sender;
        try
        {
            e.Effects = button.DataContext is Place place ? PlaceDropEffect(e, place) & e.AllowedEffects : DragDropEffects.None;
        }
        catch (Exception ex)
        {
            Log.Error("Archivos: falló el arrastre", ex);
            e.Effects = DragDropEffects.None;
        }
        button.Tag = e.Effects != DragDropEffects.None ? "drop" : null;
        DragGhost.Caption(e.Effects, (button.DataContext as Place)?.Name);
        e.Handled = true;
    }

    private void Place_DragLeave(object sender, DragEventArgs e)
    {
        ((FrameworkElement)sender).Tag = null;
        DragGhost.Caption(DragDropEffects.None, null);
    }

    private async void Place_Drop(object sender, DragEventArgs e)
    {
        var button = (FrameworkElement)sender;
        button.Tag = null;
        if (button.DataContext is not Place { Path: { } target } place)
            return;
        e.Handled = true;
        try
        {
            var effect = PlaceDropEffect(e, place) & e.AllowedEffects;
            if (effect == DragDropEffects.None)
                return;
            if (e.Data.GetData(PinnedFormat) is string pinned)
            {
                Places.MovePinned(pinned, target);
                RefreshPinned();
                return;
            }
            var files = (string[])e.Data.GetData(DataFormats.FileDrop)!;
            var handle = new WindowInteropHelper(this).Handle;
            var placed = new List<(string From, string To)>();
            if (target == Places.RecycleBin)
            {
                var since = DateTime.Now;
                if (await FileOperations.RecycleAsync(files, handle))
                    FileUndo.Recycled(files, since);
            }
            else if (effect == DragDropEffects.Move)
            {
                await FileOperations.MoveAsync(files, target, handle, placed);
                FileUndo.Moved(placed);
            }
            else if (effect == DragDropEffects.Copy)
            {
                await FileOperations.CopyAsync(files, target, handle, placed);
                FileUndo.Copied(placed);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Archivos: falló al soltar en la barra lateral", ex);
        }
    }

    /// <summary>Carpetas soltadas en la barra lateral (fuera de un lugar): se anclan.</summary>
    private static string[] FoldersToPin(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] files
            ? files.Where(f => System.IO.Directory.Exists(f) && !Places.IsPinned(f)).ToArray()
            : [];

    private void Sidebar_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = FoldersToPin(e).Length > 0 ? DragDropEffects.Link & e.AllowedEffects : DragDropEffects.None;
        e.Handled = true;
    }

    private void Sidebar_Drop(object sender, DragEventArgs e)
    {
        var folders = FoldersToPin(e);
        if (folders.Length == 0)
            return;
        e.Handled = true;
        foreach (var folder in folders)
            Places.SetPinned(folder, true);
        RefreshPinned();
    }

    private static void RefreshPinned()
    {
        foreach (var window in Application.Current.Windows.OfType<FilesWindow>())
            window.UpdatePinned();
    }

    /// <summary>"Conectar unidad de red" de Windows, en su propio proceso.</summary>
    private void ConnectDrive_Click(object sender, RoutedEventArgs e) =>
        FileOperations.ConnectNetworkDrive();

    /// <summary>"Uso compartido avanzado" de Windows: ahí está también el interruptor de la contraseña.</summary>
    private void SharingSettings_Click(object sender, RoutedEventArgs e) =>
        FileOperations.Open("ms-settings:network-advancedsharing");

    private const int WmClipboardUpdate = 0x031D;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    // ── Copias y traslados ──────────────────────────────────────────────────

    /// <summary>La X: cancela la que está en curso o quita de la lista la que terminó.</summary>
    private void TransferClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FileTransfer transfer })
            return;
        if (transfer.IsActive)
            transfer.Cancel();
        else
            FileTransfers.Dismiss(transfer);
    }

    private async void TransferRetry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FileTransfer transfer })
            await FileTransfers.RetryAsAdminAsync(transfer, new WindowInteropHelper(this).Handle);
    }
}
