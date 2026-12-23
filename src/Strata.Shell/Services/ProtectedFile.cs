using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Shell.Services;

/// <summary>
/// Texto privado del usuario (lo fijado del portapapeles, los enlaces de sus calendarios), cifrado con su
/// cuenta de Windows: otra cuenta u otra PC no lo puede leer. No va en settings.json, que se exporta.
/// </summary>
internal static class ProtectedFile
{
    private static string PathOf(string name) => Path.Combine(Path.GetDirectoryName(Settings.FilePath)!, name);

    public static string? Read(string name)
    {
        try
        {
            string path = PathOf(name);
            return File.Exists(path) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Log.Error($"No se pudo leer {name}", ex);
            return null;
        }
    }

    public static void Write(string name, string text)
    {
        try
        {
            string path = PathOf(name), fresh = path + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(fresh, ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));
            File.Move(fresh, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Log.Error($"No se pudo guardar {name}", ex);
        }
    }
}
