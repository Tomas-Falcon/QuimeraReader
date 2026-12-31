using System.Net;

namespace QuimeraReader.Shared.Services;

/// <summary>El servidor no responde (o se trabaja sin conexión): la petición no llegó a salir o se cortó a propósito.</summary>
public sealed class ServerUnreachableException(Exception? inner = null)
    : HttpRequestException("El servidor no responde", inner);

/// <summary>Tiempos de <see cref="ServerReachability"/>; aparte para poder probarlo sin esperas.</summary>
public sealed record ReachabilityTimings
{
    /// <summary>Si la última respuesta es más antigua, una petición nueva se acompaña de una comprobación desde el principio.</summary>
    public TimeSpan FreshFor { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Con el servidor visto hace poco, cuánto puede tardar una petición antes de comprobar si sigue ahí.</summary>
    public TimeSpan SlowAfter { get; init; } = TimeSpan.FromSeconds(1.5);
    /// <summary>Cada cuánto se vuelve a comprobar mientras una petición lenta sigue en marcha.</summary>
    public TimeSpan RecheckPending { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Separación mínima entre comprobaciones pedidas por peticiones con el servidor caído.</summary>
    public TimeSpan MinProbeGap { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Con el servidor caído, esperas entre comprobaciones (la última se repite).</summary>
    public IReadOnlyList<TimeSpan> Backoff { get; init; } = [.. new[] { 3, 5, 10, 15, 30 }.Select(s => TimeSpan.FromSeconds(s))];
}

/// <summary>
/// Sabe si el servidor responde de verdad, no solo si el dispositivo dice tener red: con una VPN (Tailscale) Android
/// sigue viendo "conexión" aunque no haya wifi, y cada pantalla esperaba entre 8 y 25 s antes de usar lo guardado.
/// Las peticiones pasan por <see cref="GuardAsync"/>: si el servidor no da señales se cortan a los pocos segundos, las
/// siguientes fallan al momento y, en cuanto vuelve, <see cref="Changed"/> avisa para recargar.
/// </summary>
public sealed class ServerReachability : IDisposable
{
    private readonly Func<CancellationToken, Task<bool>> _probe;
    private readonly ReachabilityTimings _timings;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _disposed = new();
    private CancellationTokenSource _down = new();
    private bool _isDown;
    private long _lastSuccess = long.MinValue / 2;
    private int _successes;
    private long _lastProbe = long.MinValue / 2;
    private Task<bool>? _checking;

    public ServerReachability(Func<CancellationToken, Task<bool>> probe, ReachabilityTimings? timings = null)
    {
        _probe = probe;
        _timings = timings ?? new ReachabilityTimings();
    }

    /// <summary>Veces que el servidor ha vuelto tras una caída: lo que falló antes (portadas) se puede reintentar.</summary>
    public static int Recoveries { get; private set; }

    public bool IsDown { get { lock (_lock) return _isDown; } }

    /// <summary>App en segundo plano: no se gasta batería preguntando por el servidor.</summary>
    public bool Paused { get; set; }

    /// <summary>Cambió <see cref="IsDown"/>. Puede llegar desde cualquier hilo.</summary>
    public event Action? Changed;

    /// <summary>Una respuesta real del servidor.</summary>
    public void ReportSuccess()
    {
        lock (_lock)
        {
            _lastSuccess = Environment.TickCount64;
            _successes++;
            if (!_isDown) return;
            _isDown = false;
            _down = new CancellationTokenSource();
            Recoveries++;
        }
        Changed?.Invoke();
    }

    /// <summary>El servidor no está: corta lo que se estuviera esperando y empieza a vigilar su vuelta.</summary>
    public void MarkDown()
    {
        CancellationTokenSource down;
        lock (_lock)
        {
            if (_isDown) return;
            _isDown = true;
            down = _down;
        }
        // Primero el aviso: quien reaccione a la cancelación ya ve el estado nuevo
        Changed?.Invoke();
        down.Cancel();
        _ = WatchForReturnAsync();
    }

    /// <summary>Pregunta al servidor ahora. Las llamadas simultáneas comparten la misma comprobación.</summary>
    public Task<bool> CheckAsync()
    {
        lock (_lock)
        {
            if (_checking is { IsCompleted: false }) return _checking;
            _lastProbe = Environment.TickCount64;
            return _checking = RunCheckAsync(_successes);
        }
    }

    private async Task<bool> RunCheckAsync(int successesBefore)
    {
        await Task.Yield(); // nunca avisar con el candado tomado
        bool alive;
        try { alive = await _probe(_disposed.Token).ConfigureAwait(false); }
        catch { alive = false; }
        if (_disposed.IsCancellationRequested) return alive;

        if (!alive)
        {
            // Otra petición recibió respuesta mientras tanto: manda ella (contadas: el reloj no distingue menos de ~15 ms)
            lock (_lock) alive = _successes != successesBefore;
            if (!alive) MarkDown();
        }
        else ReportSuccess();
        return alive;
    }

    private async Task WatchForReturnAsync()
    {
        try
        {
            for (var i = 0; IsDown; i++)
            {
                await Task.Delay(_timings.Backoff[Math.Min(i, _timings.Backoff.Count - 1)], _disposed.Token).ConfigureAwait(false);
                if (!Paused && IsDown) await CheckAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ignored) { ClientLog.Swallowed(ignored, "Comprobación del servidor cancelada"); }
    }

    /// <summary>
    /// Ejecuta una lectura (se puede repetir sin efectos). Con el servidor caído falla al momento; si deja de responder a
    /// mitad se corta; y si la conexión falla pero el servidor sigue ahí (un microcorte), se repite una vez.
    /// </summary>
    /// <param name="isAlive">Si la respuesta cuenta como señal de vida (un 502 de un proxy no lo es).</param>
    /// <exception cref="ServerUnreachableException">El servidor no responde.</exception>
    public async Task<T> GuardAsync<T>(Func<CancellationToken, Task<T>> send, CancellationToken cancellationToken = default, Func<T, bool>? isAlive = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            CancellationToken down;
            lock (_lock)
            {
                if (_isDown)
                {
                    if (Environment.TickCount64 - _lastProbe > _timings.MinProbeGap.TotalMilliseconds) _ = CheckAsync();
                    throw new ServerUnreachableException();
                }
                down = _down.Token;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, down);
            try
            {
                var pending = send(linked.Token);
                _ = WatchPendingAsync(pending);
                var result = await pending;
                if (isAlive == null || isAlive(result)) ReportSuccess();
                return result;
            }
            catch (Exception ex) when (IsConnectionFailure(ex) && !cancellationToken.IsCancellationRequested)
            {
                // Cortada porque ya se dio al servidor por caído: preguntar otra vez serían otros 4 s de espera
                if (attempt > 0 || down.IsCancellationRequested || !await CheckAsync()) throw new ServerUnreachableException(ex);
            }
        }
    }

    private async Task WatchPendingAsync(Task pending)
    {
        long age;
        lock (_lock) age = Environment.TickCount64 - _lastSuccess;
        if (age < _timings.FreshFor.TotalMilliseconds)
            await Task.WhenAny(pending, Task.Delay(_timings.SlowAfter)).ConfigureAwait(false);
        while (!pending.IsCompleted && await CheckAsync().ConfigureAwait(false))
            await Task.WhenAny(pending, Task.Delay(_timings.RecheckPending)).ConfigureAwait(false);
    }

    /// <summary>Fallo de conexión (no una respuesta del servidor con error).</summary>
    public static bool IsConnectionFailure(Exception ex) =>
        ex is OperationCanceledException or IOException or WebException || ex is HttpRequestException { StatusCode: null };

    public void Dispose() => _disposed.Cancel();
}

/// <summary>La comprobación: GET api/health (público, no necesita sesión).</summary>
public static class ServerProbe
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    public static Func<CancellationToken, Task<bool>> Create(Func<string?> serverUrl, HttpMessageHandler? handler = null)
    {
        var http = handler == null ? new HttpClient() : new HttpClient(handler);
        return async cancellationToken =>
        {
            var url = serverUrl();
            if (string.IsNullOrWhiteSpace(url)) return true; // sin configurar: no hay servidor que dar por caído
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(url.EndsWith('/') ? url : url + "/"), "api/health"));
            // Conexión nueva: una reutilizada puede haber muerto con el wifi anterior
            if (!OperatingSystem.IsBrowser()) request.Headers.ConnectionClose = true;
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            return IsAlive(response);
        };
    }

    /// <summary>Un 5xx es del proxy de delante o de un servidor averiado; una página HTML, del portal de un wifi público.</summary>
    public static bool IsAlive(HttpResponseMessage response) =>
        (int)response.StatusCode < 500 && response.Content.Headers.ContentType?.MediaType != "text/html";
}
