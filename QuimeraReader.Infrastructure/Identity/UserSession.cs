namespace QuimeraReader.Infrastructure.Identity;

/// <summary>
/// Sesión opaca: el cliente guarda un token aleatorio (cookie HttpOnly en la web, Bearer en las apps) y aquí solo
/// queda su hash SHA-256. Cada sesión se puede listar y revocar por separado.
/// </summary>
public class UserSession
{
    public const string KindWeb = "web";
    public const string KindNative = "native";

    public int Id { get; set; }
    public int UserId { get; set; }
    public AppUser? User { get; set; }

    /// <summary>SHA-256 del token en hexadecimal (el token en claro nunca se guarda).</summary>
    public string TokenHash { get; set; } = string.Empty;

    public string Kind { get; set; } = KindWeb;
    public string? DeviceName { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;
    /// <summary>Caducidad deslizante (30 días desde el último uso), nunca después del ExpiresAt del usuario.</summary>
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}
