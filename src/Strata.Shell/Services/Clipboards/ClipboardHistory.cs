using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Strata.Shell.Services.Clipboards;

/// <summary>
/// Historial del portapapeles. Solo escucha mientras alguna barra lleva su botón. Vive en memoria (se
/// pierde al cerrar Strata UI) salvo los textos fijados, que se guardan cifrados. Lo que una app marca como
/// privado (los administradores de contraseñas) no se guarda nunca.
/// </summary>
public static class ClipboardHistory
{
    private const string PinsFile = "clipboard-pins.dat";
    private const int WmClipboardUpdate = 0x031D;
    private const int MaxText = 200_000;
    private const long MaxPixels = 16_000_000;
    private static readonly IntPtr MessageOnly = -3;

    private static HwndSource? _window;
    private static int _reads;

    public static ClipList List { get; } = new();

    /// <summary>Cambió la lista (en el hilo de la UI).</summary>
    public static event Action? Changed;

    /// <summary>Empieza o deja de escuchar según si alguna barra lo muestra (hilo de la UI).</summary>
    public static void Update(bool wanted)
    {
        if (wanted == (_window != null))
            return;
        if (!wanted)
        {
            RemoveClipboardFormatListener(_window!.Handle);
            _window.Dispose();
            _window = null;
            List.Clear();
            Changed?.Invoke();
            return;
        }
        if (List.Items.Count == 0)
            LoadPins();
        _window = new HwndSource(new HwndSourceParameters("Strata UI clipboard") { ParentWindow = MessageOnly, Width = 0, Height = 0, WindowStyle = 0 });
        _window.AddHook((IntPtr _, int message, IntPtr _, IntPtr _, ref bool _) =>
        {
            if (message == WmClipboardUpdate)
                Capture();
            return IntPtr.Zero;
        });
        if (!AddClipboardFormatListener(_window.Handle))
            Log.Error($"Portapapeles: no se pudo escuchar (error {Marshal.GetLastWin32Error()})");
        Capture();
    }

    /// <summary>
    /// Lee lo copiado en un hilo aparte: la app que lo copió puede tardar en entregarlo (Excel) y eso
    /// congelaría la barra.
    /// </summary>
    private static void Capture()
    {
        int read = ++_reads;
        var dispatcher = Application.Current.Dispatcher;
        var thread = new Thread(() =>
        {
            Thread.Sleep(80); // varias apps lo escriben en partes
            if (read != Volatile.Read(ref _reads))
                return; // ya se copió otra cosa
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Read(Clipboard.GetDataObject()) is { } item)
                        dispatcher.BeginInvoke(() =>
                        {
                            if (_window is null)
                                return;
                            List.Add(item);
                            Changed?.Invoke();
                        });
                    return;
                }
                catch (COMException)
                {
                    Thread.Sleep(60); // otra app lo tiene abierto
                }
                catch (Exception ex) when (ex is ExternalException or OutOfMemoryException or ArgumentException or NotSupportedException or IOException or InvalidOperationException)
                {
                    Log.Info($"Portapapeles: no se pudo leer lo copiado ({ex.GetType().Name})");
                    return;
                }
            }
        }) { IsBackground = true, Name = "Strata UI clipboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>Lo copiado, o null si no interesa o la app pidió que no se guarde.</summary>
    internal static ClipItem? Read(IDataObject? data)
    {
        if (data is null || IsPrivate(data))
            return null;
        if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            return new ClipItem { Files = files };
        // Antes la imagen que el texto no: Excel y Word dan las dos y ahí interesa el texto.
        if (data.GetDataPresent(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string text)
            return text.Trim().Length == 0 || text.Length > MaxText ? null : new ClipItem { Text = text };
        if (data.GetDataPresent(DataFormats.Bitmap) && data.GetData(DataFormats.Bitmap) is BitmapSource image
            && (long)image.PixelWidth * image.PixelHeight <= MaxPixels)
        {
            // Copia propia: la original sigue atada al portapapeles y a este hilo.
            var plain = new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
            int stride = plain.PixelWidth * 4;
            var pixels = new byte[stride * plain.PixelHeight];
            plain.CopyPixels(pixels, stride, 0);
            var copy = BitmapSource.Create(plain.PixelWidth, plain.PixelHeight, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
            copy.Freeze();
            return new ClipItem { Image = copy, ImageHash = Convert.ToHexString(SHA256.HashData(pixels)) };
        }
        return null;
    }

    /// <summary>Las marcas con las que una app pide que no se guarde (las mismas que respeta Windows).</summary>
    internal static bool IsPrivate(IDataObject data)
    {
        if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") || data.GetDataPresent("Clipboard Viewer Ignore"))
            return true;
        if (!data.GetDataPresent("CanIncludeInClipboardHistory"))
            return false;
        // Un DWORD: 0 es "no". Si no se puede leer, mejor no guardar.
        return data.GetData("CanIncludeInClipboardHistory") is not MemoryStream stream || stream.Length < 4 || BitConverter.ToInt32(stream.ToArray(), 0) == 0;
    }

    /// <summary>Lo vuelve a poner en el portapapeles, listo para pegar. False si otra app no lo suelta.</summary>
    public static bool Copy(ClipItem item)
    {
        var data = new DataObject();
        if (item.Text != null)
            data.SetText(item.Text);
        else if (item.Image != null)
            data.SetImage(item.Image);
        else
            data.SetData(DataFormats.FileDrop, item.Files!.ToArray());
        try
        {
            Clipboard.SetDataObject(data, copy: true);
            return true;
        }
        catch (ExternalException ex)
        {
            Log.Info($"Portapapeles: no se pudo copiar ({ex.Message.Trim()})");
            return false;
        }
    }

    public static void TogglePin(ClipItem item)
    {
        item.Pinned = !item.Pinned;
        SavePins();
        Changed?.Invoke();
    }

    public static void Remove(ClipItem item)
    {
        List.Remove(item);
        if (item.Pinned)
            SavePins();
        Changed?.Invoke();
    }

    public static void Clear()
    {
        List.Clear();
        Changed?.Invoke();
    }

    private static void SavePins() =>
        ProtectedFile.Write(PinsFile, JsonSerializer.Serialize(List.Items.Where(i => i.Pinned && i.Text != null).Select(i => i.Text)));

    private static void LoadPins()
    {
        try
        {
            if (ProtectedFile.Read(PinsFile) is { } json)
                foreach (string text in Enumerable.Reverse(JsonSerializer.Deserialize<List<string>>(json) ?? []))
                    List.Add(new ClipItem { Text = text, Pinned = true });
        }
        catch (JsonException ex)
        {
            Log.Error("Portapapeles: no se pudo leer lo fijado", ex);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
