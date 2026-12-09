using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using QuimeraReader.API.Security;
using QuimeraReader.Application.Common;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace QuimeraReader.API.Controllers;

[ApiController]
[Route("api/media")]
public class MediaController : ControllerBase
{
    private readonly AppDbContext _dbContext;
    private readonly MediaPackagerService _packagerService;

    public MediaController(AppDbContext dbContext, MediaPackagerService packagerService)
    {
        _dbContext = dbContext;
        _packagerService = packagerService;
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("books/{id}/package")]
    public async Task<IActionResult> GetPackage(int id, [FromQuery] string format)
    {
        var book = await _dbContext.Books
            .Include(b => b.AudioTracks)
            .FirstOrDefaultAsync(b => b.Id == id);
        if (book == null) return NotFound();

        if (format == "audiobook" || format == "readaloud")
        {
            var zipStream = await _packagerService.CreateAudiobookPackageAsync(book);
            return File(zipStream, "application/zip", $"{book.Title}.drb");
        }
        
        var resolvedEpub = await GetResolvedPathAsync(book.EpubFilePath);
        if (resolvedEpub == null) return NotFound();

        return PhysicalFile(resolvedEpub, "application/epub+zip", enableRangeProcessing: true);
    }

    private async Task<string?> GetResolvedPathAsync(string? originalPath)
    {
        if (string.IsNullOrEmpty(originalPath)) return null;
        if (System.IO.File.Exists(originalPath)) return originalPath;
        return LibraryPathResolver.Resolve(originalPath, await GetLibraryRootAsync());
    }

    private Task<string?> GetLibraryRootAsync() =>
        _dbContext.SystemSettings.Where(s => s.Key == "LibraryRootPath").Select(s => s.Value).FirstOrDefaultAsync();

