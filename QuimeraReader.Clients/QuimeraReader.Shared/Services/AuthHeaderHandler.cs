using System.Net;
using System.Net.Http.Headers;

namespace QuimeraReader.Shared.Services;

/// <summary>
/// Avisos de autenticación entre el HttpClient y la interfaz. Estático para que el handler (que se crea fuera del
/// contenedor de servicios de Blazor) y el layout se hablen sin dependencias circulares.
/// </summary>
public static class AuthEvents
{
    /// <summary>El servidor respondió 401 a una petición de la app: la sesión caducó o se revocó.</summary>
    public static event Action? SessionExpired;

    public static void RaiseSessionExpired() => SessionExpired?.Invoke();
}

/// <summary>
/// Añade <c>Authorization: Bearer</c> a cada petición (apps nativas) y avisa cuando el servidor dice 401.
/// En la web no hay token (va la cookie) pero sí se vigilan los 401.
/// También es donde se nota que el servidor no responde (<see cref="ServerReachability"/>): las lecturas se cortan a los
/// pocos segundos en vez de agotar el tiempo de espera, y sin conexión ni siquiera salen.
/// </summary>
public sealed class AuthHeaderHandler : DelegatingHandler
{
    private readonly Func<string?> _token;
    private readonly ServerReachability? _reachability;
    private readonly Func<bool>? _isOffline;

    public AuthHeaderHandler(Func<string?> token, HttpMessageHandler inner, ServerReachability? reachability = null, Func<bool>? isOffline = null) : base(inner)
    {
        _token = token;
        _reachability = reachability;
        _isOffline = isOffline;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = _token();
        if (!string.IsNullOrEmpty(token) && request.Headers.Authorization == null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var response = await SendWatchedAsync(request, path, cancellationToken);

        // Un 401 de /api/auth/* es la respuesta normal de un login fallido: no es una sesión caducada
        if (response.StatusCode == HttpStatusCode.Unauthorized && !path.Contains("/api/auth/", StringComparison.OrdinalIgnoreCase))
        {
            AuthEvents.RaiseSessionExpired();
        }
        return response;
    }

    private async Task<HttpResponseMessage> SendWatchedAsync(HttpRequestMessage request, string path, CancellationToken cancellationToken)
    {
        if (_reachability == null) return await base.SendAsync(request, cancellationToken);

        // La sesión se puede comprobar siempre (es lo que hace "Reintentar"); las descargas (api/media) van a su ritmo
        var isAuth = path.Contains("/api/auth/", StringComparison.OrdinalIgnoreCase);
        // salvo el índice de páginas de un cómic, que se espera para poder abrirlo
        var isDownload = path.Contains("/api/media/", StringComparison.OrdinalIgnoreCase) && !path.EndsWith("/pages", StringComparison.OrdinalIgnoreCase);
        var isRead = request.Method == HttpMethod.Get && !isDownload;
        var isDown = _reachability.IsDown;
        if (isRead && !isAuth && !isDown && _isOffline?.Invoke() == true) throw new ServerUnreachableException();
        if (isRead && !(isAuth && isDown))
        {
            return await _reachability.GuardAsync(async token =>
            {
                var response = await base.SendAsync(request, token);
                // El cuerpo también: la conexión puede caerse después de las cabeceras
                await response.Content.LoadIntoBufferAsync(token);
                return response;
            }, cancellationToken, ServerProbe.IsAlive);
        }

        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (ServerProbe.IsAlive(response)) _reachability.ReportSuccess();
            return response;
        }
        catch (Exception ex) when (ServerReachability.IsConnectionFailure(ex) && !cancellationToken.IsCancellationRequested)
        {
            _ = _reachability.CheckAsync();
            throw;
        }
    }
}
