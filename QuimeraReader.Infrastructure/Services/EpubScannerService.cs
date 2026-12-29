using QuimeraReader.Application.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using VersOne.Epub;
using QuimeraReader.Domain.Common;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Domain.Interfaces;
using QuimeraReader.Infrastructure.Providers;

namespace QuimeraReader.Infrastructure.Services;

public class EpubScannerService : QuimeraReader.Application.Interfaces.IEpubScannerService
{
    private readonly IEnumerable<IMetadataProvider> _providers;
    private readonly HttpClient _httpClient;
    private readonly AppDbContext _dbContext;
    private readonly AudioAlignmentQueue _queue;
    private readonly ILogger<EpubScannerService> _logger;
    private readonly BookFormatRegistry _formats;

    /// <summary>Resultado del último ScanEpubAsync: Imported, Duplicate (se ignoró) o Relinked (recuperó un libro sin archivo).</summary>
    public string LastScanOutcome { get; private set; } = "";
    private static readonly SemaphoreSlim _scanLock = new(1, 1);

    public EpubScannerService(IEnumerable<IMetadataProvider> providers, HttpClient httpClient, AppDbContext dbContext, AudioAlignmentQueue queue, ILogger<EpubScannerService> logger,
        BookFormatRegistry? formats = null)
    {
        _providers = providers;
        _httpClient = httpClient;
        _dbContext = dbContext;
        _queue = queue;
        _logger = logger;
        _formats = formats ?? new BookFormatRegistry([]);
    }

