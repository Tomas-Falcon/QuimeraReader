using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Desktop.Services;

public class DesktopServerConfigService : IServerConfigService
{
    private const string ServerUrlKey = "ServerUrl";
    // Clave compartida de versiones anteriores (QUIMERA_API_KEY): ya no sirve y no debe quedarse en preferences
    private const string LegacyApiKeyKey = "ApiKey";

    private static readonly object TokenLock = new();
    private static string? _token;
    private static bool _tokenLoaded;
    private static string TokenPath => Path.Combine(DesktopStorage.AppDataDirectory, "session.bin");

    public bool NeedsConfiguration => string.IsNullOrWhiteSpace(DesktopPreferences.Get(ServerUrlKey, ""));

    public string? ServerUrl => CurrentServerUrl;

    public static string? CurrentServerUrl
    {
        get
        {
            var url = DesktopPreferences.Get(ServerUrlKey, "");
            return string.IsNullOrWhiteSpace(url) ? null : url;
        }
    }

    public void SaveServerUrl(string url)
    {
        if (!url.EndsWith("/")) url += "/";
        DesktopPreferences.Set(ServerUrlKey, url);
    }

    public bool UsesBearerToken => true;

    public string? AuthToken => CurrentToken;

    public void SaveAuthToken(string? token) => StoreToken(token);

    private const string CachedUserKey = "CachedUser";
    public string? CachedUserJson { get { var json = DesktopPreferences.Get(CachedUserKey, ""); return string.IsNullOrEmpty(json) ? null : json; } }
    public void SaveCachedUser(string? json) => DesktopPreferences.Set(CachedUserKey, json ?? "");

    /// <summary>
    /// Token de sesión guardado en disco: cifrado con DPAPI (ligado al usuario de Windows) o, en Linux/macOS, en un
    /// archivo legible solo por el usuario. Estático para que lo use también el proxy de medios de loopback.
    /// </summary>
    public static string? CurrentToken
    {
        get
        {
            lock (TokenLock)
            {
                if (!_tokenLoaded)
                {
                    _token = ReadToken();
                    if (!string.IsNullOrEmpty(DesktopPreferences.Get(LegacyApiKeyKey, ""))) DesktopPreferences.Set(LegacyApiKeyKey, "");
                    _tokenLoaded = true;
                }
                return _token;
            }
        }
    }

    private static string? ReadToken()
    {
        try
        {
            if (!File.Exists(TokenPath)) return null;
            var data = File.ReadAllBytes(TokenPath);
            if (OperatingSystem.IsWindows()) data = ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
            var token = Encoding.UTF8.GetString(data).Trim();
            return token.Length == 0 ? null : token;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Auth] No se pudo leer la sesión guardada: {ex.Message}");
            return null;
        }
    }

    private static void StoreToken(string? token)
    {
        lock (TokenLock)
        {
            _token = string.IsNullOrWhiteSpace(token) ? null : token;
            _tokenLoaded = true;
            try
            {
                if (_token == null)
                {
                    if (File.Exists(TokenPath)) File.Delete(TokenPath);
                    return;
                }

                var data = Encoding.UTF8.GetBytes(_token);
                if (OperatingSystem.IsWindows())
                {
                    File.WriteAllBytes(TokenPath, ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
                }
                else
                {
                    // Se crea vacío con permisos 600 antes de escribir el token
                    using (var fs = new FileStream(TokenPath, new FileStreamOptions
                           {
                               Mode = FileMode.Create,
                               Access = FileAccess.Write,
                               UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                           }))
                    {
                        fs.Write(data);
                    }
                    File.SetUnixFileMode(TokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Auth] No se pudo guardar la sesión: {ex.Message}");
            }
        }
    }

    public bool UseNativeMediaProxy => false;
}
