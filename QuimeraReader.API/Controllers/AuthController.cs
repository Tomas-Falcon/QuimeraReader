using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.API.Security;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Identity;

namespace QuimeraReader.API.Controllers;

/// <summary>Inicio y cierre de sesión, configuración inicial y "Mi cuenta".</summary>
[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    // Un único mensaje para todo fallo de login: no revela si el usuario existe, está bloqueado o caducado
    private const string GenericLoginError = "Usuario o contraseña incorrectos.";

    // Hash de una contraseña cualquiera: se verifica contra él cuando el usuario no existe, para tardar lo mismo
    private static readonly Lazy<string> DummyHash = new(() => new PasswordHasher<AppUser>().HashPassword(new AppUser(), Guid.NewGuid().ToString()));

    private readonly UserManager<AppUser> _users;
    private readonly SessionService _sessions;
    private readonly UserBootstrapper _bootstrapper;
    private readonly AppDbContext _db;
    private readonly ILogger<AuthController> _logger;

    public AuthController(UserManager<AppUser> users, SessionService sessions, UserBootstrapper bootstrapper, AppDbContext db, ILogger<AuthController> logger)
    {
        _users = users;
        _sessions = sessions;
        _bootstrapper = bootstrapper;
        _db = db;
        _logger = logger;
    }

    public class LoginRequest
    {
        public string UserName { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        /// <summary>"web" (cookie HttpOnly) o "native" (el token vuelve en la respuesta para usarlo como Bearer).</summary>
        public string? Client { get; set; }
        public string? DeviceName { get; set; }
    }

    public class SetupRequest : LoginRequest
    {
        public string Code { get; set; } = string.Empty;
    }

    public class ChangePasswordRequest
    {
        public string CurrentPassword { get; set; } = string.Empty;
        public string NewPassword { get; set; } = string.Empty;
    }

    public record UserInfo(int Id, string UserName, string Role, bool MustChangePassword, DateTime? ExpiresAt);

    private UserInfo CurrentUserInfo() => new(
        User.GetUserId(),
        User.Identity?.Name ?? string.Empty,
        User.IsAdmin() ? AppRoles.Admin : AppRoles.Reader,
        User.HasClaim(c => c.Type == AuthConstants.MustChangePasswordClaim),
        null);

    [HttpGet("status")]
    [AllowAnonymous]
    public IActionResult GetStatus()
    {
        var authenticated = User.Identity?.IsAuthenticated == true;
        return Ok(new
        {
            SetupRequired = _bootstrapper.SetupPending,
            Authenticated = authenticated,
            User = authenticated ? CurrentUserInfo() : null,
            // El cliente lo usa para no ofrecer la administración por el túnel público
            PublicAccess = PublicTunnel.IsPublic(Request)
        });
    }

    [HttpGet("me")]
    [Authorize(Policy = Policies.Session)]
    public async Task<IActionResult> Me()
    {
        var user = await _users.FindByIdAsync(User.GetUserId().ToString());
        if (user == null) return Unauthorized();
        var roles = await _users.GetRolesAsync(user);
        return Ok(new UserInfo(user.Id, user.UserName ?? string.Empty, roles.FirstOrDefault() ?? AppRoles.Reader, user.MustChangePassword, user.ExpiresAt));
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(AuthSetup.LoginRateLimitPolicy)]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken cancellationToken)
    {
        var user = string.IsNullOrWhiteSpace(request.UserName) ? null : await _users.FindByNameAsync(request.UserName.Trim());
        if (user == null)
        {
            new PasswordHasher<AppUser>().VerifyHashedPassword(new AppUser(), DummyHash.Value, request.Password ?? string.Empty);
            return Unauthorized(new { error = GenericLoginError });
        }

        // Por el túnel público el admin no existe. Se rechaza antes de mirar la contraseña: así un desconocido no puede
        // bloquearle la cuenta a base de fallos, y la respuesta es la misma que la de un usuario que no existe
        if (PublicTunnel.IsPublic(Request) && await _users.IsInRoleAsync(user, AppRoles.Admin))
        {
            new PasswordHasher<AppUser>().VerifyHashedPassword(user, DummyHash.Value, request.Password ?? string.Empty);
            _logger.LogWarning("Login de administrador {User} rechazado: llegó por el túnel público", user.UserName);
            return Unauthorized(new { error = GenericLoginError });
        }

        if (await _users.IsLockedOutAsync(user))
        {
            new PasswordHasher<AppUser>().VerifyHashedPassword(user, DummyHash.Value, request.Password ?? string.Empty);
            _logger.LogWarning("Login rechazado para {User}: cuenta bloqueada temporalmente", user.UserName);
            return Unauthorized(new { error = GenericLoginError });
        }

        if (!await _users.CheckPasswordAsync(user, request.Password ?? string.Empty))
        {
            await CountFailedAttemptAsync(user, cancellationToken);
            _logger.LogWarning("Contraseña incorrecta para {User} desde {Ip}", user.UserName, HttpContext.Connection.RemoteIpAddress);
            return Unauthorized(new { error = GenericLoginError });
        }

        var now = DateTime.UtcNow;
        if (!user.CanSignIn(now))
        {
            _logger.LogWarning("Login rechazado para {User}: cuenta deshabilitada o caducada", user.UserName);
            return Unauthorized(new { error = GenericLoginError });
        }

        var role = (await _users.GetRolesAsync(user)).FirstOrDefault();
        if (!AppRoles.IsValid(role)) return Unauthorized(new { error = GenericLoginError });

        // Directo en la base: UpdateAsync choca (ConcurrencyStamp) cuando el usuario entra desde dos sitios a la vez
        _db.ChangeTracker.Clear();
        await _db.Users.Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.AccessFailedCount, 0).SetProperty(x => x.LastLoginAt, now), cancellationToken);

        return await IssueSessionAsync(user, role!, request.Client, request.DeviceName, cancellationToken);
    }

    /// <summary>Con intentos simultáneos solo uno guarda su fallo; los demás releen y repiten, o se saltarían el bloqueo.</summary>
    private async Task CountFailedAttemptAsync(AppUser user, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20 && !(await _users.AccessFailedAsync(user)).Succeeded; attempt++)
        {
            await _db.Entry(user).ReloadAsync(cancellationToken);
            if (await _users.IsLockedOutAsync(user)) return;
        }
    }

    /// <summary>Configuración inicial: crea el primer administrador con el código de un solo uso del log.</summary>
    [HttpPost("setup")]
    [AllowAnonymous]
    [EnableRateLimiting(AuthSetup.LoginRateLimitPolicy)]
    public async Task<IActionResult> Setup([FromBody] SetupRequest request, CancellationToken cancellationToken)
    {
        if (!_bootstrapper.SetupPending) return Conflict(new { error = "La configuración inicial ya está hecha." });
        if (PublicTunnel.IsPublic(Request)) return StatusCode(StatusCodes.Status403Forbidden, new { error = "No disponible por acceso público." });
        if (string.IsNullOrWhiteSpace(request.UserName)) return BadRequest(new { error = "Falta el nombre de usuario." });

        var (user, errors) = await _bootstrapper.CompleteSetupAsync(_db, _users, request.Code, request.UserName, request.Password ?? string.Empty, cancellationToken);
        if (user == null) return BadRequest(new { error = string.Join(" ", errors) });

        user.LastLoginAt = DateTime.UtcNow;
        await _users.UpdateAsync(user);
        return await IssueSessionAsync(user, AppRoles.Admin, request.Client, request.DeviceName, cancellationToken);
    }

    private async Task<IActionResult> IssueSessionAsync(AppUser user, string role, string? client, string? deviceName, CancellationToken cancellationToken)
    {
        var native = string.Equals(client, UserSession.KindNative, StringComparison.OrdinalIgnoreCase);
        var (token, session) = await _sessions.CreateAsync(user, native ? UserSession.KindNative : UserSession.KindWeb,
            deviceName ?? Request.Headers.UserAgent.ToString(), cancellationToken);

        var info = new UserInfo(user.Id, user.UserName ?? string.Empty, role, user.MustChangePassword, user.ExpiresAt);
        if (native)
        {
            // Las apps guardan el token cifrado (SecureStorage / DPAPI) y lo mandan como Bearer
            return Ok(new { User = info, Token = token, session.ExpiresAt });
        }

        SessionCookies.Append(HttpContext, token, session.ExpiresAt);
        return Ok(new { User = info, session.ExpiresAt });
    }

    [HttpPost("logout")]
    [AllowAnonymous]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        var sessionId = User.GetSessionId();
        if (sessionId.HasValue) await _sessions.RevokeAsync(sessionId.Value, cancellationToken);
        SessionCookies.Delete(HttpContext);
        return Ok();
    }

    /// <summary>Cierra todas las sesiones del usuario en todos sus dispositivos (también esta).</summary>
    [HttpPost("logout-all")]
    [Authorize(Policy = Policies.Session)]
    public async Task<IActionResult> LogoutEverywhere(CancellationToken cancellationToken)
    {
        await _sessions.RevokeAllAsync(User.GetUserId(), null, cancellationToken);
        SessionCookies.Delete(HttpContext);
        return Ok();
    }

    [HttpPost("change-password")]
    [Authorize(Policy = Policies.Session)]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        var user = await _users.FindByIdAsync(User.GetUserId().ToString());
        if (user == null) return Unauthorized();

        var result = await _users.ChangePasswordAsync(user, request.CurrentPassword ?? string.Empty, request.NewPassword ?? string.Empty);
        if (!result.Succeeded)
        {
            var wrongPassword = result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordMismatch));
            return BadRequest(new { error = wrongPassword ? "La contraseña actual no es correcta." : string.Join(" ", result.Errors.Select(e => e.Description)) });
        }

        user.MustChangePassword = false;
        await _users.UpdateAsync(user);
        // Las demás sesiones (posibles robos de la contraseña anterior) dejan de valer; esta sigue
        await _sessions.RevokeAllAsync(user.Id, User.GetSessionId(), cancellationToken);
        return Ok();
    }
}
