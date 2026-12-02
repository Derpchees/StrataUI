using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Linq;
using Microsoft.Win32;

namespace Strata.Setup;

public partial class MainWindow : Window
{
    public event Action<int> Finished;

    private bool _uninstall = Program.Has("--uninstall");
    private readonly bool _silent = Program.Has("/SILENT", "--update");
    private readonly Payload _payload;
    private readonly Installation _existing;
    private readonly Plan _plan = new();
    private readonly string _blocked;
    private bool _busy, _done, _customDir;

    public MainWindow()
    {
        InitializeComponent();
        ApplyTheme();
        Logo.Source = IconFrame(56);
        SmallLogo.Source = IconFrame(16);
        SourceInitialized += (_, _) => ApplyBackdrop();

        _existing = Installation.Find();
        if (!_uninstall)
        {
            _payload = Payload.TryOpen(Program.Self);
            // El desinstalador (sin la app pegada) abierto a mano desde la carpeta de la app.
            if (_payload == null && _existing != null) _uninstall = true;
        }

        if (Environment.OSVersion.Version.Build < 22000 || !Environment.Is64BitOperatingSystem)
            _blocked = Strings.T("NeedsWindows11");
        else if (_uninstall && _existing == null)
            _blocked = Strings.T("NotInstalled");
        else if (!_uninstall && _payload == null)
            _blocked = Strings.T("NoPayload");

        PreparePlan();
        Loaded += OnLoaded;
    }

    // ───────────────────────────── Preparación ─────────────────────────────

    private void PreparePlan()
    {
        if (_existing != null)
        {
            _plan.Dir = _existing.Dir;
            _plan.PerMachine = _existing.PerMachine;
            if (_existing.Tasks.Length > 0) _plan.SetTasks(_existing.Tasks);
            // Cuando se llamaba WINX: la app pasa a la carpeta hermana ...\StrataUI.
            if (Path.GetFileName(_existing.Dir).Equals("WINX", StringComparison.OrdinalIgnoreCase))
            {
                _plan.LegacyDir = _existing.Dir;
                _plan.Dir = Path.Combine(Path.GetDirectoryName(_existing.Dir), "StrataUI");
            }
        }
        else
        {
            _plan.PerMachine = Program.Has("/ALLUSERS");
            _plan.Dir = Installation.DefaultDir(_plan.PerMachine);
        }
        if (Program.Value("/DIR") is { Length: > 0 } dir) { _plan.Dir = dir.TrimEnd('\\'); _customDir = true; }
        if (Program.Value("/TASKS") is { } tasks) _plan.SetTasks(tasks);
        _plan.DeleteData = false;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MinButton.Visibility = Visibility.Visible;
        if (_blocked != null)
        {
            ShowResult(Strings.T("Failed"), _blocked, showLog: false);
            return;
        }

        if (_uninstall)
        {
            TitleText.Text = Strings.T("TitleUninstall");
            SubtitleText.Text = Strings.T("UninstallText");
            ScopePanel.Visibility = Visibility.Collapsed;
            ChangeButton.Visibility = Visibility.Collapsed;
            AutoStartBox.Visibility = ContextMenuBox.Visibility = DesktopBox.Visibility = Visibility.Collapsed;
            DeleteDataBox.Visibility = Visibility.Visible;
            DeleteDataBox.Content = Strings.T("DeleteData");
            PrimaryButton.Content = Strings.T("Uninstall");
        }
        else
        {
            var version = _payload.Version;
            TitleText.Text = _existing == null ? Strings.F("TitleInstall", version)
                : _existing.Version == version ? Strings.F("TitleReinstall", version)
                : Strings.F("TitleUpdate", version);
            SubtitleText.Text = _existing == null ? Strings.T("Subtitle")
                : IsNewer(_existing.Version, version) ? Strings.F("Newer", _existing.Version)
                : Strings.F("Installed", _existing.Version);
            ForMe.Content = Strings.T("ForMe");
            ForAll.Content = Strings.T("ForAll");
            (_plan.PerMachine ? ForAll : ForMe).IsChecked = true;
            // Al actualizar se usa la misma carpeta y modalidad.
            if (_existing != null)
            {
                ScopePanel.Visibility = Visibility.Collapsed;
                ChangeButton.Visibility = Visibility.Collapsed;
            }
            ChangeButton.Content = Strings.T("Change");
            AutoStartBox.Content = Strings.T("AutoStart");
            ContextMenuBox.Content = Strings.T("ContextMenu");
            DesktopBox.Content = Strings.T("DesktopIcon");
            AutoStartBox.IsChecked = _plan.AutoStart;
            ContextMenuBox.IsChecked = _plan.ContextMenu;
            DesktopBox.IsChecked = _plan.DesktopIcon;
            PrimaryButton.Content = Strings.T(_existing == null ? "Install" : "Update");
        }
        SecondaryButton.Content = Strings.T("Cancel");
        UpdateFolder();
        Intro();

        if (_silent) _ = RunAsync();
    }

