using Microsoft.AspNetCore.Identity;

namespace QuimeraReader.Infrastructure.Identity;

/// <summary>
/// Usuario de QuimeraReader. De ASP.NET Core Identity solo se usa el núcleo (hash de contraseña, bloqueo y roles);
/// las sesiones son propias (<see cref="UserSession"/>).
/// </summary>
public class AppUser : IdentityUser<int>
{
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Cuenta temporal: a partir de esta fecha (UTC) no puede entrar y sus sesiones dejan de valer.</summary>
    public DateTime? ExpiresAt { get; set; }

    public bool IsDisabled { get; set; }

    /// <summary>Contraseña temporal: hasta que la cambie solo puede usar "Mi cuenta".</summary>
    public bool MustChangePassword { get; set; }

    public DateTime? LastLoginAt { get; set; }

    public bool IsExpired(DateTime nowUtc) => ExpiresAt.HasValue && ExpiresAt.Value <= nowUtc;

    public bool CanSignIn(DateTime nowUtc) => !IsDisabled && !IsExpired(nowUtc);
}

public class AppRole : IdentityRole<int>
{
    public AppRole() { }
    public AppRole(string name) : base(name) { }
}

public static class AppRoles
{
    public const string Admin = "Admin";
    public const string Reader = "Reader";

    public static readonly string[] All = { Admin, Reader };

    public static bool IsValid(string? role) => role == Admin || role == Reader;
}
