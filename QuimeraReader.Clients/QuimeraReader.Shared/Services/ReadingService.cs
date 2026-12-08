using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace QuimeraReader.Shared.Services;

/// <summary>Velocidad de lectura, minutos de hoy y racha del usuario (los calcula el servidor con sus ratos de lectura).</summary>
public sealed record ReadingStatsDto(int? WordsPerMinute, int SampleMinutes, int MinutesToday, int StreakDays, DateTime? LastReadAt);

public sealed record ReadingSessionDto(int BookId, DateTime StartedAt, DateTime EndedAt, int ActiveSeconds, int WordsRead,
    double? StartPercentage, double? EndPercentage);

public interface IReadingService
{
    /// <summary>Último resumen conocido (puede ser de la caché si no hay conexión).</summary>
    ReadingStatsDto? CachedStats { get; }
    Task<ReadingStatsDto?> GetStatsAsync(bool refresh = false);
    /// <summary>Guarda un rato de lectura. Sin conexión queda pendiente y se reintenta con el siguiente.</summary>
    Task SaveSessionAsync(ReadingSessionDto session);
}

public sealed class ReadingService : IReadingService
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly ILogger<ReadingService> _logger;

    // Estáticos: el servicio es "scoped" y en Android/escritorio el ámbito dura lo que la app; en la web, la pestaña
    private static ReadingStatsDto? _stats;
    private static DateTime _statsAt = DateTime.MinValue;
    private static readonly List<ReadingSessionDto> Pending = new();
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public ReadingService(HttpClient http, ILogger<ReadingService> logger)
    {
        _http = http;
        _logger = logger;
    }

    public ReadingStatsDto? CachedStats => _stats;

    public async Task<ReadingStatsDto?> GetStatsAsync(bool refresh = false)
    {
        if (!refresh && _stats != null && DateTime.UtcNow - _statsAt < CacheFor) return _stats;
        try
        {
            var offset = (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes;
            var stats = await _http.GetFromJsonAsync<ReadingStatsDto>($"api/reading/stats?utcOffsetMinutes={offset}");
            if (stats != null)
            {
                _stats = stats;
                _statsAt = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[ReadingService] Sin estadísticas de lectura (¿sin conexión?)");
        }
        return _stats;
    }

    public async Task SaveSessionAsync(ReadingSessionDto session)
    {
        await Gate.WaitAsync();
        try
        {
            Pending.Add(session);
            // Los pendientes de antes (sin conexión) salen primero; se guardan como mucho 50
            while (Pending.Count > 50) Pending.RemoveAt(0);
            while (Pending.Count > 0)
            {
                var next = Pending[0];
                var response = await _http.PostAsJsonAsync("api/reading/sessions", next);
                // 400/404: la sesión no es válida o el libro ya no existe; no tiene sentido reintentarla
                if (!response.IsSuccessStatusCode && (int)response.StatusCode >= 500) break;
                Pending.RemoveAt(0);
            }
            _statsAt = DateTime.MinValue; // la próxima consulta trae la velocidad actualizada
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[ReadingService] Rato de lectura pendiente de enviar");
        }
        finally
        {
            Gate.Release();
        }
    }
}
