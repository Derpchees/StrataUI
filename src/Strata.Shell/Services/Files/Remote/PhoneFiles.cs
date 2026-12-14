using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Strata.Shell.Services.Localization;
using Windows.Devices.Enumeration;
using Windows.Devices.Portable;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Search;

namespace Strata.Shell.Services.Files.Remote;

/// <summary>
/// Celulares, cámaras y reproductores conectados por USB en modo "transferencia de archivos" (MTP):
/// no tienen letra de unidad, así que System.IO no los ve. Se leen con las carpetas de WinRT sobre su
/// interfaz WPD (<see cref="StorageDevice.FromId"/>), con rutas "mtp://Nombre/Almacenamiento/DCIM".
/// </summary>
/// <remarks>
/// <see cref="RemoteFiles"/> atiende estas rutas igual que las de un servidor FTP (el explorador las
/// trata como remotas: se bajan para abrirlas, se suben al pegar y al borrar no hay papelera). Cada
/// paso por una carpeta del celular cuesta (es un pedido por USB): las carpetas ya resueltas quedan en
/// memoria hasta que el celular se desconecta.
/// </remarks>
public static class PhoneFiles
{
    public const string Scheme = "mtp://";

    /// <summary>Un aparato MTP conectado: su nombre (el de las rutas) y su interfaz WPD.</summary>
    public sealed record Phone(string Name, string Id);

    private static List<Phone> _phones = [];
    private static readonly Dictionary<string, StorageFolder> _folders = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim _lock = new(1, 1);

    public static bool IsPhone(string? path) => path != null && path.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>Los conectados la última vez que se buscaron (<see cref="DevicesAsync"/>).</summary>
    public static IReadOnlyList<Phone> Phones => _phones;

    /// <summary>Las unidades USB también salen como WPD con su letra ("E:\"): esas ya están en Unidades.</summary>
    private static readonly Regex DriveName = new(@"^[A-Za-z]:\\?$", RegexOptions.Compiled);

    /// <summary>
    /// Una unidad (USB, tarjeta o disco externo) que Windows también publica como WPD: el enumerador
    /// WPDBUSENUM es solo de volúmenes ("SWD\WPDBUSENUM\_??_USBSTOR…" o "SWD\WPDBUSENUM\{GUID del
    /// volumen}"), con un nombre como "Disk 20", su letra o su etiqueta ("ACTUS 2"). Ya sale en
    /// Unidades con su letra; los celulares por MTP llegan por USB, no por WPDBUSENUM.
    /// </summary>
    private static bool IsVolume(string id) =>
        id.Contains("WPDBUSENUM#_??_", StringComparison.OrdinalIgnoreCase)
        || id.Contains("WPDBUSENUM#{", StringComparison.OrdinalIgnoreCase);

    /// <summary>Busca los aparatos MTP conectados (los que tienen letra de unidad no).</summary>
    public static async Task<IReadOnlyList<Phone>> DevicesAsync()
    {
        var found = new List<Phone>();
        try
        {
            string selector = "System.Devices.InterfaceClassGuid:=\"{" + DeviceEvents.PortableDevice.ToString().ToUpperInvariant() + "}\""
                              + " AND System.Devices.InterfaceEnabled:=System.StructuredQueryType.Boolean#True";
            foreach (var device in await DeviceInformation.FindAllAsync(selector))
            {
                string name = Clean(device.Name);
                if (name.Length == 0 || DriveName.IsMatch(device.Name.Trim()) || IsVolume(device.Id))
                    continue;
                // Dos iguales conectados: el segundo con número.
                string unique = name;
                for (int i = 2; found.Any(p => p.Name.Equals(unique, StringComparison.OrdinalIgnoreCase)); i++)
                    unique = $"{name} ({i})";
                found.Add(new Phone(unique, device.Id));
            }
        }
        catch (Exception ex)
        {
            Log.Error("Archivos: no se pudieron buscar los celulares conectados", ex);
        }
        bool changed = found.Count != _phones.Count || found.Where((p, i) => p != _phones[i]).Any();
        _phones = found;
        if (changed)
        {
            await _lock.WaitAsync();
            try { _folders.Clear(); }
            finally { _lock.Release(); }
            Log.Info($"Archivos: celulares conectados: {(found.Count == 0 ? "ninguno" : string.Join(", ", found.Select(p => p.Name)))}");
        }
        return found;
    }

