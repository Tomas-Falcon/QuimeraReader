using System.Text.RegularExpressions;

namespace QuimeraReader.Plugins.Comics.Metadata;

/// <summary>
/// Respeta las condiciones de uso de la API de Comic Vine (comicvine.gamespot.com/api):
/// <list type="bullet">
/// <item>Como mucho <see cref="MaxPerHour"/> peticiones por hora y recurso (ellos admiten 200): pasado el cupo no se
/// pregunta y el libro se queda con lo que ya tenía; se puede volver a buscar más tarde.</item>
/// <item>Sin ráfagas: una petición cada <see cref="MinInterval"/> como mínimo (bloquean a quien va demasiado rápido).</item>
/// <item>Las respuestas se guardan <see cref="CacheFor"/>: la misma búsqueda no vuelve a salir a internet.</item>
/// <item>Si responden «límite superado» (107), no se les pregunta nada durante <see cref="BlockFor"/>.</item>
/// </list>
/// </summary>
public sealed partial class ComicVineLimiter
{
    public const int MaxPerHour = 180;
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1.5);
    public static readonly TimeSpan CacheFor = TimeSpan.FromHours(24);
    public static readonly TimeSpan BlockFor = TimeSpan.FromMinutes(15);
    private const int MaxCacheEntries = 1000;

    private readonly Func<DateTime> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private readonly Dictionary<string, (DateTime Expires, string Body)> _cache = new();
    private readonly Dictionary<string, Queue<DateTime>> _calls = new();
    private DateTime _lastCall = DateTime.MinValue;
    private DateTime _blockedUntil = DateTime.MinValue;

    /// <param name="now">Reloj (UTC); para pruebas.</param>
    /// <param name="delay">Espera entre peticiones; para pruebas.</param>
    public ComicVineLimiter(Func<DateTime>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    /// <summary>El cuerpo de la respuesta (de la caché si se pidió hace poco), o null si no se puede preguntar ahora o falló.</summary>
    public async Task<string?> GetAsync(HttpClient http, string url, CancellationToken cancellationToken = default)
    {
        var key = CacheKey(url);
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var hit) && hit.Expires > _now()) return hit.Body;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var resource = Resource(url);
            lock (_lock)
            {
                // Otra petición igual pudo terminar mientras se esperaba el turno
                if (_cache.TryGetValue(key, out var hit) && hit.Expires > _now()) return hit.Body;
                if (_now() < _blockedUntil || !HasQuota(resource)) return null;
            }

            var wait = _lastCall + MinInterval - _now();
            if (wait > TimeSpan.Zero) await _delay(wait, cancellationToken);

            lock (_lock)
            {
                _lastCall = _now();
                _calls[resource].Enqueue(_lastCall);
            }

            using var response = await http.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // 420/429: los propios avisos de velocidad de Comic Vine
                if ((int)response.StatusCode is 420 or 429) Block(url);
                return null;
            }
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            lock (_lock)
            {
                if (_cache.Count >= MaxCacheEntries)
                {
                    foreach (var old in _cache.OrderBy(e => e.Value.Expires).Take(MaxCacheEntries / 10).Select(e => e.Key).ToList())
                        _cache.Remove(old);
                }
                _cache[key] = (_now() + CacheFor, body);
            }
            return body;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Comic Vine dijo que nos pasamos: no se pregunta nada durante un rato.</summary>
    public void Block(string url)
    {
        lock (_lock) _blockedUntil = _now() + BlockFor;
    }

    /// <summary>Una respuesta que resultó ser un error (clave no válida, límite): no se guarda.</summary>
    public void Forget(string url)
    {
        lock (_lock) _cache.Remove(CacheKey(url));
    }

    // Peticiones de la última hora para ese recurso
    private bool HasQuota(string resource)
    {
        if (!_calls.TryGetValue(resource, out var calls)) _calls[resource] = calls = new Queue<DateTime>();
        var since = _now() - TimeSpan.FromHours(1);
        while (calls.Count > 0 && calls.Peek() <= since) calls.Dequeue();
        return calls.Count < MaxPerHour;
    }

    /// <summary>"search", "issues", "issue"…: el primer tramo tras /api/.</summary>
    public static string Resource(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var api = Array.FindIndex(parts, p => p.Equals("api", StringComparison.OrdinalIgnoreCase));
        return api >= 0 && api + 1 < parts.Length ? parts[api + 1].ToLowerInvariant() : "other";
    }

    // La clave de API no forma parte de la búsqueda (ni debe quedarse en memoria como clave del diccionario)
    private static string CacheKey(string url) => ApiKeyParam().Replace(url, "");

    [GeneratedRegex(@"api_key=[^&]*&?", RegexOptions.IgnoreCase)]
    private static partial Regex ApiKeyParam();
}
