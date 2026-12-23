using System.Net.NetworkInformation;
using System.Net.Sockets;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;
using Windows.Networking.Connectivity;
using Windows.Security.Credentials;
using Strata.Shell.Services.Localization;

namespace Strata.Shell.Services.Network;

public sealed record ConnectionInfo(bool Connected, bool IsWifi, string Name, string Status, string? Address);

public sealed record WifiNetwork(WiFiAvailableNetwork Network, string Ssid, int Bars, bool Secured, bool Connected);

public enum WifiAccess { Available, NoAdapter, Denied }

public enum WifiConnectResult { Connected, NeedsPassword, WrongPassword, Failed }

/// <summary>Estado de la conexión y control del Wi-Fi mediante las APIs WinRT de Windows.</summary>
public sealed class NetworkService
{
    private WiFiAdapter? _adapter;

    public static ConnectionInfo GetConnection() => LastConnection = ReadConnection();

    /// <summary>Lo último que contestó <see cref="GetConnection"/> (null si todavía no se consultó).</summary>
    public static ConnectionInfo? LastConnection { get; private set; }

    private static ConnectionInfo ReadConnection()
    {
        // Al cambiar de red, Windows tarda unos segundos en dar la nueva como la de Internet y mientras
        // da otra sin Internet (una VPN como Tailscale) o ninguna: se muestra la red Wi-Fi conectada.
        var profile = NetworkInformation.GetInternetConnectionProfile();
        if (profile is null || profile.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.InternetAccess)
            profile = ConnectedWifiProfile() ?? profile;
        if (profile is null)
            return new ConnectionInfo(false, false, Loc.T("Sin conexión"), Loc.T("No hay ninguna red conectada"), null);

        var level = profile.GetNetworkConnectivityLevel();
        string status = level switch
        {
            NetworkConnectivityLevel.InternetAccess => Loc.T("Conectado, con acceso a Internet"),
            NetworkConnectivityLevel.ConstrainedInternetAccess => Loc.T("Conectado, acceso limitado"),
            NetworkConnectivityLevel.LocalAccess => Loc.T("Conectado, sin Internet"),
            _ => Loc.T("Sin conexión"),
        };
        bool wifi = profile.IsWlanConnectionProfile;
        string name = wifi
            ? profile.WlanConnectionProfileDetails?.GetConnectedSsid() ?? profile.ProfileName
            : profile.ProfileName;
        return new ConnectionInfo(level != NetworkConnectivityLevel.None, wifi, name, status,
                                  GetAddress(profile.NetworkAdapter?.NetworkAdapterId));
    }