    private static bool IsNewer(string installed, string offered) =>
        Version.TryParse(installed, out var a) && Version.TryParse(offered, out var b) && a > b;

    private void UpdateFolder()
    {
        FolderText.Text = _plan.Dir;
        var size = _payload != null ? Strings.F("Space", FormatSize(_payload.TotalLength)) : "";
        FooterText.Text = NeedsElevation() ? (size.Length > 0 ? size + " · " : "") + Strings.T("NeedsAdmin") : size;
    }

    private static string FormatSize(long bytes) => bytes >= 1 << 30
        ? $"{bytes / (double)(1 << 30):0.0} GB"
        : $"{bytes / (double)(1 << 20):0} MB";

    private bool NeedsElevation() =>
        !Installation.IsAdmin && (_plan.PerMachine || !Installation.CanWrite(_plan.Dir));

    private void OnScopeChanged(object sender, RoutedEventArgs e)
    {
        if (_existing != null || !IsLoaded && sender == null) return;
        _plan.PerMachine = ForAll.IsChecked == true;
        if (!_customDir) _plan.Dir = Installation.DefaultDir(_plan.PerMachine);
        if (FolderText != null) UpdateFolder();
    }

    private void OnChangeFolder(object sender, RoutedEventArgs e)
    {
        var picked = FolderPicker.Pick(new WindowInteropHelper(this).Handle, Path.GetDirectoryName(_plan.Dir));
        if (picked == null) return;
        // Siempre en su propia carpeta: al desinstalar se borra entera.
        _plan.Dir = Path.GetFileName(picked).Equals("StrataUI", StringComparison.OrdinalIgnoreCase) ? picked : Path.Combine(picked, "StrataUI");
        _customDir = true;
        UpdateFolder();
    }

    // ───────────────────────────── Trabajo ─────────────────────────────

