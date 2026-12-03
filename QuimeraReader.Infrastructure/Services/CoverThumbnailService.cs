using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace QuimeraReader.Infrastructure.Services;

/// <summary>
/// Miniaturas de portada (WebP; JPEG si el codificador WebP no está disponible) generadas una vez y guardadas en disco.
/// El nombre incluye la versión de la portada, así que una portada nueva genera archivos nuevos y los viejos se borran.
/// Ruta: {cacheDir}/{id/1000:D3}/{id}-{version}-{ancho}.webp
/// </summary>
public sealed class CoverThumbnailService
{
    private const int WebpQuality = 80;
    private const int JpegQuality = 82;

    private readonly string _cacheDir;
    private readonly ILogger<CoverThumbnailService> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _inflight = new();
    // Decodificar portadas de 1000 px usa CPU y memoria: pocas a la vez aunque la grilla pida 60 de golpe
    private readonly SemaphoreSlim _gate = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));

    public CoverThumbnailService(string cacheDir, ILogger<CoverThumbnailService> logger)
    {
        _cacheDir = cacheDir;
        _logger = logger;
    }

    public string CacheDir => _cacheDir;

    private string BookDir(int bookId) => Path.Combine(_cacheDir, (bookId / 1000).ToString("D3"));

    private string BaseName(int bookId, long version, int width) => $"{bookId}-{version}-{width}";

    /// <summary>La miniatura ya generada, sin tocar la base de datos ni la portada original (camino rápido).</summary>
    public string? TryGetCached(int bookId, long version, int width)
    {
        var basePath = Path.Combine(BookDir(bookId), BaseName(bookId, version, width));
        if (File.Exists(basePath + ".webp")) return basePath + ".webp";
        if (File.Exists(basePath + ".jpg")) return basePath + ".jpg";
        return null;
    }

    /// <summary>
    /// Devuelve la miniatura, generándola desde <paramref name="sourcePath"/> si hace falta.
    /// Null si la portada original no se puede decodificar (quien llama sirve la original).
    /// </summary>
    public Task<string?> GetOrCreateAsync(int bookId, long version, int width, string sourcePath, CancellationToken cancellationToken = default)
    {
        var cached = TryGetCached(bookId, version, width);
        if (cached != null) return Task.FromResult<string?>(cached);

        // Varias peticiones simultáneas de la misma miniatura esperan a una sola generación
        var key = BaseName(bookId, version, width);
        var lazy = _inflight.GetOrAdd(key, _ => new Lazy<Task<string?>>(() => GenerateAsync(bookId, version, width, sourcePath)));
        return lazy.Value.WaitAsync(cancellationToken);
    }

    private async Task<string?> GenerateAsync(int bookId, long version, int width, string sourcePath)
    {
        var key = BaseName(bookId, version, width);
        await _gate.WaitAsync();
        try
        {
            var cached = TryGetCached(bookId, version, width);
            if (cached != null) return cached;

            var source = await File.ReadAllBytesAsync(sourcePath);
            var thumb = CreateThumbnail(source, width);
            if (thumb == null) return null;

            var dir = BookDir(bookId);
            Directory.CreateDirectory(dir);
            DeleteStaleVersions(dir, bookId, version);

            var target = Path.Combine(dir, key + thumb.Value.Extension);
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temp, thumb.Value.Bytes);
            File.Move(temp, target, overwrite: true);
            return target;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo generar la miniatura {Width}px de la portada del libro {BookId}", width, bookId);
            return null;
        }
        finally
        {
            _gate.Release();
            _inflight.TryRemove(key, out _);
        }
    }

    /// <summary>Borra miniaturas de versiones anteriores de la portada de este libro.</summary>
    private static void DeleteStaleVersions(string dir, int bookId, long version)
    {
        var current = $"{bookId}-{version}-";
        foreach (var file in Directory.EnumerateFiles(dir, $"{bookId}-*"))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith(current, StringComparison.Ordinal)) continue;
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Reduce la imagen a <paramref name="width"/> px de ancho (nunca la amplía) y la codifica en WebP, o JPEG si no se puede.
    /// Null si los bytes no son una imagen decodificable.
    /// </summary>
    public static (byte[] Bytes, string Extension, int Width, int Height)? CreateThumbnail(byte[] source, int width)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));

        using var data = SKData.CreateCopy(source);
        using var codec = SKCodec.Create(data);
        if (codec == null) return null;

        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0) return null;

        int targetWidth = Math.Min(width, info.Width);
        int targetHeight = Math.Max(1, (int)Math.Round(info.Height * (double)targetWidth / info.Width));

        // JPEG se puede decodificar ya reducido (1/2, 1/4, 1/8): mucho más rápido y con menos memoria que decodificar entero
        var decodeSize = codec.GetScaledDimensions((float)targetWidth / info.Width);
        if (decodeSize.Width < targetWidth || decodeSize.Height < targetHeight) decodeSize = info.Size;

        var decodeInfo = new SKImageInfo(decodeSize.Width, decodeSize.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, decoded.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;

        using var resized = decoded.Width == targetWidth && decoded.Height == targetHeight
            ? decoded.Copy()
            : decoded.Resize(new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul),
                new SKSamplingOptions(SKCubicResampler.Mitchell));
        if (resized == null) return null;

        using var image = SKImage.FromBitmap(resized);
        using var webp = image.Encode(SKEncodedImageFormat.Webp, WebpQuality);
        if (webp != null && webp.Size > 0) return (webp.ToArray(), ".webp", targetWidth, targetHeight);

        // JPEG no tiene transparencia: se aplana sobre negro (igual que se vería sobre el fondo oscuro de la app)
        using var surface = SKSurface.Create(new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Black);
        surface.Canvas.DrawImage(image, 0, 0);
        using var flat = surface.Snapshot();
        using var jpeg = flat.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
        return jpeg == null ? null : (jpeg.ToArray(), ".jpg", targetWidth, targetHeight);
    }
}
