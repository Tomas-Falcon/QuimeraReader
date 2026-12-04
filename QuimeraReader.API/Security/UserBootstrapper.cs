using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Identity;

namespace QuimeraReader.API.Security;

/// <summary>
/// Alta del primer administrador. Mientras no hay ningún usuario el servidor escribe en stdout (docker logs) un código
/// de un solo uso; la web lo pide en la pantalla de configuración inicial junto con el usuario y la contraseña.
/// Alternativa sin pantalla: QUIMERA_ADMIN_USER y QUIMERA_ADMIN_PASSWORD crean el admin al arrancar.
/// </summary>
public sealed class UserBootstrapper
{
    private readonly SemaphoreSlim _setupLock = new(1, 1);
    private readonly ILogger<UserBootstrapper> _logger;
    private string? _setupCode;

    public UserBootstrapper(ILogger<UserBootstrapper> logger) => _logger = logger;

    public bool SetupPending => _setupCode != null;

    /// <summary>Solo para los tests: fija el código en lugar de leerlo del log.</summary>
    public string? SetupCodeForTests => _setupCode;

    // Sin caracteres que se confundan (0/O, 1/I/L) para que se pueda copiar a mano desde el log
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public static string GenerateCode() =>
        string.Join('-', Enumerable.Range(0, 3).Select(_ => RandomNumberGenerator.GetString(CodeAlphabet, 4)));

    public static string GenerateTemporaryPassword() =>
        RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyzABCDEFGHJKMNPQRSTUVWXYZ23456789", 16);

    /// <summary>Se ejecuta al arrancar, después de migrar la base.</summary>
    public async Task InitializeAsync(IServiceProvider services, IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<AppRole>>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        foreach (var role in AppRoles.All)
        {
            if (!await roles.RoleExistsAsync(role)) await roles.CreateAsync(new AppRole(role));
        }

        if (!await db.Users.AnyAsync(cancellationToken))
        {
            var envUser = configuration["QUIMERA_ADMIN_USER"];
            var envPassword = configuration["QUIMERA_ADMIN_PASSWORD"];
            if (!string.IsNullOrWhiteSpace(envUser) && !string.IsNullOrEmpty(envPassword))
            {
                var (user, errors) = await CreateUserAsync(users, envUser.Trim(), envPassword, AppRoles.Admin, null, mustChangePassword: false);
                if (user != null)
                {
                    var claimed = await LegacyDataClaimer.ClaimAsync(db, user.Id, cancellationToken);
                    _logger.LogWarning("Administrador '{User}' creado desde QUIMERA_ADMIN_USER. Datos anteriores asignados: {States} libros, {Notes} anotaciones.",
                        user.UserName, claimed.StatesCreated, claimed.AnnotationsClaimed);
                    return;
                }
                _logger.LogError("No se pudo crear el administrador de QUIMERA_ADMIN_USER: {Errors}", string.Join(" ", errors));
            }

            _setupCode = GenerateCode();
            var banner = $"QuimeraReader: no hay ningún usuario. Abre la web y crea el administrador con este código de un solo uso: {_setupCode}";
            Console.WriteLine(new string('=', banner.Length));
            Console.WriteLine(banner);
            Console.WriteLine(new string('=', banner.Length));
            _logger.LogWarning("Configuración inicial pendiente. Código de un solo uso: {SetupCode}", _setupCode);
            return;
        }

        // Una base con usuarios pero sin la marca de reparto (p. ej. admin creado por la CLI): se reparte ahora
        if (!await db.SystemSettings.AnyAsync(s => s.Key == LegacyDataClaimer.ClaimedSettingKey, cancellationToken))
        {
            var adminId = await LegacyDataClaimer.FirstAdminIdAsync(db, cancellationToken);
            if (adminId.HasValue) await LegacyDataClaimer.ClaimAsync(db, adminId.Value, cancellationToken);
        }
    }

    public bool IsValidCode(string? code)
    {
        var expected = _setupCode;
        if (expected == null || string.IsNullOrWhiteSpace(code)) return false;
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(code.Trim().ToUpperInvariant());
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>Crea el primer admin con el código del log. Devuelve null y los errores si no se pudo.</summary>
    public async Task<(AppUser? User, IReadOnlyList<string> Errors)> CompleteSetupAsync(AppDbContext db, UserManager<AppUser> users,
        string? code, string userName, string password, CancellationToken cancellationToken = default)
    {
        await _setupLock.WaitAsync(cancellationToken);
        try
        {
            if (!IsValidCode(code) || await db.Users.AnyAsync(cancellationToken)) return (null, new[] { "Código no válido." });

            var (user, errors) = await CreateUserAsync(users, userName, password, AppRoles.Admin, null, mustChangePassword: false);
            if (user == null) return (null, errors);

            _setupCode = null;
            var claimed = await LegacyDataClaimer.ClaimAsync(db, user.Id, cancellationToken);
            _logger.LogWarning("Administrador '{User}' creado. Datos anteriores asignados: {States} libros, {Notes} anotaciones.",
                user.UserName, claimed.StatesCreated, claimed.AnnotationsClaimed);
            return (user, Array.Empty<string>());
        }
        finally
        {
            _setupLock.Release();
        }
    }

    /// <summary>Pone una contraseña nueva sin pedir la anterior (restablecer). Sin proveedores de tokens de Identity.</summary>
    public static async Task<IdentityResult> ReplacePasswordAsync(UserManager<AppUser> users, AppUser user, string newPassword)
    {
        // Validar antes de quitar la vieja: nunca dejar la cuenta sin contraseña
        foreach (var validator in users.PasswordValidators)
        {
            var check = await validator.ValidateAsync(users, user, newPassword);
            if (!check.Succeeded) return check;
        }
        var removed = await users.RemovePasswordAsync(user);
        if (!removed.Succeeded) return removed;
        return await users.AddPasswordAsync(user, newPassword);
    }

    public static async Task<(AppUser? User, IReadOnlyList<string> Errors)> CreateUserAsync(UserManager<AppUser> users, string userName,
        string password, string role, DateTime? expiresAt, bool mustChangePassword)
    {
        var user = new AppUser
        {
            UserName = userName.Trim(),
            ExpiresAt = expiresAt,
            MustChangePassword = mustChangePassword,
            CreatedAt = DateTime.UtcNow
        };
        var created = await users.CreateAsync(user, password);
        if (!created.Succeeded) return (null, created.Errors.Select(e => e.Description).ToList());

        var added = await users.AddToRoleAsync(user, role);
        if (!added.Succeeded)
        {
            await users.DeleteAsync(user);
            return (null, added.Errors.Select(e => e.Description).ToList());
        }
        return (user, Array.Empty<string>());
    }
}
