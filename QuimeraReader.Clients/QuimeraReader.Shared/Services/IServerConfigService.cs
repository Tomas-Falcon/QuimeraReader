namespace QuimeraReader.Shared.Services;

public interface IServerConfigService
{
    bool NeedsConfiguration { get; }
    string? ServerUrl { get; }
    void SaveServerUrl(string url);

    /// <summary>
    /// true en las apps nativas (MAUI/Desktop): la sesión es un token que se manda como <c>Authorization: Bearer</c>.
    /// false en la web: allí la sesión va en una cookie HttpOnly que el navegador gestiona solo.
    /// </summary>
    bool UsesBearerToken { get; }

    /// <summary>Token de sesión guardado de forma segura (SecureStorage / DPAPI). Siempre null en la web.</summary>
    string? AuthToken { get; }
    void SaveAuthToken(string? token);

    /// <summary>
    /// true si los medios (portadas, audio, EPUB) deben pedirse a través de <see cref="MediaProxy"/> en lugar de
    /// cargarse directamente desde el servidor (necesario en MAUI Android con servidores http://).
    /// </summary>
    bool UseNativeMediaProxy { get; }

    /// <summary>
    /// Datos básicos del último usuario que entró (nombre, rol, caducidad) en JSON, para enseñar "Mi cuenta" sin
    /// conexión. No es una credencial: el servidor sigue decidiendo qué puede hacer.
    /// </summary>
    string? CachedUserJson => null;
    void SaveCachedUser(string? json) { }
}
