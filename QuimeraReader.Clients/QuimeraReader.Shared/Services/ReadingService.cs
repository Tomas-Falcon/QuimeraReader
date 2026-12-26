using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace QuimeraReader.Shared.Services;

/// <summary>Velocidad de lectura, minutos de hoy y racha del usuario (los calcula el servidor con sus ratos de lectura).</summary>
public sealed record ReadingStatsDto(int? WordsPerMinute, int SampleMinutes, int MinutesToday, int StreakDays, DateTime? LastReadAt);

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

    private readonly PendingReadingSender _pending;

    public ReadingService(HttpClient http, ILogger<ReadingService> logger, PendingReadingSender pending)
    {
        _http = http;
        _logger = logger;
        _pending = pending;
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
        // Siempre por la lista de pendientes (en disco): sale ya si hay conexión, con lo que quedara de antes
        try { await _pending.SaveSessionAsync(session); }
        catch (Exception ex) { _logger.LogDebug(ex, "[ReadingService] Rato de lectura sin enviar"); }
        _statsAt = DateTime.MinValue; // la próxima consulta trae la velocidad actualizada
    }
}
