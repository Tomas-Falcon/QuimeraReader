using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Identity;

namespace QuimeraReader.API.Security;

public static class AuthSetup
{
    public const string LoginRateLimitPolicy = "login";

    /// <summary>Proxies de confianza por defecto: loopback y las redes privadas que usa Docker.</summary>
    public const string DefaultTrustedProxies = "127.0.0.0/8,::1/128,172.16.0.0/12,10.0.0.0/8";

    public static IServiceCollection AddQuimeraAuth(this IServiceCollection services, IConfiguration configuration, string configDirectory)
    {
        services.AddHttpContextAccessor();

        // Identity, solo el núcleo: hash de contraseñas (PBKDF2), bloqueo y roles. Sin cookies ni tokens de Identity.
        services.AddIdentityCore<AppUser>(options =>
            {
                options.Password.RequiredLength = 10;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Password.RequiredUniqueChars = 1;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.User.RequireUniqueEmail = false;
            })
            .AddRoles<AppRole>()
            .AddEntityFrameworkStores<AppDbContext>();

        services.AddSingleton<SessionCache>();
        services.AddScoped<SessionService>();
        services.AddSingleton<UserBootstrapper>();

        services.AddAuthentication(AuthConstants.Scheme)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(AuthConstants.Scheme, _ => { });

        services.AddSingleton<IAuthorizationHandler, NotViaPublicTunnelHandler>();
        services.AddAuthorization(options =>
        {
            options.AddPolicy(Policies.Session, p => p.RequireAuthenticatedUser());
            options.AddPolicy(Policies.Reader, p => p
                .RequireAuthenticatedUser()
                .RequireRole(AppRoles.Admin, AppRoles.Reader)
                .RequireAssertion(ctx => !ctx.User.HasClaim(c => c.Type == AuthConstants.MustChangePasswordClaim)));
            options.AddPolicy(Policies.Admin, p => p
                .RequireAuthenticatedUser()
                .RequireRole(AppRoles.Admin)
                .RequireAssertion(ctx => !ctx.User.HasClaim(c => c.Type == AuthConstants.MustChangePasswordClaim))
                .AddRequirements(new NotViaPublicTunnelRequirement()));

            // Red de seguridad: un endpoint sin atributo exige al menos ser lector (el test por reflexión lo evita)
            options.FallbackPolicy = options.GetPolicy(Policies.Reader);
        });

        // Intentos de login/setup por IP (antes era un límite global: cualquiera podía agotarlo y dejarte fuera)
        var loginLimit = int.TryParse(configuration["QUIMERA_LOGIN_RATE_LIMIT"], out var parsed) && parsed > 0 ? parsed : 5;
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(LoginRateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = loginLimit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });

        // Detrás del https-proxy (nginx) o del túnel: esquema e IP reales, solo si vienen de un proxy de confianza
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var entry in (configuration["QUIMERA_TRUSTED_PROXIES"] ?? DefaultTrustedProxies)
                         .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (System.Net.IPNetwork.TryParse(entry, out var network)) options.KnownIPNetworks.Add(network);
                else if (IPAddress.TryParse(entry, out var address)) options.KnownProxies.Add(address);
            }
        });

        // Claves de Data Protection persistentes (por defecto en <config>/keys): sobreviven a recrear el contenedor
        var keysDirectory = configuration["QUIMERA_KEYS_DIR"] ?? Path.Combine(configDirectory, "keys");
        try
        {
            Directory.CreateDirectory(keysDirectory);
            services.AddDataProtection()
                .SetApplicationName("QuimeraReader")
                .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Startup] No se pudo preparar la carpeta de claves {keysDirectory}: {ex.Message}");
        }

        return services;
    }
}
