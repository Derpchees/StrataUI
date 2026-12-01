using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using Strata.Shell.Services;

namespace Strata.Shell.Files;

/// <summary>
/// Anota una ventana de Archivos en la lista de ventanas del shell (IShellWindows), como si fuera una del
/// Explorador. Así "Mostrar en la carpeta" del navegador y de otras apps (SHOpenFolderAndSelectItems)
/// encuentra la ventana al momento y le pide marcar el archivo; sin esto, Windows abría la carpeta sin
/// marcar nada y se quedaba 20 s esperando una ventana del Explorador.
/// </summary>
// Pública (y sus clases anidadas): COM solo expone por IDispatch los tipos visibles fuera del ensamblado;
// dentro de una clase internal, Register fallaba con «Specified cast is not valid».
public sealed class ShellWindowRegistration : IDisposable
{
    private const int SwcBrowser = 1;
    private const string ComputerFolder = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

    private readonly IShellWindows? _windows;
    private int _cookie;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _reveal;
    private string? _folder;
    private readonly object _gate = new();
    private IntPtr _pidl;
    private bool _disposed;

    private ShellWindowRegistration(IShellWindows windows, int cookie, Dispatcher dispatcher, Action<string> reveal)
    {
        _windows = windows;
        _cookie = cookie;
        _dispatcher = dispatcher;
        _reveal = reveal;
    }

    /// <summary>
    /// Anota la ventana, que ya muestra <paramref name="folder"/>; null si Windows no lo permite (la
    /// ventana sigue funcionando igual). Primero se anota como pendiente con su carpeta, como el
    /// Explorador: "Mostrar en la carpeta" sin ventanas abiertas abre una y busca la de esa carpeta en
    /// cuanto aparece; anotada sin carpeta, no la reconocía y esperaba 20 s.
    /// </summary>
    public static ShellWindowRegistration? Register(IntPtr hwnd, string? folder, Dispatcher dispatcher, Action<string> reveal)
    {
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"));
            if (type is null || Activator.CreateInstance(type) is not IShellWindows windows)
                return null;
            var registration = new ShellWindowRegistration(windows, 0, dispatcher, reveal);
            string target = Target(folder);
            IntPtr pidl = Pidl(target);
            object location = pidl != IntPtr.Zero ? Bytes(pidl) : null!, root = null!;
            windows.RegisterPending((int)GetCurrentThreadId(), ref location, ref root, SwcBrowser, out int pending);
            var browser = new ShellBrowser(hwnd) { Owner = registration };
            browser.View.Owner = registration;
            if (windows.Register(browser, (int)hwnd, SwcBrowser, out int cookie) != 0)
            {
                windows.Revoke(pending);
                if (pidl != IntPtr.Zero)
                    ILFree(pidl);
                return null;
            }
            if (pending != cookie)
                windows.Revoke(pending);
            registration._cookie = cookie;
            registration._pidl = pidl;
            registration._folder = target;
            if (pidl != IntPtr.Zero)
            {
                location = Bytes(pidl);
                windows.OnNavigate(cookie, ref location);
            }
            return registration;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
        {
            Log.Info($"No se pudo anotar la ventana de Archivos en el shell: {ex.Message}");
            return null;
        }
    }

    /// <summary>Avisa la carpeta que muestra la ventana (null o una que no es del disco: Este equipo).</summary>
    public void Navigated(string? folder)
    {
        if (_disposed || _windows is null)
            return;
        string target = Target(folder);
        if (string.Equals(target, _folder, StringComparison.OrdinalIgnoreCase))
            return;
        IntPtr pidl = Pidl(target);
        if (pidl == IntPtr.Zero)
            return;
        try
        {
            object location = Bytes(pidl);
            _windows.OnNavigate(_cookie, ref location);
        }
        catch (COMException)
        {
        }
        lock (_gate)
        {
            if (_pidl != IntPtr.Zero)
                ILFree(_pidl);
            _pidl = pidl;
            _folder = target;
        }
    }