    /// <summary>
    /// Importa un libro: un EPUB o cualquier formato de plugin (<see cref="BookFormatRegistry"/>). Los formatos de
    /// plugin pasan por el mismo flujo (duplicados, caché de metadatos, organización en la biblioteca) con los metadatos
    /// que su <see cref="QuimeraReader.Plugins.IBookFormatHandler"/> lee del archivo.
    /// </summary>
    public async Task<Book> ScanEpubAsync(string sourceFilePath, string preferredProviderName, string? originalFileName = null, bool forceMove = false)
    {
        var formatHandler = _formats.Find(originalFileName ?? sourceFilePath) ?? _formats.Find(sourceFilePath);
        EpubBook? epubBook = null;
        QuimeraReader.Plugins.BookFileMetadata? fileMeta = null;
        // El nombre original importa: al subir un archivo, sourceFilePath es un temporal ("Invencible #14-19.cbr" → saga y número)
        if (formatHandler != null) fileMeta = await formatHandler.ReadMetadataAsync(sourceFilePath, originalFileName ?? Path.GetFileName(sourceFilePath));
        else epubBook = await EpubReader.ReadBookAsync(sourceFilePath);

        string? embeddedTitle = epubBook != null ? epubBook.Title : fileMeta!.Title;
        // Sin título incrustado: el nombre del archivo (un cómic sin ComicInfo.xml casi nunca trae otro)
        string? nameFallback = originalFileName ?? (formatHandler != null ? Path.GetFileName(sourceFilePath) : null);
        string bookTitle = string.IsNullOrWhiteSpace(embeddedTitle) && !string.IsNullOrWhiteSpace(nameFallback)
            ? Path.GetFileNameWithoutExtension(nameFallback)
            : (embeddedTitle ?? "Sin Título");
        List<string> embeddedAuthors = epubBook != null ? (epubBook.AuthorList ?? new List<string>()) : fileMeta!.Authors.ToList();
            
        // El mismo archivo (mismo hash) es el mismo libro aunque venga de otra ruta: si ya lo tenemos con su
        // archivo no se toca; si su archivo se perdió, se vuelve a enlazar a este.
        string contentHash = await BookFingerprint.ComputeAsync(sourceFilePath);
        var settingsForRoot = await _dbContext.SystemSettings.Where(s => s.Key == "LibraryRootPath").Select(s => s.Value).FirstOrDefaultAsync();
        var sameFile = await _dbContext.Books
            .Include(b => b.Authors).ThenInclude(ba => ba.Author)
            .Include(b => b.Categories).ThenInclude(bc => bc.Category)
            .Where(b => b.ContentHash == contentHash)
            .OrderBy(b => b.Id)
            .ToListAsync();
        var present = sameFile.FirstOrDefault(b => LibraryPathResolver.Resolve(b.EpubFilePath, settingsForRoot) != null);
        if (present != null)
        {
            LastScanOutcome = "Duplicate";
            return present;
        }

        // Si no, el mismo título solo es el mismo libro si comparte algún autor (antes bastaba el título y se mezclaban ediciones y obras distintas)
        var epubAuthors = embeddedAuthors.Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
        var book = sameFile.FirstOrDefault();
        if (book == null)
        {
            var sameTitle = await _dbContext.Books
                .Include(b => b.Authors).ThenInclude(ba => ba.Author)
                .Include(b => b.Categories).ThenInclude(bc => bc.Category)
                .Where(b => b.Title == bookTitle)
                .OrderBy(b => b.Id)
                .ToListAsync();
            var candidates = sameTitle.Where(b => epubAuthors.Count == 0 || b.Authors.Count == 0
                                                  || b.Authors.Any(ba => ba.Author != null && epubAuthors.Contains(ba.Author.Name, StringComparer.OrdinalIgnoreCase)))
                                      .ToList();
            // Preferir uno cuyo archivo se perdió: este EPUB lo recupera
            book = candidates.FirstOrDefault(b => LibraryPathResolver.Resolve(b.EpubFilePath, settingsForRoot) == null) ?? candidates.FirstOrDefault();
        }

        if (book != null && book.Id != 0 && LibraryPathResolver.Resolve(book.EpubFilePath, settingsForRoot) == null)
        {
            LastScanOutcome = "Relinked";
            // Este archivo pasa a ser el origen del libro recuperado
            book.SourceFilePath = null;
        }
        else if (book != null && book.Id != 0)
        {
            // Mismo libro con su archivo en su sitio: otra copia (p. ej. el torrent la volvió a bajar), se ignora
            LastScanOutcome = "Duplicate";
            return book;
        }
        else
        {
            LastScanOutcome = "Imported";
        }
        book ??= new Book { Title = bookTitle };
        book.ContentHash ??= contentHash;

        // Este EPUB ya estuvo en la biblioteca (p. ej. antes de vaciarla): se reutilizan sus metadatos, con las
        // correcciones a mano, en vez de volver a consultar los servicios externos
        var cached = book.Id == 0 ? await MetadataCacheService.FindAsync(_dbContext, contentHash) : null;
        if (cached != null)
        {
            book.Title = cached.Title;
            book.Description = DescriptionText.Clean(cached.Description);
            book.AverageRating ??= cached.AverageRating;
            book.TotalPages ??= cached.TotalPages;
            foreach (var authorName in MetadataCacheService.Split(cached.Authors))
            {
                var author = _dbContext.ChangeTracker.Entries<Author>().Select(e => e.Entity).FirstOrDefault(a => a.Name == authorName)
                             ?? await _dbContext.Authors.FirstOrDefaultAsync(a => a.Name == authorName);
                if (author == null)
                {
                    author = new Author { Name = authorName, FileAs = authorName };
                    _dbContext.Authors.Add(author);
                }
                book.Authors.Add(new BookAuthor { Author = author });
            }
            foreach (var catName in MetadataCacheService.Split(cached.Categories))
            {
                var category = _dbContext.ChangeTracker.Entries<Category>().Select(e => e.Entity).FirstOrDefault(c => c.Name == catName)
                               ?? await _dbContext.Set<Category>().FirstOrDefaultAsync(c => c.Name == catName);
                if (category == null)
                {
                    category = new Category { Name = catName, IsUserGenerated = false };
                    _dbContext.Add(category);
                }
                book.Categories.Add(new BookCategory { Category = category });
            }
            if (!string.IsNullOrWhiteSpace(cached.SeriesName))
            {
                book.Series = await SeriesAssigner.FindOrCreateAsync(_dbContext, cached.SeriesName);
                book.SeriesVolume = cached.SeriesVolume;
                // Una caché anterior a las unidades no la trae: vale la del archivo si el número es el mismo
                book.SeriesNumberUnit = cached.SeriesNumberUnit
                    ?? (fileMeta?.SeriesVolume == cached.SeriesVolume && fileMeta != null ? PluginMetadataContext.Stored(fileMeta.SeriesNumberUnit) : null);
            }
            _logger.LogInformation("Metadatos de '{Title}' reutilizados de la caché (sin consultar servicios externos)", book.Title);
        }

        // Evitamos duplicar autores ya existentes
        if (cached == null)
        {
            foreach (var authorName in embeddedAuthors)
            {
                if (!book.Authors.Any(a => a.Author != null && a.Author.Name == authorName))
                {
                    var existingAuthor = await _dbContext.Authors.FirstOrDefaultAsync(a => a.Name == authorName);
                    if (existingAuthor == null)
                    {
                        existingAuthor = new Author { Name = authorName, FileAs = authorName };
                        _dbContext.Authors.Add(existingAuthor);
                    }
                    book.Authors.Add(new BookAuthor { Author = existingAuthor });
                }
            }
        }

        var settingsDict = await _dbContext.SystemSettings
            .ToDictionaryAsync(s => s.Key, s => s.Value);

        List<string> extractedIsbns = new();
        if (fileMeta != null)
        {
            await ApplyFileMetadataAsync(book, fileMeta, cached == null);
            extractedIsbns = fileMeta.Isbns.ToList();
        }
        if (epubBook?.Schema?.Package?.Metadata?.Identifiers != null)
        {
            foreach (var id in epubBook.Schema.Package.Metadata.Identifiers)
            {
                var val = id.Identifier ?? "";
                
                // Si el esquema dice explícitamente ISBN
                if (id.Scheme != null && id.Scheme.Equals("ISBN", StringComparison.OrdinalIgnoreCase))
                {
                    extractedIsbns.Add(val);
                    continue;
                }
                
                // Si el ID contiene "isbn" en alguna parte
                if (id.Id != null && id.Id.Contains("isbn", StringComparison.OrdinalIgnoreCase))
                {
                    extractedIsbns.Add(val);
                    continue;
                }

                // Intentar deducir si es un ISBN13 o ISBN10 por formato numérico
                var numericOnly = new string(val.Where(c => char.IsDigit(c) || c == 'X' || c == 'x').ToArray());
                if (numericOnly.Length == 13 && (numericOnly.StartsWith("978") || numericOnly.StartsWith("979")))
                {
                    extractedIsbns.Add(numericOnly);
                    continue;
                }
                if (numericOnly.Length == 10 && (val.Contains("urn:isbn:") || val.StartsWith("ISBN", StringComparison.OrdinalIgnoreCase)))
                {
                    extractedIsbns.Add(numericOnly);
                    continue;
                }
            }

            // Limpiar prefijos y obtener valores únicos
            var uniqueIsbns = extractedIsbns
                .Select(i => i.Replace("urn:isbn:", "", StringComparison.OrdinalIgnoreCase).Trim())
                .Where(i => !string.IsNullOrWhiteSpace(i))
                .Distinct()
                .ToList();
            
            if (uniqueIsbns.Any())
            {
                book.Isbn = uniqueIsbns.First(); // Guardamos el primero en la DB para referencia visual
                extractedIsbns = uniqueIsbns;
            }
        }

        // Extraer la sinopsis directamente del EPUB (dc:description)
        if (string.IsNullOrWhiteSpace(book.Description) && epubBook?.Schema?.Package?.Metadata?.Descriptions != null)
        {
            var epubDescription = epubBook.Schema.Package.Metadata.Descriptions.FirstOrDefault()?.Description;
            if (!string.IsNullOrWhiteSpace(epubDescription))
            {
                // Limpiar etiquetas HTML y decodificar entidades (&#160;, &amp;…)
                book.Description = DescriptionText.Clean(epubDescription);
                _logger.LogInformation("Sinopsis extraída directamente del EPUB para '{Title}'", book.Title);
            }
        }

        // Extraer categorías/subjects directamente del EPUB (dc:subject)
        if (cached == null && epubBook?.Schema?.Package?.Metadata?.Subjects != null)
        {
            foreach (var subjectRaw in epubBook.Schema.Package.Metadata.Subjects)
            {
                if (string.IsNullOrWhiteSpace(subjectRaw?.Subject)) continue;
                // Algunos EPUBs ponen "Novela, Fantástico" en un solo subject, separado por comas
                var parts = subjectRaw.Subject.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var catName in parts)
                {
                    if (string.IsNullOrWhiteSpace(catName)) continue;
                    if (book.Categories.Any(c => c.Category?.Name == catName)) continue;

                    var category = _dbContext.ChangeTracker.Entries<Category>()
                        .Select(e => e.Entity)
                        .FirstOrDefault(c => c.Name == catName)
                        ?? await _dbContext.Set<Category>().FirstOrDefaultAsync(c => c.Name == catName);

                    if (category == null)
                    {
                        category = new Category { Name = catName, IsUserGenerated = false };
                        _dbContext.Add(category);
                    }
                    book.Categories.Add(new BookCategory { Category = category });
                }
            }
            if (book.Categories.Any())
            {
                _logger.LogInformation("Categorías extraídas del EPUB para '{Title}': {Categories}", 
                    book.Title, string.Join(", ", book.Categories.Select(c => c.Category?.Name)));
            }
        }

