namespace QuimeraReader.Plugins.Comics;

/// <summary>CBZ (zip), CBR (rar) y CB7 (7z): una imagen por página, en orden natural de nombre.</summary>
public sealed class ComicBookFormatHandler : IBookFormatHandler
{
    public const string Id = "comic";

    private readonly string _cacheRoot;

    /// <param name="cacheRoot">
    /// Dónde se descomprimen una sola vez los archivos "sólidos" (RAR sólido, 7z), en los que leer una página suelta
    /// obliga a descomprimir todo lo anterior. Por defecto, una carpeta en el temporal del sistema.
    /// </param>
    public ComicBookFormatHandler(string? cacheRoot = null)
    {
        _cacheRoot = cacheRoot ?? Path.Combine(Path.GetTempPath(), "quimera-comics");
    }

    public string FormatId => Id;

    public IReadOnlyCollection<string> Extensions { get; } = [".cbz", ".cbr", ".cb7"];

    public ReaderKind ReaderKind => ReaderKind.Pages;

    // Las apps guardan las páginas para leer sin conexión (contrato 1.3).
    public OfflineMode Offline => OfflineMode.Pages;

    public Task<BookFileMetadata> ReadMetadataAsync(string path, CancellationToken cancellationToken = default) =>
        ReadMetadataAsync(path, null, cancellationToken);

    /// <summary>
    /// Sin ComicInfo.xml (o sin serie en él), la serie y el número salen del nombre del archivo: "Invencible #14-19.cbr"
    /// queda en la saga «Invencible», número 14. El tipo de obra y si el número es de tomo o de capítulo los decide
    /// <see cref="ComicClassifier"/> con todas las pistas del archivo.
    /// </summary>
    public Task<BookFileMetadata> ReadMetadataAsync(string path, string? originalFileName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fileName = originalFileName ?? Path.GetFileName(path);
        var (metadata, info, sizes) = ReadArchiveMetadata(path);
        var found = ComicClassifier.Classify(info, fileName, metadata.PageCount ?? 0, sizes);

        metadata = metadata with
        {
            Categories = metadata.Categories.Concat(found.Categories).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };
        if (metadata.SeriesName != null)
        {
            // En un cómic asiático Volume es el tomo, no la etapa: el capítulo 12 del tomo 2 es de «Naruto», no de
            // «Naruto Vol. 2»
            var series = found.IsAsian ? info!.Series ?? info.AlternateSeries! : metadata.SeriesName;
            return Task.FromResult(metadata with
            {
                SeriesName = series,
                Title = info!.Title ?? info.NumberedTitle(series, found.Unit),
                SeriesNumberUnit = found.Unit,
            });
        }
        var parsed = ComicFileName.Parse(fileName);
        return Task.FromResult(parsed?.Number != null
            ? metadata with { SeriesName = parsed.Series, SeriesVolume = parsed.Number, SeriesVolumeEnd = parsed.NumberEnd, SeriesNumberUnit = found.Unit }
            : metadata);
    }

    private (BookFileMetadata Metadata, ComicInfo? Info, IReadOnlyCollection<(int Width, int Height)> Sizes) ReadArchiveMetadata(string path)
    {
        using var archive = ComicArchive.Open(path, _cacheRoot);
        if (archive.PageCount == 0) throw new InvalidDataException($"'{Path.GetFileName(path)}' no contiene imágenes");

        var sizes = new List<(int Width, int Height)>();
        var (xml, cover) = archive.ReadForImport(0, sizes);
        var info = xml != null ? ComicInfo.Parse(xml) : null;
        // ComicInfo.xml puede marcar otra página como portada (p. ej. la 0 es una página de créditos)
        if (info?.CoverPageIndex is { } coverIndex && coverIndex > 0 && coverIndex < archive.PageCount)
            cover = archive.ReadForImport(coverIndex).Page ?? cover;

        var metadata = (info?.ToMetadata() ?? new BookFileMetadata()) with
        {
            PageCount = archive.PageCount,
            CoverImage = cover,
        };
        return (metadata, info, sizes);
    }

    public IPageSource OpenPages(string path) => ComicArchive.Open(path, _cacheRoot);
}
