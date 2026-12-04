using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.API.Security;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Identity;

namespace QuimeraReader.API.Controllers;

/// <summary>Administración de usuarios (solo Admin, nunca por el túnel público).</summary>
[ApiController]
[Route("api/users")]
[Authorize(Policy = Policies.Admin)]
public class UsersController : ControllerBase
{
    private readonly UserManager<AppUser> _users;
    private readonly SessionService _sessions;
    private readonly AppDbContext _db;
    private readonly ILogger<UsersController> _logger;

    public UsersController(UserManager<AppUser> users, SessionService sessions, AppDbContext db, ILogger<UsersController> logger)
    {
        _users = users;
        _sessions = sessions;
        _db = db;
        _logger = logger;
    }

    public class CreateUserRequest
    {
        public string UserName { get; set; } = string.Empty;
        public string Role { get; set; } = AppRoles.Reader;
        public DateTime? ExpiresAt { get; set; }
    }

    public class UpdateUserRequest
    {
        public string Role { get; set; } = AppRoles.Reader;
        public DateTime? ExpiresAt { get; set; }
        public bool IsDisabled { get; set; }
    }

    public record UserRow(int Id, string UserName, string Role, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? LastLoginAt,
        bool IsDisabled, bool MustChangePassword, bool IsLockedOut, int ActiveSessions);

    private static DateTime? ToUtc(DateTime? value) => value.HasValue
        ? (value.Value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : value.Value.ToUniversalTime())
        : null;

    [HttpGet]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> GetUsers(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var rows = await _db.Users.AsNoTracking()
            .OrderBy(u => u.UserName)
            .Select(u => new
            {
                u.Id, u.UserName, u.CreatedAt, u.ExpiresAt, u.LastLoginAt, u.IsDisabled, u.MustChangePassword, u.LockoutEnd,
                Role = (from ur in _db.UserRoles join r in _db.Roles on ur.RoleId equals r.Id where ur.UserId == u.Id select r.Name).FirstOrDefault(),
                ActiveSessions = _db.UserSessions.Count(s => s.UserId == u.Id && s.RevokedAt == null && s.ExpiresAt > now)
            })
            .ToListAsync(cancellationToken);

        return Ok(rows.Select(u => new UserRow(u.Id, u.UserName ?? string.Empty, u.Role ?? AppRoles.Reader, u.CreatedAt, u.ExpiresAt, u.LastLoginAt,
            u.IsDisabled, u.MustChangePassword, u.LockoutEnd.HasValue && u.LockoutEnd.Value > DateTimeOffset.UtcNow, u.ActiveSessions)));
    }

