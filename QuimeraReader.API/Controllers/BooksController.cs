using QuimeraReader.API.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Application.Common;
using System.Threading.Tasks;
using System.Linq;
using System.IO;
using Microsoft.Extensions.Logging;

namespace QuimeraReader.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class BooksController : ControllerBase
{
    [Authorize(Policy = Policies.Admin)]
            [HttpDelete]
    public async Task<IActionResult> DeleteBooks([FromQuery] int[] ids)
    {
        await _mediator.Send(new QuimeraReader.Application.Books.Commands.DeleteBooks.DeleteBooksCommand { Ids = ids });
        return Ok();
    }

    [Authorize(Policy = Policies.Admin)]
        [HttpDelete("authors")]
    public async Task<IActionResult> DeleteAuthors([FromQuery] int[] ids)
    {
        await _mediator.Send(new QuimeraReader.Application.Books.Commands.DeleteAuthors.DeleteAuthorsCommand { Ids = ids });
        return Ok();
    }

    [Authorize(Policy = Policies.Admin)]
        [HttpDelete("categories")]
    public async Task<IActionResult> DeleteCategories([FromQuery] int[] ids)
    {
        await _mediator.Send(new QuimeraReader.Application.Books.Commands.DeleteCategories.DeleteCategoriesCommand { Ids = ids });
        return Ok();
    }
    private readonly AppDbContext _dbContext;
    private readonly EpubScannerService _scannerService;
    private readonly AudioAlignmentQueue _queue;
    private readonly LibraryScanState _scanState;
    private readonly ILogger<BooksController> _logger;
    private readonly IEnumerable<QuimeraReader.Domain.Interfaces.IMetadataProvider> _metadataProviders;
    private readonly MediatR.IMediator _mediator;

    public BooksController(
        IEnumerable<QuimeraReader.Domain.Interfaces.IMetadataProvider> metadataProviders,
        AppDbContext dbContext, 
        EpubScannerService scannerService, 
        AudioAlignmentQueue queue, 
        LibraryScanState scanState,
        ILogger<BooksController> logger, MediatR.IMediator mediator)
    {
        _dbContext = dbContext;
        _scannerService = scannerService;
        _queue = queue;
        _scanState = scanState;
        _logger = logger;
        _mediator = mediator;
        _metadataProviders = metadataProviders;
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("categories")]
    public async Task<IActionResult> GetCategories()
    {
        var raw = await _dbContext.Categories
            .AsNoTracking()
            .OrderBy(c => c.Name)
            .Select(c => new {
                c.Id,
                c.Name,
                c.IsUserGenerated,
                BookCount = c.Books.Count(),
                // Muestra: un libro que tenga portada (antes el primero cualquiera y muchas miniaturas daban 404)
                SampleBookId = c.Books.Where(bc => bc.Book.CoverImagePath != null && bc.Book.CoverImagePath != "").OrderByDescending(bc => bc.BookId).Select(bc => (int?)bc.BookId).FirstOrDefault()
            })
            .ToListAsync();
        var versions = await CoverUrls.VersionsAsync(_dbContext.Books, raw.Select(c => c.SampleBookId));
        var categories = raw.Select(c => new {
            c.Id,
            c.Name,
            c.IsUserGenerated,
            c.BookCount,
            SampleCoverUrl = CoverUrls.Sample(c.SampleBookId, versions)
        });
        return Ok(categories);
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("authors")]
    public async Task<IActionResult> GetAuthors([FromServices] QuimeraReader.Application.Interfaces.ISearchIndex searchIndex,
        [FromQuery] string? search = null, [FromQuery] int limit = 5000, [FromQuery] int offset = 0)
    {
        try
        {
            limit = Math.Clamp(limit, 1, 5000);
            offset = Math.Max(0, offset);

            var baseQuery = _dbContext.Authors.AsNoTracking().Where(a => a.Name != null && a.Books.Any());
            List<int>? pageIds = null;

            if (!string.IsNullOrWhiteSpace(search))
            {
                // Búsqueda en servidor con el índice (sin tildes, palabras en cualquier orden, por relevancia).
                // Antes el cliente descargaba los 5000 primeros por orden alfabético y buscaba solo entre ellos.
                var ftsQuery = QuimeraReader.Application.Common.SearchQueryBuilder.Build(search);
                if (ftsQuery == null) return Ok(Array.Empty<object>());
                var ranked = await searchIndex.SearchAuthorIdsAsync(ftsQuery, Math.Min(offset + limit, 5000));
                pageIds = ranked.Skip(offset).Take(limit).ToList();
                baseQuery = baseQuery.Where(a => pageIds.Contains(a.Id));
            }
            else
            {
                // Authors.Name ya es UNIQUE: el GroupBy era redundante y rompía la traducción de EF Core 10 (EmptyProjectionMember)
                baseQuery = baseQuery.OrderBy(a => a.Name).Skip(offset).Take(limit);
            }

            var raw = await baseQuery
                .Select(a => new {
                    a.Id,
                    a.Name,
                    BookCount = a.Books.Count(),
                    // Muestra: un libro que tenga portada (antes el primero cualquiera, y muchas miniaturas daban 404)
                    SampleBookId = a.Books
                        .Where(ba => ba.Book.CoverImagePath != null && ba.Book.CoverImagePath != "")
                        .OrderByDescending(ba => ba.BookId) // los más recientes: las portadas rotas se concentran en importaciones antiguas
                        .Select(ba => (int?)ba.BookId).FirstOrDefault()
                })
                .ToListAsync();

            if (pageIds != null)
            {
                var position = pageIds.Select((id, idx) => (id, idx)).ToDictionary(x => x.id, x => x.idx);
                raw = raw.OrderBy(a => position[a.Id]).ToList();
            }
            else
            {
                raw = raw.OrderBy(a => a.Name).ToList();
            }

            var versions = await CoverUrls.VersionsAsync(_dbContext.Books, raw.Select(a => a.SampleBookId));
            var authors = raw.Select(a => new {
                a.Id,
                Name = a.Name ?? "Desconocido",
                ProfileImageUrl = (string?)null,
                a.BookCount,
                SampleCoverUrl = CoverUrls.Sample(a.SampleBookId, versions)
            });

            return Ok(authors);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al cargar autores");
            return StatusCode(500, new { Error = "Error al cargar autores." });
        }
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet]
    public async Task<IActionResult> GetBooks([FromQuery] int page = 1, [FromQuery] int pageSize = 50, [FromQuery] string? search = null, [FromQuery] int[]? categoryIds = null, [FromQuery] string? readingStatus = null, [FromQuery] int? skip = null, [FromQuery] int? take = null, [FromQuery] bool? isAvailableOffline = null, [FromQuery] string? sortBy = null, [FromQuery] string? author = null, [FromQuery] string? category = null)
    {
        try 
        {
            var mediator = HttpContext.RequestServices.GetRequiredService<MediatR.IMediator>();
            var result = await mediator.Send(new QuimeraReader.Application.Books.Queries.GetBooks.GetBooksQuery 
            {
                UserId = User.GetUserId(),
                SortBy = sortBy,
                AuthorName = author,
                CategoryName = category,
                Page = page, 
                PageSize = pageSize, 
                Skip = skip,
                Take = take,
                Search = search,
                CategoryIds = categoryIds?.ToList(),
                ReadingStatus = readingStatus,
                IsAvailableOffline = isAvailableOffline
            });
            // Formato y visor en cada libro de la lista: así el lector sabe qué visor abrir sin pedir el detalle
            var formats = HttpContext.RequestServices.GetRequiredService<BookFormatRegistry>();
            result = result with
            {
                Data = result.Data.Select(b => b with { Format = formats.FormatOf(b.FilePath), Reader = formats.ReaderOf(b.FilePath), RequiredPlugin = formats.RequiredPluginOf(b.FilePath), Offline = formats.OfflineOf(b.FilePath) }).ToList()
            };
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al cargar libros");
            return StatusCode(500, new { Error = "Error al cargar libros." });
        }
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("{id}")]
    public async Task<IActionResult> GetBook(int id, [FromServices] BookFormatRegistry formats)
    {
        var book = await _dbContext.Books
            .Include(b => b.Authors).ThenInclude(ba => ba.Author)
            .Include(b => b.Categories).ThenInclude(bc => bc.Category)
            .Include(b => b.Series).ThenInclude(s => s!.Universe)
            .Include(b => b.Universe)
            .Include(b => b.AudioTracks)
            .FirstOrDefaultAsync(b => b.Id == id);

        if (book == null) return NotFound();

        var userId = User.GetUserId();
        var state = await _dbContext.UserBookStates.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId && s.BookId == id)
                    ?? new UserBookState();