    private void OnPrimary(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_done)
        {
            if (!_uninstall && _blocked == null && PrimaryButton.Tag as string == "open") LaunchStrata();
            Close();
            return;
        }
        _ = RunAsync();
    }

    private void OnSecondary(object sender, RoutedEventArgs e)
    {
        if (!_busy) Close();
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (!_busy) Close();
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    /// <summary>/VERYSILENT: el mismo trabajo sin mostrar la ventana.</summary>
    public async Task<int> RunHeadlessAsync()
    {
        if (_blocked != null)
        {
            Log.Write(_blocked);
            return 1;
        }
        return await RunAsync(headless: true);
    }

    private async Task<int> RunAsync(bool headless = false)
    {
        _busy = true;
        // Sin ventana (/VERYSILENT) las casillas no se llenaron: valen las opciones del plan.
        if (!headless)
        {
            _plan.AutoStart = AutoStartBox.IsChecked == true;
            _plan.ContextMenu = ContextMenuBox.IsChecked == true;
            _plan.DesktopIcon = DesktopBox.IsChecked == true;
            _plan.DeleteData = DeleteDataBox.IsChecked == true;
        }
        if (!headless) ShowProgress();

        int code;
        try
        {
            bool elevate = NeedsElevation();
            Log.Write($"Strata UI Setup {(_uninstall ? "desinstalar" : "instalar " + _payload.Version)} · {Program.Self} · elevar: {elevate}");
            if (_uninstall)
            {
                Report(0.05, "Closing");
                await Task.Run(() => Engine.UninstallUser(_plan));
                if (elevate)
                {
                    Report(0.1, "Waiting");
                    await Elevated.Run("uninstall", _plan, Report);
                }
                else await Task.Run(() => Engine.UninstallMachine(_plan, Report));
                if (_plan.DeleteData) await Task.Run(Engine.DeleteData);
            }
            else
            {
                Report(0.01, "Closing");
                await Task.Run(() => Engine.CloseStrata(_plan));
                if (elevate)
                {
                    Report(0.02, "Waiting");
                    await Elevated.Run("install", _plan, Report);
                }
                else await Task.Run(() => Engine.InstallMachine(_plan, _payload, Report, CancellationToken.None));
                Report(0.96, "Registering");
                await Task.Run(() => Engine.InstallUser(_plan));
            }
            Report(1, _uninstall ? "Removing" : "Registering");
            Log.Write("Listo");
            code = 0;

            if (_uninstall)
                ShowResult(Strings.T("DoneUninstall"), Strings.T("DoneUninstallText"), showLog: false);
            else if (_silent || headless)
            {
                // Actualización desde el Hub: Strata UI se vuelve a abrir solo.
                LaunchStrata();
                if (!headless) await CloseSoon();
            }
            else
            {
                ShowResult(Strings.T("DoneInstall"), Strings.F("DoneInstallText", _payload.Version), showLog: false);
                PrimaryButton.Content = Strings.T("Open");
                PrimaryButton.Tag = "open";
                SecondaryButton.Visibility = Visibility.Visible;
                SecondaryButton.Content = Strings.T("Close");
            }
        }
        catch (OperationCanceledException)
        {
            Log.Write("Se canceló el permiso de administrador");
            code = 1223;
            ShowResult(Strings.T("Canceled"), Strings.T("CanceledText"), showLog: false);
            if (_existing != null && !_uninstall) LaunchStrata();
        }
        catch (Exception ex)
        {
            Log.Write("Error: " + ex);
            code = 1;
            ShowResult(Strings.T("Failed"), _uninstall ? ex.Message : Strings.T("FailedText"), showLog: true);
            // Si era una actualización, la versión anterior sigue ahí: se vuelve a abrir.
            if (_existing != null && !_uninstall) LaunchStrata();
        }
        _busy = false;
        Finished?.Invoke(code);
        return code;
    }

    private async Task CloseSoon()
    {
        await Task.Delay(600);
        Close();
    }

    private void LaunchStrata()
    {
        var exe = Path.Combine(_plan.Dir, "StrataUI.exe");
        if (!File.Exists(exe)) return;
        try
        {
            // Elevado, se abre a través del Explorador para que Strata UI no herede el permiso de administrador.
            if (Installation.IsAdmin) Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{exe}\"");
            else Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = _plan.Dir });
        }
        catch (Exception ex) { Log.Write("No se pudo abrir Strata UI: " + ex.Message); }
    }

    // ───────────────────────────── Vistas ─────────────────────────────

    private double _shown;

    private void Report(double fraction, string status)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (fraction < _shown) return;
            _shown = fraction;
            StatusText.Text = Strings.T(status);
            PercentText.Text = $"{fraction * 100:0} %";
            var width = ((FrameworkElement)Bar.Parent).ActualWidth * fraction;
            Bar.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(180)));
        }));
    }

    private void ShowProgress()
    {
        OptionsPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        Footer.Visibility = Visibility.Collapsed;
        CloseButton.IsEnabled = false;
        if (!_uninstall && _silent) SubtitleText.Text = Strings.T("Subtitle");
        Fade(ProgressPanel);
    }

    private void ShowResult(string title, string text, bool showLog)
    {
        _done = true;
        TitleText.Text = title;
        SubtitleText.Text = "";
        SubtitleText.Visibility = Visibility.Collapsed;
        OptionsPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Visible;
        ResultText.Text = text;
        LogLink.Visibility = showLog ? Visibility.Visible : Visibility.Collapsed;
        LogLink.Text = Log.File;
        Footer.Visibility = Visibility.Visible;
        FooterText.Text = "";
        SecondaryButton.Visibility = Visibility.Collapsed;
        PrimaryButton.Content = Strings.T("Close");
        PrimaryButton.Tag = null;
        CloseButton.IsEnabled = true;
        Fade(ResultPanel);
    }

    private void OnOpenLog(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(Log.File) { UseShellExecute = true }); } catch { }
    }

    private void Intro()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        LogoScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.7, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = ease });
        LogoScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.7, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = ease });
        Fade(Header);
        Fade(OptionsPanel);
    }

    private static void Fade(UIElement element)
    {
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
    }

    // ───────────────────────────── Tema ─────────────────────────────

    private bool _dark = true;

    /// <summary>Claro u oscuro y el color de énfasis, como los tenga Windows.</summary>
    private void ApplyTheme()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            _dark = key?.GetValue("AppsUseLightTheme") is int light ? light == 0 : true;

        void Set(string key, uint argb) => Resources[key] = Brush(argb);
        if (_dark)
        {
            Set("WindowBg", 0xFF202020); Set("Text", 0xFFFFFFFF); Set("SubText", 0xC8FFFFFF);
            Set("Card", 0x08FFFFFF); Set("CardStroke", 0x33000000); Set("Control", 0x0FFFFFFF);
            Set("ControlHover", 0x18FFFFFF); Set("ControlStroke", 0x14FFFFFF); Set("Track", 0x33FFFFFF);
            Set("OnAccent", 0xFF000000);
        }
        else
        {
            Set("WindowBg", 0xFFF3F3F3); Set("Text", 0xE4000000); Set("SubText", 0x9E000000);
            Set("Card", 0x80FFFFFF); Set("CardStroke", 0x0F000000); Set("Control", 0xB3FFFFFF);
            Set("ControlHover", 0xFFF6F6F6); Set("ControlStroke", 0x1F000000); Set("Track", 0x33000000);
            Set("OnAccent", 0xFFFFFFFF);
        }

        // AccentPalette: 8 colores RGBA de claro a oscuro; Windows 11 usa el 2.º claro en oscuro y el 1.º oscuro en claro.
        Color accent = _dark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8);
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentPalette") is byte[] p && p.Length >= 32)
            {
                int i = (_dark ? 1 : 4) * 4;
                accent = Color.FromRgb(p[i], p[i + 1], p[i + 2]);
            }
        }
        catch { }
        Resources["Accent"] = new SolidColorBrush(accent);
        var hover = Color.FromArgb(0xE6, accent.R, accent.G, accent.B);
        Resources["AccentHover"] = new SolidColorBrush(hover);
    }

    /// <summary>
    /// El cuadro del .ico justo para el tamaño en pantalla (con el escalado de Windows): WPF por su
    /// cuenta toma el primero (16 px) y lo agranda, y se ve pixelado.
    /// </summary>
    private BitmapSource IconFrame(double size)
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var frames = BitmapDecoder.Create(new Uri("pack://application:,,,/strataui.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
        int wanted = (int)Math.Ceiling(size * scale);
        return frames.Where(f => f.PixelWidth >= wanted).OrderBy(f => f.PixelWidth).FirstOrDefault()
            ?? frames.OrderBy(f => f.PixelWidth).Last();
    }

    private static SolidColorBrush Brush(uint argb) =>
        new(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));

    /// <summary>Mica de Windows 11 detrás de la ventana, esquinas redondeadas y barra de título del tema.</summary>
    private void ApplyBackdrop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = _dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
        int round = 2;
        DwmSetWindowAttribute(hwnd, 33, ref round, 4);
        int mica = 2;
        if (DwmSetWindowAttribute(hwnd, 38, ref mica, 4) == 0)
        {
            Background = Brushes.Transparent;
            HwndSource.FromHwnd(hwnd).CompositionTarget.BackgroundColor = Colors.Transparent;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
