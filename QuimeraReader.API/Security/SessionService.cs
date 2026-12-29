using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Identity;

namespace QuimeraReader.API.Security;

/// <summary>Datos de una sesión válida, tal como los ve el handler de autenticación.</summary>
public sealed record SessionInfo(
    int SessionId,
    int UserId,
    string UserName,
    string Role,
    bool MustChangePassword,
    DateTime? UserExpiresAt,
    DateTime SessionExpiresAt,
    string Kind);

/// <summary>
/// Caché de validación de sesiones (~60 s) para no consultar la base en cada petición. Se invalida al revocar,
/// deshabilitar, borrar o cambiar el rol de un usuario, así que esos cambios son inmediatos en este proceso.
/// </summary>
public sealed class SessionCache
{
    private readonly ConcurrentDictionary<string, (SessionInfo Info, DateTime CachedAt)> _entries = new();

    public bool TryGet(string tokenHash, DateTime nowUtc, out SessionInfo info)
    {
        if (_entries.TryGetValue(tokenHash, out var entry) && nowUtc - entry.CachedAt < AuthConstants.ValidationCacheTtl)
        {
            info = entry.Info;
            return true;
        }
        info = null!;
        return false;
    }

    public void Set(string tokenHash, SessionInfo info, DateTime nowUtc)
    {
        if (_entries.Count > 10_000) _entries.Clear();
        _entries[tokenHash] = (info, nowUtc);
    }

    public void RemoveSession(int sessionId)
    {
        foreach (var kv in _entries.Where(kv => kv.Value.Info.SessionId == sessionId).ToList()) _entries.TryRemove(kv.Key, out _);
    }

    public void RemoveUser(int userId)
    {
        foreach (var kv in _entries.Where(kv => kv.Value.Info.UserId == userId).ToList()) _entries.TryRemove(kv.Key, out _);
    }
}

/// <summary>
/// Sesiones opacas propias: el token aleatorio solo lo tiene el cliente y en la base queda su SHA-256.
/// Caducan a los 30 días sin uso (deslizante) y nunca después de la caducidad de la cuenta.
/// </summary>
public sealed class SessionService
{
    private static readonly TimeSpan SlideEvery = TimeSpan.FromMinutes(10);

    private readonly AppDbContext _db;
    private readonly SessionCache _cache;

    public SessionService(AppDbContext db, SessionCache cache)
    {
        _db = db;
        _cache = cache;
    }

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static DateTime ComputeExpiry(DateTime nowUtc, DateTime? userExpiresAt)
    {
        var expiry = nowUtc + AuthConstants.SessionLifetime;
        return userExpiresAt.HasValue && userExpiresAt.Value < expiry ? userExpiresAt.Value : expiry;
    }

    public async Task<(string Token, UserSession Session)> CreateAsync(AppUser user, string kind, string? deviceName, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var token = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var session = new UserSession
        {
            UserId = user.Id,
            TokenHash = HashToken(token),
            Kind = kind == UserSession.KindNative ? UserSession.KindNative : UserSession.KindWeb,
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName.Trim()[..Math.Min(deviceName.Trim().Length, 200)],
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = ComputeExpiry(now, user.ExpiresAt)
        };
        // Limpieza oportunista: las sesiones caducadas o revocadas de este usuario ya no sirven para nada.
        // Con ExecuteDelete no importa que otro login simultáneo ya las haya borrado
        await _db.UserSessions.Where(s => s.UserId == user.Id && (s.ExpiresAt < now || s.RevokedAt != null)).ExecuteDeleteAsync(cancellationToken);

        _db.UserSessions.Add(session);

        await _db.SaveChangesAsync(cancellationToken);
        return (token, session);
    }

    /// <summary>Valida el token. Devuelve null si no existe, caducó, se revocó o la cuenta ya no puede entrar.</summary>
    public async Task<(SessionInfo? Info, bool Slid)> ValidateAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) return (null, false);
        var now = DateTime.UtcNow;
        var hash = HashToken(token);

        if (_cache.TryGet(hash, now, out var cached))
        {
            var stillValid = cached.SessionExpiresAt > now && (!cached.UserExpiresAt.HasValue || cached.UserExpiresAt.Value > now);
            return (stillValid ? cached : null, false);
        }

        var row = await _db.UserSessions.AsNoTracking()
            .Where(s => s.TokenHash == hash)
            .Select(s => new
            {
                s.Id, s.UserId, s.Kind, s.ExpiresAt, s.RevokedAt, s.LastSeenAt,
                s.User!.UserName, s.User.IsDisabled, UserExpiresAt = s.User.ExpiresAt, s.User.MustChangePassword
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (row == null || row.RevokedAt != null || row.ExpiresAt <= now || row.IsDisabled
            || (row.UserExpiresAt.HasValue && row.UserExpiresAt.Value <= now))
        {
            return (null, false);
        }

        var role = await (from ur in _db.UserRoles
                          join r in _db.Roles on ur.RoleId equals r.Id
                          where ur.UserId == row.UserId
                          select r.Name).FirstOrDefaultAsync(cancellationToken);
        if (!AppRoles.IsValid(role)) return (null, false);

        var expiresAt = row.ExpiresAt;
        var slid = false;
        if (now - row.LastSeenAt > SlideEvery)
        {
            expiresAt = ComputeExpiry(now, row.UserExpiresAt);
            await _db.UserSessions.Where(s => s.Id == row.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastSeenAt, now).SetProperty(s => s.ExpiresAt, expiresAt), cancellationToken);
            slid = true;
        }

        var info = new SessionInfo(row.Id, row.UserId, row.UserName ?? string.Empty, role!, row.MustChangePassword, row.UserExpiresAt, expiresAt, row.Kind);
        _cache.Set(hash, info, now);
        return (info, slid);
    }

    public async Task RevokeAsync(int sessionId, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        await _db.UserSessions.Where(s => s.Id == sessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now), cancellationToken);
        _cache.RemoveSession(sessionId);
    }

    /// <summary>Revoca todas las sesiones del usuario (menos <paramref name="exceptSessionId"/>, si se indica).</summary>
    public async Task<int> RevokeAllAsync(int userId, int? exceptSessionId = null, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var count = await _db.UserSessions
            .Where(s => s.UserId == userId && s.RevokedAt == null && (exceptSessionId == null || s.Id != exceptSessionId))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now), cancellationToken);
        _cache.RemoveUser(userId);
        return count;
    }

    /// <summary>Olvida lo cacheado de un usuario (tras cambiar su rol, caducidad o estado).</summary>
    public void InvalidateUser(int userId) => _cache.RemoveUser(userId);

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