    /// <summary>Sin "/" ni caracteres de control (el nombre va en la ruta).</summary>
    private static string Clean(string name) =>
        new string(name.Where(c => !char.IsControl(c)).ToArray()).Replace('/', '-').Replace('\\', '-').Trim();

    public static string RootOf(Phone phone) => Scheme + phone.Name;

    // ── Rutas ────────────────────────────────────────────────────────────────

    /// <summary>"mtp://Nombre/a/b" → ("Nombre", ["a", "b"]); null si no es de un celular.</summary>
    private static (string Name, string[] Parts)? Split(string? path)
    {
        if (!IsPhone(path))
            return null;
        var parts = path![Scheme.Length..].Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : (parts[0], parts[1..]);
    }

    private static string Join(string name, IEnumerable<string> parts) =>
        Scheme + name + string.Concat(parts.Select(p => "/" + p));

    /// <summary>Una ruta escrita ("mtp://poco x8 pro\DCIM/", con el nombre en otras mayúsculas) como la de siempre.</summary>
    public static string? Normalize(string path)
    {
        if (Split(path.Trim().Trim('"')) is not { } split)
            return null;
        string name = _phones.FirstOrDefault(p => p.Name.Equals(split.Name, StringComparison.OrdinalIgnoreCase))?.Name ?? split.Name;
        return Join(name, split.Parts);
    }

    /// <summary>La carpeta de arriba (null en la raíz del celular).</summary>
    public static string? Parent(string path) =>
        Split(path) is { Parts.Length: > 0 } split ? Join(split.Name, split.Parts[..^1]) : null;

    public static string NameOf(string path) =>
        Split(path) is { } split ? split.Parts.Length == 0 ? split.Name : split.Parts[^1] : path;

    /// <summary>Las carpetas desde la raíz del celular hasta esta (para la ruta de navegación).</summary>
    public static List<(string Name, string Path)> Crumbs(string path)
    {
        var crumbs = new List<(string, string)>();
        if (Split(path) is not { } split)
            return crumbs;
        crumbs.Add((split.Name, Join(split.Name, [])));
        for (int i = 0; i < split.Parts.Length; i++)
            crumbs.Add((split.Parts[i], Join(split.Name, split.Parts[..(i + 1)])));
        return crumbs;
    }

    // ── Carpetas del celular ─────────────────────────────────────────────────

