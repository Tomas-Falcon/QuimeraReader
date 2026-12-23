using Microsoft.Extensions.Logging;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

/// <summary>
/// Tras sincronizar, trae lo que se querrá ver sin conexión aunque no se haya abierto antes: leídos, sagas, universos,
/// autores, géneros y sus portadas. Lo guardan los propios servicios (<see cref="CachedReads"/>); aquí solo se pide.
/// </summary>
public sealed class OfflineWarmup(IBookService books, CollectionsService collections, CoverDiskCache covers, HttpClient http, ILogger<OfflineWarmup> logger)
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(6);
    // Una biblioteca enorme no se baja entera: lo primero de cada lista, que es lo que se ve al entrar
    private const int MaxDetails = 60;
    private const int MaxCovers = 250;
    private static DateTime _doneAt = DateTime.MinValue;

    /// <summary>Cambió el usuario: lo guardado se borró y hay que volver a traerlo.</summary>
    public static void Reset() => _doneAt = DateTime.MinValue;

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (DateTime.UtcNow - _doneAt < Every) return;
        try
        {
            var urls = new List<string?>();
            void Covers(IEnumerable<Book>? list) => urls.AddRange((list ?? []).Where(b => b.HasCover).Select(b => (string?)CoverUrls.For(b.Id, b.CoverVersion, CoverUrls.CardWidth)));

            foreach (var status in new[] { "Reading", "NextToRead", "Read" })
                Covers((await books.GetBooksAsync(1, 20, "", readingStatus: status)).Data);
            Covers((await books.GetBooksAsync(1, BookService.FullStatusPageSize, readingStatus: "Read")).Data);
            Covers(await books.GetRecommendationsAsync());

            var universes = await collections.GetUniversesAsync();
            urls.AddRange(universes.Select(u => u.SampleCoverUrl));
            foreach (var universe in universes.Take(MaxDetails)) await collections.GetUniverseAsync(universe.Id);

            var series = await collections.GetSeriesAsync();
            urls.AddRange(series.Select(s => s.SampleCoverUrl));
            foreach (var item in series.Take(MaxDetails)) await collections.GetSeriesByIdAsync(item.Id);

            urls.AddRange((await books.GetCategoriesAsync()).Take(60).Select(c => c.SampleCoverUrl));
            urls.AddRange((await books.GetAuthorsAsync()).Take(60).Select(a => a.SampleCoverUrl));

            foreach (var url in urls.OfType<string>().Distinct().Where(u => covers.Find(u, offline: false) == null).Take(MaxCovers))
            {
                using var response = await http.GetAsync(url, cancellationToken);
                if (response.IsSuccessStatusCode) await covers.SaveAsync(url, await response.Content.ReadAsByteArrayAsync(cancellationToken));
            }
            _doneAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            // Se corta en la siguiente petición si se va la conexión; lo traído hasta ahí queda guardado
            logger.LogDebug(ex, "[OfflineWarmup] Interrumpido; se reintenta en la próxima sincronización");
        }
    }
}
