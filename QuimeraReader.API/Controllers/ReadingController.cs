using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.API.Security;
using QuimeraReader.Application.Common;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure;

namespace QuimeraReader.API.Controllers;

/// <summary>Ratos de lectura del usuario: de ahí salen su velocidad de lectura, los minutos de hoy y la racha.</summary>
[ApiController]
[Route("api/reading")]
[Authorize(Policy = Policies.Reader)]
public class ReadingController : ControllerBase
{
    // Límites de cordura para lo que manda el cliente: una sesión no dura más de un día ni se leen 2000 palabras por minuto
    private const int MaxSessionSeconds = 24 * 3600;
    private const int MaxWordsPerSecond = 30;

    private readonly AppDbContext _db;

    public ReadingController(AppDbContext db) => _db = db;

    public sealed record ReadingSessionRequest(int BookId, DateTime StartedAt, DateTime EndedAt, int ActiveSeconds, int WordsRead,
        double? StartPercentage, double? EndPercentage);

    /// <summary>Guarda un rato de lectura. Lo manda el lector al cerrarse o al pasar a segundo plano.</summary>
    [HttpPost("sessions")]
    public async Task<IActionResult> AddSession([FromBody] ReadingSessionRequest request, CancellationToken cancellationToken)
    {
        if (request.ActiveSeconds <= 0 || request.ActiveSeconds > MaxSessionSeconds
            || request.WordsRead < 0 || request.WordsRead > request.ActiveSeconds * MaxWordsPerSecond
            || request.EndedAt < request.StartedAt)
        {
            return BadRequest(new { Error = "Sesión de lectura no válida." });
        }
        if (!await _db.Books.AnyAsync(b => b.Id == request.BookId, cancellationToken)) return NotFound();

        // El cliente repite el envío si se cortó la conexión sin recibir la respuesta: el mismo rato no cuenta dos veces
        var userId = User.GetUserId();
        var startedAt = request.StartedAt.ToUniversalTime();
        if (await _db.ReadingSessions.AnyAsync(s => s.UserId == userId && s.BookId == request.BookId && s.StartedAt == startedAt, cancellationToken))
            return NoContent();

        _db.ReadingSessions.Add(new ReadingSession
        {
            UserId = userId,
            BookId = request.BookId,
            StartedAt = startedAt,
            EndedAt = request.EndedAt.ToUniversalTime(),
            ActiveSeconds = request.ActiveSeconds,
            WordsRead = request.WordsRead,
            StartPercentage = request.StartPercentage,
            EndPercentage = request.EndPercentage,
        });
        await _db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>Velocidad de lectura (palabras por minuto), minutos leídos hoy y racha de días.</summary>
    /// <param name="utcOffsetMinutes">Desfase horario del dispositivo, para saber qué es "hoy" (por ejemplo 60 en Madrid en invierno).</param>
    [HttpGet("stats")]
    public async Task<ActionResult<ReadingStatsResult>> GetStats([FromQuery] int utcOffsetMinutes, CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        // 400 días bastan para la racha más larga razonable y acotan la consulta
        var since = DateTime.UtcNow.AddDays(-400);
        var sessions = await _db.ReadingSessions.AsNoTracking()
            .Where(s => s.UserId == userId && s.EndedAt >= since)
            .ToListAsync(cancellationToken);
        return Ok(ReadingStats.Compute(sessions, DateTime.UtcNow, Math.Clamp(utcOffsetMinutes, -14 * 60, 14 * 60)));
    }
}