    /// <summary>La carpeta de WinRT de una ruta (resuelta paso a paso y guardada).</summary>
    private static async Task<StorageFolder> FolderAsync(string path, CancellationToken token)
    {
        if (Split(path) is not { } split)
            throw new DirectoryNotFoundException(path);
        string key = Join(split.Name, split.Parts);
        // Archivos abierto antes de conectar el celular, o una ruta escrita: se busca al momento.
        if (!_phones.Any(p => p.Name.Equals(split.Name, StringComparison.OrdinalIgnoreCase)))
            await DevicesAsync();
        await _lock.WaitAsync(token);
        try
        {
            if (_folders.TryGetValue(key, out var cached))
                return cached;
            // Desde la carpeta más honda que ya se conoce.
            int known = split.Parts.Length;
            StorageFolder? folder = null;
            for (; known >= 0; known--)
                if (_folders.TryGetValue(Join(split.Name, split.Parts[..known]), out folder))
                    break;
            if (folder is null)
            {
                var phone = _phones.FirstOrDefault(p => p.Name.Equals(split.Name, StringComparison.OrdinalIgnoreCase))
                            ?? throw new IOException(Loc.F("{0} no está conectado. Conéctalo por USB y elige «Transferencia de archivos» en el celular.", split.Name));
                folder = StorageDevice.FromId(phone.Id);
                known = 0;
                _folders[Join(split.Name, [])] = folder;
            }
            for (int i = known; i < split.Parts.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var next = await folder.TryGetItemAsync(split.Parts[i]) as StorageFolder
                           ?? throw new DirectoryNotFoundException(Loc.T("Esta carpeta ya no existe."));
                folder = next;
                _folders[Join(split.Name, split.Parts[..(i + 1)])] = folder;
            }
            return folder;
        }
        catch (Exception ex) when (ex is not (IOException or OperationCanceledException))
        {
            throw Translate(ex);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Lo que está en una ruta del celular (archivo o carpeta).</summary>
    private static async Task<IStorageItem> ItemAsync(string path, CancellationToken token)
    {
        if (Parent(path) is not { } parent)
            return await FolderAsync(path, token);
        var folder = await FolderAsync(parent, token);
        return await folder.TryGetItemAsync(NameOf(path)) ?? throw new FileNotFoundException(Loc.T("Ya no está en el celular."));
    }

    /// <summary>Olvida las carpetas guardadas de dentro de <paramref name="path"/> (después de cambiar algo ahí).</summary>
    private static async Task ForgetAsync(string path)
    {
        if (Normalize(path) is not { } key)
            return;
        await _lock.WaitAsync();
        try
        {
            foreach (var stale in _folders.Keys.Where(k => k == key || k.StartsWith(key + "/", StringComparison.Ordinal)).ToList())
                _folders.Remove(stale);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Un error de WPD con un mensaje que se entienda (el celular bloqueado no deja leer nada).</summary>
    private static Exception Translate(Exception ex) => ex switch
    {
        UnauthorizedAccessException => new IOException(Loc.T("El celular no deja ver sus archivos. Desbloquéalo y elige «Transferencia de archivos» en el aviso de USB."), ex),
        IOException or OperationCanceledException => ex,
        _ => new IOException(ex.Message, ex),
    };

    // ── Lectura ──────────────────────────────────────────────────────────────

    /// <summary>Lo que hay en una carpeta del celular (con tamaño y fecha leídos de una vez).</summary>
    public static async Task<List<FileEntry>> ListAsync(string path, CancellationToken token)
    {
        var folder = await FolderAsync(path, token);
        string at = Normalize(path)!;
        IReadOnlyList<IStorageItem> items;
        try
        {
            // Una consulta con las propiedades pedidas por adelantado: sin eso, cada archivo es un pedido más.
            var options = new QueryOptions { FolderDepth = FolderDepth.Shallow };
            options.SetPropertyPrefetch(PropertyPrefetchOptions.BasicProperties, ["System.Size", "System.DateModified"]);
            items = await folder.CreateItemQueryWithOptions(options).GetItemsAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { items = await folder.GetItemsAsync(); }
            catch (Exception inner) { throw Translate(inner); }
        }
        var entries = new List<FileEntry>(items.Count);
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            bool isFolder = item.IsOfType(StorageItemTypes.Folder);
            long size = -1;
            DateTime modified = item.DateCreated.LocalDateTime;
            try
            {
                var basic = await item.GetBasicPropertiesAsync();
                if (!isFolder)
                    size = (long)basic.Size;
                if (basic.DateModified.Year > 1601)
                    modified = basic.DateModified.LocalDateTime;
            }
            catch
            {
                // Sin propiedades: se ve sin tamaño.
            }
            entries.Add(new FileEntry(item.Name, at + "/" + item.Name, isFolder, Math.Max(0, size), modified,
                                      FileIcons.TypeName(isFolder ? "" : Path.GetExtension(item.Name), isFolder),
                                      hidden: item.Name.StartsWith('.')));
        }
        return entries;
    }

    public static async Task<bool> ExistsAsync(string path, CancellationToken token = default)
    {
        try { return await ItemAsync(path, token) != null; }
        catch (IOException) { return false; }
    }

    // ── Cambios ──────────────────────────────────────────────────────────────

    public static async Task CreateFolderAsync(string path, CancellationToken token = default)
    {
        var parent = await FolderAsync(Parent(path) ?? throw new IOException(Loc.T("Aquí no se pueden crear carpetas.")), token);
        try { await parent.CreateFolderAsync(NameOf(path), CreationCollisionOption.FailIfExists); }
        catch (Exception ex) { throw Translate(ex); }
    }

    /// <summary>Cambia el nombre y devuelve la ruta nueva.</summary>
    public static async Task<string> RenameAsync(string path, string newName, CancellationToken token = default)
    {
        var item = await ItemAsync(path, token);
        string parent = Parent(path) ?? throw new IOException(Loc.T("Al celular no se le puede cambiar el nombre desde aquí."));
        var folder = await FolderAsync(parent, token);
        if (await folder.TryGetItemAsync(newName) != null)
            throw new IOException(Loc.F("Ya hay algo que se llama «{0}».", newName));
        try { await item.RenameAsync(newName, NameCollisionOption.FailIfExists); }
        catch (Exception ex) { throw Translate(ex); }
        await ForgetAsync(path);
        return Normalize(parent)! + "/" + newName;
    }

    /// <summary>Borra del celular para siempre (no hay papelera); las carpetas, con todo lo de adentro.</summary>
    public static FileTransfer Delete(IReadOnlyList<FileEntry> entries, string folder) =>
        FileTransfers.Run(new FileTransfer(TransferKind.Delete, entries.Select(e => e.FullPath).ToList(), folder, TransferConflict.Replace),
            async transfer =>
            {
                transfer.TotalFiles = entries.Count;
                transfer.StateValue = TransferState.Running;
                foreach (var entry in entries)
                {
                    transfer.Cancellation.Token.ThrowIfCancellationRequested();
                    transfer.CurrentName = entry.Name;
                    try
                    {
                        var item = await ItemAsync(entry.FullPath, transfer.Cancellation.Token);
                        await item.DeleteAsync(StorageDeleteOption.PermanentDelete);
                        await ForgetAsync(entry.FullPath);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        transfer.AddError(Loc.F("{0}: {1}", entry.Name, Translate(ex).Message), admin: false, entry.FullPath);
                    }
                    transfer.DoneFiles++;
                }
            });

    // ── Transferencias ───────────────────────────────────────────────────────

    /// <summary>Pasa archivos y carpetas del equipo a una carpeta del celular.</summary>
    /// <param name="names">El nombre que lleva allá cada origen elegido uno a uno (los demás, según <paramref name="conflict"/>).</param>
    public static FileTransfer Upload(IReadOnlyList<string> sources, string folder, TransferConflict conflict,
                                      IReadOnlyDictionary<string, string>? names = null) =>
        FileTransfers.Run(new FileTransfer(TransferKind.Upload, sources, folder, conflict), async transfer =>
        {
            var token = transfer.Cancellation.Token;
            var target = await FolderAsync(folder, token);
            string at = Normalize(folder)!;
            var taken = (await target.GetItemsAsync()).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var jobs = new List<(string Local, string Folder, string Name, long Size)>();
            var folders = new List<string>();
            foreach (var source in sources)
            {
                bool isFolder = Directory.Exists(source);
                string name = Path.GetFileName(source.TrimEnd('\\'));
                if (names is not null && names.TryGetValue(source, out var chosen))
                    name = chosen;
                else if (conflict != TransferConflict.Replace)
                    name = FreeName(name, taken, conflict, isFolder);
                taken.Add(name);
                string there = at + "/" + name;
                transfer.Resolved[source] = there;
                if (isFolder)
                {
                    folders.Add(there);
                    foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
                        folders.Add(there + "/" + Path.GetRelativePath(source, directory).Replace('\\', '/'));
                    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    {
                        string relative = Path.GetRelativePath(source, file).Replace('\\', '/');
                        string parent = relative.Contains('/') ? there + "/" + relative[..relative.LastIndexOf('/')] : there;
                        jobs.Add((file, parent, Path.GetFileName(file), new FileInfo(file).Length));
                    }
                }
                else if (File.Exists(source))
                    jobs.Add((source, at, name, new FileInfo(source).Length));
            }
            transfer.TotalFiles = jobs.Count;
            transfer.TotalBytes = jobs.Sum(j => j.Size);
            transfer.StateValue = TransferState.Running;
            if (sources.Count == 1)
                transfer.Result = transfer.Resolved.Values.FirstOrDefault();

            foreach (var directory in folders)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var parent = await FolderAsync(Parent(directory)!, token);
                    await parent.CreateFolderAsync(NameOf(directory), CreationCollisionOption.OpenIfExists);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    transfer.AddError(Loc.F("{0}: {1}", NameOf(directory), Translate(ex).Message), admin: false);
                }
            }
            foreach (var job in jobs)
            {
                token.ThrowIfCancellationRequested();
                transfer.CurrentName = job.Name;
                try
                {
                    var parent = await FolderAsync(job.Folder, token);
                    var file = await StorageFile.GetFileFromPathAsync(job.Local);
                    await file.CopyAsync(parent, job.Name, NameCollisionOption.ReplaceExisting).AsTask(token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    transfer.AddError(Loc.F("{0}: {1}", job.Name, Translate(ex).Message), admin: false, job.Local);
                }
                Interlocked.Add(ref transfer.DoneBytes, job.Size);
                transfer.DoneFiles++;
            }
            await ForgetAsync(folder);
        });

    /// <summary>Pasa archivos y carpetas del celular a una carpeta del equipo.</summary>
    /// <param name="targets">A dónde va cada uno elegido uno a uno (ruta del equipo; los demás, según <paramref name="conflict"/>).</param>
    public static FileTransfer Download(IReadOnlyList<FileEntry> entries, string folder, TransferConflict conflict,
                                        IReadOnlyDictionary<string, string>? targets = null) =>
        FileTransfers.Run(new FileTransfer(TransferKind.Download, entries.Select(e => e.FullPath).ToList(), folder, conflict), async transfer =>
        {
            var token = transfer.Cancellation.Token;
            var taken = Directory.Exists(folder)
                ? Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var jobs = new List<(StorageFile File, string Local, long Size)>();
            var folders = new List<string>();
            foreach (var entry in entries)
            {
                string name = targets is not null && targets.TryGetValue(entry.FullPath, out var chosen) ? Path.GetFileName(chosen)
                    : conflict == TransferConflict.Replace ? entry.Name : FreeName(entry.Name, taken, conflict, entry.IsFolder);
                taken.Add(name);
                string local = Path.Combine(folder, name);
                transfer.Resolved[entry.FullPath] = local;
                try
                {
                    var item = await ItemAsync(entry.FullPath, token);
                    if (item is StorageFolder sub)
                    {
                        folders.Add(local);
                        await WalkAsync(sub, local, folders, jobs, token);
                    }
                    else if (item is StorageFile file)
                        jobs.Add((file, local, Math.Max(0, entry.Size)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    transfer.AddError(Loc.F("{0}: {1}", entry.Name, Translate(ex).Message), admin: false, entry.FullPath);
                }
            }
            transfer.TotalFiles = jobs.Count;
            transfer.TotalBytes = jobs.Sum(j => j.Size);
            transfer.StateValue = TransferState.Running;
            if (entries.Count == 1)
                transfer.Result = transfer.Resolved.Values.FirstOrDefault();

            foreach (var directory in folders)
                Directory.CreateDirectory(directory);
            var buffer = new byte[1 << 20];
            foreach (var job in jobs)
            {
                token.ThrowIfCancellationRequested();
                transfer.CurrentName = job.File.Name;
                long counted = 0;   // lo sumado al progreso (nunca más que el tamaño que se anunció)
                try
                {
                    string temp = job.Local + ".strata-tmp";
                    await using (var input = await job.File.OpenStreamForReadAsync())
                    await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                    {
                        int read;
                        while ((read = await input.ReadAsync(buffer, token)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read), token);
                            long add = Math.Min(read, job.Size - counted);
                            if (add > 0)
                            {
                                counted += add;
                                Interlocked.Add(ref transfer.DoneBytes, add);
                            }
                        }
                    }
                    File.Move(temp, job.Local, overwrite: true);
                    try { File.SetLastWriteTime(job.Local, (await job.File.GetBasicPropertiesAsync()).DateModified.LocalDateTime); } catch { }
                }
                catch (OperationCanceledException)
                {
                    try { File.Delete(job.Local + ".strata-tmp"); } catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    try { File.Delete(job.Local + ".strata-tmp"); } catch { }
                    transfer.AddError(Loc.F("{0}: {1}", job.File.Name, Translate(ex).Message), admin: false);
                }
                if (job.Size > counted)
                    Interlocked.Add(ref transfer.DoneBytes, job.Size - counted);
                transfer.DoneFiles++;
            }
        });

    /// <summary>Recorre una carpeta del celular y anota lo que hay que pasar.</summary>
    private static async Task WalkAsync(StorageFolder folder, string local, List<string> folders,
                                        List<(StorageFile File, string Local, long Size)> jobs, CancellationToken token)
    {
        foreach (var item in await folder.GetItemsAsync())
        {
            token.ThrowIfCancellationRequested();
            string target = Path.Combine(local, item.Name);
            if (item is StorageFolder sub)
            {
                folders.Add(target);
                await WalkAsync(sub, target, folders, jobs, token);
            }
            else if (item is StorageFile file)
            {
                long size = 0;
                try { size = (long)(await file.GetBasicPropertiesAsync()).Size; } catch { }
                jobs.Add((file, target, size));
            }
        }
    }

    /// <summary>Baja archivos a una carpeta temporal propia (para abrirlos o copiarlos al portapapeles).</summary>
    public static async Task<List<string>?> DownloadToTempAsync(IReadOnlyList<FileEntry> entries)
    {
        if (entries.Count == 0)
            return null;
        string folder = Path.Combine(Path.GetTempPath(), "StrataUI", "mtp",
                                     Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Parent(entries[0].FullPath) ?? "")))[..12]);
        Directory.CreateDirectory(folder);
        var transfer = Download(entries, folder, TransferConflict.Replace);
        return await transfer.Finished.Task ? entries.Select(e => transfer.Resolved[e.FullPath]).ToList() : null;
    }

    /// <summary>Pasa un archivo local sobre uno del celular (al guardar uno abierto desde allá).</summary>
    public static async Task<bool> UploadOverAsync(string local, string remote)
    {
        if (Parent(remote) is not { } folder)
            return false;
        var transfer = Upload([local], folder, TransferConflict.Replace, new Dictionary<string, string> { [local] = NameOf(remote) });
        return await transfer.Finished.Task;
    }

    /// <summary>"nombre (2).txt" o "nombre - copia.txt" que no esté en <paramref name="taken"/>.</summary>
    private static string FreeName(string name, ISet<string> taken, TransferConflict conflict, bool folder)
    {
        if (!taken.Contains(name))
            return name;
        string stem = folder ? name : Path.GetFileNameWithoutExtension(name), extension = folder ? "" : Path.GetExtension(name);
        if (conflict == TransferConflict.Duplicate)
        {
            string copy = Loc.F("{0} - copia", stem) + extension;
            if (!taken.Contains(copy))
                return copy;
            stem = Loc.F("{0} - copia", stem);
        }
        for (int i = 2; ; i++)
        {
            string candidate = $"{stem} ({i}){extension}";
            if (!taken.Contains(candidate))
                return candidate;
        }
    }
}
