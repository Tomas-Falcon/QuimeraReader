using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QuimeraReader.Application.Common;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Infrastructure.Services;

/// <summary>
/// Copias de seguridad de lo que el usuario ha hecho con sus libros.
/// - JSON (manifest): estado, progreso, sin conexión, notas, saga y universo. Sirve si los archivos siguen en disco.
/// - ZIP: el mismo manifest más EPUB, audios, portada y sincronización de cada libro. Sirve aunque se pierdan los archivos.
/// La restauración identifica cada libro por hash, luego ISBN, luego título + primer autor.
/// </summary>
public class BackupService
{
    public const int ManifestVersion = 1;
    public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly AppDbContext _db;
    private readonly EpubScannerService _scanner;
    private readonly ILogger<BackupService> _logger;

    // Restauración: usuarios por nombre y dueño (primer admin) para las copias anteriores a los usuarios
    private Dictionary<string, int> _userIds = new(StringComparer.OrdinalIgnoreCase);
    private int? _ownerId;

    public BackupService(AppDbContext db, EpubScannerService scanner, ILogger<BackupService> logger)
    {
        _db = db;
        _scanner = scanner;
        _logger = logger;
    }

    public class Manifest
    {
        public int Version { get; set; } = ManifestVersion;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public bool IncludesFiles { get; set; }
        public List<BackupBook> Books { get; set; } = new();
        public List<BackupUniverse> Universes { get; set; } = new();
        /// <summary>Correcciones a mano, de cualquier libro (aunque no tenga estado ni archivos en la copia). Las copias anteriores no las traen.</summary>
        public List<BackupCorrection> Corrections { get; set; } = new();
        public List<BackupSeries> Series { get; set; } = new();

        [JsonIgnore] public bool IsEmpty => Books.Count == 0 && Universes.Count == 0 && Corrections.Count == 0 && Series.Count == 0;
    }

    /// <summary>Lo justo para volver a encontrar un libro.</summary>
    public class BackupBookRef
    {
        public string? Hash { get; set; }
        public string? Isbn { get; set; }
        public string Title { get; set; } = "";
        public List<string> Authors { get; set; } = new();
    }

    public class BackupCorrection
    {
        public BackupBookRef Book { get; set; } = new();
        public bool SeriesEditedByUser { get; set; }
        /// <summary>Con SeriesEditedByUser, null = el usuario dejó el libro sin saga.</summary>
        public string? SeriesName { get; set; }
        public double? SeriesVolume { get; set; }
        public string? SeriesNumberUnit { get; set; }
        public double? GroupedInVolume { get; set; }
        public string? EditionGroup { get; set; }
    }

    /// <summary>Saga con nombres unidos o portada elegida.</summary>
    public class BackupSeries
    {
        public string Name { get; set; } = "";
        public List<string> Aliases { get; set; } = new();
        public BackupBookRef? Cover { get; set; }
    }

    public class BackupUniverse
    {
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public List<string> Series { get; set; } = new();
        /// <summary>Libros sueltos del universo (los que no van por saga).</summary>
        public List<BackupUniverseBook> Books { get; set; } = new();
    }

    public class BackupUniverseBook
    {
        public string Title { get; set; } = "";
        public string? Author { get; set; }
    }

    public class BackupBook
    {
        public int OriginalId { get; set; }
        public string? Hash { get; set; }
        public string? Isbn { get; set; }
        public string Title { get; set; } = "";
        public List<string> Authors { get; set; } = new();
        public string? ReadingStatus { get; set; }
        public DateTime? LastReadAt { get; set; }
        public double? PercentageCompleted { get; set; }
        public string? CurrentEpubCfi { get; set; }
        public double? CurrentAudioPosition { get; set; }
        public int? CurrentAudioTrackNumber { get; set; }
        public bool IsAvailableOffline { get; set; }
        public bool IsReadInHardcover { get; set; }
        public string? SeriesName { get; set; }
        public double? SeriesVolume { get; set; }
        public string? SeriesNumberUnit { get; set; }
        public string? UniverseName { get; set; }
        public string? SyncMapJson { get; set; }
        public List<BackupAnnotation> Annotations { get; set; } = new();
        public List<BackupAudioTrack> AudioTracks { get; set; } = new();
        /// <summary>Estado de cada usuario (por nombre). Las copias anteriores a los usuarios no lo traen.</summary>
        public List<BackupUserState> UserStates { get; set; } = new();
        /// <summary>Ratos de lectura de cada usuario. Las copias anteriores no los traen.</summary>
        public List<BackupReadingSession> ReadingSessions { get; set; } = new();
        /// <summary>Rutas dentro del ZIP (null en la copia solo JSON o si el archivo no existía).</summary>
        public string? EpubEntry { get; set; }
        public string? CoverEntry { get; set; }
    }

    public class BackupUserState
    {
        public string UserName { get; set; } = "";
        public string? ReadingStatus { get; set; }
        public DateTime? LastReadAt { get; set; }
        public double? PercentageCompleted { get; set; }
        public string? CurrentEpubCfi { get; set; }
        public double? CurrentAudioPosition { get; set; }
        public int? CurrentAudioTrackNumber { get; set; }
        public bool IsAvailableOffline { get; set; }
        public bool IsReadInHardcover { get; set; }
    }

    public class BackupReadingSession
    {
        public string UserName { get; set; } = "";
        public DateTime StartedAt { get; set; }
        public DateTime EndedAt { get; set; }
        public int ActiveSeconds { get; set; }
        public int WordsRead { get; set; }
        public double? StartPercentage { get; set; }
        public double? EndPercentage { get; set; }
    }