    /// <summary>Crea un usuario con una contraseña temporal que se muestra una sola vez y debe cambiar al entrar.</summary>
    [HttpPost]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> Create([FromBody] CreateUserRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.UserName)) return BadRequest(new { error = "Falta el nombre de usuario." });
        if (!AppRoles.IsValid(request.Role)) return BadRequest(new { error = "Rol no válido." });

        var password = UserBootstrapper.GenerateTemporaryPassword();
        var (user, errors) = await UserBootstrapper.CreateUserAsync(_users, request.UserName, password, request.Role, ToUtc(request.ExpiresAt), mustChangePassword: true);
        if (user == null) return BadRequest(new { error = string.Join(" ", errors) });

        _logger.LogInformation("Usuario {User} ({Role}) creado por {Admin}", user.UserName, request.Role, User.Identity?.Name);
        return Ok(new { user.Id, user.UserName, TemporaryPassword = password });
    }

    [HttpPut("{id:int}")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateUserRequest request)
    {
        if (!AppRoles.IsValid(request.Role)) return BadRequest(new { error = "Rol no válido." });
        var user = await _users.FindByIdAsync(id.ToString());
        if (user == null) return NotFound();

        var currentRole = (await _users.GetRolesAsync(user)).FirstOrDefault();
        var losesAdmin = currentRole == AppRoles.Admin && (request.Role != AppRoles.Admin || request.IsDisabled || IsPast(ToUtc(request.ExpiresAt)));
        if (losesAdmin)
        {
            if (id == User.GetUserId()) return BadRequest(new { error = "No puedes quitarte el rol de administrador ni deshabilitarte a ti mismo." });
            if (await ActiveAdminCountAsync() <= 1) return BadRequest(new { error = "Debe quedar al menos un administrador activo." });
        }

        if (currentRole != request.Role)
        {
            if (currentRole != null) await _users.RemoveFromRoleAsync(user, currentRole);
            await _users.AddToRoleAsync(user, request.Role);
        }
        user.ExpiresAt = ToUtc(request.ExpiresAt);
        user.IsDisabled = request.IsDisabled;
        await _users.UpdateAsync(user);

        // Las sesiones abiertas nunca duran más que la cuenta
        if (user.ExpiresAt.HasValue)
        {
            var cap = user.ExpiresAt.Value;
            await _db.UserSessions.Where(s => s.UserId == id && s.ExpiresAt > cap).ExecuteUpdateAsync(u => u.SetProperty(s => s.ExpiresAt, cap));
        }
        if (user.IsDisabled) await _sessions.RevokeAllAsync(id);
        else _sessions.InvalidateUser(id);
        return Ok();
    }

    [HttpPost("{id:int}/reset-password")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> ResetPassword(int id)
    {
        var user = await _users.FindByIdAsync(id.ToString());
        if (user == null) return NotFound();

        var password = UserBootstrapper.GenerateTemporaryPassword();
        var result = await UserBootstrapper.ReplacePasswordAsync(_users, user, password);
        if (!result.Succeeded) return BadRequest(new { error = string.Join(" ", result.Errors.Select(e => e.Description)) });

        user.MustChangePassword = true;
        await _users.UpdateAsync(user);
        await _users.SetLockoutEndDateAsync(user, null);
        await _users.ResetAccessFailedCountAsync(user);
        await _sessions.RevokeAllAsync(id);
        return Ok(new { TemporaryPassword = password });
    }

    [HttpPost("{id:int}/revoke-sessions")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> RevokeSessions(int id)
    {
        if (await _users.FindByIdAsync(id.ToString()) == null) return NotFound();
        var revoked = await _sessions.RevokeAllAsync(id);
        return Ok(new { Revoked = revoked });
    }

    /// <summary>Borra el usuario y, con él, su progreso, anotaciones y sesiones.</summary>
    [HttpDelete("{id:int}")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> Delete(int id)
    {
        if (id == User.GetUserId()) return BadRequest(new { error = "No puedes borrar tu propia cuenta." });
        var user = await _users.FindByIdAsync(id.ToString());
        if (user == null) return NotFound();

        var roles = await _users.GetRolesAsync(user);
        if (roles.Contains(AppRoles.Admin) && await ActiveAdminCountAsync() <= 1)
            return BadRequest(new { error = "Debe quedar al menos un administrador activo." });

        await _sessions.RevokeAllAsync(id);
        var result = await _users.DeleteAsync(user);
        if (!result.Succeeded) return BadRequest(new { error = string.Join(" ", result.Errors.Select(e => e.Description)) });
        _logger.LogInformation("Usuario {User} borrado por {Admin}", user.UserName, User.Identity?.Name);
        return NoContent();
    }

    private static bool IsPast(DateTime? utc) => utc.HasValue && utc.Value <= DateTime.UtcNow;

    private async Task<int> ActiveAdminCountAsync()
    {
        var now = DateTime.UtcNow;
        return await (from ur in _db.UserRoles
                      join r in _db.Roles on ur.RoleId equals r.Id
                      join u in _db.Users on ur.UserId equals u.Id
                      where r.Name == AppRoles.Admin && !u.IsDisabled && (u.ExpiresAt == null || u.ExpiresAt > now)
                      select u.Id).CountAsync();
    }
}
