using System.Text.Json;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

public sealed record ReadingSessionDto(int BookId, DateTime StartedAt, DateTime EndedAt, int ActiveSeconds, int WordsRead,
    double? StartPercentage, double? EndPercentage);

/// <summary>
/// Progreso y ratos de lectura que no llegaron al servidor. En disco: si el sistema cierra la app antes de volver la
/// conexión no se pierden. Cada entrada lleva su usuario y solo se envía con esa sesión.
/// </summary>
public sealed class PendingReading(string? path)
{
    public sealed record Position(int UserId, int BookId, UpdatePositionRequest Request);
    public sealed record Session(int UserId, ReadingSessionDto Data);
    private sealed record Contents(List<Position> Positions, List<Session> Sessions);

    /// <summary>Último usuario que leyó aquí: suyo es lo que se guarde justo después de caducar su sesión.</summary>
    public int? LastUserId { get; set; }

    private const int MaxSessions = 200;
    private readonly object _lock = new();
    private Contents? _contents;

    private Contents Load()
    {
        if (_contents != null) return _contents;
        try
        {
            if (path != null && File.Exists(path)) _contents = JsonSerializer.Deserialize<Contents>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { ClientLog.Swallowed(ex, "Leer la lectura pendiente de enviar"); }
        return _contents ??= new Contents([], []);
    }

    private void Save()
    {
        if (path == null) return;
        try
        {
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(_contents));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ClientLog.Swallowed(ex, "Guardar la lectura pendiente de enviar"); }
    }

    /// <summary>Una entrada por libro: se queda lo último de cada dato (leer y escuchar se guardan por separado).</summary>
    public void AddPosition(int userId, int bookId, UpdatePositionRequest request)
    {
        lock (_lock)
        {
            var positions = Load().Positions;
            var index = positions.FindIndex(p => p.UserId == userId && p.BookId == bookId);
            if (index < 0) positions.Add(new Position(userId, bookId, request));
            else
            {
                var before = positions[index].Request;
                positions[index] = new Position(userId, bookId, new UpdatePositionRequest
                {
                    CurrentEpubCfi = string.IsNullOrEmpty(request.CurrentEpubCfi) ? before.CurrentEpubCfi : request.CurrentEpubCfi,
                    PercentageCompleted = request.PercentageCompleted ?? before.PercentageCompleted,
                    CurrentAudioPosition = request.CurrentAudioPosition ?? before.CurrentAudioPosition,
                    CurrentAudioTrackNumber = request.CurrentAudioTrackNumber ?? before.CurrentAudioTrackNumber,
                    ReadAt = request.ReadAt,
                });
            }
            Save();
        }
    }

    public void AddSession(int userId, ReadingSessionDto session)
    {
        lock (_lock)
        {
            var sessions = Load().Sessions;
            sessions.Add(new Session(userId, session));
            if (sessions.Count > MaxSessions) sessions.RemoveRange(0, sessions.Count - MaxSessions);
            Save();
        }
    }

    public List<Position> Positions(int userId) { lock (_lock) return Load().Positions.Where(p => p.UserId == userId).ToList(); }
    public List<Session> Sessions(int userId) { lock (_lock) return Load().Sessions.Where(s => s.UserId == userId).ToList(); }

    /// <summary>Quita lo enviado. Si mientras tanto se guardó una posición más nueva del mismo libro, esa se queda.</summary>
    public void Remove(Position position) { lock (_lock) { if (Load().Positions.RemoveAll(p => ReferenceEquals(p, position)) > 0) Save(); } }
    public void Remove(Session session) { lock (_lock) { if (Load().Sessions.RemoveAll(s => ReferenceEquals(s, session)) > 0) Save(); } }
}
