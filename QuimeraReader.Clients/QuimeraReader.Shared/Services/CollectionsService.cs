using System.Net.Http.Json;

namespace QuimeraReader.Shared.Services;

/// <summary>Sagas (series) y universos de la biblioteca.</summary>
public class CollectionsService
{
    private readonly HttpClient _httpClient;
    private readonly CachedReads _reads;

    public CollectionsService(HttpClient httpClient, CachedReads reads)
    {
        _httpClient = httpClient;
        _reads = reads;
    }

    public async Task<List<SeriesSummary>> GetSeriesAsync(string? search = null, int offset = 0, int limit = 60, bool withoutUniverse = false)
    {
        var url = $"api/series?offset={offset}&limit={limit}";
        if (withoutUniverse) url += "&withoutUniverse=true";
        if (string.IsNullOrWhiteSpace(search)) return (await _reads.GetAsync<List<SeriesSummary>>(url)).Value ?? new();
        try
        {
            return await _httpClient.GetFromJsonAsync<List<SeriesSummary>>($"{url}&search={Uri.EscapeDataString(search.Trim())}") ?? new();
        }
        catch (Exception ex) when (ServerReachability.IsConnectionFailure(ex))
        {
            // Sin conexión se busca entre las guardadas
            var stored = await _reads.GetStoredAsync<List<SeriesSummary>>(url) ?? throw new ServerUnreachableException(ex);
            return stored.Where(s => s.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }

    public async Task<SeriesDetail?> GetSeriesByIdAsync(int id) => (await _reads.GetAsync<SeriesDetail>($"api/series/{id}")).Value;

    public async Task AssignSeriesToUniverseAsync(int seriesId, int? universeId)
    {
        using var response = await _httpClient.PutAsJsonAsync($"api/series/{seriesId}/universe", new { UniverseId = universeId });
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Saga y número de un libro, puestos a mano. Nombre vacío: sin saga.</summary>
    public Task SetBookSeriesAsync(int bookId, string? seriesName, double? volume, string? numberUnit) =>
        PutAsync($"api/series/books/{bookId}", new { SeriesName = seriesName, Volume = volume, NumberUnit = numberUnit });

    public Task RenameSeriesAsync(int seriesId, string name) => PutAsync($"api/series/{seriesId}", new { Name = name });

    /// <summary>null: vuelve a la portada del primer volumen.</summary>
    public Task SetSeriesCoverAsync(int seriesId, int? bookId) => PutAsync($"api/series/{seriesId}/cover", new { BookId = bookId });

    /// <summary>Agrupa capítulos sueltos en un tomo; con null vuelven a estar sueltos.</summary>
    public Task GroupChaptersAsync(int seriesId, List<int> bookIds, double? volume) =>
        PutAsync($"api/series/{seriesId}/volume-group", new { BookIds = bookIds, Volume = volume });

    public async Task MergeSeriesAsync(int keepId, int otherId)
    {
        using var response = await _httpClient.PostAsJsonAsync($"api/series/{keepId}/merge", new { SeriesIds = new[] { otherId } });
        response.EnsureSuccessStatusCode();
    }

    public async Task<List<UniverseSuggestion>> GetMergeSuggestionsAsync() =>
        await _httpClient.GetFromJsonAsync<List<UniverseSuggestion>>("api/series/merge-suggestions") ?? new();

    public async Task<List<SeriesBook>> GetEditionsAsync(int bookId) =>
        (await _reads.GetAsync<List<SeriesBook>>($"api/books/{bookId}/editions")).Value ?? new();

    public Task LinkEditionAsync(int bookId, int otherId) => PutAsync($"api/books/{bookId}/editions/{otherId}", new { });

    public async Task UnlinkEditionAsync(int bookId)
    {
        using var response = await _httpClient.DeleteAsync($"api/books/{bookId}/editions");
        response.EnsureSuccessStatusCode();
    }

    private async Task PutAsync(string url, object body)
    {
        using var response = await _httpClient.PutAsJsonAsync(url, body);
        response.EnsureSuccessStatusCode();
    }

    public async Task<List<UniverseSummary>> GetUniversesAsync() =>
        (await _reads.GetAsync<List<UniverseSummary>>("api/universes")).Value ?? new();

    public async Task<UniverseDetail?> GetUniverseAsync(int id) => (await _reads.GetAsync<UniverseDetail>($"api/universes/{id}")).Value;

    public async Task<List<UniverseSuggestion>> GetSuggestionsAsync() =>
        await _httpClient.GetFromJsonAsync<List<UniverseSuggestion>>("api/universes/suggestions") ?? new();

    /// <returns>Id del universo creado.</returns>
    public async Task<int> CreateUniverseAsync(string name, IEnumerable<int>? seriesIds = null)
    {
        using var response = await _httpClient.PostAsJsonAsync("api/universes", new { Name = name, SeriesIds = seriesIds?.ToList() ?? new List<int>() });
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) throw new InvalidOperationException("Ya existe un universo con ese nombre.");
        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<CreatedUniverse>();
        return created?.Id ?? 0;
    }

    public async Task UpdateUniverseAsync(int id, string name, string? description)
    {
        using var response = await _httpClient.PutAsJsonAsync($"api/universes/{id}", new { Name = name, Description = description });
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) throw new InvalidOperationException("Ya existe un universo con ese nombre.");
        response.EnsureSuccessStatusCode();
    }

    public async Task DeleteUniverseAsync(int id)
    {
        using var response = await _httpClient.DeleteAsync($"api/universes/{id}");
        response.EnsureSuccessStatusCode();
    }

    public async Task AddBookToUniverseAsync(int universeId, int bookId)
    {
        using var response = await _httpClient.PutAsync($"api/universes/{universeId}/books/{bookId}", null);
        response.EnsureSuccessStatusCode();
    }

    public async Task RemoveBookFromUniverseAsync(int universeId, int bookId)
    {
        using var response = await _httpClient.DeleteAsync($"api/universes/{universeId}/books/{bookId}");
        response.EnsureSuccessStatusCode();
    }

    private sealed class CreatedUniverse
    {
        public int Id { get; set; }
    }
}
