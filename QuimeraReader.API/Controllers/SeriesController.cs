using QuimeraReader.API.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Application.Common;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;

namespace QuimeraReader.API.Controllers;

/// <summary>Sagas (series): una secuencia concreta de libros, p. ej. "Percy Jackson". Pueden pertenecer a un universo.</summary>
[ApiController]
[Route("api/series")]
public class SeriesController : ControllerBase
{
    private readonly AppDbContext _dbContext;

    public SeriesController(AppDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public class AssignUniverseRequest
    {
        public int? UniverseId { get; set; }
    }

    public class RenameRequest
    {
        public string Name { get; set; } = string.Empty;
    }

    // Libro dentro de una saga o universo (lo justo para pintar la tarjeta)
    internal static IQueryable<object> ProjectBooks(IQueryable<Book> books, int userId) => books
        // Los capítulos sueltos, detrás de los tomos: el 3 de unos y otros no es el mismo sitio de la historia.
        // Los agrupados en un tomo van en el sitio de ese tomo.
        .OrderBy(b => b.SeriesVolume == null && b.GroupedInVolume == null).ThenBy(b => b.SeriesNumberUnit == "chapter" && b.GroupedInVolume == null)
        .ThenBy(b => b.GroupedInVolume ?? b.SeriesVolume).ThenBy(b => b.GroupedInVolume != null).ThenBy(b => b.SeriesVolume).ThenBy(b => b.Title)
        .Select(b => new
        {
            b.Id,
            b.Title,
            b.SeriesVolume,
            b.SeriesNumberUnit,
            b.GroupedInVolume,
            Authors = b.Authors.Where(a => a.Author != null).Select(a => a.Author!.Name).ToList(),
            HasCover = b.CoverImagePath != null && b.CoverImagePath != "",
            b.CoverVersion,
            HasEpub = b.EpubFilePath != null && b.EpubFilePath != "",
            HasAudio = b.AudioTracks.Any(),
            // Progreso y estado del usuario que consulta
            PercentageCompleted = b.UserStates.Where(s => s.UserId == userId).Select(s => s.PercentageCompleted).FirstOrDefault(),
            ReadingStatus = b.UserStates.Where(s => s.UserId == userId).Select(s => s.ReadingStatus).FirstOrDefault()
        });

    [Authorize(Policy = Policies.Reader)]
    [HttpGet]
    public async Task<IActionResult> GetSeries([FromQuery] string? search = null, [FromQuery] int? universeId = null,
        [FromQuery] bool withoutUniverse = false, [FromQuery] int offset = 0, [FromQuery] int limit = 60)
    {
        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);

        var query = _dbContext.Series.AsNoTracking().Where(s => s.Books.Any());
        if (universeId.HasValue) query = query.Where(s => s.UniverseId == universeId);
        if (withoutUniverse) query = query.Where(s => s.UniverseId == null);

        // Las sagas son pocas comparadas con los libros: la búsqueda sin tildes se resuelve en memoria sobre los nombres
        var candidates = await query.Select(s => new { s.Id, s.Name }).ToListAsync();
        var ordered = string.IsNullOrWhiteSpace(search)
            ? candidates.OrderBy(s => s.Name)
            : candidates.Where(s => TextNormalizer.MatchesAllWords(s.Name, search))
                        .OrderBy(s => TextNormalizer.Fold(s.Name).StartsWith(TextNormalizer.Fold(search)) ? 0 : 1)
                        .ThenBy(s => s.Name);
        var pageIds = ordered.Skip(offset).Take(limit).Select(s => s.Id).ToList();

        var rows = await _dbContext.Series.AsNoTracking()
            .Where(s => pageIds.Contains(s.Id))
            .Select(s => new
            {
                s.Id,
                s.Name,
                s.UniverseId,
                UniverseName = s.Universe != null ? s.Universe.Name : null,
                BookCount = s.Books.Count(),
                // La elegida a mano (si el libro sigue en la saga) o la del primer volumen que la tenga
                ChosenBookId = s.Books.Where(b => b.Id == s.CoverBookId && b.CoverImagePath != null && b.CoverImagePath != "").Select(b => (int?)b.Id).FirstOrDefault(),
                FirstBookId = s.Books.Where(b => b.CoverImagePath != null && b.CoverImagePath != "")
                    .OrderBy(b => b.SeriesVolume == null).ThenBy(b => b.SeriesNumberUnit == "chapter").ThenBy(b => b.SeriesVolume).ThenByDescending(b => b.Id)
                    .Select(b => (int?)b.Id).FirstOrDefault()
            })
            .ToListAsync();

        // Autores por saga en una consulta plana aparte (en una sola consulta EF necesitaría APPLY, que SQLite no soporta)
        var authorPairs = await _dbContext.BookAuthors.AsNoTracking()
            .Where(ba => ba.Book.SeriesId != null && pageIds.Contains(ba.Book.SeriesId.Value))
            .Select(ba => new { SeriesId = ba.Book.SeriesId!.Value, ba.Author.Name })
            .Distinct()
            .ToListAsync();
        var authorsBySeries = authorPairs.GroupBy(p => p.SeriesId).ToDictionary(g => g.Key, g => g.Select(p => p.Name).OrderBy(n => n).Take(2).ToList());

        var versions = await CoverUrls.VersionsAsync(_dbContext.Books, rows.Select(r => r.ChosenBookId ?? r.FirstBookId));
        var position = pageIds.Select((id, idx) => (id, idx)).ToDictionary(x => x.id, x => x.idx);
        return Ok(rows.OrderBy(r => position[r.Id]).Select(r => new
        {
            r.Id,
            r.Name,
            r.UniverseId,
            r.UniverseName,
            r.BookCount,
            Authors = authorsBySeries.GetValueOrDefault(r.Id) ?? new List<string>(),
            SampleCoverUrl = CoverUrls.Sample(r.ChosenBookId ?? r.FirstBookId, versions)
        }));
    }