    private static string? GetAddress(Guid? adapterId)
    {
        if (adapterId is null)
            return null;
        var nic = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => Guid.TryParse(n.Id, out var id) && id == adapterId);
        return nic?.GetIPProperties().UnicastAddresses
            .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
    }

    public async Task<WifiAccess> InitializeWifiAsync()
    {
        if (await WiFiAdapter.RequestAccessAsync() != WiFiAccessStatus.Allowed)
            return WifiAccess.Denied;
        _adapter = (await WiFiAdapter.FindAllAdaptersAsync()).FirstOrDefault();
        return _adapter is null ? WifiAccess.NoAdapter : WifiAccess.Available;
    }

    public static async Task<Radio?> GetWifiRadioAsync()
    {
        if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed)
            return null;
        return (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.WiFi);
    }

    /// <summary>Busca redes; agrupa por nombre quedándose con la señal más fuerte.</summary>
    public async Task<IReadOnlyList<WifiNetwork>> ScanAsync()
    {
        if (_adapter is null)
            return [];
        await _adapter.ScanAsync();
        // Los perfiles de Windows responden al momento; la consulta al adaptador puede no volver.
        var connectedSsid = await Task.Run(ConnectedWifiSsid) ?? await AdapterSsidAsync();

        return _adapter.NetworkReport.AvailableNetworks
            .Where(n => !string.IsNullOrWhiteSpace(n.Ssid))
            .GroupBy(n => n.Ssid)
            .Select(g => g.OrderByDescending(n => n.SignalBars).First())
            .Select(n => new WifiNetwork(n, n.Ssid, n.SignalBars,
                n.SecuritySettings.NetworkAuthenticationType is not (NetworkAuthenticationType.Open80211 or NetworkAuthenticationType.None),
                n.Ssid == connectedSsid))
            .OrderByDescending(n => n.Connected)
            .ThenByDescending(n => n.Bars)
            .ThenBy(n => n.Ssid, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<WifiConnectResult> ConnectAsync(WifiNetwork network, string? password)
    {
        if (_adapter is null)
            return WifiConnectResult.Failed;

        try
        {
            var connect = (string.IsNullOrEmpty(password)
                ? _adapter.ConnectAsync(network.Network, WiFiReconnectionKind.Automatic)
                : _adapter.ConnectAsync(network.Network, WiFiReconnectionKind.Automatic,
                                        new PasswordCredential { Password = password })).AsTask();

            // ConnectAsync a veces tarda mucho o no vuelve aunque Windows ya se conectó (espera la IP u
            // otros pasos): mientras tanto se mira si el adaptador ya está en esa red. El panel se quedaba
            // en "Conectando…" con la conexión hecha.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
            while (await Task.WhenAny(connect, Task.Delay(1000)) != connect)
            {
                if (await IsConnectedToAsync(network.Ssid))
                {
                    Log.Info($"Wi-Fi: {network.Ssid} conectada (ConnectAsync aún no respondía)");
                    return WifiConnectResult.Connected;
                }
                if (DateTime.UtcNow > deadline)
                {
                    Log.Info($"Wi-Fi: {network.Ssid} no respondió a tiempo");
                    return WifiConnectResult.Failed;
                }
            }
            var result = await connect;
            if (result.ConnectionStatus != WiFiConnectionStatus.Success)
                Log.Info($"Wi-Fi: {network.Ssid} → {result.ConnectionStatus}");
            return result.ConnectionStatus switch
            {
                WiFiConnectionStatus.Success => WifiConnectResult.Connected,
                WiFiConnectionStatus.InvalidCredential when string.IsNullOrEmpty(password) => WifiConnectResult.NeedsPassword,
                WiFiConnectionStatus.InvalidCredential => WifiConnectResult.WrongPassword,
                // Algunas veces informa un error aunque la conexión quedó hecha.
                _ when await IsConnectedToAsync(network.Ssid) => WifiConnectResult.Connected,
                _ => WifiConnectResult.Failed,
            };
        }
        catch (Exception ex)
        {
            Log.Error($"No se pudo conectar a {network.Ssid}", ex);
            return await IsConnectedToAsync(network.Ssid) ? WifiConnectResult.Connected : WifiConnectResult.Failed;
        }
    }

    /// <summary>
    /// Windows ya está conectado a esa red. Primero mira los perfiles de conexión (no se cuelgan);
    /// la consulta al adaptador puede quedarse sin volver igual que ConnectAsync, así que tiene un
    /// límite: antes, si no volvía, el panel nunca llegaba al plazo y se quedaba en "Conectando…".
    /// </summary>
    private async Task<bool> IsConnectedToAsync(string ssid) =>
        IsProfileConnected(ssid) || await AdapterSsidAsync() == ssid;

    /// <summary>La red del adaptador, con límite de 2 s (la consulta a veces no vuelve).</summary>
    private async Task<string?> AdapterSsidAsync()
    {
        try
        {
            if (_adapter is null)
                return null;
            var profile = await _adapter.NetworkAdapter.GetConnectedProfileAsync().AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2));
            return profile?.WlanConnectionProfileDetails?.GetConnectedSsid();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>Algún perfil Wi-Fi conectado (con o sin Internet) es esa red.</summary>
    private static bool IsProfileConnected(string ssid) => WifiProfiles().Any(p => p.Ssid == ssid);

    /// <summary>Nombre de la red Wi-Fi conectada (la que da Internet si hay varias), o null.</summary>
    public static string? ConnectedWifiSsid() => ConnectedWifi()?.Ssid;

    private static ConnectionProfile? ConnectedWifiProfile() => ConnectedWifi()?.Profile;

    private static (ConnectionProfile Profile, string Ssid)? ConnectedWifi()
    {
        var best = WifiProfiles().OrderByDescending(p => p.Level).FirstOrDefault();
        return best.Ssid is null ? null : (best.Profile, best.Ssid);
    }

    /// <summary>Perfiles Wi-Fi conectados ahora (con o sin Internet) y su nombre de red.</summary>
    private static IEnumerable<(ConnectionProfile Profile, string Ssid, NetworkConnectivityLevel Level)> WifiProfiles()
    {
        IReadOnlyList<ConnectionProfile> profiles;
        try
        {
            profiles = NetworkInformation.GetConnectionProfiles();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            yield break;
        }
        foreach (var p in profiles)
        {
            string? ssid = null;
            var level = NetworkConnectivityLevel.None;
            try
            {
                if (p.IsWlanConnectionProfile)
                {
                    level = p.GetNetworkConnectivityLevel();
                    ssid = p.WlanConnectionProfileDetails?.GetConnectedSsid();
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
            }
            if (level != NetworkConnectivityLevel.None && !string.IsNullOrEmpty(ssid))
                yield return (p, ssid, level);
        }
    }

    public void Disconnect() => _adapter?.Disconnect();
}
