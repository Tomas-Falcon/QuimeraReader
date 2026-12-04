using System.Security.Claims;

namespace QuimeraReader.API.Security;

public static class AuthConstants
{
    public const string Scheme = "QuimeraSession";

    /// <summary>Cookie de sesión de la web servida por HTTPS: <c>__Host-</c> obliga a Secure, Path=/ y sin Domain.</summary>
    public const string SecureCookieName = "__Host-qr_session";
    /// <summary>
    /// Cookie para la web servida por HTTP plano (p. ej. por Tailscale al puerto 5000): el navegador descarta las
    /// cookies Secure en HTTP, así que ahí la sesión no puede llevar ese atributo. Por un túnel público siempre es HTTPS.
    /// </summary>
    public const string PlainCookieName = "qr_session";

    public const string SessionIdClaim = "qr:sid";
    public const string MustChangePasswordClaim = "qr:must_change_password";
    public const string AuthViaClaim = "qr:via";
    public const string ViaCookie = "cookie";
    public const string ViaBearer = "bearer";

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan ValidationCacheTtl = TimeSpan.FromSeconds(60);
}

/// <summary>Políticas de autorización. Toda acción de un controlador declara una (test por reflexión).</summary>
public static class Policies
{
    /// <summary>Cualquier sesión válida, aunque tenga que cambiar la contraseña ("Mi cuenta").</summary>
    public const string Session = "Session";
    /// <summary>Lector o Admin: navegar, leer y escuchar, y su propio progreso.</summary>
    public const string Reader = "Reader";
    /// <summary>Solo Admin, y nunca a través del túnel público.</summary>
    public const string Admin = "Admin";
}

public static class ClaimsPrincipalExtensions
{
    /// <summary>Id del usuario autenticado (0 si no hay sesión, que no coincide con ningún usuario).</summary>
    public static int GetUserId(this ClaimsPrincipal? user) =>
        int.TryParse(user?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    public static int? GetSessionId(this ClaimsPrincipal? user) =>
        int.TryParse(user?.FindFirstValue(AuthConstants.SessionIdClaim), out var id) ? id : null;

    public static bool IsAdmin(this ClaimsPrincipal? user) => user?.IsInRole(QuimeraReader.Infrastructure.Identity.AppRoles.Admin) == true;
}
