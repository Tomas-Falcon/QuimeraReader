namespace QuimeraReader.Shared.Services;

/// <summary>
/// Ruta del propio origen de la app que el host nativo (MAUI Android) intercepta y reenvía al servidor.
/// El WebView corre en https://0.0.0.1 y bloquea por "mixed content" las imágenes/audio servidos por http://,
/// mientras que una ruta relativa del mismo origen nunca se considera contenido mixto.
/// </summary>
public static class MediaProxy
{
    public const string PathPrefix = "/_qrmedia/";

    // Archivos descargados para uso offline, servidos por el host desde su carpeta de datos (ILocalMediaServer)
    public const string LocalPathPrefix = "/_qrlocal/";

    /// <summary>
    /// Dirección a la que se reenvía lo que va detrás del prefijo, o null si no es del servidor configurado: la petición
    /// lleva el token de sesión y no puede salir hacia otro sitio ("https://otro/", "//otro/", "C:Users...").
    /// </summary>
    public static Uri? ResolveTarget(string serverUrl, string relative)
    {
        if (!Uri.TryCreate(serverUrl.EndsWith('/') ? serverUrl : serverUrl + "/", UriKind.Absolute, out var server)) return null;
        if (!Uri.TryCreate(server, relative, out var target)) return null;
        return server.IsBaseOf(target) && string.IsNullOrEmpty(target.UserInfo) ? target : null;
    }
}