    public class BackupAnnotation
    {
        /// <summary>Dueño de la marca (null en copias anteriores a los usuarios).</summary>
        public string? UserName { get; set; }
        public string CfiRange { get; set; } = "";
        public string SelectedText { get; set; } = "";
        public string? Note { get; set; }
        public string? ColorHex { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    public class BackupAudioTrack
    {
        public int TrackNumber { get; set; }
        public string? FileName { get; set; }
        public string? OriginalPath { get; set; }
        public string? Entry { get; set; }
    }

    public class RestoreReport
    {
        public int BooksInBackup { get; set; }
        public int MatchedByHash { get; set; }
        public int MatchedByIsbn { get; set; }
        public int MatchedByTitle { get; set; }
        public int Imported { get; set; }
        public int AnnotationsAdded { get; set; }
        public int AudioTracksAdded { get; set; }
        public List<string> NotFound { get; set; } = new();
        public List<string> Errors { get; set; } = new();
        public int UniversesApplied { get; set; }
        /// <summary>Universos a los que aún les falta alguna saga o libro por importar.</summary>
        public int UniversesPending { get; set; }
        public int CorrectionsApplied { get; set; }
        /// <summary>Correcciones a mano (o portadas de saga) cuyo libro aún no se ha importado.</summary>
        public int CorrectionsPending { get; set; }
        /// <summary>Lo que no se pudo restaurar: libros sin encontrar o con error, y las sagas y libros que faltan en cada universo.</summary>
        [JsonIgnore] public Manifest Remaining { get; set; } = new();
    }

    private async Task<string?> GetLibraryRootAsync(CancellationToken cancellationToken) =>
        await _db.SystemSettings.AsNoTracking().Where(s => s.Key == "LibraryRootPath").Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);

    /// <summary>Libros con algo del usuario: estado, progreso, sin conexión, notas o audio.</summary>
    public async Task<Manifest> BuildManifestAsync(CancellationToken cancellationToken = default)
    {
        var books = await _db.Books.AsNoTracking()
            .Include(b => b.Authors).ThenInclude(ba => ba.Author)
            .Include(b => b.Annotations)
            .Include(b => b.AudioTracks)
            .Include(b => b.SyncMap)
            .Include(b => b.Series)
            .Include(b => b.Universe)
            .Include(b => b.UserStates)
            .Where(b => (b.ReadingStatus != null && b.ReadingStatus != "Unread") || b.IsAvailableOffline || b.LastReadAt != null
                        || b.PercentageCompleted > 0 || b.CurrentAudioPosition > 0 || b.CurrentEpubCfi != null
                        || b.Annotations.Any() || b.AudioTracks.Any() || b.UserStates.Any()
                        || _db.ReadingSessions.Any(s => s.BookId == b.Id))
            .AsSplitQuery()
            .OrderBy(b => b.Id)
            .ToListAsync(cancellationToken);

        var userNames = await _db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.UserName ?? "", cancellationToken);
        string? NameOf(int? userId) => userId.HasValue ? userNames.GetValueOrDefault(userId.Value) : null;

        var sessions = (await _db.ReadingSessions.AsNoTracking().OrderBy(s => s.StartedAt).ToListAsync(cancellationToken)).ToLookup(s => s.BookId);

        var manifest = new Manifest();
        foreach (var b in books)
        {
            manifest.Books.Add(new BackupBook
            {
                OriginalId = b.Id,
                Hash = b.ContentHash,
                Isbn = b.Isbn,
                Title = b.Title,
                Authors = b.Authors.Where(a => a.Author != null).Select(a => a.Author.Name).ToList(),
                ReadingStatus = b.ReadingStatus,
                LastReadAt = b.LastReadAt,
                PercentageCompleted = b.PercentageCompleted,
                CurrentEpubCfi = b.CurrentEpubCfi,
                CurrentAudioPosition = b.CurrentAudioPosition,
                CurrentAudioTrackNumber = b.CurrentAudioTrackNumber,
                IsAvailableOffline = b.IsAvailableOffline,
                IsReadInHardcover = b.IsReadInHardcover,
                SeriesName = b.Series?.Name,
                SeriesVolume = b.SeriesVolume,
                SeriesNumberUnit = b.SeriesNumberUnit,
                UniverseName = b.Universe?.Name,
                SyncMapJson = b.SyncMap?.SyncMapJson,
                UserStates = b.UserStates.Where(s => NameOf(s.UserId) != null).OrderBy(s => s.UserId).Select(s => new BackupUserState
                {
                    UserName = NameOf(s.UserId)!, ReadingStatus = s.ReadingStatus, LastReadAt = s.LastReadAt,
                    PercentageCompleted = s.PercentageCompleted, CurrentEpubCfi = s.CurrentEpubCfi,
                    CurrentAudioPosition = s.CurrentAudioPosition, CurrentAudioTrackNumber = s.CurrentAudioTrackNumber,
                    IsAvailableOffline = s.IsAvailableOffline, IsReadInHardcover = s.IsReadInHardcover
                }).ToList(),
                ReadingSessions = sessions[b.Id].Where(s => NameOf(s.UserId) != null).Select(s => new BackupReadingSession
                {
                    UserName = NameOf(s.UserId)!, StartedAt = s.StartedAt, EndedAt = s.EndedAt, ActiveSeconds = s.ActiveSeconds,
                    WordsRead = s.WordsRead, StartPercentage = s.StartPercentage, EndPercentage = s.EndPercentage
                }).ToList(),
                Annotations = b.Annotations.OrderBy(a => a.CreatedAt).Select(a => new BackupAnnotation
                {
                    UserName = NameOf(a.UserId),
                    CfiRange = a.CfiRange, SelectedText = a.SelectedText, Note = a.Note, ColorHex = a.ColorHex,
                    CreatedAt = a.CreatedAt, UpdatedAt = a.UpdatedAt
                }).ToList(),
                AudioTracks = b.AudioTracks.OrderBy(t => t.TrackNumber).Select(t => new BackupAudioTrack
                {
                    TrackNumber = t.TrackNumber, FileName = t.FileName, OriginalPath = t.FilePath
                }).ToList()
            });
        }