        // Saga declarada en el propio EPUB (calibre:series / belongs-to-collection). Antes no se leía y
        // ningún proveedor la rellenaba, así que nunca se creaban sagas.
        if (epubBook?.Schema?.Package?.Metadata?.MetaItems != null)
        {
            var seriesInfo = EpubSeriesParser.Parse(epubBook.Schema.Package.Metadata.MetaItems
                .Select(m => new EpubMeta(m.Name, m.Content, m.Id, m.Refines, m.Property)));
            if (seriesInfo != null && await SeriesAssigner.ApplyAsync(_dbContext, book, seriesInfo))
            {
                _logger.LogInformation("Saga extraída del EPUB para '{Title}': {Series} #{Volume}", book.Title, seriesInfo.Name, seriesInfo.Volume);
            }
        }

        bool hasTitle = !string.IsNullOrWhiteSpace(book.Title);
        bool hasAuthor = book.Authors.Any();
        bool hasSynopsis = !string.IsNullOrWhiteSpace(book.Description);
        bool hasCover = (epubBook?.CoverImage ?? fileMeta?.CoverImage) != null;

        var fallbackName = originalFileName ?? Path.GetFileNameWithoutExtension(sourceFilePath);
        var query = hasTitle ? book.Title : Path.GetFileNameWithoutExtension(fallbackName);
        var authorHint = book.Authors.FirstOrDefault()?.Author?.Name;
        
        // Con metadatos en caché no se consulta ningún servicio externo. Un formato de plugin usa los proveedores de su
        // plugin (los de libros, sin ISBN, daban a "Akira 3" la sinopsis y la portada de otra obra)
        var bookProviders = _formats.ProvidersFor(originalFileName ?? sourceFilePath,
            new PluginMetadataContext(book.Title, book.Series?.Name, book.SeriesVolume, originalFileName ?? Path.GetFileName(sourceFilePath),
                book.Categories.Select(c => c.Category?.Name).OfType<string>().ToList(), book.SeriesNumberUnit),
            _providers, _logger);
        var orderedProviders = cached != null
            ? Enumerable.Empty<IMetadataProvider>()
            : bookProviders.OrderByDescending(p => p.ProviderName == preferredProviderName);