    /// <summary>La portada que trae el propio EPUB, para ofrecerla en el editor aunque se haya reemplazado.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("books/{id}/epub-cover")]
    public async Task<IActionResult> GetEpubCover(int id, [FromServices] CoverSearchService coverSearch)
    {
        var book = await _dbContext.Books.FindAsync(id);
        if (book == null) return NotFound();

        var bytes = await coverSearch.ReadEpubCoverAsync(book);
        if (!CoverRepairService.IsImage(bytes)) return NotFound();
        var mime = CoverRepairService.ImageExtension(bytes!) switch { ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", _ => "image/jpeg" };
        return File(bytes!, mime);
    }

    /// <summary>
    /// Portada del libro. Con <paramref name="w"/> (200, 300 o 600) devuelve una miniatura WebP generada una vez y
    /// cacheada en disco; sin él, la original. Si <paramref name="v"/> coincide con la versión actual de la portada la
    /// respuesta es inmutable (un año): una portada nueva cambia la versión y por tanto la URL.
    /// Nunca abre el EPUB dentro de la petición: si la portada no está en disco se encola su reparación y se responde 404.
    /// </summary>
    [Authorize(Policy = Policies.Reader)]
    [HttpGet("books/{id}/cover")]
    public async Task<IActionResult> GetCover(int id, [FromQuery] long? v, [FromQuery] int? w,
        [FromServices] CoverThumbnailService thumbnails, [FromServices] CoverRepairQueue repairQueue,
        [FromServices] CoverRepairService coverRepair, CancellationToken cancellationToken)
    {
        if (w is int requestedWidth && !CoverUrls.IsAllowedWidth(requestedWidth))
        {
            Response.Headers.CacheControl = "no-store";
            return BadRequest($"Anchos permitidos: {string.Join(", ", CoverUrls.ThumbnailWidths)}");
        }

        // Camino rápido: miniatura ya generada para esta versión, sin tocar la base de datos
        if (v is long requestedVersion && w is int width && thumbnails.TryGetCached(id, requestedVersion, width) is string cachedThumb)
        {
            return CoverFile(cachedThumb, immutable: true);
        }

        var book = await _dbContext.Books.AsNoTracking()
            .Where(b => b.Id == id)
            .Select(b => new { b.CoverImagePath, b.CoverVersion })
            .FirstOrDefaultAsync(cancellationToken);
        if (book == null || string.IsNullOrEmpty(book.CoverImagePath)) return NoCover();

        var version = book.CoverVersion;
        var resolvedPath = await GetResolvedPathAsync(book.CoverImagePath);
        if (resolvedPath == null)
        {
            if (book.CoverImagePath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                // Portada externa: se descarga una vez y se guarda en la biblioteca (antes se redirigía al servicio externo)
                var tracked = await _dbContext.Books.FirstAsync(b => b.Id == id, cancellationToken);
                if (await coverRepair.CacheExternalAsync(tracked, await GetLibraryRootAsync(), cancellationToken))
                {
                    await _dbContext.SaveChangesAsync(cancellationToken);
                    resolvedPath = tracked.CoverImagePath;
                    version = tracked.CoverVersion;
                }
            }
            else
            {
                repairQueue.TryEnqueue(id);
            }
        }
        if (resolvedPath == null) return NoCover();

        if (w is int thumbWidth && await thumbnails.GetOrCreateAsync(id, version, thumbWidth, resolvedPath, cancellationToken) is string thumb)
        {
            resolvedPath = thumb;
        }
        return CoverFile(resolvedPath, immutable: v == version);
    }

    /// <summary>404 que nadie debe cachear: la portada puede aparecer en cuanto termine su reparación.</summary>
    private NotFoundResult NoCover()
    {
        Response.Headers.CacheControl = "no-store";
        return NotFound();
    }

    private IActionResult CoverFile(string path, bool immutable)
    {
        // Contenido con sesión: solo en la caché del navegador, nunca en proxies compartidos
        Response.Headers.CacheControl = immutable ? "private, max-age=31536000, immutable" : "private, no-cache";
        return CachedPhysicalFile(path, GetMimeType(path), enableRangeProcessing: false);
    }

    /// <summary>
    /// Archivo con ETag y Last-Modified (fecha + tamaño), para que el navegador revalide con un 304 en vez de volver a
    /// descargarlo. PhysicalFile resuelve If-None-Match/If-Modified-Since y los rangos.
    /// </summary>
    private PhysicalFileResult CachedPhysicalFile(string path, string mimeType, bool enableRangeProcessing)
    {
        var info = new FileInfo(path);
        var lastModified = new DateTimeOffset(info.LastWriteTimeUtc);
        var etag = new EntityTagHeaderValue($"\"{info.LastWriteTimeUtc.Ticks:x}-{info.Length:x}\"");
        return PhysicalFile(path, mimeType, lastModified, etag, enableRangeProcessing);
    }

    /// <summary>EPUB y audio: el navegador los reutiliza una hora sin preguntar y después revalida con el ETag.</summary>
    private PhysicalFileResult MediaFile(string path, string mimeType)
    {
        Response.Headers.CacheControl = "private, max-age=3600";
        return CachedPhysicalFile(path, mimeType, enableRangeProcessing: true);
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("books/{id}/file.epub")]
    [HttpHead("books/{id}/file.epub")]
    public async Task<IActionResult> GetEpub(int id)
    {
        var epubPath = await _dbContext.Books.AsNoTracking().Where(b => b.Id == id).Select(b => b.EpubFilePath).FirstOrDefaultAsync();
        if (epubPath == null) return NotFound();

        var resolvedPath = await GetResolvedPathAsync(epubPath);
        if (resolvedPath == null) return NotFound();

        // Un libro de formato de plugin (.cbz…) se entrega tal cual, sin hacerlo pasar por EPUB
        var mime = Path.GetExtension(resolvedPath).Equals(".epub", StringComparison.OrdinalIgnoreCase) ? "application/epub+zip" : "application/octet-stream";
        return MediaFile(resolvedPath, mime);
    }

    /// <summary>Páginas de un libro de imágenes (formato de plugin con ReaderKind.Pages, p. ej. un cómic).</summary>
    /// <summary>Flow: "paged", "continuous" (cascada) o null si el archivo no lo indica.</summary>
    public sealed record PageManifestDto(string Format, int PageCount, string Direction, string? Flow);

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("books/{id}/pages")]
    public async Task<ActionResult<PageManifestDto>> GetPages(int id, [FromServices] BookFormatRegistry formats)
    {
        var (handler, path) = await FindPagedBookAsync(id, formats);
        if (handler == null || path == null) return NotFound();

        using var pages = handler.OpenPages(path);
        Response.Headers.CacheControl = "private, no-cache";
        return new PageManifestDto(handler.FormatId, pages.PageCount,
            pages.Direction == QuimeraReader.Plugins.ReadingDirection.RightToLeft ? "rtl" : "ltr",
            pages.Flow switch
            {
                QuimeraReader.Plugins.PageFlow.Paged => "paged",
                QuimeraReader.Plugins.PageFlow.Continuous => "continuous",
                _ => null,
            });
    }