        // Los universos los crea el usuario: no salen de los EPUB, así que se guardan todos
        var universes = await _db.Universes.AsNoTracking()
            .Select(u => new { u.Name, u.Description, Series = u.Series.Select(s => s.Name).ToList() })
            .ToListAsync(cancellationToken);
        var standalone = await _db.Books.AsNoTracking()
            .Where(b => b.UniverseId != null)
            .Select(b => new { UniverseName = b.Universe!.Name, b.Title, Author = b.Authors.OrderBy(a => a.AuthorId).Select(a => a.Author.Name).FirstOrDefault() })
            .ToListAsync(cancellationToken);
        manifest.Universes = universes.Select(u => new BackupUniverse
        {
            Name = u.Name,
            Description = u.Description,
            Series = u.Series,
            Books = standalone.Where(b => b.UniverseName == u.Name).Select(b => new BackupUniverseBook { Title = b.Title, Author = b.Author }).ToList()
        }).ToList();

        var corrected = await _db.Books.AsNoTracking().Include(b => b.Authors).ThenInclude(ba => ba.Author).Include(b => b.Series)
            .Where(b => b.SeriesEditedByUser || b.GroupedInVolume != null || b.EditionGroup != null)
            .AsSplitQuery().OrderBy(b => b.Id).ToListAsync(cancellationToken);
        manifest.Corrections = corrected.Select(b => new BackupCorrection
        {
            Book = RefTo(b), SeriesEditedByUser = b.SeriesEditedByUser,
            SeriesName = b.Series?.Name, SeriesVolume = b.SeriesVolume, SeriesNumberUnit = b.SeriesNumberUnit,
            GroupedInVolume = b.GroupedInVolume, EditionGroup = b.EditionGroup
        }).ToList();

        var series = await _db.Series.AsNoTracking().Where(s => s.Aliases != null || s.CoverBookId != null).OrderBy(s => s.Id).ToListAsync(cancellationToken);
        var coverIds = series.Select(s => s.CoverBookId).OfType<int>().ToList();
        var covers = await _db.Books.AsNoTracking().Include(b => b.Authors).ThenInclude(ba => ba.Author)
            .Where(b => coverIds.Contains(b.Id)).ToDictionaryAsync(b => b.Id, cancellationToken);
        manifest.Series = series.Select(s => new BackupSeries
        {
            Name = s.Name,
            Aliases = SeriesMaintenance.SplitAliases(s.Aliases).ToList(),
            Cover = s.CoverBookId is { } id && covers.TryGetValue(id, out var cover) ? RefTo(cover) : null
        }).ToList();

        return manifest;
    }

    private static BackupBookRef RefTo(Book book) => new()
    {
        Hash = book.ContentHash, Isbn = book.Isbn, Title = book.Title,
        Authors = book.Authors.Where(a => a.Author != null).Select(a => a.Author.Name).ToList()
    };

    /// <summary>Escribe el ZIP (manifest.json + archivos de cada libro) en <paramref name="output"/>, que debe admitir escritura síncrona.</summary>
    public async Task WriteZipAsync(Stream output, CancellationToken cancellationToken = default)
    {
        var manifest = await BuildManifestAsync(cancellationToken);
        manifest.IncludesFiles = true;
        var libraryRoot = await GetLibraryRootAsync(cancellationToken);

        var paths = await _db.Books.AsNoTracking()
            .Where(b => manifest.Books.Select(m => m.OriginalId).Contains(b.Id))
            .Select(b => new { b.Id, b.EpubFilePath, b.CoverImagePath })
            .ToDictionaryAsync(b => b.Id, cancellationToken);

        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var book in manifest.Books)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var epub = LibraryPathResolver.Resolve(paths[book.OriginalId].EpubFilePath, libraryRoot);
            if (epub != null && book.Hash == null)
            {
                book.Hash = await BookFingerprint.ComputeAsync(epub, cancellationToken);
            }
            var folder = $"books/{book.Hash ?? "book-" + book.OriginalId}";

            if (epub != null)
            {
                // Con la extensión real: un cómic (.cbz) se restaura como cómic, no como EPUB
                book.EpubEntry = $"{folder}/book{BookFileExtension(epub)}";
                await AddFileAsync(zip, epub, book.EpubEntry, CompressionLevel.NoCompression, cancellationToken);
            }

            var cover = LibraryPathResolver.Resolve(paths[book.OriginalId].CoverImagePath, libraryRoot);
            if (cover != null)
            {
                book.CoverEntry = $"{folder}/cover{Path.GetExtension(cover).ToLowerInvariant()}";
                await AddFileAsync(zip, cover, book.CoverEntry, CompressionLevel.NoCompression, cancellationToken);
            }

