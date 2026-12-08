namespace QuimeraReader.Shared.Services;

/// <summary>
/// Reglas para seguir leyendo en otro dispositivo sin perder páginas. Sin dependencias para poder probarlas.
/// </summary>
public static class ReadingContinuity
{
    /// <summary>Margen para relojes de dispositivos que no van exactamente a la par.</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);

    /// <summary>
    /// La posición del servidor es de otro dispositivo (y hay que ofrecer ir allí en vez de pisarla) si es distinta
    /// de la que muestra este lector y se guardó después de la última posición que este lector conoce como suya.
    /// </summary>
    public static bool IsRemoteProgressNewer(string? remoteCfi, DateTime remoteReadAtUtc, string? localCfi, DateTime localBaselineUtc) =>
        !string.IsNullOrEmpty(remoteCfi)
        && !string.Equals(remoteCfi, localCfi, StringComparison.Ordinal)
        && remoteReadAtUtc > localBaselineUtc + ClockTolerance;
}
