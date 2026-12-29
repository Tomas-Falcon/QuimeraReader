namespace QuimeraReader.Shared.Services;

public enum PositionChoice { Local, Server, Ask }

public readonly record struct KnownPosition(string? Cfi, double? Percentage, DateTime? ReadAt);

/// <summary>Los dos sitios por los que se puede seguir cuando se leyó en dos dispositivos a la vez.</summary>
public sealed record PositionConflict(int BookId, KnownPosition Here, KnownPosition There);

/// <summary>Por dónde se sigue un libro con lectura de este dispositivo sin sincronizar. Sin dependencias para poder probarla.</summary>
public static class PositionConflictPolicy
{
    /// <summary>Por debajo de esta diferencia (puntos de porcentaje) no se pregunta: gana la más avanzada.</summary>
    public const double AskFromDifference = 5;

    /// <param name="local">Lo leído aquí que el servidor no tiene; null si no hay nada pendiente.</param>
    /// <param name="knownServerReadAt">Lectura del servidor conocida al empezar a leer aquí. MinValue: no había; null: no se sabe.</param>
    /// <param name="triedReadAt">Hora de lo último que este dispositivo intentó enviar.</param>
    public static PositionChoice Decide(KnownPosition? local, KnownPosition server, DateTime? knownServerReadAt, DateTime? triedReadAt = null)
    {
        if (local is not { } here) return PositionChoice.Server;
        if (server.ReadAt is not { } serverValue) return PositionChoice.Local;
        var serverReadAt = ReadingContinuity.AsUtc(serverValue);

        // Lo del servidor lo envió este dispositivo, aunque la respuesta se perdiera
        if (triedReadAt is { } tried && (ReadingContinuity.AsUtc(tried) - serverReadAt).Duration() < TimeSpan.FromMilliseconds(5)) return PositionChoice.Local;

        // Sin saber qué se conocía (guardado por una versión anterior): gana lo último que se leyó
        if (knownServerReadAt is not { } known)
            return here.ReadAt is { } readAt && ReadingContinuity.AsUtc(readAt) >= serverReadAt ? PositionChoice.Local : PositionChoice.Server;

        // Desde entonces solo se leyó aquí (la suma se hace en este lado: MinValue + margen es válido, MaxValue no aparece)
        if (serverReadAt <= ReadingContinuity.AsUtc(known) + ReadingContinuity.ClockTolerance) return PositionChoice.Local;

        // Se leyó en los dos
        if (!string.IsNullOrEmpty(here.Cfi) && here.Cfi == server.Cfi) return PositionChoice.Local;
        var difference = (here.Percentage ?? 0) - (server.Percentage ?? 0);
        if (Math.Abs(difference) >= AskFromDifference) return PositionChoice.Ask;
        return difference >= 0 ? PositionChoice.Local : PositionChoice.Server;
    }
}