        BookMetadata? metadata = null;
        foreach (var provider in orderedProviders)
        {
            _logger.LogInformation("Buscando metadatos en {Provider} para '{Title}' (Autor: {AuthorHint}, ISBNs: {Isbns})", 
                provider.ProviderName, query, authorHint ?? "N/A", extractedIsbns.Any() ? string.Join(",", extractedIsbns) : "Ninguno");
                
            metadata = await provider.GetMetadataAsync(query, isbns: extractedIsbns, settings: settingsDict, authorHint: authorHint);
            metadata = RejectIfOtherAuthor(metadata, authorHint, provider.ProviderName, query);

            if (metadata != null)
            {
                _logger.LogInformation("Metadatos obtenidos de {ProviderName} para '{Title}' (Rating: {HasRating})", 
                    provider.ProviderName, book.Title, metadata.AverageRating.HasValue);
                break;
            }
        }
        
        if (metadata == null)
        {
            _logger.LogWarning("Ningún proveedor devolvió metadatos para '{Title}'", book.Title);
        }

        byte[]? apiCoverBytes = null;
        if (cached != null)
        {
            if (!string.IsNullOrWhiteSpace(cached.Isbn)) book.Isbn = cached.Isbn;
            apiCoverBytes = await MetadataCacheService.ReadCoverAsync(cached, settingsDict.GetValueOrDefault("LibraryRootPath"));
        }

