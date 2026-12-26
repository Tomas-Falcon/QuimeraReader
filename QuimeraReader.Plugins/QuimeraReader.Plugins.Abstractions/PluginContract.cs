namespace QuimeraReader.Plugins;

/// <summary>
/// Versión del contrato de plugins (versionado semántico). Un plugin declara en plugin.json la mínima que necesita
/// ("contract"): se carga si la mayor coincide y la menor del servidor es igual o superior.
/// </summary>
public static class PluginContract
{
    public const int Major = 1;
    // 1.1: IBookMetadataProvider, IPageSource.Flow y el nombre original del archivo al importar
    // 1.2: MetadataResult.SourceUrl (la ficha del servicio, para citarlo junto a sus datos)
    // 1.3: IBookFormatHandler.Offline e IPageSource.OpenOfflinePage (el plugin decide si y cómo se lee sin conexión)
    // 1.4: SeriesNumberUnit (si el número de la serie es de tomo, de número suelto o de capítulo)
    public const int Minor = 4;
    public static string Version => $"{Major}.{Minor}";

    /// <summary>Si el servidor (este contrato) puede cargar un plugin que pide <paramref name="required"/> ("1.0").</summary>
    public static bool IsCompatible(string? required)
    {
        if (string.IsNullOrWhiteSpace(required)) return false;
        var parts = required.Trim().Split('.');
        if (!int.TryParse(parts[0], out var major)) return false;
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var m) ? m : 0;
        return major == Major && minor <= Minor;
    }
}
