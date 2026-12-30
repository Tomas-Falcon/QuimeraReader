using System.Net.Http.Json;
using System.Text.Json;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

/// <summary>Las páginas de un libro de imágenes guardadas para leerlo sin conexión: su índice y una URL por página.</summary>
public sealed record OfflinePageSet(PageManifestDto Manifest, IReadOnlyList<string> Urls);

/// <summary>
/// Descargas sin conexión de los libros de páginas (cómics, manga y cualquier formato de plugin con visor de páginas).
/// Las apps no pueden ejecutar el plugin (vive en el servidor), así que guardan las páginas que el plugin ya sirve
/// (<c>api/media/books/{id}/pages/{n}</c>) y su índice: funciona igual para cualquier plugin de páginas.
/// </summary>
public interface IOfflinePageStore
{
    /// <summary>Descarga las páginas que falten. true si el libro queda completo para leerse sin conexión.</summary>
    Task<bool> DownloadAsync(HttpClient http, int bookId, CancellationToken cancellationToken = default);

    /// <summary>Las páginas descargadas, o null si el libro no está completo sin conexión.</summary>
    Task<OfflinePageSet?> GetAsync(int bookId);

    Task DeleteAsync(int bookId);
}

/// <summary>Rutas y nombres comunes a las implementaciones.</summary>
public static class OfflinePages
{
    public static string ManifestPath(int bookId) => $"api/media/books/{bookId}/pages";
    // La versión para guardar la entrega el plugin (IPageSource.OpenOfflinePage), solo si su formato lo permite
    public static string PagePath(int bookId, int page) => $"api/media/books/{bookId}/offline-pages/{page}";

    /// <summary>Extensión del archivo de una página según su tipo (lo que sirva el plugin).</summary>
    public static string Extension(string? contentType) => contentType?.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        "image/avif" => ".avif",
        "image/bmp" => ".bmp",
        _ => ".jpg",
    };
}

/// <summary>
/// Android, Windows y Desktop: un archivo por página en la carpeta de datos de la app (pages_{id}_{n}.jpg) y el índice
/// en pages_{id}.json, que se escribe al final: si existe, el libro está completo. El WebView las carga por
/// <see cref="ILocalMediaServer"/>, que solo sirve archivos sueltos de esa carpeta.
/// </summary>
public sealed class FileOfflinePageStore(string directory, ILocalMediaServer? mediaServer) : IOfflinePageStore
{
    private sealed record Index(PageManifestDto Manifest, List<string> Files);

    private string IndexPath(int bookId) => Path.Combine(directory, $"pages_{bookId}.json");

    public async Task<bool> DownloadAsync(HttpClient http, int bookId, CancellationToken cancellationToken = default)
    {
        if (File.Exists(IndexPath(bookId))) return true;
        var manifest = await http.GetFromJsonAsync<PageManifestDto>(OfflinePages.ManifestPath(bookId), cancellationToken);
        if (manifest == null || manifest.PageCount <= 0) return false;

        Directory.CreateDirectory(directory);
        var files = new List<string>(manifest.PageCount);
        for (var page = 0; page < manifest.PageCount; page++)
        {
            // Una descarga interrumpida sigue donde se quedó: las páginas ya bajadas se conservan
            var existing = Directory.GetFiles(directory, $"pages_{bookId}_{page:D4}.*").FirstOrDefault(f => !f.EndsWith(".tmp"));
            if (existing != null && new FileInfo(existing).Length > 0) { files.Add(Path.GetFileName(existing)); continue; }

            using var response = await http.GetAsync(OfflinePages.PagePath(bookId, page), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return false;
            var name = $"pages_{bookId}_{page:D4}{OfflinePages.Extension(response.Content.Headers.ContentType?.MediaType)}";
            var path = Path.Combine(directory, name);
            var temp = path + ".tmp";
            await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                await response.Content.CopyToAsync(output, cancellationToken);
            File.Move(temp, path, overwrite: true);
            files.Add(name);
        }
        await File.WriteAllTextAsync(IndexPath(bookId), JsonSerializer.Serialize(new Index(manifest, files)), cancellationToken);
        return true;
    }

    public async Task<OfflinePageSet?> GetAsync(int bookId)
    {
        if (mediaServer == null || !File.Exists(IndexPath(bookId))) return null;
        try
        {
            var index = JsonSerializer.Deserialize<Index>(await File.ReadAllTextAsync(IndexPath(bookId)));
            if (index == null || index.Files.Count != index.Manifest.PageCount) return null;
            var urls = new List<string>(index.Files.Count);
            foreach (var file in index.Files)
            {
                var url = mediaServer.GetUrl(Path.Combine(directory, file));
                if (url == null) return null; // falta una página: mejor leer del servidor
                urls.Add(url);
            }
            return new OfflinePageSet(index.Manifest, urls);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    public Task DeleteAsync(int bookId)
    {
        if (!Directory.Exists(directory)) return Task.CompletedTask;
        foreach (var file in Directory.GetFiles(directory, $"pages_{bookId}_*").Append(IndexPath(bookId)))
        {
            try { if (File.Exists(file)) File.Delete(file); }
            catch (IOException ignored) { ClientLog.Swallowed(ignored, "Borrar las páginas guardadas"); }
            catch (UnauthorizedAccessException ignored) { ClientLog.Swallowed(ignored, "Borrar las páginas guardadas"); }
        }
        return Task.CompletedTask;
    }
}