    public void Activated(bool active)
    {
        if (_disposed || _windows is null)
            return;
        try
        {
            _windows.OnActivated(_cookie, active);
        }
        catch (COMException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _windows?.Revoke(_cookie);
        }
        catch (COMException)
        {
        }
        lock (_gate)
        {
            if (_pidl != IntPtr.Zero)
                ILFree(_pidl);
            _pidl = IntPtr.Zero;
        }
    }

    /// <summary>Windows pide marcar un elemento de la carpeta actual (llega en un hilo de COM).</summary>
    private void Select(IntPtr child)
    {
        if (child == IntPtr.Zero)
            return;
        IntPtr full;
        lock (_gate)
        {
            if (_disposed || _pidl == IntPtr.Zero)
                return;
            full = ILCombine(_pidl, child);
        }
        if (full == IntPtr.Zero)
            return;
        try
        {
            var path = new StringBuilder(260);
            if (!SHGetPathFromIDListW(full, path) || path.Length == 0)
                return;
            string target = path.ToString();
            Log.Info($"Mostrar en la carpeta: {target}");
            _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                    _reveal(target);
            });
        }
        finally
        {
            ILFree(full);
        }
    }

    private static string Target(string? folder) => folder != null && Directory.Exists(folder) ? folder : ComputerFolder;

    private static byte[] Bytes(IntPtr pidl)
    {
        byte[] bytes = new byte[(int)ILGetSize(pidl)];
        Marshal.Copy(pidl, bytes, 0, bytes.Length);
        return bytes;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static IntPtr Pidl(string path)
    {
        if (path.StartsWith("::", StringComparison.Ordinal))
            return SHParseDisplayName(path, IntPtr.Zero, out IntPtr parsed, 0, out _) == 0 ? parsed : IntPtr.Zero;
        return ILCreateFromPathW(path);
    }

    // ── Lo que ve Windows ───────────────────────────────────────────────────
    // Lo mínimo que usa SHOpenFolderAndSelectItems: IWebBrowserApp (HWND y Document), el documento como
    // IServiceProvider y la vista (IShellView.SelectItem). Las propiedades públicas son las que leen por
    // automatización las apps que recorren Shell.Application.Windows().

    [ComVisible(true), ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class ShellBrowser : IWebBrowserApp
    {
        private readonly IntPtr _hwnd;
        private readonly ShellDocument _document;

        internal ShellBrowser(IntPtr hwnd)
        {
            _hwnd = hwnd;
            _document = new ShellDocument(this);
        }

        internal ShellWindowRegistration? Owner { get; set; }
        internal ShellView View { get; } = new();

        public long HWND => (long)_hwnd;
        public string Name => "Strata Files";
        public object Document => _document;
        public string LocationName => Owner?._folder is { } folder && !folder.StartsWith("::", StringComparison.Ordinal)
            ? Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } name ? name : folder
            : "";
        public string LocationURL => Owner?._folder is { } folder && !folder.StartsWith("::", StringComparison.Ordinal)
            ? new Uri(folder).AbsoluteUri
            : "";
        public bool Visible => true;

        private const int NotImplemented = unchecked((int)0x80004001);

        int IWebBrowserApp.get_HWND(IntPtr value)
        {
            Marshal.WriteIntPtr(value, _hwnd);
            return 0;
        }

        int IWebBrowserApp.get_Document(IntPtr value)
        {
            Marshal.WriteIntPtr(value, Marshal.GetIDispatchForObject(_document));
            return 0;
        }

        int IWebBrowserApp.get_Visible(IntPtr value)
        {
            Marshal.WriteInt16(value, -1);
            return 0;
        }

        int IWebBrowserApp.GoBack() => NotImplemented;
        int IWebBrowserApp.GoForward() => NotImplemented;
        int IWebBrowserApp.GoHome() => NotImplemented;
        int IWebBrowserApp.GoSearch() => NotImplemented;
        int IWebBrowserApp.Navigate(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e) => NotImplemented;
        int IWebBrowserApp.Refresh() => NotImplemented;
        int IWebBrowserApp.Refresh2(IntPtr a) => NotImplemented;
        int IWebBrowserApp.Stop() => NotImplemented;
        int IWebBrowserApp.get_Application(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_Parent(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_Container(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_TopLevelContainer(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_Type(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_Left(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_Left(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_Top(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_Top(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_Width(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_Width(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_Height(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_Height(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_LocationName(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_LocationURL(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_Busy(IntPtr a) => NotImplemented;
        int IWebBrowserApp.Quit() => NotImplemented;
        int IWebBrowserApp.ClientToWindow(IntPtr a, IntPtr b) => NotImplemented;
        int IWebBrowserApp.PutProperty(IntPtr a, IntPtr b) => NotImplemented;
        int IWebBrowserApp.GetProperty(IntPtr a, IntPtr b) => NotImplemented;
        int IWebBrowserApp.get_Name(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_FullName(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_Path(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_Visible(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_StatusBar(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_StatusBar(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_StatusText(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_StatusText(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_ToolBar(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_ToolBar(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_MenuBar(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_MenuBar(IntPtr a) => NotImplemented;
        int IWebBrowserApp.get_FullScreen(IntPtr a) => NotImplemented;
        int IWebBrowserApp.put_FullScreen(IntPtr a) => NotImplemented;
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class ShellDocument : IShellServiceProvider
    {
        private readonly ShellBrowser _browser;

        internal ShellDocument(ShellBrowser browser) => _browser = browser;

        int IShellServiceProvider.QueryService(ref Guid service, ref Guid riid, out IntPtr obj)
        {
            IntPtr unknown = Marshal.GetIUnknownForObject(_browser.View);
            try
            {
                return Marshal.QueryInterface(unknown, in riid, out obj);
            }
            finally
            {
                Marshal.Release(unknown);
            }
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class ShellView : IShellView
    {
        private const int NotImplemented = unchecked((int)0x80004001);
        private const uint SvsiSelect = 0x1;

        internal ShellWindowRegistration? Owner { get; set; }

        int IShellView.SelectItem(IntPtr pidl, uint flags)
        {
            // Solo el primero que se marca (los demás llegan sin quitar la selección anterior).
            if ((flags & SvsiSelect) != 0 && (flags & 0x4) != 0)
                Owner?.Select(pidl);
            return 0;
        }

        int IShellView.UIActivate(uint state) => 0;
        int IShellView.GetWindow(out IntPtr hwnd)
        {
            hwnd = IntPtr.Zero;
            return NotImplemented;
        }
        int IShellView.ContextSensitiveHelp(int enter) => NotImplemented;
        int IShellView.TranslateAccelerator(IntPtr msg) => NotImplemented;
        int IShellView.EnableModeless(int enable) => NotImplemented;
        int IShellView.Refresh() => NotImplemented;
        int IShellView.CreateViewWindow(IntPtr previous, IntPtr settings, IntPtr browser, IntPtr rect, out IntPtr hwnd)
        {
            hwnd = IntPtr.Zero;
            return NotImplemented;
        }
        int IShellView.DestroyViewWindow() => NotImplemented;
        int IShellView.GetCurrentInfo(IntPtr settings) => NotImplemented;
        int IShellView.AddPropertySheetPages(uint reserved, IntPtr add, IntPtr param) => NotImplemented;
        int IShellView.SaveViewState() => NotImplemented;
        int IShellView.GetItemObject(uint item, ref Guid riid, out IntPtr ppv)
        {
            ppv = IntPtr.Zero;
            return NotImplemented;
        }
    }

    // ── Interfaces de COM ───────────────────────────────────────────────────

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        [PreserveSig] int get_Count(out int count);
        [PreserveSig] int Item(object index, [MarshalAs(UnmanagedType.IDispatch)] out object folder);
        [PreserveSig] int _NewEnum([MarshalAs(UnmanagedType.IUnknown)] out object enumerator);
        [PreserveSig] int Register([MarshalAs(UnmanagedType.IDispatch)] object window, int hwnd, int swClass, out int cookie);
        [PreserveSig] int RegisterPending(int thread, ref object location, ref object root, int swClass, out int cookie);
        [PreserveSig] int Revoke(int cookie);
        [PreserveSig] int OnNavigate(int cookie, ref object location);
        [PreserveSig] int OnActivated(int cookie, [MarshalAs(UnmanagedType.VariantBool)] bool active);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid riid, out IntPtr obj);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellView
    {
        [PreserveSig] int GetWindow(out IntPtr hwnd);
        [PreserveSig] int ContextSensitiveHelp(int enter);
        [PreserveSig] int TranslateAccelerator(IntPtr msg);
        [PreserveSig] int EnableModeless(int enable);
        [PreserveSig] int UIActivate(uint state);
        [PreserveSig] int Refresh();
        [PreserveSig] int CreateViewWindow(IntPtr previous, IntPtr settings, IntPtr browser, IntPtr rect, out IntPtr hwnd);
        [PreserveSig] int DestroyViewWindow();
        [PreserveSig] int GetCurrentInfo(IntPtr settings);
        [PreserveSig] int AddPropertySheetPages(uint reserved, IntPtr add, IntPtr param);
        [PreserveSig] int SaveViewState();
        [PreserveSig] int SelectItem(IntPtr pidl, uint flags);
        [PreserveSig] int GetItemObject(uint item, ref Guid riid, out IntPtr ppv);
    }

    /// <summary>IWebBrowserApp con todos sus métodos en orden (la tabla tiene que coincidir).</summary>
    [ComImport, Guid("0002DF05-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    public interface IWebBrowserApp
    {
        [PreserveSig] int GoBack();
        [PreserveSig] int GoForward();
        [PreserveSig] int GoHome();
        [PreserveSig] int GoSearch();
        [PreserveSig] int Navigate(IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e);
        [PreserveSig] int Refresh();
        [PreserveSig] int Refresh2(IntPtr a);
        [PreserveSig] int Stop();
        [PreserveSig] int get_Application(IntPtr a);
        [PreserveSig] int get_Parent(IntPtr a);
        [PreserveSig] int get_Container(IntPtr a);
        [PreserveSig] int get_Document(IntPtr a);
        [PreserveSig] int get_TopLevelContainer(IntPtr a);
        [PreserveSig] int get_Type(IntPtr a);
        [PreserveSig] int get_Left(IntPtr a);
        [PreserveSig] int put_Left(IntPtr a);
        [PreserveSig] int get_Top(IntPtr a);
        [PreserveSig] int put_Top(IntPtr a);
        [PreserveSig] int get_Width(IntPtr a);
        [PreserveSig] int put_Width(IntPtr a);
        [PreserveSig] int get_Height(IntPtr a);
        [PreserveSig] int put_Height(IntPtr a);
        [PreserveSig] int get_LocationName(IntPtr a);
        [PreserveSig] int get_LocationURL(IntPtr a);
        [PreserveSig] int get_Busy(IntPtr a);
        [PreserveSig] int Quit();
        [PreserveSig] int ClientToWindow(IntPtr a, IntPtr b);
        [PreserveSig] int PutProperty(IntPtr a, IntPtr b);
        [PreserveSig] int GetProperty(IntPtr a, IntPtr b);
        [PreserveSig] int get_Name(IntPtr a);
        [PreserveSig] int get_HWND(IntPtr a);
        [PreserveSig] int get_FullName(IntPtr a);
        [PreserveSig] int get_Path(IntPtr a);
        [PreserveSig] int get_Visible(IntPtr a);
        [PreserveSig] int put_Visible(IntPtr a);
        [PreserveSig] int get_StatusBar(IntPtr a);
        [PreserveSig] int put_StatusBar(IntPtr a);
        [PreserveSig] int get_StatusText(IntPtr a);
        [PreserveSig] int put_StatusText(IntPtr a);
        [PreserveSig] int get_ToolBar(IntPtr a);
        [PreserveSig] int put_ToolBar(IntPtr a);
        [PreserveSig] int get_MenuBar(IntPtr a);
        [PreserveSig] int put_MenuBar(IntPtr a);
        [PreserveSig] int get_FullScreen(IntPtr a);
        [PreserveSig] int put_FullScreen(IntPtr a);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPathW(string path);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl, uint attributes, out uint result);

    [DllImport("shell32.dll")]
    private static extern uint ILGetSize(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILCombine(IntPtr folder, IntPtr child);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, StringBuilder path);
}
