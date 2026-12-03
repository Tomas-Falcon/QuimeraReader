using System;

namespace QuimeraReader.Application.Common;

/// <summary>
/// Decide si una actualización de progreso de lectura debe aplicarse. Gana la lectura más reciente
/// según cuándo se leyó (no cuándo llegó al servidor): así un dispositivo que sincroniza tarde
/// su progreso offline no pisa lo leído después en otro dispositivo.
/// </summary>
public static class ReadingProgressPolicy
{
    /// <summary>
    /// Porcentaje a partir del cual un libro se da por terminado. El lector envía 100 en la última página;
    /// el margen absorbe redondeos de coma flotante.
    /// </summary>
    public const double FinishedPercentage = 99.9;

    /// <summary>
    /// Estado de lectura tras guardar progreso: llegar al final lo marca "Read"; un libro ya leído sigue "Read"
    /// (solo vuelve a "Reading" si el usuario lo relee, y eso lo pide el cliente aparte); cualquier otro pasa a "Reading".
    /// </summary>
    public static string StatusAfterProgress(string? currentStatus, double? percentage)
    {
        if (percentage >= FinishedPercentage) return "Read";
        return currentStatus == "Read" ? "Read" : "Reading";
    }

    /// <summary>
    /// Momento de lectura efectivo en UTC. Sin valor del cliente (lectura en directo) es "ahora";
    /// un reloj de dispositivo adelantado nunca puede fechar una lectura en el futuro.
    /// </summary>
    public static DateTime ResolveReadAt(DateTime? clientReadAt, DateTime utcNow)
    {
        if (!clientReadAt.HasValue) return utcNow;
        var readAt = AsUtc(clientReadAt.Value);
        return readAt > utcNow ? utcNow : readAt;
    }

    /// <summary>
    /// true si el progreso que llega es más antiguo que el ya guardado y debe descartarse.
    /// </summary>
    public static bool IsStale(DateTime? currentLastReadAt, DateTime readAt)
    {
        return currentLastReadAt.HasValue && AsUtc(readAt) < AsUtc(currentLastReadAt.Value);
    }

    /// <summary>Margen para considerar que una posición de audio es la misma que la de la marca.</summary>
    public const double ListenMarkerToleranceSeconds = 5;

    /// <summary>
    /// true si una posición de audio recién guardada deja obsoleta la marca "Seguir escuchando aquí": el audio se movió
    /// a otro punto (otra pista o a más de 5 s). Antes la marca vieja se aplicaba siempre al abrir y pisaba la posición
    /// más reciente. Guardar solo páginas (sin posición de audio) no la toca.
    /// </summary>
    public static bool SupersedesListenMarker(double? markerPosition, int? markerTrack, double? savedPosition, int? savedTrack)
    {
        if (!savedPosition.HasValue || !markerPosition.HasValue) return false;
        int a = markerTrack is > 0 ? markerTrack.Value : 1;
        int b = savedTrack is > 0 ? savedTrack.Value : 1;
        return a != b || Math.Abs(markerPosition.Value - savedPosition.Value) > ListenMarkerToleranceSeconds;
    }

    // SQLite devuelve las fechas sin Kind; en esta app siempre se guardan en UTC
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