            foreach (var track in book.AudioTracks)
            {
                var audio = LibraryPathResolver.Resolve(track.OriginalPath, libraryRoot);
                if (audio == null) continue;
                track.Entry = $"{folder}/audio/{track.TrackNumber:D3}{Path.GetExtension(audio).ToLowerInvariant()}";
                await AddFileAsync(zip, audio, track.Entry, CompressionLevel.NoCompression, cancellationToken);
            }
        }

        var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
        await using (var stream = manifestEntry.Open())
        {
            await JsonSerializer.SerializeAsync(stream, manifest, JsonOptions, cancellationToken);
        }
    }

    private static async Task AddFileAsync(ZipArchive zip, string path, string entryName, CompressionLevel level, CancellationToken cancellationToken)
    {
        // EPUB, MP3 y JPG ya vienen comprimidos: guardarlos sin comprimir ahorra CPU sin apenas perder espacio
        var entry = zip.CreateEntry(entryName, level);
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        await using var target = entry.Open();
        await source.CopyToAsync(target, cancellationToken);
    }

    /// <summary>Restaura un manifest (JSON) o un ZIP. Con ZIP, los libros que no estén en la biblioteca se importan desde él.</summary>
    public async Task<RestoreReport> RestoreAsync(Stream input, bool isZip, CancellationToken cancellationToken = default)
    {
        if (!isZip)
        {
            var manifest = await JsonSerializer.DeserializeAsync<Manifest>(input, JsonOptions, cancellationToken)
                           ?? throw new QuimeraReader.Application.Common.InvalidBackupException("La copia de seguridad está vacía.");
            return await RestoreManifestAsync(manifest, null, cancellationToken);
        }

        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var manifestEntry = zip.GetEntry("manifest.json") ?? throw new QuimeraReader.Application.Common.InvalidBackupException("El ZIP no contiene manifest.json.");
        Manifest? zipManifest;
        await using (var stream = manifestEntry.Open())
        {
            zipManifest = await JsonSerializer.DeserializeAsync<Manifest>(stream, JsonOptions, cancellationToken);
        }
        return await RestoreManifestAsync(zipManifest ?? throw new QuimeraReader.Application.Common.InvalidBackupException("manifest.json está vacío."), zip, cancellationToken);
    }

    private async Task<RestoreReport> RestoreManifestAsync(Manifest manifest, ZipArchive? zip, CancellationToken cancellationToken)
    {
        if (manifest.Version > ManifestVersion) throw new QuimeraReader.Application.Common.InvalidBackupException($"Copia de una versión más nueva ({manifest.Version}).");
        var report = new RestoreReport { BooksInBackup = manifest.Books.Count };
        var libraryRoot = await GetLibraryRootAsync(cancellationToken);
        _userIds = await _db.Users.AsNoTracking().Where(u => u.UserName != null)
            .ToDictionaryAsync(u => u.UserName!, u => u.Id, StringComparer.OrdinalIgnoreCase, cancellationToken);
        _ownerId = await Identity.LegacyDataClaimer.FirstAdminIdAsync(_db, cancellationToken);

        // Antes que los libros: los que vengan con un nombre viejo entran ya en la saga unida
        var missingNames = await RestoreSeriesNamesAsync(manifest.Series, cancellationToken);

        foreach (var item in manifest.Books)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var label = $"{item.Title} ({string.Join(", ", item.Authors)})";
            try
            {
                var book = await FindAsync(item, report, cancellationToken);
                if (book == null && zip != null && item.EpubEntry != null && zip.GetEntry(item.EpubEntry) is { } epubEntry)
                {
                    book = await ImportFromZipAsync(epubEntry, item, cancellationToken);
                    report.Imported++;
                }
                if (book == null)
                {
                    report.NotFound.Add(label);
                    report.Remaining.Books.Add(item);
                    continue;
                }

                await ApplyAsync(book, item, zip, libraryRoot, report, cancellationToken);
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "No se pudo restaurar {Book}", label);
                report.Errors.Add($"{label}: {QuimeraReader.Application.Common.IUserFacingError.MessageFor(ex)}");
                report.Remaining.Books.Add(item);
                _db.ChangeTracker.Clear();
            }
        }

        await RestoreCorrectionsAsync(manifest, report, cancellationToken);
        // Las que solo han aparecido con los libros de esta misma copia; el resto queda pendiente
        foreach (var item in await RestoreSeriesNamesAsync(missingNames, cancellationToken))
        {
            var pending = report.Remaining.Series.FirstOrDefault(s => s.Name == item.Name);
            if (pending == null) report.Remaining.Series.Add(new BackupSeries { Name = item.Name, Aliases = item.Aliases });
            else pending.Aliases = item.Aliases;
        }
        await RestoreUniversesAsync(manifest.Universes, report, cancellationToken);
        return report;
    }

    /// <returns>Las que aún no tienen ningún libro. No se crean vacías: la limpieza de sagas huérfanas las borraría con sus nombres.</returns>
    private async Task<List<BackupSeries>> RestoreSeriesNamesAsync(List<BackupSeries> saved, CancellationToken cancellationToken)
    {
        var missing = new List<BackupSeries>();
        foreach (var item in saved.Where(s => s.Aliases.Count > 0 && !string.IsNullOrWhiteSpace(s.Name)))
        {
            bool exists = false;
            foreach (var name in item.Aliases.Prepend(item.Name))
                exists = exists || await _db.Series.AnyAsync(s => s.Books.Any() && EF.Functions.Collate(s.Name, "NOCASE") == name, cancellationToken);
            if (!exists) { missing.Add(item); continue; }

            var series = await SeriesAssigner.FindOrCreateAsync(_db, item.Name, cancellationToken);
            SeriesMaintenance.AddAliases(series, item.Aliases);
            await _db.SaveChangesAsync(cancellationToken);

            // El escáner pudo volver a crear las que el usuario había unido
            var split = new List<int>();
            foreach (var alias in item.Aliases)
                split.AddRange(await _db.Series.Where(s => s.Id != series.Id && EF.Functions.Collate(s.Name, "NOCASE") == alias).Select(s => s.Id).ToListAsync(cancellationToken));
            if (split.Count == 0) continue;
            await SeriesMaintenance.MergeAsync(_db, series, split, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
        }
        return missing;
    }

    /// <summary>
    /// Vuelve a aplicar lo corregido a mano, sin pisar lo que el usuario haya corregido después. Lo de los libros que
    /// aún no están queda pendiente.
    /// </summary>
    private async Task RestoreCorrectionsAsync(Manifest manifest, RestoreReport report, CancellationToken cancellationToken)
    {
        foreach (var item in manifest.Corrections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var book = await FindAsync(item.Book, cancellationToken);
            if (book == null) { report.CorrectionsPending++; report.Remaining.Corrections.Add(item); continue; }

            if (item.SeriesEditedByUser && !book.SeriesEditedByUser)
            {
                var series = string.IsNullOrWhiteSpace(item.SeriesName) ? null : await SeriesAssigner.FindOrCreateAsync(_db, item.SeriesName, cancellationToken);
                if (series?.Id == 0) await _db.SaveChangesAsync(cancellationToken);
                book.SeriesId = series?.Id;
                (book.SeriesVolume, book.SeriesNumberUnit) = series == null ? (null, null) : (item.SeriesVolume, item.SeriesNumberUnit);
                book.SeriesEditedByUser = true;
            }
            if (book.SeriesNumberUnit is "chapter" or "issue") book.GroupedInVolume ??= item.GroupedInVolume;
            await EditionGroups.JoinAsync(_db, book, item.EditionGroup, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            report.CorrectionsApplied++;
        }

        foreach (var item in manifest.Series.Where(s => s.Cover != null))
        {
            var cover = await FindAsync(item.Cover!, cancellationToken);
            if (cover == null) { report.CorrectionsPending++; report.Remaining.Series.Add(new BackupSeries { Name = item.Name, Cover = item.Cover }); continue; }
            var series = await _db.Series.FirstOrDefaultAsync(s => s.Id == cover.SeriesId, cancellationToken);
            if (series == null || !(SeriesMaintenance.SplitAliases(series.Aliases).Append(series.Name)).Contains(item.Name, StringComparer.OrdinalIgnoreCase)) continue;
            series.CoverBookId ??= cover.Id;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private Task<Book?> FindAsync(BackupBookRef book, CancellationToken cancellationToken) =>
        FindAsync(new BackupBook { Hash = book.Hash, Isbn = book.Isbn, Title = book.Title, Authors = book.Authors }, new RestoreReport(), cancellationToken);

    /// <summary>
    /// Recrea los universos y les vuelve a asignar sus sagas y libros sueltos (por nombre). Idempotente: lo que aún
    /// no existe (la saga o el libro todavía no se ha importado) cuenta como pendiente para un intento posterior.
    /// </summary>
    private async Task RestoreUniversesAsync(List<BackupUniverse> universes, RestoreReport report, CancellationToken cancellationToken)
    {
        foreach (var item in universes)
        {
            var universe = await _db.Universes.FirstOrDefaultAsync(u => EF.Functions.Collate(u.Name, "NOCASE") == item.Name, cancellationToken);
            if (universe == null)
            {
                universe = new Universe { Name = item.Name, Description = item.Description };
                _db.Universes.Add(universe);
                await _db.SaveChangesAsync(cancellationToken);
            }

            var missing = new BackupUniverse { Name = item.Name, Description = item.Description };
            foreach (var seriesName in item.Series)
            {
                var series = await _db.Series.FirstOrDefaultAsync(s => EF.Functions.Collate(s.Name, "NOCASE") == seriesName, cancellationToken);
                if (series == null) { missing.Series.Add(seriesName); continue; }
                series.UniverseId ??= universe.Id;
            }
            foreach (var standalone in item.Books)
            {
                var title = TextNormalizer.Fold(standalone.Title);
                var author = TextNormalizer.Fold(standalone.Author);
                var candidates = await _db.Books.Include(b => b.Authors).ThenInclude(ba => ba.Author)
                    .Where(b => EF.Functions.Collate(b.Title, "NOCASE") == standalone.Title).ToListAsync(cancellationToken);
                var book = candidates.FirstOrDefault(b => TextNormalizer.Fold(b.Title) == title
                    && (author.Length == 0 || b.Authors.Any(a => a.Author != null && TextNormalizer.Fold(a.Author.Name) == author)));
                if (book == null) { missing.Books.Add(standalone); continue; }
                book.UniverseId ??= universe.Id;
            }
            await _db.SaveChangesAsync(cancellationToken);

            if (missing.Series.Count == 0 && missing.Books.Count == 0) report.UniversesApplied++;
            else
            {
                report.UniversesPending++;
                report.Remaining.Universes.Add(missing);
            }
        }
    }

    /// <summary>
    /// Aplica la restauración pendiente y deja en el archivo solo lo que falta: lo ya restaurado no se vuelve a aplicar
    /// (reaparecían las notas que el usuario borraba después). null si no hay nada pendiente.
    /// </summary>
    public async Task<RestoreReport?> ApplyPendingRestoreAsync(CancellationToken cancellationToken = default)
    {
        var path = PendingRestorePath(_db);
        if (!File.Exists(path)) return null;

        RestoreReport report;
        await using (var stream = File.OpenRead(path))
        {
            report = await RestoreAsync(stream, isZip: false, cancellationToken);
        }
        // Lo restaurado ya está guardado: aunque el servidor se esté parando, hay que anotarlo
        await SavePendingRestoreAsync(_db, report.Remaining);
        return report;
    }

    /// <summary>Guarda lo que queda por restaurar; si no queda nada, retira el archivo.</summary>
    public static async Task SavePendingRestoreAsync(AppDbContext db, Manifest remaining)
    {
        var path = PendingRestorePath(db);
        if (remaining.IsEmpty)
        {
            if (File.Exists(path)) File.Move(path, Path.Combine(BackupsDir(db), $"pending-restore.applied-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json"), overwrite: true);
            return;
        }
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(remaining, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Restauración que se reaplica tras cada pasada del escáner después de vaciar la biblioteca.</summary>
    public static string PendingRestorePath(AppDbContext db) =>
        Path.Combine(BackupsDir(db), "pending-restore.json");

    public static string BackupsDir(AppDbContext db) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(db.Database.GetDbConnection().DataSource)) ?? ".", "backups");

    private IQueryable<Book> BooksWithChildren() => _db.Books
        .Include(b => b.Authors).ThenInclude(ba => ba.Author)
        .Include(b => b.Annotations)
        .Include(b => b.AudioTracks)
        .Include(b => b.SyncMap)
        .AsSplitQuery();

    private async Task<Book?> FindAsync(BackupBook item, RestoreReport report, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(item.Hash))
        {
            var byHash = await BooksWithChildren().Where(b => b.ContentHash == item.Hash).OrderBy(b => b.Id).FirstOrDefaultAsync(cancellationToken);
            if (byHash != null) { report.MatchedByHash++; return byHash; }
        }
        if (!string.IsNullOrWhiteSpace(item.Isbn))
        {
            var byIsbn = await BooksWithChildren().Where(b => b.Isbn == item.Isbn).OrderBy(b => b.Id).FirstOrDefaultAsync(cancellationToken);
            if (byIsbn != null) { report.MatchedByIsbn++; return byIsbn; }
        }

        var title = TextNormalizer.Fold(item.Title);
        var author = TextNormalizer.Fold(item.Authors.FirstOrDefault());
        var candidates = await BooksWithChildren().Where(b => EF.Functions.Collate(b.Title, "NOCASE") == item.Title).ToListAsync(cancellationToken);
        var byTitle = candidates.FirstOrDefault(b => TextNormalizer.Fold(b.Title) == title
                                                     && (author.Length == 0 || b.Authors.Any(a => a.Author != null && TextNormalizer.Fold(a.Author.Name) == author)));
        if (byTitle != null) report.MatchedByTitle++;
        return byTitle;
    }

    private async Task<Book> ImportFromZipAsync(ZipArchiveEntry entry, BackupBook item, CancellationToken cancellationToken)
    {
        var extension = BookFileExtension(entry.FullName);
        var tempPath = Path.Combine(Path.GetTempPath(), $"quimera-restore-{Guid.NewGuid():N}{extension}");
        await using (var source = entry.Open())
        await using (var target = new FileStream(tempPath, FileMode.CreateNew))
        {
            await source.CopyToAsync(target, cancellationToken);
        }

        // Igual que una subida desde la app: el escáner lo organiza en la biblioteca y lee sus metadatos
        var book = await _scanner.ScanEpubAsync(tempPath, "GoogleBooks", SafeName(item.Title) + extension, forceMove: true);
        if (book.Id == 0) _db.Books.Add(book);
        await _db.SaveChangesAsync(cancellationToken);
        if (File.Exists(tempPath)) File.Delete(tempPath);
        return await BooksWithChildren().FirstAsync(b => b.Id == book.Id, cancellationToken);
    }

    private static string SafeName(string title) => LibraryPathUtils.SafeFileName(title, "libro");

    /// <summary>Extensión del archivo del libro (".epub", ".cbz"…); ".epub" si no tiene una razonable.</summary>
    internal static string BookFileExtension(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext.Length is > 1 and <= 6 && ext.Skip(1).All(char.IsAsciiLetterOrDigit) ? ext : ".epub";
    }

    private async Task ApplyAsync(Book book, BackupBook item, ZipArchive? zip, string? libraryRoot, RestoreReport report, CancellationToken cancellationToken)
    {
        // El progreso más reciente gana (misma regla que la sincronización)
        if (item.LastReadAt != null && (book.LastReadAt == null || item.LastReadAt > book.LastReadAt))
        {
            book.LastReadAt = item.LastReadAt;
            book.CurrentEpubCfi = item.CurrentEpubCfi ?? book.CurrentEpubCfi;
            book.PercentageCompleted = item.PercentageCompleted ?? book.PercentageCompleted;
            book.CurrentAudioPosition = item.CurrentAudioPosition ?? book.CurrentAudioPosition;
            book.CurrentAudioTrackNumber = item.CurrentAudioTrackNumber ?? book.CurrentAudioTrackNumber;
        }
        else if (book.LastReadAt == null && book.CurrentEpubCfi == null)
        {
            book.CurrentEpubCfi = item.CurrentEpubCfi;
            book.PercentageCompleted ??= item.PercentageCompleted;
            book.CurrentAudioPosition ??= item.CurrentAudioPosition;
            book.CurrentAudioTrackNumber ??= item.CurrentAudioTrackNumber;
        }
        if ((string.IsNullOrEmpty(book.ReadingStatus) || book.ReadingStatus == "Unread") && !string.IsNullOrEmpty(item.ReadingStatus))
            book.ReadingStatus = item.ReadingStatus;
        book.IsAvailableOffline |= item.IsAvailableOffline;
        book.IsReadInHardcover |= item.IsReadInHardcover;
        book.ContentHash ??= item.Hash;

        if (book.SeriesId == null && !book.SeriesEditedByUser && !string.IsNullOrWhiteSpace(item.SeriesName))
        {
            book.Series = await SeriesAssigner.FindOrCreateAsync(_db, item.SeriesName, cancellationToken);
            if (book.SeriesVolume == null) (book.SeriesVolume, book.SeriesNumberUnit) = (item.SeriesVolume, item.SeriesNumberUnit);
        }
        if (book.UniverseId == null && !string.IsNullOrWhiteSpace(item.UniverseName))
        {
            book.Universe = await _db.Universes.FirstOrDefaultAsync(u => EF.Functions.Collate(u.Name, "NOCASE") == item.UniverseName, cancellationToken)
                            ?? _db.Universes.Add(new Universe { Name = item.UniverseName }).Entity;
        }

        // Estado por usuario. Una copia anterior a los usuarios solo trae el estado "del libro": es del dueño.
        var states = item.UserStates.Count > 0
            ? item.UserStates
            : _ownerId.HasValue && (item.LastReadAt != null || item.CurrentEpubCfi != null || item.IsAvailableOffline || item.IsReadInHardcover
                                    || (!string.IsNullOrEmpty(item.ReadingStatus) && item.ReadingStatus != "Unread"))
                ? new List<BackupUserState> { new()
                {
                    UserName = "", ReadingStatus = item.ReadingStatus, LastReadAt = item.LastReadAt, PercentageCompleted = item.PercentageCompleted,
                    CurrentEpubCfi = item.CurrentEpubCfi, CurrentAudioPosition = item.CurrentAudioPosition,
                    CurrentAudioTrackNumber = item.CurrentAudioTrackNumber, IsAvailableOffline = item.IsAvailableOffline, IsReadInHardcover = item.IsReadInHardcover
                } }
                : new List<BackupUserState>();
        foreach (var saved in states)
        {
            var userId = saved.UserName.Length == 0 ? _ownerId : _userIds.TryGetValue(saved.UserName, out var id) ? id : null;
            if (userId == null || book.Id == 0) continue;
            var state = await UserBookStates.GetOrAddAsync(_db, userId.Value, book.Id, cancellationToken);
            if (saved.LastReadAt != null && (state.LastReadAt == null || saved.LastReadAt > state.LastReadAt))
            {
                state.LastReadAt = saved.LastReadAt;
                state.CurrentEpubCfi = saved.CurrentEpubCfi ?? state.CurrentEpubCfi;
                state.PercentageCompleted = saved.PercentageCompleted ?? state.PercentageCompleted;
                state.CurrentAudioPosition = saved.CurrentAudioPosition ?? state.CurrentAudioPosition;
                state.CurrentAudioTrackNumber = saved.CurrentAudioTrackNumber ?? state.CurrentAudioTrackNumber;
            }
            else if (state.LastReadAt == null && state.CurrentEpubCfi == null)
            {
                state.CurrentEpubCfi = saved.CurrentEpubCfi;
                state.PercentageCompleted ??= saved.PercentageCompleted;
                state.CurrentAudioPosition ??= saved.CurrentAudioPosition;
                state.CurrentAudioTrackNumber ??= saved.CurrentAudioTrackNumber;
            }
            if ((string.IsNullOrEmpty(state.ReadingStatus) || state.ReadingStatus == "Unread") && !string.IsNullOrEmpty(saved.ReadingStatus))
                state.ReadingStatus = saved.ReadingStatus;
            state.IsAvailableOffline |= saved.IsAvailableOffline;
            state.IsReadInHardcover |= saved.IsReadInHardcover;
        }

        await RestoreSessionsAsync(book, item, cancellationToken);

        foreach (var note in item.Annotations)
        {
            // Sin dueño en la copia (o el usuario ya no existe): para el primer admin; sin admin, queda pendiente de asignar
            int? owner = note.UserName != null && _userIds.TryGetValue(note.UserName, out var noteUser) ? noteUser : _ownerId;
            if (book.Annotations.Any(a => a.UserId == owner && a.CfiRange == note.CfiRange && a.SelectedText == note.SelectedText)) continue;
            book.Annotations.Add(new BookAnnotation
            {
                UserId = owner,
                CfiRange = note.CfiRange, SelectedText = note.SelectedText, Note = note.Note, ColorHex = note.ColorHex,
                CreatedAt = note.CreatedAt, UpdatedAt = note.UpdatedAt
            });
            report.AnnotationsAdded++;
        }

        if (book.SyncMap == null && !string.IsNullOrEmpty(item.SyncMapJson))
        {
            book.SyncMap = new SyncMap { SyncMapJson = item.SyncMapJson };
        }

        await RestoreAudioAsync(book, item, zip, libraryRoot, report, cancellationToken);
        await RestoreCoverAsync(book, item, zip, libraryRoot, cancellationToken);
    }

    /// <summary>Ratos de lectura por nombre de usuario; los que ya están (mismo usuario, libro e inicio) no se repiten.</summary>
    private async Task RestoreSessionsAsync(Book book, BackupBook item, CancellationToken cancellationToken)
    {
        if (book.Id == 0 || item.ReadingSessions is not { Count: > 0 }) return;
        var existing = (await _db.ReadingSessions.AsNoTracking().Where(s => s.BookId == book.Id)
            .Select(s => new { s.UserId, s.StartedAt }).ToListAsync(cancellationToken))
            .Select(s => (s.UserId, s.StartedAt)).ToHashSet();
        foreach (var saved in item.ReadingSessions)
        {
            if (!_userIds.TryGetValue(saved.UserName, out var userId) || !existing.Add((userId, saved.StartedAt))) continue;
            _db.ReadingSessions.Add(new ReadingSession
            {
                UserId = userId, BookId = book.Id, StartedAt = saved.StartedAt, EndedAt = saved.EndedAt, ActiveSeconds = saved.ActiveSeconds,
                WordsRead = saved.WordsRead, StartPercentage = saved.StartPercentage, EndPercentage = saved.EndPercentage
            });
        }
    }

    private async Task RestoreAudioAsync(Book book, BackupBook item, ZipArchive? zip, string? libraryRoot, RestoreReport report, CancellationToken cancellationToken)
    {
        if (item.AudioTracks.Count == 0) return;
        var existing = book.AudioTracks.Select(t => LibraryPathResolver.Resolve(t.FilePath, libraryRoot)).Where(p => p != null).Select(p => Path.GetFileName(p!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Si el libro ya tiene todas sus pistas con archivo, no se duplican
        if (book.AudioTracks.Count >= item.AudioTracks.Count && existing.Count == book.AudioTracks.Count) return;

        var bookDir = Path.GetDirectoryName(LibraryPathResolver.Resolve(book.EpubFilePath, libraryRoot) ?? book.EpubFilePath) ?? libraryRoot ?? Path.GetTempPath();
        int next = book.AudioTracks.Count == 0 ? 1 : book.AudioTracks.Max(t => t.TrackNumber) + 1;

        var incomingFolder = await _db.SystemSettings.AsNoTracking().Where(s => s.Key == "IncomingScanFolder").Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
        foreach (var track in item.AudioTracks.OrderBy(t => t.TrackNumber))
        {
            string? path = null;
            if (zip != null && track.Entry != null && zip.GetEntry(track.Entry) is { } entry)
            {
                Directory.CreateDirectory(bookDir);
                path = LibraryPathUtils.GetUniqueFilePath(bookDir, $"{SafeName(book.Title)} track {track.TrackNumber}{Path.GetExtension(track.Entry)}");
                await using var source = entry.Open();
                await using var target = new FileStream(path, FileMode.CreateNew);
                await source.CopyToAsync(target, cancellationToken);
            }
            else
            {
                // Solo JSON: reutilizar el audio original si sigue en disco
                path = LibraryPathResolver.Resolve(track.OriginalPath, libraryRoot);
                if (path != null && !IsRestorableAudio(path, libraryRoot, incomingFolder))
                {
                    _logger.LogWarning("Pista de audio omitida al restaurar {Book}: no es un audio de la biblioteca", book.Title);
                    continue;
                }
            }
            if (path == null || book.AudioTracks.Any(t => t.FilePath == path)) continue;

            book.AudioTracks.Add(new BookAudioTrack { FilePath = path, FileName = track.FileName ?? Path.GetFileName(path), TrackNumber = next++ });
            report.AudioTracksAdded++;
        }
    }

    /// <summary>
    /// La ruta viene del archivo de copia y luego se sirve a los lectores: solo vale un audio dentro de la biblioteca o
    /// de la carpeta de entrada.
    /// </summary>
    private static bool IsRestorableAudio(string path, string? libraryRoot, string? incomingFolder)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".mp3" or ".m4b" or ".m4a" or ".wav" or ".ogg")) return false;
        if (string.IsNullOrWhiteSpace(libraryRoot)) libraryRoot = LibraryPathUtils.DefaultLibraryRoot;
        var fullPath = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return new[] { libraryRoot, incomingFolder }.Any(root => !string.IsNullOrWhiteSpace(root)
            && fullPath.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, comparison));
    }

    private async Task RestoreCoverAsync(Book book, BackupBook item, ZipArchive? zip, string? libraryRoot, CancellationToken cancellationToken)
    {
        if (zip == null || item.CoverEntry == null || LibraryPathResolver.Resolve(book.CoverImagePath, libraryRoot) != null) return;
        if (zip.GetEntry(item.CoverEntry) is not { } entry) return;
        var dir = Path.GetDirectoryName(LibraryPathResolver.Resolve(book.EpubFilePath, libraryRoot) ?? "") ;
        if (string.IsNullOrEmpty(dir)) return;

        var path = Path.Combine(dir, "cover" + Path.GetExtension(item.CoverEntry));
        await using (var source = entry.Open())
        await using (var target = new FileStream(path, FileMode.Create))
        {
            await source.CopyToAsync(target, cancellationToken);
        }
        book.CoverImagePath = path;
        book.MarkCoverChanged(); // mismo nombre de archivo con otros bytes: la URL de la portada tiene que cambiar
    }

    /// <summary>
    /// Copia consistente de la base de datos con el servidor en marcha (VACUUM INTO) en la carpeta backups junto a ella.
    /// Conserva las <paramref name="keep"/> más recientes de ese mismo motivo; las hechas por otros motivos no se tocan.
    /// </summary>
    public static async Task<string> SnapshotDatabaseAsync(AppDbContext db, string reason, int keep = 5, CancellationToken cancellationToken = default)
    {
        var dbPath = db.Database.GetDbConnection().DataSource;
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? ".", "backups");
        Directory.CreateDirectory(dir);
        var suffix = $"-{LibraryPathUtils.SafeFileName(reason, "manual")}.db";
        var target = Path.Combine(dir, $"quimerareader-{DateTime.UtcNow:yyyyMMdd-HHmmss}{suffix}");

        await db.Database.ExecuteSqlRawAsync($"VACUUM INTO '{target.Replace("'", "''")}'", cancellationToken);

        int nameLength = Path.GetFileName(target).Length;
        foreach (var old in new DirectoryInfo(dir).GetFiles("quimerareader-*.db")
                     .Where(f => f.Name.Length == nameLength && f.Name.EndsWith(suffix, StringComparison.Ordinal)).OrderByDescending(f => f.Name).Skip(keep))
        {
            try { old.Delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* se borrará con la próxima copia */ }
        }
        return target;
    }

    /// <summary>
    /// Aplica las migraciones pendientes. Si la base de datos ya existía, antes hace una copia; si la copia falla no se
    /// migra nada y se lanza un error que lo explica.
    /// </summary>
    public static async Task MigrateWithSnapshotAsync(AppDbContext db, ILogger logger, CancellationToken cancellationToken = default)
    {
        var file = new FileInfo(db.Database.GetDbConnection().DataSource);
        if (file is { Exists: true, Length: > 0 })
        {
            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
            if (pending.Count > 0)
            {
                try
                {
                    var snapshot = await SnapshotDatabaseAsync(db, "antes-de-migrar", cancellationToken: cancellationToken);
                    logger.LogInformation("Copia de la base de datos antes de aplicar {Count} migraciones: {Path}", pending.Count, snapshot);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogCritical(ex, "No se pudo copiar la base de datos a {Dir} antes de actualizarla. No se ha cambiado nada: "
                        + "revisa el espacio libre y los permisos de esa carpeta y vuelve a arrancar el servidor.", BackupsDir(db));
                    throw new InvalidOperationException("No se pudo hacer la copia previa a las migraciones; la base de datos no se ha modificado.", ex);
                }
            }
        }
        await db.Database.MigrateAsync(cancellationToken);
    }
}
