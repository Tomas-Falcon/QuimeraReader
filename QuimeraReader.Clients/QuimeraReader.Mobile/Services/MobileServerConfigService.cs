using QuimeraReader.Shared.Services;

namespace QuimeraReader.Mobile.Services;

public class MobileServerConfigService : IServerConfigService
{
    public const string ServerUrlKey = "ServerUrl";
    private const string AuthTokenKey = "AuthToken";
    // Clave compartida de versiones anteriores (QUIMERA_API_KEY): ya no sirve y no debe quedarse en Preferences
    private const string LegacyApiKeyKey = "ApiKey";

    private static readonly object TokenLock = new();
    private static string? _token;
    private static bool _tokenLoaded;

    public bool NeedsConfiguration => string.IsNullOrWhiteSpace(Preferences.Default.Get(ServerUrlKey, ""));

    public string? ServerUrl { get { var url = Preferences.Default.Get(ServerUrlKey, ""); return string.IsNullOrWhiteSpace(url) ? null : url; } }

    public void SaveServerUrl(string url)
    {
        if (!url.EndsWith("/")) url += "/";
        Preferences.Default.Set(ServerUrlKey, url);
    }

    public bool UsesBearerToken => true;

    public string? AuthToken => CurrentToken;

    public void SaveAuthToken(string? token) => StoreToken(token);

    private const string CachedUserKey = "CachedUser";
    public string? CachedUserJson { get { var json = Preferences.Default.Get(CachedUserKey, ""); return string.IsNullOrEmpty(json) ? null : json; } }
    public void SaveCachedUser(string? json)
    {
        if (string.IsNullOrEmpty(json)) Preferences.Default.Remove(CachedUserKey);
        else Preferences.Default.Set(CachedUserKey, json);
    }

    /// <summary>
    /// Token de sesión en SecureStorage (Keystore en Android), cacheado en memoria. Estático para que lo usen también
    /// el proxy de medios y el envío de logs, que viven fuera del contenedor de servicios.
    /// </summary>
    public static string? CurrentToken
    {
        get
        {
            lock (TokenLock)
            {
                if (!_tokenLoaded)
                {
                    try
                    {
                        // Task.Run: evita bloquear el hilo de UI esperando una continuación que necesita ese mismo hilo
                        _token = Task.Run(() => SecureStorage.Default.GetAsync(AuthTokenKey)).GetAwaiter().GetResult();
                    }
                    catch
                    {
                        _token = null;
                    }
                    Preferences.Default.Remove(LegacyApiKeyKey);
                    _tokenLoaded = true;
                }
                return string.IsNullOrWhiteSpace(_token) ? null : _token;
            }
        }
    }

    private static void StoreToken(string? token)
    {
        lock (TokenLock)
        {
            _token = string.IsNullOrWhiteSpace(token) ? null : token;
            _tokenLoaded = true;
        }
        try
        {
            if (string.IsNullOrWhiteSpace(token)) SecureStorage.Default.Remove(AuthTokenKey);
            else Task.Run(() => SecureStorage.Default.SetAsync(AuthTokenKey, token)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // Sin almacén seguro la sesión dura lo que la app abierta: mejor que guardarla en claro
            System.Diagnostics.Debug.WriteLine($"[Auth] No se pudo guardar el token: {ex.Message}");
        }
    }

    // Android y Windows sirven la app desde https://0.0.0.1 y bloquean los medios http:// del servidor (mixed content)
    public bool UseNativeMediaProxy => OperatingSystem.IsAndroid() || OperatingSystem.IsWindows();
}
