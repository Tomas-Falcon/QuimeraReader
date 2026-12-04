namespace QuimeraReader.API.Security;

/// <summary>Cabeceras de seguridad para todas las respuestas (API y web).</summary>
public sealed class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Content-Security-Policy"] = "frame-ancestors 'self'";
            headers["X-Frame-Options"] = "SAMEORIGIN";
            return Task.CompletedTask;
        });
        return _next(context);
    }
}

/// <summary>
/// Protección CSRF para las peticiones que modifican algo y se autentican con la cookie: el navegador debe declarar
/// que vienen del mismo origen (Sec-Fetch-Site) o, si no lo dice, mandar un Origin igual al del servidor.
/// Las apps nativas usan Bearer, que un sitio ajeno no puede añadir, así que no se comprueban.
/// </summary>
public sealed class CsrfProtectionMiddleware
{
    private readonly RequestDelegate _next;

    public CsrfProtectionMiddleware(RequestDelegate next) => _next = next;

    public static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method);

    public static bool IsCrossSite(HttpRequest request)
    {
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (!string.IsNullOrEmpty(fetchSite))
        {
            return !string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase)
                   && !string.Equals(fetchSite, "none", StringComparison.OrdinalIgnoreCase);
        }

        var origin = request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return false; // cliente que no es navegador (o navegador muy antiguo)
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri)) return true;
        return !string.Equals(originUri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!IsSafeMethod(request.Method) && request.Path.StartsWithSegments("/api"))
        {
            var (token, via) = SessionAuthenticationHandler.ReadToken(request);
            // Con cookie (o sin credencial: login/setup) un sitio ajeno no puede mandar la petición en nombre del usuario
            if ((via == AuthConstants.ViaCookie || string.IsNullOrEmpty(token)) && IsCrossSite(request))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "Petición de otro origen rechazada." });
                return;
            }
        }
        await _next(context);
    }
}
