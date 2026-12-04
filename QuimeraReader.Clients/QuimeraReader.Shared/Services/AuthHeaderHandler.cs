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
/// </summary>
public sealed class AuthHeaderHandler : DelegatingHandler
{
    private readonly Func<string?> _token;

    public AuthHeaderHandler(Func<string?> token, HttpMessageHandler inner) : base(inner)
    {
        _token = token;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = _token();
        if (!string.IsNullOrEmpty(token) && request.Headers.Authorization == null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await base.SendAsync(request, cancellationToken);

        // Un 401 de /api/auth/* es la respuesta normal de un login fallido: no es una sesión caducada
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        if (response.StatusCode == HttpStatusCode.Unauthorized && !path.Contains("/api/auth/", StringComparison.OrdinalIgnoreCase))
        {
            AuthEvents.RaiseSessionExpired();
        }
        return response;
    }
}