        if (metadata != null)
        {
            if (string.IsNullOrWhiteSpace(book.Title) && !string.IsNullOrWhiteSpace(metadata.Title))
                book.Title = metadata.Title;

            if (string.IsNullOrWhiteSpace(book.Description) && !string.IsNullOrWhiteSpace(metadata.Synopsis))
                book.Description = DescriptionText.Clean(metadata.Synopsis);

            // Puntuación: la que más gente votó (de este proveedor o de Hardcover), no la del primero que responde
            RatingLookup.Apply(book, await RatingLookup.FindBestAsync(bookProviders, book.Title, authorHint, settingsDict, metadata));

            if (!book.Authors.Any() && metadata.Authors != null && metadata.Authors.Any())
            {
                foreach (var auth in metadata.Authors)
                {
                    var existingAuthor = await _dbContext.Authors.FirstOrDefaultAsync(a => a.Name == auth);
                    if (existingAuthor == null)
                    {
                        existingAuthor = new Author { Name = auth, FileAs = auth };
                        _dbContext.Authors.Add(existingAuthor);
                    }
                    book.Authors.Add(new BookAuthor { Author = existingAuthor });
                }
            }

            if (metadata.Categories != null && metadata.Categories.Any())
            {
                foreach (var catName in metadata.Categories)
                {
                    if (!book.Categories.Any(c => c.Category != null && c.Category.Name == catName))
                    {
                        var category = _dbContext.ChangeTracker.Entries<Category>()
                            .Select(e => e.Entity)
                            .FirstOrDefault(c => c.Name == catName) 
                            ?? await _dbContext.Set<Category>().FirstOrDefaultAsync(c => c.Name == catName);
                        
                        if (category == null)
                        {
                            category = new Category { Name = catName, IsUserGenerated = false };
                            _dbContext.Add(category);
                        }
                        book.Categories.Add(new BookCategory { Category = category });
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(metadata.SeriesName))
            {
                var seriesName = metadata.SeriesName;
                double? seriesVolume = null;
                
                var match = System.Text.RegularExpressions.Regex.Match(seriesName, @"(?:Vol\.|Book|#)\s*([\d\.]+)");
                if (match.Success && double.TryParse(match.Groups[1].Value, out double parsedVol))
                {
                    seriesVolume = parsedVol;
                }
                
                var series = _dbContext.ChangeTracker.Entries<Series>()
                    .Select(e => e.Entity)
                    .FirstOrDefault(s => s.Name == seriesName)
                    ?? await _dbContext.Set<Series>().FirstOrDefaultAsync(s => s.Name == seriesName);
                    
                if (series == null)
                {
                    series = new Series { Name = seriesName };
                    _dbContext.Add(series);
                }
                book.Series = series;
                book.SeriesVolume = seriesVolume;
            }

            // Universo del proveedor (p. ej. la editorial que da Comic Vine), si la saga o el libro no tienen
            await UniverseAssigner.ApplyAsync(_dbContext, book, metadata.Universe);

            // Quién dio los datos: la ficha del libro lo cita (Comic Vine lo exige en sus condiciones de uso)
            book.MetadataSource = metadata.Source;
            book.MetadataSourceUrl = metadata.SourceUrl;

            if (!string.IsNullOrWhiteSpace(metadata.CoverImageUri))
            {
                try
                {
                    apiCoverBytes = await RemoteImages.DownloadAsync(_httpClient, metadata.CoverImageUri);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Error descargando portada previa al enriquecimiento"); }
            }
        }

        // --- ORGANIZACION FÍSICA ---
        settingsDict.TryGetValue("LibraryRootPath", out var libraryRoot);
        if (string.IsNullOrWhiteSpace(libraryRoot)) libraryRoot = QuimeraReader.Application.Common.LibraryPathUtils.DefaultLibraryRoot;

        string mainAuthor = book.Authors.FirstOrDefault()?.Author.Name ?? "Unknown Author";
        string sagaName = book.Series?.Name;
        string volumeStr = book.SeriesVolume.HasValue ? $"Vol {book.SeriesVolume} - " : "";

        string safeAuthor = GetSafeFilename(mainAuthor);
        
        // Si el título sigue estando vacío, usamos el originalFileName o un nombre por defecto
        if (string.IsNullOrWhiteSpace(book.Title))
        {
            book.Title = originalFileName != null ? Path.GetFileNameWithoutExtension(originalFileName) : "Unknown Book";
        }
        string safeTitle = GetSafeFilename(book.Title);
        
        string targetDir = Path.Combine(libraryRoot, safeAuthor);
        if (!string.IsNullOrWhiteSpace(sagaName))
        {
            targetDir = Path.Combine(targetDir, GetSafeFilename(sagaName));
        }
        
        // Mover o crear Symlink basado en IngestionMode
        // El archivo conserva la extensión de su formato (.cbz…): de ella sale el formato del libro (BookFormatRegistry)
        string fileExtension = formatHandler != null
            ? FormatExtension(formatHandler, originalFileName, sourceFilePath)
            : ".epub";
        string bookSubDir = await FreeBookDirAsync(Path.Combine(targetDir, $"{volumeStr}{safeTitle}"), $"{safeTitle}{fileExtension}", book, sourceFilePath, contentHash);
        Directory.CreateDirectory(bookSubDir);
        string newEpubPath = Path.Combine(bookSubDir, $"{safeTitle}{fileExtension}");
        settingsDict.TryGetValue("IngestionMode", out var ingestionMode);
        if (forceMove) ingestionMode = "MoveAndOrganize";
        
        // No sobrescribir el origen de un libro ya existente con el de un EPUB duplicado:
        // hacerlo dejaba el archivo original "sin procesar" y provocaba un re-escaneo infinito cada 5 minutos.
        if (book.Id == 0 || string.IsNullOrEmpty(book.SourceFilePath))
        {
            book.SourceFilePath = sourceFilePath;
        }

        if (string.Equals(Path.GetFullPath(sourceFilePath), Path.GetFullPath(newEpubPath), StringComparison.OrdinalIgnoreCase))
        {
            book.EpubFilePath = newEpubPath;
        }
        else if (ingestionMode == "LeaveInPlace")
        {
            try
            {
                if (File.Exists(newEpubPath)) File.Delete(newEpubPath);
                File.CreateSymbolicLink(newEpubPath, sourceFilePath);
                book.EpubFilePath = newEpubPath;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error creando Symlink para {File}. En modo torrent NO se copiará el archivo para ahorrar espacio. Se guardará la ruta original.", sourceFilePath);
                // Si falla el symlink en Docker/Windows, no copiamos (evitamos duplicar 140k libros).
                // Guardamos la ruta original del torrent.
                book.EpubFilePath = sourceFilePath;
            }
        }
        else
        {
            if (File.Exists(newEpubPath)) File.Delete(newEpubPath); File.Copy(sourceFilePath, newEpubPath, overwrite: true);
            try { File.Delete(sourceFilePath); } catch (Exception ex) { _logger.LogWarning(ex, "No se pudo borrar el archivo original: {File}", sourceFilePath); }
            book.EpubFilePath = newEpubPath;
        }

        // Mover Audio (si existe)
        string sourceDir = Path.GetDirectoryName(sourceFilePath)!;
        string baseFileName = Path.GetFileNameWithoutExtension(sourceFilePath);
        string[] possibleAudioExtensions = { ".mp3", ".m4b", ".m4a" };
        
        bool hasAudio = false;
        foreach (var ext in possibleAudioExtensions)
        {
            string possibleAudioPath = Path.Combine(sourceDir, baseFileName + ext);
            if (File.Exists(possibleAudioPath))
            {
                string newAudioPath = Path.Combine(bookSubDir, $"{safeTitle}{ext}");
                // Un audio de verdad (no un enlace) que ya estaba ahí no se pisa
                if (new FileInfo(newAudioPath) is { Exists: true, LinkTarget: null }
                    && !string.Equals(Path.GetFullPath(possibleAudioPath), Path.GetFullPath(newAudioPath), StringComparison.OrdinalIgnoreCase))
                    newAudioPath = LibraryPathUtils.GetUniqueFilePath(bookSubDir, $"{safeTitle}{ext}");
                if (string.Equals(Path.GetFullPath(possibleAudioPath), Path.GetFullPath(newAudioPath), StringComparison.OrdinalIgnoreCase))
                {
                    hasAudio = true;
                }
                else if (ingestionMode == "LeaveInPlace")
                {
                    try
                    {
                        if (File.Exists(newAudioPath)) File.Delete(newAudioPath);
                        File.CreateSymbolicLink(newAudioPath, possibleAudioPath);
                        // keep same variable for next steps if needed
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error creando Symlink Audio. No se copiará el archivo. Se mantendrá la ruta original: {File}", possibleAudioPath);
                        newAudioPath = possibleAudioPath; // usar la ruta original del torrent
                    }
                    hasAudio = true;
                }
                else
                {
                    if (File.Exists(newAudioPath)) File.Delete(newAudioPath); File.Copy(possibleAudioPath, newAudioPath, overwrite: true);
                    try { File.Delete(possibleAudioPath); } catch (Exception ex) { _logger.LogWarning(ex, "No se pudo borrar el audio original: {File}", possibleAudioPath); }
                }
                
                book.AudioTracks.Clear();
                book.AudioTracks.Add(new BookAudioTrack { FilePath = newAudioPath, TrackNumber = 1 });
                hasAudio = true;
                break;
            }
        }

        // --- MANEJO DE COLA DE SINCRONIZACIÓN (Just-In-Time) ---
        if (hasAudio)
        {
            if (book.Id != 0 && await _dbContext.UserBookStates.AnyAsync(s => s.BookId == book.Id && s.LastReadAt != null))
            {
                // El libro ya estaba activo, encolar automáticamente
                book.ProcessingStatus = "PENDING_SYNC";
                await _queue.EnqueueAsync(book.Id);
            }
            else
            {
                // El libro no está activo, esperar al Trigger 1 (Lectura)
                book.ProcessingStatus = "CREATED";
            }
        }
        else
        {
            book.ProcessingStatus = "NONE"; // No hay audio
        }

        // Carátula: la del EPUB salvo que no haya o la de internet sea claramente más grande
        byte[]? finalCoverBytes = CoverPolicy.Choose(epubBook?.CoverImage ?? fileMeta?.CoverImage, apiCoverBytes);
        if (finalCoverBytes != null)
        {
            string coverPath = Path.Combine(bookSubDir, "cover.jpg");
            await File.WriteAllBytesAsync(coverPath, finalCoverBytes);
            book.CoverImagePath = coverPath;
            book.MarkCoverChanged();
        }
        
        // Evaluar completitud de metadatos
        hasTitle = !string.IsNullOrWhiteSpace(book.Title);
        hasAuthor = book.Authors.Any();
        hasSynopsis = !string.IsNullOrWhiteSpace(book.Description);
        hasCover = !string.IsNullOrWhiteSpace(book.CoverImagePath) || (epubBook?.CoverImage ?? fileMeta?.CoverImage) != null;
        
        settingsDict.TryGetValue("GoogleBooksApiKey", out var googleBooksKey);
        bool hasGoogleBooksKey = !string.IsNullOrWhiteSpace(googleBooksKey);
        bool needsRating = hasGoogleBooksKey;
        bool ratingSatisfied = !needsRating || book.AverageRating.HasValue;

        book.IsMetadataComplete = hasTitle && hasAuthor && hasSynopsis && hasCover && ratingSatisfied;
        if (!book.IsMetadataComplete)
        {
            var faltaMetaCat = await _dbContext.Categories.FirstOrDefaultAsync(c => c.Name == "Falta Metadatos");
            if (faltaMetaCat == null)
            {
                faltaMetaCat = new Category { Name = "Falta Metadatos", IsUserGenerated = false };
                _dbContext.Add(faltaMetaCat);
            }
            if (!book.Categories.Any(c => c.Category?.Name == "Falta Metadatos"))
            {
                book.Categories.Add(new BookCategory { Category = faltaMetaCat });
            }
        }
        else
        {
            var faltaMetaCat = book.Categories.FirstOrDefault(c => c.Category != null && c.Category.Name == "Falta Metadatos");
            if (faltaMetaCat != null)
            {
                book.Categories.Remove(faltaMetaCat);
            }
        }


        return book;
    }

    /// <summary>
    /// Carpeta donde guardar el libro sin pisar nada: la suya o, si ya es de otro libro (dos títulos que dan el mismo
    /// nombre) o guarda un archivo distinto que ningún libro conoce, "X (2)", "X (3)"…
    /// </summary>
    private async Task<string> FreeBookDirAsync(string baseDir, string fileName, Book book, string sourceFilePath, string contentHash)
    {
        for (int i = 1; ; i++)
        {
            var dir = i == 1 ? baseDir : $"{baseDir} ({i})";
            if (!Directory.Exists(dir)) return dir;

            var prefix = dir + Path.DirectorySeparatorChar;
            if (await _dbContext.Books.AnyAsync(b => b.Id != book.Id && (b.EpubFilePath.StartsWith(prefix) || (b.CoverImagePath != null && b.CoverImagePath.StartsWith(prefix))))
                || await _dbContext.BookAudioTracks.AnyAsync(t => t.BookId != book.Id && t.FilePath.StartsWith(prefix)))
                continue;

            var target = new FileInfo(Path.Combine(dir, fileName));
            if (!target.Exists || target.LinkTarget != null
                || string.Equals(target.FullName, Path.GetFullPath(sourceFilePath), StringComparison.OrdinalIgnoreCase)
                || await BookFingerprint.ComputeAsync(target.FullName) == contentHash)
                return dir;
        }
    }

    /// <summary>Extensión con la que se guarda un libro de plugin: la del archivo si el formato la reconoce.</summary>
    internal static string FormatExtension(QuimeraReader.Plugins.IBookFormatHandler handler, string? originalFileName, string sourceFilePath)
    {
        foreach (var name in new[] { originalFileName, sourceFilePath })
        {
            var ext = Path.GetExtension(name ?? "").ToLowerInvariant();
            if (handler.Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return ext;
        }
        return handler.Extensions.First().ToLowerInvariant();
    }

    // Metadatos que un formato de plugin leyó del archivo (p. ej. ComicInfo.xml): sinopsis, ISBN, páginas y, si no
    // vienen de la caché, categorías y saga. Título y autores ya se aplicaron con los del EPUB.
    private async Task ApplyFileMetadataAsync(Book book, QuimeraReader.Plugins.BookFileMetadata meta, bool applyCategoriesAndSeries)
    {
        if (string.IsNullOrWhiteSpace(book.Description) && !string.IsNullOrWhiteSpace(meta.Description))
            book.Description = DescriptionText.Clean(meta.Description);
        if (string.IsNullOrWhiteSpace(book.Isbn) && meta.Isbns.Count > 0)
            book.Isbn = meta.Isbns[0];
        if (meta.PageCount is > 0)
            book.TotalPages = meta.PageCount;
        if (!applyCategoriesAndSeries) return;

        foreach (var catName in meta.Categories.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (book.Categories.Any(c => c.Category?.Name == catName)) continue;
            var category = _dbContext.ChangeTracker.Entries<Category>().Select(e => e.Entity).FirstOrDefault(c => c.Name == catName)
                           ?? await _dbContext.Set<Category>().FirstOrDefaultAsync(c => c.Name == catName);
            if (category == null)
            {
                category = new Category { Name = catName, IsUserGenerated = false };
                _dbContext.Add(category);
            }
            book.Categories.Add(new BookCategory { Category = category });
        }

        if (!string.IsNullOrWhiteSpace(meta.SeriesName)
            && await SeriesAssigner.ApplyAsync(_dbContext, book, new EpubSeriesInfo(meta.SeriesName.Trim(), meta.SeriesVolume)))
            book.SeriesNumberUnit = meta.SeriesVolume != null ? PluginMetadataContext.Stored(meta.SeriesNumberUnit) : null;
        // El universo que dice el archivo (la editorial de un cómic): a la saga si aún no tiene, o al libro suelto
        await UniverseAssigner.ApplyAsync(_dbContext, book, meta.Universe);
    }

    // Un resultado de otro autor es otro libro: sus datos y su portada no sirven (p. ej. "Drive" de Corey recibía la
    // portada de un libro de hacking). Así se pasa al siguiente proveedor.
    private BookMetadata? RejectIfOtherAuthor(BookMetadata? metadata, string? authorHint, string providerName, string query)
    {
        if (metadata == null || CoverPolicy.AuthorsMatch(authorHint, metadata.Authors)) return metadata;
        _logger.LogInformation("{Provider} devolvió '{FoundTitle}' de {FoundAuthors} para '{Title}' (autor {Author}): descartado por autor distinto",
            providerName, metadata.Title, string.Join(", ", metadata.Authors), query, authorHint);
        return null;
    }

    public async Task EnrichMetadataAsync(Book book, string preferredProviderName)
    {
        var settingsDict = await _dbContext.SystemSettings.ToDictionaryAsync(s => s.Key, s => s.Value);

        var query = !string.IsNullOrWhiteSpace(book.Title) ? book.Title : Path.GetFileNameWithoutExtension(book.EpubFilePath);
        var authorHint = book.Authors.FirstOrDefault()?.Author?.Name;
        
        // Un formato de plugin busca con los proveedores de su plugin; un EPUB, con los del núcleo
        var bookProviders = _formats.ProvidersFor(book.EpubFilePath,
            new PluginMetadataContext(book.Title, book.Series?.Name, book.SeriesVolume, Path.GetFileName(book.EpubFilePath),
                book.Categories.Select(c => c.Category?.Name).OfType<string>().ToList(), book.SeriesNumberUnit), _providers, _logger);
        var orderedProviders = bookProviders.OrderByDescending(p => p.ProviderName == preferredProviderName);

        BookMetadata? metadata = null;
        foreach (var provider in orderedProviders)
        {
            var isbnsList = !string.IsNullOrWhiteSpace(book.Isbn) ? new List<string> { book.Isbn } : null;
            
            _logger.LogInformation("Enriqueciendo metadatos con {Provider} para '{Title}' (Autor: {AuthorHint}, ISBN: {Isbn})", 
                provider.ProviderName, query, authorHint ?? "N/A", book.Isbn ?? "Ninguno");
                
            metadata = await provider.GetMetadataAsync(query, isbns: isbnsList, settings: settingsDict, authorHint: authorHint);
            metadata = RejectIfOtherAuthor(metadata, authorHint, provider.ProviderName, query);

            if (metadata != null)
            {
                _logger.LogInformation("Metadatos obtenidos de {ProviderName} para '{Title}' (Rating: {HasRating})", 
                    provider.ProviderName, book.Title, metadata.AverageRating.HasValue);
                break;
            }
        }
        
        if (metadata == null)
        {
            _logger.LogWarning("Ningún proveedor devolvió metadatos adicionales para '{Title}'", book.Title);
        }

        if (metadata != null)
        {
            if (string.IsNullOrWhiteSpace(book.Title) && !string.IsNullOrWhiteSpace(metadata.Title))
                book.Title = metadata.Title;

            if (string.IsNullOrWhiteSpace(book.Description) && !string.IsNullOrWhiteSpace(metadata.Synopsis))
                book.Description = DescriptionText.Clean(metadata.Synopsis);

            // Puntuación: la que más gente votó (de este proveedor o de Hardcover), no la del primero que responde
            RatingLookup.Apply(book, await RatingLookup.FindBestAsync(bookProviders, book.Title, authorHint, settingsDict, metadata));

            if (!book.Authors.Any() && metadata.Authors != null && metadata.Authors.Any())
            {
                foreach (var auth in metadata.Authors)
                {
                    var existingAuthor = await _dbContext.Authors.FirstOrDefaultAsync(a => a.Name == auth);
                    if (existingAuthor == null)
                    {
                        existingAuthor = new Author { Name = auth, FileAs = auth };
                        _dbContext.Authors.Add(existingAuthor);
                    }
                    book.Authors.Add(new BookAuthor { Author = existingAuthor });
                }
            }

            if (metadata.Categories != null && metadata.Categories.Any())
            {
                foreach (var catName in metadata.Categories)
                {
                    if (!book.Categories.Any(c => c.Category != null && c.Category.Name == catName))
                    {
                        var category = await _dbContext.Categories.FirstOrDefaultAsync(c => c.Name == catName);
                        if (category == null)
                        {
                            category = new Category { Name = catName, IsUserGenerated = false };
                            _dbContext.Add(category);
                        }
                        book.Categories.Add(new BookCategory { Category = category });
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(metadata.SeriesName) && book.Series == null)
            {
                var seriesName = metadata.SeriesName;
                double? seriesVolume = null;
                var match = System.Text.RegularExpressions.Regex.Match(seriesName, @"(?:Vol\.|Book|#)\s*([\d\.]+)");
                if (match.Success && double.TryParse(match.Groups[1].Value, out double parsedVol))
                {
                    seriesVolume = parsedVol;
                }
                
                var series = await _dbContext.Series.FirstOrDefaultAsync(s => s.Name == seriesName);
                if (series == null)
                {
                    series = new Series { Name = seriesName };
                    _dbContext.Add(series);
                }
                book.Series = series;
                book.SeriesVolume = seriesVolume;
            }

            // Universo del proveedor (p. ej. la editorial que da Comic Vine), si la saga o el libro no tienen
            await UniverseAssigner.ApplyAsync(_dbContext, book, metadata.Universe);

            // Quién dio los datos: la ficha del libro lo cita (Comic Vine lo exige en sus condiciones de uso)
            book.MetadataSource = metadata.Source;
            book.MetadataSourceUrl = metadata.SourceUrl;

            if (!string.IsNullOrWhiteSpace(metadata.CoverImageUri))
            {
                try
                {
                    var imageBytes = await RemoteImages.DownloadAsync(_httpClient, metadata.CoverImageUri)
                        ?? throw new HttpRequestException("El servicio no devolvió la portada, o es demasiado grande");

                    // Solo si no tiene portada o la nueva es claramente más grande (antes pisaba portadas buenas del EPUB)
                    byte[]? currentCover = !string.IsNullOrEmpty(book.CoverImagePath) && File.Exists(book.CoverImagePath)
                        ? await File.ReadAllBytesAsync(book.CoverImagePath)
                        : null;
                    if (CoverPolicy.ShouldReplace(currentCover, imageBytes))
                    {
                        // Junto al libro dentro de la biblioteca; nunca en la carpeta del torrent (modo LeaveInPlace sin enlace)
                        settingsDict.TryGetValue("LibraryRootPath", out var libraryRoot);
                        string coverPath = CoverRepairService.CoverPathFor(book, book.EpubFilePath, libraryRoot, CoverRepairService.ImageExtension(imageBytes) is { Length: > 0 } ext ? ext : ".jpg");
                        Directory.CreateDirectory(Path.GetDirectoryName(coverPath)!);
                        await File.WriteAllBytesAsync(coverPath, imageBytes);
                        book.CoverImagePath = coverPath;
                        book.MarkCoverChanged();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error descargando carátula de {CoverUri}", metadata.CoverImageUri);
                }
            }
        }

        bool hasTitle = !string.IsNullOrWhiteSpace(book.Title);
        bool hasAuthor = book.Authors.Any();
        bool hasSynopsis = !string.IsNullOrWhiteSpace(book.Description);
        bool hasCover = !string.IsNullOrWhiteSpace(book.CoverImagePath);
        
        settingsDict.TryGetValue("GoogleBooksApiKey", out var googleBooksKey);
        bool hasGoogleBooksKey = !string.IsNullOrWhiteSpace(googleBooksKey);
        bool needsRating = hasGoogleBooksKey;
        bool ratingSatisfied = !needsRating || book.AverageRating.HasValue;

        book.IsMetadataComplete = hasTitle && hasAuthor && hasSynopsis && hasCover && ratingSatisfied;
        if (!book.IsMetadataComplete)
        {
            var faltaMetaCat = await _dbContext.Categories.FirstOrDefaultAsync(c => c.Name == "Falta Metadatos");
            if (faltaMetaCat == null)
            {
                faltaMetaCat = new Category { Name = "Falta Metadatos", IsUserGenerated = false };
                _dbContext.Add(faltaMetaCat);
            }
            if (!book.Categories.Any(c => c.Category?.Name == "Falta Metadatos"))
            {
                book.Categories.Add(new BookCategory { Category = faltaMetaCat });
            }
        }
        else
        {
            var faltaMetaCat = book.Categories.FirstOrDefault(c => c.Category != null && c.Category.Name == "Falta Metadatos");
            if (faltaMetaCat != null)
            {
                book.Categories.Remove(faltaMetaCat);
            }
        }

    }

    private string GetSafeFilename(string filename)
    {
        return QuimeraReader.Application.Common.LibraryPathUtils.SafeFileName(filename, "Unknown");
    }
}