    [Authorize(Policy = Policies.Reader)]
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetSeriesById(int id)
    {
        var series = await _dbContext.Series.AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => new { s.Id, s.Name, s.UniverseId, s.CoverBookId, UniverseName = s.Universe != null ? s.Universe.Name : null })
            .FirstOrDefaultAsync();
        if (series == null) return NotFound();

        var books = await ProjectBooks(_dbContext.Books.AsNoTracking().Where(b => b.SeriesId == id), User.GetUserId()).ToListAsync();
        return Ok(new { series.Id, series.Name, series.UniverseId, series.UniverseName, series.CoverBookId, Books = books });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("{id:int}/universe")]
    public async Task<IActionResult> AssignUniverse(int id, [FromBody] AssignUniverseRequest request)
    {
        var series = await _dbContext.Series.FindAsync(id);
        if (series == null) return NotFound();
        if (request.UniverseId.HasValue && !await _dbContext.Universes.AnyAsync(u => u.Id == request.UniverseId)) return NotFound("Universo no encontrado.");

        series.UniverseId = request.UniverseId;
        await _dbContext.SaveChangesAsync();
        return Ok();
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Rename(int id, [FromBody] RenameRequest request)
    {
        var name = EpubSeriesParser.NormalizeName(request.Name);
        if (name.Length == 0) return BadRequest("El nombre no puede estar vacío.");
        var series = await _dbContext.Series.FindAsync(id);
        if (series == null) return NotFound();

        // Otra saga con ese nombre no se une sin que el usuario lo pida
        if (await _dbContext.Series.AnyAsync(s => s.Id != id && s.Books.Any() && EF.Functions.Collate(s.Name, "NOCASE") == name))
            return Conflict("Ya existe una saga con ese nombre.");

        var previous = series.Name;
        series.Name = name;
        SeriesMaintenance.AddAliases(series, new[] { previous });
        await _dbContext.SaveChangesAsync();
        return Ok();
    }

    public class BookSeriesRequest
    {
        /// <summary>Vacío: el libro queda sin saga.</summary>
        public string? SeriesName { get; set; }
        public double? Volume { get; set; }
        public string? NumberUnit { get; set; }
    }

    private static readonly string[] NumberUnits = { "volume", "issue", "chapter" };

    /// <summary>Saga y número de un libro puestos a mano: ningún escaneo posterior los cambia.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("books/{bookId:int}")]
    public async Task<IActionResult> SetBookSeries(int bookId, [FromBody] BookSeriesRequest request)
    {
        if (request.Volume is < 0 or >= 100000) return BadRequest("Número no válido.");
        var unit = string.IsNullOrWhiteSpace(request.NumberUnit) ? null : request.NumberUnit;
        if (unit != null && !NumberUnits.Contains(unit)) return BadRequest("Unidad no válida.");
        var book = await _dbContext.Books.FindAsync(bookId);
        if (book == null) return NotFound();

        var name = EpubSeriesParser.NormalizeName(request.SeriesName);
        var previousId = book.SeriesId;
        var series = name.Length == 0 ? null : await SeriesAssigner.FindOrCreateAsync(_dbContext, name);
        // Una saga nueva se guarda antes para tener su id: el índice de búsqueda se actualiza al cambiar SeriesId
        if (series?.Id == 0) await _dbContext.SaveChangesAsync();

        book.SeriesId = series?.Id;
        book.SeriesVolume = series == null ? null : request.Volume;
        book.SeriesNumberUnit = book.SeriesVolume == null ? null : unit;
        book.SeriesEditedByUser = true;
        if (previousId != book.SeriesId || !CanBeGrouped(book)) book.GroupedInVolume = null;
        await _dbContext.SaveChangesAsync();
        return Ok(new { book.SeriesId });
    }

    public class MergeRequest
    {
        public List<int> SeriesIds { get; set; } = new();
    }

    /// <summary>Une otras sagas a esta, que conserva su nombre. Los libros que lleguen con los nombres viejos entran aquí.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("{id:int}/merge")]
    public async Task<IActionResult> Merge(int id, [FromBody] MergeRequest request)
    {
        var keep = await _dbContext.Series.FindAsync(id);
        if (keep == null) return NotFound();
        var ids = request.SeriesIds.Where(s => s != id).Distinct().ToList();
        if (ids.Count == 0) return BadRequest("Elige al menos otra saga.");
        if (await _dbContext.Series.CountAsync(s => ids.Contains(s.Id)) != ids.Count) return NotFound("Saga no encontrada.");

        var merged = await SeriesMaintenance.MergeAsync(_dbContext, keep, ids);
        await _dbContext.SaveChangesAsync();
        return Ok(new { Merged = merged });
    }

    /// <summary>Parejas de sagas que parecen la misma: comparten autor y el nombre de una está contenido en el de la otra. Solo se proponen.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("merge-suggestions")]
    public async Task<IActionResult> GetMergeSuggestions()
    {
        var pairs = await _dbContext.BookAuthors.AsNoTracking()
            .Where(ba => ba.Book.SeriesId != null)
            .Select(ba => new { ba.AuthorId, AuthorName = ba.Author.Name, SeriesId = ba.Book.SeriesId!.Value, SeriesName = ba.Book.Series!.Name })
            .Distinct()
            .ToListAsync();
        var words = pairs.GroupBy(p => p.SeriesId).ToDictionary(g => g.Key, g => PaddedWords(g.First().SeriesName));
        var counts = await _dbContext.Books.AsNoTracking().Where(b => b.SeriesId != null)
            .GroupBy(b => b.SeriesId!.Value).Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Id, g => g.Count);

        var seen = new HashSet<(int, int)>();
        var suggestions = new List<object>();
        foreach (var author in pairs.GroupBy(p => p.AuthorId))
        {
            var series = author.OrderBy(s => s.SeriesId).ToList();
            for (int i = 0; i < series.Count; i++)
                for (int j = i + 1; j < series.Count; j++)
                {
                    var (a, b) = (series[i], series[j]);
                    var (wa, wb) = (words[a.SeriesId], words[b.SeriesId]);
                    // Un nombre de una o dos letras está dentro de cualquier otro
                    if (Math.Min(wa.Length, wb.Length) < 5 || !(wa.Contains(wb) || wb.Contains(wa))) continue;
                    if (!seen.Add((a.SeriesId, b.SeriesId))) continue;
                    suggestions.Add(new
                    {
                        Author = a.AuthorName,
                        // Primero la que más libros tiene: es la que se propone conservar
                        Series = new[] { a, b }.OrderByDescending(s => counts.GetValueOrDefault(s.SeriesId)).ThenBy(s => s.SeriesId)
                            .Select(s => new { Id = s.SeriesId, Name = s.SeriesName, BookCount = counts.GetValueOrDefault(s.SeriesId) }).ToList()
                    });
                }
        }
        return Ok(suggestions);
    }

    // " los diarios de matabot ": con espacios a los lados, contener es contener palabras enteras
    private static string PaddedWords(string name) =>
        " " + string.Join(' ', System.Text.RegularExpressions.Regex.Split(TextNormalizer.Fold(name), @"[^\p{L}\p{Nd}]+").Where(w => w.Length > 0)) + " ";

    public class GroupVolumeRequest
    {
        public List<int> BookIds { get; set; } = new();
        /// <summary>null: los capítulos vuelven a estar sueltos.</summary>
        public double? Volume { get; set; }
    }

    // Lo que ya es un tomo se queda como tomo
    private static bool CanBeGrouped(Book book) => book.SeriesNumberUnit is "chapter" or "issue";

    /// <summary>Agrupa capítulos sueltos de la saga en un tomo (o los suelta). Los archivos no se tocan.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("{id:int}/volume-group")]
    public async Task<IActionResult> GroupInVolume(int id, [FromBody] GroupVolumeRequest request)
    {
        if (request.Volume is < 0 or >= 100000) return BadRequest("Número no válido.");
        var ids = request.BookIds.Distinct().ToList();
        var books = await _dbContext.Books.Where(b => b.SeriesId == id && ids.Contains(b.Id)).ToListAsync();
        if (ids.Count == 0 || books.Count != ids.Count) return BadRequest("Hay libros que no son de esta saga.");
        if (books.Any(b => !CanBeGrouped(b))) return BadRequest("Solo se agrupan capítulos sueltos.");

        foreach (var book in books) book.GroupedInVolume = request.Volume;
        await _dbContext.SaveChangesAsync();
        return Ok();
    }

    public class SeriesCoverRequest
    {
        /// <summary>null: la del primer volumen.</summary>
        public int? BookId { get; set; }
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpPut("{id:int}/cover")]
    public async Task<IActionResult> SetCover(int id, [FromBody] SeriesCoverRequest request)
    {
        var series = await _dbContext.Series.FindAsync(id);
        if (series == null) return NotFound();
        if (request.BookId is { } bookId && !await _dbContext.Books.AnyAsync(b => b.Id == bookId && b.SeriesId == id))
            return BadRequest("El libro no es de esta saga.");

        series.CoverBookId = request.BookId;
        await _dbContext.SaveChangesAsync();
        return Ok();
    }

    /// <summary>Estado del relleno de sagas de los libros ya importados (se ejecuta una vez en segundo plano).</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("backfill-status")]
    public async Task<IActionResult> GetBackfillStatus()
    {
        var keys = new[] { BackgroundServices.SeriesBackfillBackgroundService.LastIdKey, BackgroundServices.SeriesBackfillBackgroundService.StatsKey, BackgroundServices.SeriesBackfillBackgroundService.VersionKey };
        var settings = await _dbContext.SystemSettings.AsNoTracking().Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, s => s.Value);
        return Ok(new
        {
            LastBookId = settings.GetValueOrDefault(BackgroundServices.SeriesBackfillBackgroundService.LastIdKey),
            Stats = settings.GetValueOrDefault(BackgroundServices.SeriesBackfillBackgroundService.StatsKey),
            SeriesCount = await _dbContext.Series.CountAsync(s => s.Books.Any())
        });
    }
}