    /// <summary>
    /// Imagen de la página <paramref name="index"/> (desde 0). Las páginas no cambian mientras no cambie el archivo:
    /// el ETag sale del archivo y el navegador las guarda un día sin preguntar.
    /// </summary>
    [Authorize(Policy = Policies.Reader)]
    [HttpGet("books/{id}/pages/{index:int}")]
    public async Task<IActionResult> GetPage(int id, int index, [FromServices] BookFormatRegistry formats)
    {
        var (handler, path) = await FindPagedBookAsync(id, formats);
        if (handler == null || path == null) return NotFound();

        var info = new FileInfo(path);
        var etag = new EntityTagHeaderValue($"\"{info.LastWriteTimeUtc.Ticks:x}-{info.Length:x}-{index}\"");
        Response.Headers.CacheControl = "private, max-age=86400";

        using var pages = handler.OpenPages(path);
        if (index < 0 || index >= pages.PageCount) return NotFound();
        // OpenPage devuelve una copia (memoria o archivo de caché) que sobrevive al cierre del archivo
        var (content, contentType) = pages.OpenPage(index);
        return File(content, contentType, new DateTimeOffset(info.LastWriteTimeUtc), etag);
    }

    /// <summary>
    /// La página que las apps guardan para leer sin conexión. Solo si el plugin del formato lo permite
    /// (<c>IBookFormatHandler.Offline</c>), y la entrega el plugin (<c>IPageSource.OpenOfflinePage</c>), que puede
    /// darla distinta de la que se lee en línea.
    /// </summary>
    [Authorize(Policy = Policies.Reader)]
    [HttpGet("books/{id}/offline-pages/{index:int}")]
    public async Task<IActionResult> GetOfflinePage(int id, int index, [FromServices] BookFormatRegistry formats)
    {
        var (handler, path) = await FindPagedBookAsync(id, formats);
        if (handler == null || path == null || BookFormatRegistry.OfflineName(handler) != "pages") return NotFound();

        Response.Headers.CacheControl = "private, no-store";
        using var pages = handler.OpenPages(path);
        if (index < 0 || index >= pages.PageCount) return NotFound();
        var (content, contentType) = pages.OpenOfflinePage(index);
        return File(content, contentType);
    }

    private async Task<(QuimeraReader.Plugins.IBookFormatHandler? Handler, string? Path)> FindPagedBookAsync(int id, BookFormatRegistry formats)
    {
        var filePath = await _dbContext.Books.AsNoTracking().Where(b => b.Id == id).Select(b => b.EpubFilePath).FirstOrDefaultAsync();
        var handler = formats.Find(filePath);
        if (handler == null || handler.ReaderKind != QuimeraReader.Plugins.ReaderKind.Pages) return (null, null);
        return (handler, await GetResolvedPathAsync(filePath));
    }

    // HEAD además de GET: los reproductores consultan tamaño y tipo antes de pedir rangos. Sin [HttpHead] la petición
    // no encontraba ruta y acababa en el fallback de la SPA (devolvía el HTML de la app con 200).
    [Authorize(Policy = Policies.Reader)]
    [HttpGet("books/{id}/tracks/{trackNumber}")]
    [HttpHead("books/{id}/tracks/{trackNumber}")]
    public async Task<IActionResult> GetAudioTrack(int id, int trackNumber)
    {
        var book = await _dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == id);
        if (book == null) return NotFound();

        var audioTrack = book.AudioTracks.FirstOrDefault(t => t.TrackNumber == trackNumber);
        var audioFilePath = audioTrack?.FilePath;

        var resolvedPath = await GetResolvedPathAsync(audioFilePath);
        if (resolvedPath == null) return NotFound();

        return MediaFile(resolvedPath, GetMimeType(resolvedPath));
    }

    // Escucha previa de una pista ya asignada por su Id (pantalla "Administrar Audios"): no toca el progreso del libro
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("audio-tracks/{trackId}")]
    [HttpHead("audio-tracks/{trackId}")]
    public async Task<IActionResult> GetAudioTrackById(int trackId)
    {
        var track = await _dbContext.BookAudioTracks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == trackId);
        if (track == null) return NotFound();

        var resolvedPath = await GetResolvedPathAsync(track.FilePath);
        if (resolvedPath == null) return NotFound();

        return MediaFile(resolvedPath, GetMimeType(resolvedPath));
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("books/{id}/audio")]
    [HttpHead("books/{id}/audio")]
    public async Task<IActionResult> GetAudio(int id)
    {
        var book = await _dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == id);
        if (book == null) return NotFound();

        var audioTrack = book.AudioTracks.OrderBy(t => t.TrackNumber).FirstOrDefault();
        var audioFilePath = audioTrack?.FilePath;

        var resolvedPath = await GetResolvedPathAsync(audioFilePath);
        if (resolvedPath == null) return NotFound();

        // MediaFile activa los rangos: imprescindible para el streaming de audio (206 Partial Content)
        return MediaFile(resolvedPath, GetMimeType(resolvedPath));
    }

    private string GetMimeType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".m4b" or ".m4a" => "audio/mp4",
            _ => "application/octet-stream"
        };
    }
}
