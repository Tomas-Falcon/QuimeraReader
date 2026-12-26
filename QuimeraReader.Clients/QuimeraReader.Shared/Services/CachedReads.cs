using System.Net;
using System.Text.Json;
using QuimeraReader.Shared.Interfaces;

namespace QuimeraReader.Shared.Services;

/// <summary>
/// Lecturas del servidor que además se guardan en el dispositivo: sin conexión devuelven lo último que se recibió.
/// Solo para lo que se enseña en pantalla; nunca para decidir qué borrar o sincronizar.
/// </summary>
public sealed class CachedReads(HttpClient http, INetworkStateService network, IResponseCache cache)
{
    // Un detalle con el mapa de sincronización de un audiolibro puede pesar megas: eso ya lo guarda la descarga del libro
    private const int MaxStoredBytes = 2 * 1024 * 1024;

    private string Key(string url) => http.BaseAddress + url;

    /// <summary>Del servidor o, si no responde, lo guardado.</summary>
    /// <exception cref="HttpRequestException">No hay servidor ni nada guardado, o el servidor respondió con error.</exception>
    public async Task<(T? Value, bool FromDevice)> GetAsync<T>(string url, CancellationToken cancellationToken = default)
    {
        if (network.IsOffline) return (await GetStoredAsync<T>(url) ?? throw new ServerUnreachableException(), true);
        try
        {
            using var response = await http.GetAsync(url, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound) cache.Remove(Key(url));
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var value = JsonSerializer.Deserialize<T>(body, JsonSerializerOptions.Web);
            if (body.Length <= MaxStoredBytes) await cache.SetAsync(Key(url), body);
            return (value, false);
        }
        catch (Exception ex) when (ServerReachability.IsConnectionFailure(ex) && !cancellationToken.IsCancellationRequested)
        {
            return (await GetStoredAsync<T>(url) ?? throw new ServerUnreachableException(ex), true);
        }
    }

    /// <summary>Lo guardado, sin preguntar al servidor. null si no hay nada.</summary>
    public async Task<T?> GetStoredAsync<T>(string url)
    {
        var body = await cache.GetAsync(Key(url));
        if (body == null) return default;
        try { return JsonSerializer.Deserialize<T>(body, JsonSerializerOptions.Web); }
        catch (JsonException) { cache.Remove(Key(url)); return default; }
    }

    public void Clear() => cache.Clear();
}
