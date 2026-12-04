namespace QuimeraReader.Shared.Interfaces;

/// <summary>
/// Sirve al WebView los archivos descargados para uso offline. El WebView no puede cargar rutas del disco en
/// &lt;audio src&gt;, así que el host nativo las expone por una URL propia con soporte de Range (saltos en el audio).
/// Solo existe en los clientes nativos que lo implementan.
/// </summary>
public interface ILocalMediaServer
{
    /// <summary>URL que el WebView puede cargar para ese archivo local, o null si no se puede servir</summary>
    string? GetUrl(string localFilePath);

    /// <summary>
    /// URL local que reenvía la petición al servidor añadiendo la sesión en la cabecera (para clientes cuyo WebView
    /// no puede mandar cabeceras en &lt;img&gt;/&lt;audio&gt;). <paramref name="serverRelativePath"/> es relativa a la
    /// raíz del servidor, p. ej. "api/media/books/1/cover?v=3". null si el host no lo ofrece.
    /// </summary>
    string? GetRemoteUrl(string serverRelativePath) => null;
}