        return Ok(new
        {
            Id = book.Id,
            Title = book.Title,
            Isbn = book.Isbn,
            Description = book.Description,
            AverageRating = book.AverageRating,
            RatingsCount = book.RatingsCount,
            ProcessingStatus = book.ProcessingStatus == "SYNCED" ? "ALIGNED" : book.ProcessingStatus,
            Authors = book.Authors.Where(a => a.Author != null).Select(a => a.Author!.Name).ToList(),
            Categories = book.Categories.Where(c => c.Category != null).Select(c => c.Category!.Name).ToList(),
            Series = book.Series != null ? book.Series.Name : null,
            SeriesId = book.SeriesId,
            SeriesVolume = book.SeriesVolume,
            SeriesNumberUnit = book.SeriesNumberUnit,
            // Universo efectivo: el de su saga o, si es un libro suelto, el suyo propio
            Universe = book.Series?.Universe?.Name ?? book.Universe?.Name,
            UniverseId = book.Series?.UniverseId ?? book.UniverseId,
            HasCover = !string.IsNullOrEmpty(book.CoverImagePath),
            CoverVersion = book.CoverVersion,
            IsAvailableOffline = state.IsAvailableOffline,
            HasEpub = !string.IsNullOrEmpty(book.EpubFilePath),
            HasAudio = book.AudioTracks.Any(),
            IsAligned = book.ProcessingStatus == "SYNCED",
            LastReadAt = state.LastReadAt,
            CurrentEpubCfi = state.CurrentEpubCfi,
            CurrentAudioPosition = state.CurrentAudioPosition,
            CurrentAudioTrackNumber = state.CurrentAudioTrackNumber,
            AudioTracks = book.AudioTracks.Select(t => new { t.Id, t.TrackNumber, t.FileName, t.DurationSeconds }).ToList(),
            PercentageCompleted = state.PercentageCompleted,
            ReadingStatus = state.ReadingStatus,
            EpubLocationsCache = book.EpubLocationsCache,
            TotalPages = book.TotalPages,
            // Formato del archivo ("epub", "comic"…) y visor que deben usar las apps ("epub" o "pages")
            Format = formats.FormatOf(book.EpubFilePath),
            Reader = formats.ReaderOf(book.EpubFilePath),
            RequiredPlugin = formats.RequiredPluginOf(book.EpubFilePath),
            Offline = formats.OfflineOf(book.EpubFilePath),
            MetadataSource = book.MetadataSource,
            MetadataSourceUrl = book.MetadataSourceUrl
        });
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("recommendations")]
    public async Task<IActionResult> GetRecommendations()
    {
        // 1. Get categories from recently read books (de este usuario)
        var userId = User.GetUserId();
        var readBooksCategories = await _dbContext.Books
            .AsNoTracking()
            .Where(b => b.UserStates.Any(s => s.UserId == userId && s.LastReadAt != null))
            .SelectMany(b => b.Categories.Select(c => c.CategoryId))
            .Distinct()
            .Take(50)
            .ToListAsync();

        var query = _dbContext.Books
            .AsNoTracking()
            .Where(b => !string.IsNullOrEmpty(b.EpubFilePath) || b.AudioTracks.Any());

        // 2. Prioritize unread books from those categories
        if (readBooksCategories.Any())
        {
            query = query.Where(b => !b.UserStates.Any(s => s.UserId == userId && s.LastReadAt != null) && b.Categories.Any(c => readBooksCategories.Contains(c.CategoryId)))
                         .OrderByDescending(b => b.AverageRating).ThenByDescending(b => b.Id);
        }
        else
        {
            // Fallback: Highest rated unread books
            query = query.Where(b => !b.UserStates.Any(s => s.UserId == userId && s.LastReadAt != null)).OrderByDescending(b => b.AverageRating);
        }

        var recommendations = await query
            .Take(8)
            .Select(b => new 
            {
                Id = b.Id,
                Title = b.Title,
                Isbn = b.Isbn,
                Description = b.Description,
                AverageRating = b.AverageRating,
                ProcessingStatus = b.ProcessingStatus == "SYNCED" ? "ALIGNED" : b.ProcessingStatus,
                Authors = b.Authors.Select(a => a.Author!.Name).ToList(),
                Categories = b.Categories.Select(c => c.Category!.Name).ToList(),
                Series = b.Series != null ? b.Series.Name : null,
                Universe = b.Series != null && b.Series.Universe != null ? b.Series.Universe.Name : (b.Universe != null ? b.Universe.Name : null),
                HasCover = !string.IsNullOrEmpty(b.CoverImagePath),
                CoverVersion = b.CoverVersion,
                // Son libros que el usuario no ha leído: solo pueden tener "sin conexión", estado o progreso sin fecha
                IsAvailableOffline = b.UserStates.Any(s => s.UserId == userId && s.IsAvailableOffline),
                HasEpub = !string.IsNullOrEmpty(b.EpubFilePath),
                HasAudio = b.AudioTracks.Any(),
                IsAligned = b.ProcessingStatus == "SYNCED",
                LastReadAt = (DateTime?)null,
                CurrentEpubCfi = b.UserStates.Where(s => s.UserId == userId).Select(s => s.CurrentEpubCfi).FirstOrDefault(),
                CurrentAudioPosition = b.UserStates.Where(s => s.UserId == userId).Select(s => s.CurrentAudioPosition).FirstOrDefault(),
                PercentageCompleted = b.UserStates.Where(s => s.UserId == userId).Select(s => s.PercentageCompleted).FirstOrDefault(),
                ReadingStatus = b.UserStates.Where(s => s.UserId == userId).Select(s => s.ReadingStatus).FirstOrDefault(),
                EpubLocationsCache = (string?)null,
                TotalPages = b.TotalPages
            })
            .ToListAsync();

        return Ok(recommendations);
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("scan/status")]
    public IActionResult GetScanStatus()
    {
        return Ok(new
        {
            _scanState.IsScanning,
            _scanState.TotalFilesFound,
            _scanState.FilesProcessed,
            _scanState.CurrentFile,
            _scanState.UnavailableFolders
        });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("scan")]
    public async Task<IActionResult> ScanFolder([FromBody] ScanRequest request)
    {
        if (!FolderAccess.CanRead(request.FolderPath)) return BadRequest(new { error = FolderAccess.Explain(request.FolderPath) });

        var setting = await _dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == "IncomingScanFolder");
        if (setting == null) 
        {
            _dbContext.SystemSettings.Add(new SystemSetting { Key = "IncomingScanFolder", Value = request.FolderPath });
        }
        else 
        {
            setting.Value = request.FolderPath;
        }

        await _dbContext.SaveChangesAsync();
        _scanState.RequestScan();
        return Ok(new { Message = "Escaneo programado." });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("scan/cancel")]
    public IActionResult CancelScan()
    {
        // La carpeta configurada no se toca: es un ajuste del usuario y sin ella dejaría de importarse lo nuevo
        _scanState.CancelScan();
        return Ok(new { Message = "Escaneo cancelado." });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("scan/metadata")]
    public IActionResult RescanMetadata([FromServices] IServiceScopeFactory scopeFactory, [FromServices] LibraryScanState scanState)
    {
        if (scanState.IsScanning) return BadRequest("Ya hay un escaneo en progreso.");

        _ = Task.Run(async () =>
        {
            scanState.IsScanning = true;
            scanState.FilesProcessed = 0;
            
            try
            {
                using var scope = scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var scanner = scope.ServiceProvider.GetRequiredService<QuimeraReader.Infrastructure.Services.EpubScannerService>();

                var ghostBooks = await dbContext.Books
                    .Include(b => b.Authors)
                    .ThenInclude(ba => ba.Author)
                    .Include(b => b.Categories)
                    .ThenInclude(bc => bc.Category)
                    .Include(b => b.Series)
                    .Where(b => !b.IsMetadataComplete || string.IsNullOrEmpty(b.CoverImagePath) || string.IsNullOrEmpty(b.Description))
                    .ToListAsync();

                scanState.TotalFilesFound = ghostBooks.Count;

                foreach (var book in ghostBooks)
                {
                    scanState.CurrentFile = $"Obteniendo metadatos: {book.Title}";
                    try
                    {
                        await scanner.EnrichMetadataAsync(book, "GoogleBooks");
                        await dbContext.SaveChangesAsync();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error enriqueciendo metadatos del libro {BookId}", book.Id);
                    }
                    scanState.FilesProcessed++;
                }
            }
            finally
            {
                // Limpieza de huérfanos generados durante la actualización de metadatos
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var orphanedAuthors = await db.Authors.Include(a => a.Books).Where(a => !a.Books.Any()).ToListAsync();
                    if (orphanedAuthors.Any()) db.Authors.RemoveRange(orphanedAuthors);

                    var orphanedCategories = await db.Categories.Include(c => c.Books).Where(c => !c.Books.Any()).ToListAsync();
                    if (orphanedCategories.Any()) db.Categories.RemoveRange(orphanedCategories);

                    var orphanedSeries = await db.Series.Include(s => s.Books).Where(s => !s.Books.Any()).ToListAsync();
                    if (orphanedSeries.Any()) db.Series.RemoveRange(orphanedSeries);

                    await db.SaveChangesAsync();

                    var orphanedUniverses = await db.Universes.Include(u => u.Series).Where(u => !u.Series.Any() && !u.Books.Any()).ToListAsync();
                    if (orphanedUniverses.Any()) db.Universes.RemoveRange(orphanedUniverses);

                    await db.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error en la limpieza de huérfanos post-escaneo");
                }

                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var syncService = scope.ServiceProvider.GetRequiredService<QuimeraReader.Infrastructure.Services.HardcoverSyncService>();
                    await syncService.PullReadBooksAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error en la sincronización con Hardcover");
                }

                scanState.IsScanning = false;
                scanState.CurrentFile = string.Empty;
                scanState.TotalFilesFound = 0;
                scanState.FilesProcessed = 0;
            }
        });
        return Ok(new { Message = "Escaneo de metadatos iniciado en segundo plano." });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("{id}/scan/metadata")]
    public async Task<IActionResult> RescanSingleBookMetadata(int id)
    {
        var book = await _dbContext.Books
            .Include(b => b.Authors)
            .ThenInclude(ba => ba.Author)
            .Include(b => b.Categories)
            .ThenInclude(bc => bc.Category)
            .Include(b => b.Series)
            .FirstOrDefaultAsync(b => b.Id == id);
            
        if (book == null) return NotFound();

        try
        {
            await _scannerService.EnrichMetadataAsync(book, "GoogleBooks");
            await _dbContext.SaveChangesAsync();
            return Ok(new { Message = "Metadatos actualizados." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error actualizando metadatos del libro {BookId}", id);
            return StatusCode(500, "Error interno al actualizar metadatos.");
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("maintenance/merge-duplicates")]
    public async Task<IActionResult> MergeDuplicates()
    {
        try
        {
            var mediator = HttpContext.RequestServices.GetRequiredService<MediatR.IMediator>();
            var result = await mediator.Send(new QuimeraReader.Application.Books.Commands.MergeDuplicates.MergeDuplicatesCommand());
            return Ok(new { Message = result.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error crítico durante MergeDuplicates");
            return StatusCode(500, new { Message = "Error interno durante la fusión" });
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("{bookId}/categories")]
    public async Task<IActionResult> AddCustomCategory(int bookId, [FromBody] string categoryName)
    {
        if (string.IsNullOrWhiteSpace(categoryName)) return BadRequest("El nombre de la categoría no puede estar vacío.");

        var book = await _dbContext.Books.Include(b => b.Categories).ThenInclude(bc => bc.Category).FirstOrDefaultAsync(b => b.Id == bookId);
        if (book == null) return NotFound();

        var category = await _dbContext.Categories.FirstOrDefaultAsync(c => c.Name == categoryName);
        if (category == null)
        {
            category = new Category { Name = categoryName };
            _dbContext.Categories.Add(category);
            await _dbContext.SaveChangesAsync();
        }

        if (!book.Categories.Any(bc => bc.CategoryId == category.Id))
        {
            book.Categories.Add(new BookCategory { Category = category });
            await _dbContext.SaveChangesAsync();
        }

        return Ok(new { Message = "Categoría añadida exitosamente." });
    }

    /// <summary>Audios que se pueden subir para emparejarlos con un libro.</summary>
    public static readonly string[] UploadAudioExtensions = { ".mp3", ".m4b", ".m4a", ".wav", ".ogg" };

    /// <summary>
    /// Extensiones que acepta la subida: EPUB, las de los plugins de formato cargados y los audios. Las apps las piden
    /// para que un formato de plugin nuevo se pueda subir sin publicar una versión de las apps.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("upload/formats")]
    public IActionResult GetUploadFormats([FromServices] BookFormatRegistry formats) =>
        Ok(new[] { ".epub" }.Concat(formats.Extensions.OrderBy(e => e, StringComparer.Ordinal)).Concat(UploadAudioExtensions)
            .Select(e => e.ToLowerInvariant()).Distinct().ToList());

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("upload")]
    [RequestSizeLimit(1073741824)]
    [RequestFormLimits(MultipartBodyLengthLimit = 1073741824)]
    public async Task<IActionResult> UploadEpub(IFormFile file)
    {
        if (file == null || file.Length == 0)
            return BadRequest("No se proporcionó ningún archivo.");

        bool isAudio = UploadAudioExtensions.Contains(Path.GetExtension(file.FileName).ToLowerInvariant());

        var formats = HttpContext.RequestServices.GetRequiredService<BookFormatRegistry>();
        if (!isAudio && formats.RequiredPluginOf(file.FileName) is { } missingPlugin)
            return BadRequest($"Para subir archivos {Path.GetExtension(file.FileName).ToLowerInvariant()} hace falta el plugin «{missingPlugin}», que está desactivado o no instalado.");
        if (!formats.IsBookFile(file.FileName) && !isAudio)
            return BadRequest($"Solo se permiten libros ({string.Join(", ", new[] { ".epub" }.Concat(formats.Extensions))}) o audios compatibles (.mp3, .m4b, .m4a, .wav).");

        // El nombre lo envía el cliente: nunca se usa tal cual para construir rutas
        string safeFileName = LibraryPathUtils.SafeFileName(file.FileName);
        string baseTemp = Path.GetTempFileName();
        string tempPath = baseTemp + Path.GetExtension(safeFileName);
        
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            if (isAudio)
            {
                var audioMatcher = HttpContext.RequestServices.GetRequiredService<QuimeraReader.Infrastructure.Services.AudioMatchingService>();
                var matchedBookId = await audioMatcher.TryMatchAudioToBookAsync(tempPath);
                if (matchedBookId.HasValue)
                {
                    var matchedBook = await _dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == matchedBookId.Value);
                    if (matchedBook != null)
                    {
                        string outDir = await GetBookOutputDirAsync(matchedBook, _dbContext);
                        if (!string.IsNullOrEmpty(outDir))
                        {
                            // Se añade como pista nueva: antes se vaciaban las pistas existentes y se sobrescribía el archivo anterior
                            Directory.CreateDirectory(outDir);
                            int nextTrack = matchedBook.AudioTracks.Any() ? matchedBook.AudioTracks.Max(t => t.TrackNumber) + 1 : 1;
                            string baseName = !string.IsNullOrEmpty(matchedBook.EpubFilePath)
                                ? Path.GetFileNameWithoutExtension(matchedBook.EpubFilePath)
                                : matchedBook.Title;
                            string newAudioPath = LibraryPathUtils.GetUniqueFilePath(outDir, $"{baseName}_track{nextTrack}{LibraryPathUtils.AudioExtension(safeFileName, null)}");
                            System.IO.File.Move(tempPath, newAudioPath);
                            matchedBook.AudioTracks.Add(new BookAudioTrack { FilePath = newAudioPath, TrackNumber = nextTrack, FileName = safeFileName });
                            matchedBook.ProcessingStatus = "PENDING_SYNC";
                            await _dbContext.SaveChangesAsync();
                            await _queue.EnqueueAsync(matchedBook.Id);
                            return Ok(new { Message = "Audio emparejado con libro existente: " + matchedBook.Title });
                        }
                    }
                }
                var settingsDict = await _dbContext.SystemSettings.ToDictionaryAsync(s => s.Key, s => s.Value);
                settingsDict.TryGetValue("LibraryRootPath", out var libraryRoot);
                if (string.IsNullOrWhiteSpace(libraryRoot)) libraryRoot = QuimeraReader.Application.Common.LibraryPathUtils.DefaultLibraryRoot;

                string orphansDir = Path.Combine(libraryRoot, "Orphans");
                Directory.CreateDirectory(orphansDir);
                string orphanPath = LibraryPathUtils.GetUniqueFilePath(orphansDir, safeFileName);
                System.IO.File.Move(tempPath, orphanPath);
                _dbContext.UnmatchedAudioTracks.Add(new UnmatchedAudioTrack { OriginalFileName = safeFileName, PhysicalPath = orphanPath, FileSizeBytes = file.Length, UploadedAt = DateTime.UtcNow });
                await _dbContext.SaveChangesAsync();
                return Ok(new { Message = "El audio fue guardado como huérfano porque no se encontró coincidencia." });
            }

            var scannerService = HttpContext.RequestServices.GetRequiredService<QuimeraReader.Infrastructure.Services.EpubScannerService>();
            
            var book = await scannerService.ScanEpubAsync(tempPath, "GoogleBooks", safeFileName, forceMove: true);
            
            if (book.Id == 0)
            {
                _dbContext.Books.Add(book);
            }
            
            await _dbContext.SaveChangesAsync();

            return Ok(new
            {
                Id = book.Id,
                Title = book.Title,
                HasEpub = !string.IsNullOrEmpty(book.EpubFilePath),
                HasCover = !string.IsNullOrEmpty(book.CoverImagePath),
            CoverVersion = book.CoverVersion,
            IsAvailableOffline = book.IsAvailableOffline,
                HasAudio = book.AudioTracks != null && book.AudioTracks.Any(),
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error en UploadEpub");
            return StatusCode(500, "Error interno al procesar el archivo.");
        }
        finally
        {
            // Limpieza de archivos temporales
            if (System.IO.File.Exists(baseTemp))
            {
                TryDeleteFile(baseTemp);
            }
            if (System.IO.File.Exists(tempPath))
            {
                TryDeleteFile(tempPath);
            }
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("{id}/audio")]
    [RequestSizeLimit(1073741824)]
    [RequestFormLimits(MultipartBodyLengthLimit = 1073741824)]
    public async Task<IActionResult> UploadAudio(int id, IFormFile file)
    {
        if (file == null || file.Length == 0) return BadRequest("No se proporcionó ningún archivo de audio.");
        
        string[] audioExtensions = { ".mp3", ".m4b", ".m4a", ".wav", ".ogg" };
        string ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!audioExtensions.Contains(ext)) return BadRequest("Formato de audio no soportado.");

        var book = await _dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == id);
        if (book == null) return NotFound("Libro no encontrado.");

        string bookDir;
        if (!string.IsNullOrEmpty(book.EpubFilePath)) bookDir = Path.GetDirectoryName(book.EpubFilePath)!;
        else if (!string.IsNullOrEmpty(book.CoverImagePath)) bookDir = Path.GetDirectoryName(book.CoverImagePath)!;
        else return BadRequest("El libro no tiene una ruta física establecida.");

        int nextTrack = book.AudioTracks.Any() ? book.AudioTracks.Max(t => t.TrackNumber) + 1 : 1;
        string safeTitle = LibraryPathUtils.SafeFileName(book.Title, "audio");
        string newAudioPath = LibraryPathUtils.GetUniqueFilePath(bookDir, $"{safeTitle} track {nextTrack}{ext}");

        try
        {
            using (var stream = new FileStream(newAudioPath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            book.AudioTracks.Add(new BookAudioTrack { FilePath = newAudioPath, TrackNumber = nextTrack, FileName = LibraryPathUtils.SafeFileName(file.FileName) });
            await _dbContext.SaveChangesAsync();
            return Ok(new { Message = "Audio añadido correctamente." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error añadiendo audio al libro {BookId}", id);
            return StatusCode(500, "Error interno del servidor.");
        }
    }

        public class BulkStatusUpdateRequest
    {
        public List<int> BookIds { get; set; } = new();
        public string Status { get; set; } = string.Empty;
        /// <summary>Cuándo se cambió, si el dispositivo estaba sin conexión.</summary>
        public DateTime? ChangedAt { get; set; }
    }

    public class UpdateMetadataRequest
    {
        public string Title { get; set; } = string.Empty;
        public string? ReadingStatus { get; set; }
        public List<string> Categories { get; set; } = new();
    }

    public class UpdatePositionRequest
    {
        public string? CurrentEpubCfi { get; set; }
        public double? CurrentAudioPosition { get; set; }
        public int? CurrentAudioTrackNumber { get; set; }
        public double? PercentageCompleted { get; set; }
        // Cuándo se leyó (UTC). Lo envían las sincronizaciones offline; sin valor = lectura en directo (ahora)
        public DateTime? ReadAt { get; set; }
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpPost("{bookId}/positions")]
    public async Task<IActionResult> UpdatePosition(int bookId, [FromBody] UpdatePositionRequest request)
    {
        var book = await _dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == bookId);
        if (book == null) return NotFound();

        var userId = User.GetUserId();
        var state = await UserBookStates.GetOrAddAsync(_dbContext, userId, bookId);

        // Un progreso leído antes que el ya guardado (p. ej. sincronización offline tardía) no pisa el más reciente
        var readAt = ReadingProgressPolicy.ResolveReadAt(request.ReadAt, DateTime.UtcNow);
        if (ReadingProgressPolicy.IsStale(state.LastReadAt, readAt))
        {
            _logger.LogInformation("Progreso descartado para el libro {BookId}: leído {ReadAt:o}, el guardado es de {LastReadAt:o}", bookId, readAt, state.LastReadAt);
            return Ok(new { Applied = false });
        }

        state.LastReadAt = readAt;
        state.ReadingStatus = ReadingProgressPolicy.StatusAfterProgress(state.ReadingStatus, request.PercentageCompleted);
        if (request.CurrentEpubCfi != null) state.CurrentEpubCfi = request.CurrentEpubCfi;
        if (request.CurrentAudioPosition.HasValue) state.CurrentAudioPosition = request.CurrentAudioPosition;
        if (request.CurrentAudioTrackNumber.HasValue) state.CurrentAudioTrackNumber = request.CurrentAudioTrackNumber;
        if (request.PercentageCompleted.HasValue) state.PercentageCompleted = request.PercentageCompleted;

        // Una posición de audio más reciente y distinta deja obsoleta la marca "Seguir escuchando aquí" (la de este usuario)
        if (request.CurrentAudioPosition.HasValue)
        {
            var savedTrack = request.CurrentAudioTrackNumber ?? state.CurrentAudioTrackNumber;
            var listenMarkers = await _dbContext.BookAnnotations
                .Where(a => a.BookId == bookId && a.UserId == userId && a.Kind == QuimeraReader.Domain.Entities.BookAnnotation.ListenKind)
                .ToListAsync();
            var obsolete = listenMarkers
                .Where(m => ReadingProgressPolicy.SupersedesListenMarker(m.AudioPosition, m.AudioTrackNumber, request.CurrentAudioPosition, savedTrack))
                .ToList();
            if (obsolete.Count > 0) _dbContext.BookAnnotations.RemoveRange(obsolete);
        }

        if (book.AudioTracks.Any() && 
            (string.IsNullOrEmpty(book.ProcessingStatus) || 
             (book.ProcessingStatus == "NONE" || book.ProcessingStatus == "CREATED")))
        {
            book.ProcessingStatus = "PENDING_SYNC";
            await _queue.EnqueueAsync(book.Id);
        }

        await _dbContext.SaveChangesAsync();
        return Ok(new { Applied = true });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("sync-batch")]
    public async Task<IActionResult> SyncBatch([FromBody] int[] bookIds)
    {
        if (bookIds == null || !bookIds.Any()) return BadRequest("No se proporcionaron IDs.");

        var books = await _dbContext.Books
            .Include(b => b.AudioTracks)
            .Where(b => bookIds.Contains(b.Id))
            .ToListAsync();

        int queuedCount = 0;
        foreach (var book in books)
        {
            if (book.AudioTracks.Any() && 
                book.ProcessingStatus != "SYNCED" && 
                book.ProcessingStatus != "PROCESSING" && 
                book.ProcessingStatus != "PENDING_SYNC")
            {
                book.ProcessingStatus = "PENDING_SYNC";
                await _queue.EnqueueAsync(book.Id);
                queuedCount++;
            }
        }

        await _dbContext.SaveChangesAsync();
        return Ok(new { Message = $"Se agregaron {queuedCount} libros a la cola de sincronización." });
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("{id}/syncmap")]
    public async Task<IActionResult> GetSyncMap(int id)
    {
        var book = await _dbContext.Books
            .Include(b => b.SyncMap)
            .FirstOrDefaultAsync(b => b.Id == id);
            
        if (book == null || book.SyncMap == null || string.IsNullOrEmpty(book.SyncMap.SyncMapJson))
            return NotFound();

        return Content(book.SyncMap.SyncMapJson, "application/json");
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpDelete("{id}/epub")]
    public async Task<IActionResult> DeleteEpub(int id)
    {
        var book = await _dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == id);
        if (book == null) return NotFound();

        if (!string.IsNullOrEmpty(book.EpubFilePath) && System.IO.File.Exists(book.EpubFilePath))
        {
            TryDeleteFile(book.EpubFilePath);
        }
        book.EpubFilePath = null;
        
        if (!book.AudioTracks.Any())
        {
            await _mediator.Send(new QuimeraReader.Application.Books.Commands.DeleteBooks.DeleteBooksCommand { Ids = new[] { book.Id } });
        }
        else 
        {
            await _dbContext.SaveChangesAsync();
        }
        return Ok();
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpDelete("{id}/audio")]
    public async Task<IActionResult> DeleteAudio(int id)
    {
        var book = await _dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == id);
        if (book == null) return NotFound();

        foreach (var track in book.AudioTracks)
        {
            if (!string.IsNullOrEmpty(track.FilePath) && System.IO.File.Exists(track.FilePath))
            {
                TryDeleteFile(track.FilePath);
            }
        }
        book.AudioTracks.Clear();
        
        if (string.IsNullOrEmpty(book.EpubFilePath))
        {
            await _mediator.Send(new QuimeraReader.Application.Books.Commands.DeleteBooks.DeleteBooksCommand { Ids = new[] { book.Id } });
        }
        else
        {
            await _dbContext.SaveChangesAsync();
        }
        return Ok();
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("audio-tracks/{id}/unmatch")]
    public async Task<IActionResult> UnmatchAudioTrack(int id)
    {
        var track = await _dbContext.BookAudioTracks.Include(t => t.Book).FirstOrDefaultAsync(t => t.Id == id);
        if (track == null) return NotFound();

        var unmatched = new QuimeraReader.Domain.Entities.UnmatchedAudioTrack
        {
            OriginalFileName = track.FileName ?? System.IO.Path.GetFileName(track.FilePath),
            PhysicalPath = track.FilePath,
            UploadedAt = DateTime.UtcNow,
            FileSizeBytes = new System.IO.FileInfo(track.FilePath).Exists ? new System.IO.FileInfo(track.FilePath).Length : 0
        };

        _dbContext.UnmatchedAudioTracks.Add(unmatched);
        
        if (track.Book != null)
        {
            track.Book.AudioTracks.Remove(track);
        }
        _dbContext.BookAudioTracks.Remove(track);
        
        await _dbContext.SaveChangesAsync();
        return Ok();
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("audio-tracks/{id}/reassign/{bookId}")]
    public async Task<IActionResult> ReassignAudioTrack(int id, int bookId)
    {
        var track = await _dbContext.BookAudioTracks.Include(t => t.Book).FirstOrDefaultAsync(t => t.Id == id);
        var targetBook = await _dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == bookId);
        
        if (track == null || targetBook == null) return NotFound();

        if (track.Book != null)
        {
            track.Book.AudioTracks.Remove(track);
        }

        int nextTrack = targetBook.AudioTracks.Any() ? targetBook.AudioTracks.Max(t => t.TrackNumber) + 1 : 1;
        track.TrackNumber = nextTrack;
        
        // Mover el archivo físicamente al directorio del nuevo libro
        string outDir = await GetBookOutputDirAsync(targetBook, _dbContext);
        if (!string.IsNullOrEmpty(outDir))
        {
            // Usar el nombre original si lo tenemos, si no, el del archivo actual
            string originalFileName = track.FileName ?? System.IO.Path.GetFileName(track.FilePath);
            string baseName = !string.IsNullOrEmpty(targetBook.EpubFilePath) 
                ? System.IO.Path.GetFileNameWithoutExtension(targetBook.EpubFilePath) 
                : LibraryPathUtils.SafeFileName(targetBook.Title, "audio");
                
            string newAudioPath = LibraryPathUtils.GetUniqueFilePath(outDir, baseName + $"_track{nextTrack}" + LibraryPathUtils.AudioExtension(originalFileName, track.FilePath));
            
            if (System.IO.File.Exists(track.FilePath))
            {
                // Crear el directorio si no existe
                if (!System.IO.Directory.Exists(outDir)) System.IO.Directory.CreateDirectory(outDir);
                System.IO.File.Move(track.FilePath, newAudioPath);
                track.FilePath = newAudioPath;
            }
        }

        targetBook.AudioTracks.Add(track);
        targetBook.ProcessingStatus = "PENDING_SYNC";

        await _dbContext.SaveChangesAsync();
        await _queue.EnqueueAsync(targetBook.Id);

        return Ok();
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpPut("bulk/status")]
    public async Task<IActionResult> BulkUpdateStatus([FromBody] BulkStatusUpdateRequest request)
    {
        var userId = User.GetUserId();
        var bookIds = await _dbContext.Books.Where(b => request.BookIds.Contains(b.Id)).Select(b => b.Id).ToListAsync();
        foreach (var bookId in bookIds)
        {
            var state = await UserBookStates.GetOrAddAsync(_dbContext, userId, bookId);
            // Un cambio hecho sin conexión no pisa lo que se leyó después en otro dispositivo
            if (request.ChangedAt.HasValue && ReadingProgressPolicy.IsStale(state.LastReadAt, ReadingProgressPolicy.ResolveReadAt(request.ChangedAt, DateTime.UtcNow))) continue;
            // Como antes, cambiar el estado en bloque no toca la fecha de lectura
            state.ReadingStatus = request.Status;
        }
        await _dbContext.SaveChangesAsync();
        return Ok();
    }

    [Authorize(Policy = Policies.Admin)]
        [HttpPut("{bookId}/metadata")]
    public async Task<IActionResult> UpdateMetadata(int bookId, [FromBody] UpdateMetadataRequest request)
    {
        await _mediator.Send(new QuimeraReader.Application.Books.Commands.UpdateMetadata.UpdateMetadataCommand 
        { 
            BookId = bookId,
            UserId = User.GetUserId(),
            Title = request.Title,
            ReadingStatus = request.ReadingStatus, 
            Categories = request.Categories 
        });
        return Ok();
    }

    /// <summary>
    /// Portadas candidatas: la del propio EPUB y las de todos los proveedores, con su tamaño real y los datos del libro
    /// al que pertenecen. Título y autor son editables (búsqueda aproximada); <paramref name="provider"/> filtra por origen.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("{bookId}/cover/search")]
    public async Task<IActionResult> SearchCovers(int bookId, [FromQuery] string? title, [FromQuery] string? author, [FromQuery] string? provider,
        [FromServices] CoverSearchService coverSearch, CancellationToken cancellationToken)
    {
        var book = await _dbContext.Books.Include(b => b.Authors).ThenInclude(ba => ba.Author).Include(b => b.Series).FirstOrDefaultAsync(b => b.Id == bookId, cancellationToken);
        if (book == null) return NotFound();
        return Ok(await coverSearch.SearchAsync(book, title, author, provider, cancellationToken));
    }

    /// <summary>
    /// Aplica una portada: se descarga y se guarda junto al libro (antes se guardaba la URL tal cual y la portada
    /// dependía de que el servicio externo siguiera ahí). Opcionalmente completa sinopsis, puntuación y categorías.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("{bookId}/cover")]
    public async Task<IActionResult> UpdateCover(int bookId, [FromBody] CoverSearchService.ApplyRequest request,
        [FromServices] CoverSearchService coverSearch, CancellationToken cancellationToken)
    {
        var book = await _dbContext.Books.FindAsync(new object[] { bookId }, cancellationToken);
        if (book == null) return NotFound();

        if (!await coverSearch.ApplyAsync(book, request, cancellationToken))
            return BadRequest("No se pudo obtener una imagen válida de esa portada.");
        await _dbContext.SaveChangesAsync(cancellationToken);
        return Ok();
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpPost("{bookId}/epub-locations")]
    [RequestSizeLimit(MaxEpubLocationsBytes)]
    public async Task<IActionResult> SaveEpubLocations(int bookId, [FromBody] string locationsJson)
    {
        if (!IsEpubLocations(locationsJson)) return BadRequest("Se esperaba la lista de posiciones del EPUB.");
        var book = await _dbContext.Books.FindAsync(bookId);
        if (book == null) return NotFound();
        // Las comparten todos los lectores: el primero las calcula y solo un admin puede cambiarlas
        if (!string.IsNullOrEmpty(book.EpubLocationsCache) && !User.IsAdmin()) return Ok();

        book.EpubLocationsCache = locationsJson;
        await _dbContext.SaveChangesAsync();
        return Ok();
    }

    private const int MaxEpubLocationsBytes = 2 * 1024 * 1024;

    /// <summary>Lo que guarda epub.js (locations.save()): un array JSON de "epubcfi(...)".</summary>
    private static bool IsEpubLocations(string? json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > MaxEpubLocationsBytes) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                && document.RootElement.GetArrayLength() > 0
                && document.RootElement.EnumerateArray().All(e => e.ValueKind == System.Text.Json.JsonValueKind.String
                    && e.GetString() is { } cfi && cfi.StartsWith("epubcfi(", StringComparison.Ordinal) && cfi.EndsWith(')'));
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpPut("{id}/offline")]
    public async Task<IActionResult> ToggleOfflineAvailability(int id, [FromQuery] bool isAvailable)
    {
        if (!await _dbContext.Books.AnyAsync(b => b.Id == id)) return NotFound();

        var state = await UserBookStates.GetOrAddAsync(_dbContext, User.GetUserId(), id);
        state.IsAvailableOffline = isAvailable;
        await _dbContext.SaveChangesAsync();

        return Ok(new { Id = id, state.IsAvailableOffline });
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpPost("{id}/annotations")]
    public async Task<IActionResult> CreateAnnotation(int id, [FromBody] QuimeraReader.Domain.Entities.BookAnnotation annotation)
    {
        if (!await _dbContext.Books.AnyAsync(b => b.Id == id)) return NotFound();

        var userId = User.GetUserId();
        annotation.Id = 0;
        annotation.BookId = id;
        annotation.UserId = userId;
        annotation.Book = null;
        // Una marca hecha sin conexión conserva su hora: la de audio se compara con la última lectura
        annotation.CreatedAt = annotation.CreatedAt == default ? DateTime.UtcNow : ReadingProgressPolicy.ResolveReadAt(annotation.CreatedAt, DateTime.UtcNow);
        annotation.UpdatedAt = DateTime.UtcNow;

        // "Seguir escuchando aquí": una por libro y usuario, la nueva sustituye a la anterior
        if (annotation.Kind == QuimeraReader.Domain.Entities.BookAnnotation.ListenKind)
        {
            var previous = await _dbContext.BookAnnotations
                .Where(a => a.BookId == id && a.UserId == userId && a.Kind == QuimeraReader.Domain.Entities.BookAnnotation.ListenKind)
                .ToListAsync();
            _dbContext.BookAnnotations.RemoveRange(previous);
        }

        _dbContext.BookAnnotations.Add(annotation);
        await _dbContext.SaveChangesAsync();

        return Ok(annotation);
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("{id}/annotations")]
    public async Task<IActionResult> GetAnnotations(int id)
    {
        var userId = User.GetUserId();
        var annotations = await _dbContext.BookAnnotations
            .Where(a => a.BookId == id && a.UserId == userId)
            .OrderBy(a => a.CreatedAt)
            .Select(a => new
            {
                a.Id,
                a.CfiRange,
                a.SelectedText,
                a.ColorHex,
                a.Note,
                a.CreatedAt,
                a.Kind,
                a.AudioPosition,
                a.AudioTrackNumber
            })
            .ToListAsync();

        return Ok(annotations);
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpPut("{id}/annotations/{annotationId}")]
    public async Task<IActionResult> UpdateAnnotation(int id, int annotationId, [FromBody] QuimeraReader.Domain.Entities.BookAnnotation updatedAnnotation)
    {
        var userId = User.GetUserId();
        var annotation = await _dbContext.BookAnnotations.FirstOrDefaultAsync(a => a.Id == annotationId && a.BookId == id && a.UserId == userId);
        if (annotation == null) return NotFound();

        annotation.Note = updatedAnnotation.Note;
        annotation.ColorHex = updatedAnnotation.ColorHex;
        annotation.UpdatedAt = DateTime.UtcNow;
        
        await _dbContext.SaveChangesAsync();
        return Ok(annotation);
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpDelete("{id}/annotations/{annotationId}")]
    public async Task<IActionResult> DeleteAnnotation(int id, int annotationId)
    {
        var userId = User.GetUserId();
        var annotation = await _dbContext.BookAnnotations.FirstOrDefaultAsync(a => a.Id == annotationId && a.BookId == id && a.UserId == userId);
        if (annotation == null) return NotFound();

        _dbContext.BookAnnotations.Remove(annotation);
        await _dbContext.SaveChangesAsync();
        
        return NoContent();
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("all-audios")]
    public async Task<ActionResult<IEnumerable<QuimeraReader.Application.Books.DTOs.ManagedAudioDto>>> GetAllAudios()
    {
        var unmatched = await _dbContext.UnmatchedAudioTracks.Select(u => new QuimeraReader.Application.Books.DTOs.ManagedAudioDto
        {
            Id = u.Id,
            IsMatched = false,
            FileName = u.OriginalFileName,
            BookTitle = ""
        }).ToListAsync();

        var matchedEntities = await _dbContext.BookAudioTracks.Include(t => t.Book).Select(m => new 
        {
            m.Id,
            m.FileName,
            m.FilePath,
            m.BookId,
            BookTitle = m.Book != null ? m.Book.Title : ""
        }).ToListAsync();

        var matched = matchedEntities.Select(m => new QuimeraReader.Application.Books.DTOs.ManagedAudioDto
        {
            Id = m.Id,
            IsMatched = true,
            FileName = string.IsNullOrEmpty(m.FileName) ? System.IO.Path.GetFileName(m.FilePath) : m.FileName,
            BookId = m.BookId,
            BookTitle = m.BookTitle
        }).ToList();

        return Ok(unmatched.Concat(matched).OrderBy(x => x.IsMatched).ThenBy(x => x.FileName));
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("unmatched-audios")]
    public async Task<ActionResult<IEnumerable<QuimeraReader.Domain.Entities.UnmatchedAudioTrack>>> GetUnmatchedAudios()
    {
        return await _dbContext.UnmatchedAudioTracks.OrderByDescending(u => u.UploadedAt).ToListAsync();
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpDelete("unmatched-audios/{id}")]
    public async Task<IActionResult> DeleteUnmatchedAudio(int id)
    {
        var audio = await _dbContext.UnmatchedAudioTracks.FindAsync(id);
        if (audio == null) return NotFound();
        TryDeleteFile(audio.PhysicalPath);
        _dbContext.UnmatchedAudioTracks.Remove(audio);
        await _dbContext.SaveChangesAsync();
        return Ok();
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("unmatched-audios/{id}/match/{bookId}")]
    public async Task<IActionResult> MatchUnmatchedAudio(int id, int bookId)
    {
        var audio = await _dbContext.UnmatchedAudioTracks.FindAsync(id);
        var book = await _dbContext.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == bookId);
        if (audio == null || book == null) return NotFound();
        
        int nextTrack = book.AudioTracks.Any() ? book.AudioTracks.Max(t => t.TrackNumber) + 1 : 1;
        
        string outDir = await GetBookOutputDirAsync(book, _dbContext);
        string newAudioPath = audio.PhysicalPath;
        if (!string.IsNullOrEmpty(outDir))
        {
            string baseName = !string.IsNullOrEmpty(book.EpubFilePath)
                ? Path.GetFileNameWithoutExtension(book.EpubFilePath)
                : LibraryPathUtils.SafeFileName(book.Title, "audio");
            newAudioPath = LibraryPathUtils.GetUniqueFilePath(outDir, baseName + $"_track{nextTrack}" + LibraryPathUtils.AudioExtension(audio.OriginalFileName, audio.PhysicalPath));
            Directory.CreateDirectory(outDir);
            if (System.IO.File.Exists(audio.PhysicalPath))
            {
                System.IO.File.Move(audio.PhysicalPath, newAudioPath);
            }
        }
        
        book.AudioTracks.Add(new QuimeraReader.Domain.Entities.BookAudioTrack { FilePath = newAudioPath, TrackNumber = nextTrack, FileName = LibraryPathUtils.SafeFileName(audio.OriginalFileName) });
        book.ProcessingStatus = "PENDING_SYNC";
        _dbContext.UnmatchedAudioTracks.Remove(audio);
        await _dbContext.SaveChangesAsync();
        
        await _queue.EnqueueAsync(book.Id);
        
        return Ok();
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("unmatched-audios/{id}/stream")]
    [HttpHead("unmatched-audios/{id}/stream")]
    public async Task<IActionResult> StreamUnmatchedAudio(int id)
    {
        var audio = await _dbContext.UnmatchedAudioTracks.FindAsync(id);
        if (audio == null || !System.IO.File.Exists(audio.PhysicalPath)) return NotFound();
        
        string ext = System.IO.Path.GetExtension(audio.PhysicalPath).ToLower();
        string mimeType = ext switch {
            ".mp3" => "audio/mpeg",
            ".m4a" => "audio/mp4",
            ".m4b" => "audio/mp4",
            ".ogg" => "audio/ogg",
            ".wav" => "audio/wav",
            _ => "application/octet-stream"
        };
        return PhysicalFile(audio.PhysicalPath, mimeType, enableRangeProcessing: true);
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPost("unmatched-audios/auto-match")]
    public IActionResult AutoMatchUnmatchedAudios([FromServices] Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopeFactory)
    {
        _ = Task.Run(async () => {
            try {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<QuimeraReader.Infrastructure.AppDbContext>();
                var audioMatchingService = scope.ServiceProvider.GetRequiredService<QuimeraReader.Infrastructure.Services.AudioMatchingService>();
                
                var unmatched = await db.UnmatchedAudioTracks.ToListAsync();
                foreach (var audio in unmatched)
                {
                    var matchId = await audioMatchingService.TryMatchAudioToBookAsync(audio.PhysicalPath);
                    if (matchId.HasValue)
                    {
                        var book = await db.Books.Include(b => b.AudioTracks).FirstOrDefaultAsync(b => b.Id == matchId.Value);
                        if (book != null)
                        {
                            int nextTrack = book.AudioTracks.Any() ? book.AudioTracks.Max(t => t.TrackNumber) + 1 : 1;
                            
                            string outDir = await GetBookOutputDirAsync(book, db);
                            string newAudioPath = audio.PhysicalPath;
                            if (!string.IsNullOrEmpty(outDir))
                            {
                                string baseName = !string.IsNullOrEmpty(book.EpubFilePath)
                    ? Path.GetFileNameWithoutExtension(book.EpubFilePath)
                    : LibraryPathUtils.SafeFileName(book.Title, "audio");
                newAudioPath = LibraryPathUtils.GetUniqueFilePath(outDir, baseName + $"_track{nextTrack}" + LibraryPathUtils.AudioExtension(audio.OriginalFileName, audio.PhysicalPath));
                                Directory.CreateDirectory(outDir);
                                if (System.IO.File.Exists(audio.PhysicalPath))
                                {
                                    System.IO.File.Move(audio.PhysicalPath, newAudioPath);
                                }
                            }
                            
                            book.AudioTracks.Add(new QuimeraReader.Domain.Entities.BookAudioTrack { FilePath = newAudioPath, TrackNumber = nextTrack, FileName = LibraryPathUtils.SafeFileName(audio.OriginalFileName) });
                            book.ProcessingStatus = "PENDING_SYNC";
                            db.UnmatchedAudioTracks.Remove(audio);
                            await db.SaveChangesAsync();

                            var queue = scope.ServiceProvider.GetService<QuimeraReader.Infrastructure.Services.AudioAlignmentQueue>();
                            if (queue != null) {
                                await queue.EnqueueAsync(book.Id);
                            }
                        }
                    }
                }
            } catch (Exception ex) {
                _logger.LogError(ex, "Error al emparejar los audios sin libro");
            }
        });
        return Ok("El proceso ha iniciado en segundo plano. Esto tardará unos minutos.");
    }

    private void TryDeleteFile(string? path)
    {
        try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); }
        catch (Exception ex) when (FolderAccess.IsAccessError(ex)) { _logger.LogWarning(ex, "No se pudo borrar {Path}", path); }
    }

    private static Task<string> GetBookOutputDirAsync(QuimeraReader.Domain.Entities.Book book, QuimeraReader.Infrastructure.AppDbContext db) =>
        LibraryPathUtils.GetBookOutputDirAsync(book, db);
}
public class ScanRequest 
{ 
    public string FolderPath { get; set; } = string.Empty; 
}
