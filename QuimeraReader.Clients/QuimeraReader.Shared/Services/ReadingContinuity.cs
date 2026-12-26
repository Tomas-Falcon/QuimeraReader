namespace QuimeraReader.Shared.Services;

/// <summary>
/// Reglas para seguir leyendo en otro dispositivo sin perder páginas. Sin dependencias para poder probarlas.
/// </summary>
public static class ReadingContinuity
{
    /// <summary>Margen para relojes de dispositivos que no van exactamente a la par.</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);

    /// <summary>Las bases locales (SQLite, IndexedDB) guardan UTC pero lo devuelven sin decirlo.</summary>
    public static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    /// <summary>
    /// La posición del servidor es de otro dispositivo (y hay que ofrecer ir allí en vez de pisarla) si es distinta
    /// de la que muestra este lector y se guardó después de la última posición que este lector conoce como suya.
    /// </summary>
    public static bool IsRemoteProgressNewer(string? remoteCfi, DateTime remoteReadAtUtc, string? localCfi, DateTime localBaselineUtc) =>
        !string.IsNullOrEmpty(remoteCfi)
        && !string.Equals(remoteCfi, localCfi, StringComparison.Ordinal)
        && remoteReadAtUtc > localBaselineUtc + ClockTolerance;
}
