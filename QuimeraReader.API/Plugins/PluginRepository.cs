using System.Security.Cryptography;
using System.Text.Json;
using QuimeraReader.Plugins;

namespace QuimeraReader.API.Plugins;

/// <summary>Un plugin del catálogo descargable. <paramref name="Sha256"/> es obligatorio: sin él no se instala.</summary>
public sealed record PluginCatalogEntry(string Id, string Name, string Version, string? Author, string? Description, string? Contract,
    string? DownloadUrl, string? Sha256, string? Homepage, bool Official = false);

/// <summary>
/// Catálogo de plugins que se pueden descargar desde Ajustes: un JSON <c>{ "plugins": [ … ] }</c> publicado con cada versión
/// (o el de QUIMERA_PLUGINS_CATALOG). Solo se consulta cuando un administrador abre la lista. Comprobar el sha256 garantiza
/// que el paquete es el del catálogo, no que sea seguro: se carga con las mismas condiciones que un .zip subido a mano.
/// </summary>
public sealed class PluginRepository(IConfiguration configuration, IHttpClientFactory httpClientFactory, ILogger<PluginRepository> logger)
{
    public const string UrlVariable = "QUIMERA_PLUGINS_CATALOG";
    public const string DefaultUrl = "https://github.com/Tomas-Falcon/QuimeraReader/releases/latest/download/plugins.json";
    private const int MaxCatalogBytes = 1024 * 1024;
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private IReadOnlyList<PluginCatalogEntry>? _cached;
    private DateTime _cachedAt;

    private sealed record CatalogFile(List<PluginCatalogEntry?>? Plugins);

    /// <summary>Los plugins del catálogo, o null si no se pudo leer.</summary>
    public async Task<IReadOnlyList<PluginCatalogEntry>?> ListAsync(CancellationToken cancellationToken = default)
    {
        if (_cached != null && DateTime.UtcNow - _cachedAt < CacheFor) return _cached;
        var custom = configuration[UrlVariable];
        var url = string.IsNullOrWhiteSpace(custom) ? DefaultUrl : custom.Trim();
        try
        {
            var bytes = await DownloadAsync(url, MaxCatalogBytes, TimeSpan.FromSeconds(15), cancellationToken);
            var entries = (JsonSerializer.Deserialize<CatalogFile>(bytes, Json)?.Plugins ?? [])
                .Where(e => e != null && !string.IsNullOrWhiteSpace(e.Id) && !string.IsNullOrWhiteSpace(e.Name) && !string.IsNullOrWhiteSpace(e.Version))
                // «Oficial» solo lo puede decir el catálogo del proyecto
                .Select(e => e! with { Official = e!.Official && url == DefaultUrl, Homepage = IsHttps(e!.Homepage) ? e!.Homepage : null })
                .DistinctBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _cachedAt = DateTime.UtcNow;
            return _cached = entries;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException or IOException
            && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("No se pudo leer el catálogo de plugins: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>Por qué no se puede instalar una entrada, o null si se puede.</summary>
    public static string? Problem(PluginCatalogEntry entry)
    {
        if (PluginContract.Incompatibility(entry.Contract) is { } incompatible) return incompatible;
        if (!IsHttps(entry.DownloadUrl)) return "el catálogo no da una descarga https";
        return entry.Sha256 is { Length: 64 } sha && sha.All(char.IsAsciiHexDigit) ? null : "el catálogo no da su sha256";
    }

    /// <summary>Descarga el paquete, comprueba su sha256 y lo deja listo para el siguiente arranque.</summary>
    public async Task<PluginStore.StageResult> StageAsync(PluginCatalogEntry entry, string directory, CancellationToken cancellationToken = default)
    {
        if (Problem(entry) is { } problem) return new(null, problem);
        byte[] package;
        try
        {
            package = await DownloadAsync(entry.DownloadUrl!, PluginStore.MaxPackageBytes, TimeSpan.FromMinutes(5), cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException or IOException
            && !cancellationToken.IsCancellationRequested)
        {
            return new(null, $"no se pudo descargar: {ex.Message}");
        }
        if (!Convert.ToHexString(SHA256.HashData(package)).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            _cached = null; // puede que se acabara de publicar otra versión
            return new(null, "el archivo descargado no coincide con el sha256 del catálogo");
        }
        return PluginStore.Stage(new MemoryStream(package), directory, entry.Id);
    }

    private async Task<byte[]> DownloadAsync(string url, long maxBytes, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!IsHttps(url)) throw new InvalidDataException("la dirección no es https");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        using var client = httpClientFactory.CreateClient();
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("ocupa demasiado");
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var result = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cts.Token)) > 0)
        {
            if (result.Length + read > maxBytes) throw new InvalidDataException("ocupa demasiado");
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }

    private static bool IsHttps(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}
