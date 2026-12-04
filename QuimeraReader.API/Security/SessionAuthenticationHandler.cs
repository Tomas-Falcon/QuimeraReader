using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace QuimeraReader.API.Security;

/// <summary>
/// Único esquema de autenticación: lee el token de sesión de la cookie (web) o de <c>Authorization: Bearer</c>
/// (apps nativas). Las credenciales nunca viajan en la URL.
/// </summary>
public sealed class SessionAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly SessionService _sessions;

    public SessionAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder, SessionService sessions) : base(options, logger, encoder)
    {
        _sessions = sessions;
    }

    public static (string? Token, string Via) ReadToken(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return (authorization["Bearer ".Length..].Trim(), AuthConstants.ViaBearer);
        }
        var cookie = request.Cookies[AuthConstants.SecureCookieName] ?? request.Cookies[AuthConstants.PlainCookieName];
        return (cookie, AuthConstants.ViaCookie);
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var (token, via) = ReadToken(Request);
        if (string.IsNullOrEmpty(token)) return AuthenticateResult.NoResult();

        var (info, slid) = await _sessions.ValidateAsync(token, Context.RequestAborted);
        if (info == null) return AuthenticateResult.Fail("Sesión no válida.");

        // La caducidad de la cookie acompaña a la de la sesión (deslizante)
        if (slid && via == AuthConstants.ViaCookie) SessionCookies.Append(Context, token, info.SessionExpiresAt);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, info.UserId.ToString()),
            new(ClaimTypes.Name, info.UserName),
            new(ClaimTypes.Role, info.Role),
            new(AuthConstants.SessionIdClaim, info.SessionId.ToString()),
            new(AuthConstants.AuthViaClaim, via)
        };
        if (info.MustChangePassword) claims.Add(new Claim(AuthConstants.MustChangePasswordClaim, "true"));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name, ClaimTypes.Name, ClaimTypes.Role));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        await Response.WriteAsJsonAsync(new { error = "No autorizado." });
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await Response.WriteAsJsonAsync(new { error = "No tienes permiso para esto." });
    }
}

public static class SessionCookies
{
    public static void Append(HttpContext context, string token, DateTime expiresAtUtc)
    {
        var secure = context.Request.IsHttps;
        context.Response.Cookies.Append(secure ? AuthConstants.SecureCookieName : AuthConstants.PlainCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = secure,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            IsEssential = true,
            Expires = new DateTimeOffset(DateTime.SpecifyKind(expiresAtUtc, DateTimeKind.Utc))
        });
    }

    public static void Delete(HttpContext context)
    {
        if (context.Request.Cookies.ContainsKey(AuthConstants.SecureCookieName))
            context.Response.Cookies.Delete(AuthConstants.SecureCookieName, new CookieOptions { Path = "/", Secure = true, SameSite = SameSiteMode.Strict });
        if (context.Request.Cookies.ContainsKey(AuthConstants.PlainCookieName))
            context.Response.Cookies.Delete(AuthConstants.PlainCookieName, new CookieOptions { Path = "/", SameSite = SameSiteMode.Strict });
    }
}

/// <summary>El rol Admin no se puede ejercer desde el túnel público.</summary>
public sealed class NotViaPublicTunnelRequirement : IAuthorizationRequirement { }

public sealed class NotViaPublicTunnelHandler : AuthorizationHandler<NotViaPublicTunnelRequirement>
{
    private readonly IHttpContextAccessor _accessor;

    public NotViaPublicTunnelHandler(IHttpContextAccessor accessor) => _accessor = accessor;

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, NotViaPublicTunnelRequirement requirement)
    {
        var http = context.Resource as HttpContext ?? _accessor.HttpContext;
        if (http != null && !PublicTunnel.IsPublic(http.Request)) context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
