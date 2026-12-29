using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using QuimeraReader.API.Security;
using QuimeraReader.Infrastructure;

namespace QuimeraReader.Tests.Integration;

/// <summary>
/// La API completa (pipeline, autenticación, autorización, EF + SQLite en un archivo temporal) para tests de
/// integración. Sin servicios en segundo plano. Las peticiones van por https://localhost para que la cookie
/// __Host- (Secure) funcione igual que detrás del proxy.
/// </summary>
public sealed class QuimeraApiFactory : WebApplicationFactory<Program>
{
    public const string AdminUser = "admin";
    public const string AdminPassword = "admin-password-123";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "quimera-it-" + Guid.NewGuid().ToString("N"));

    public QuimeraApiFactory()
    {
        Directory.CreateDirectory(_dir);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("QUIMERA_DB_PATH", Path.Combine(_dir, "quimera.db"));
        builder.UseSetting("QUIMERA_CACHE_DIR", Path.Combine(_dir, "cache"));
        builder.UseSetting("QUIMERA_LOGIN_RATE_LIMIT", "10000");
        builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
    }

    public HttpClient NewClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        HandleCookies = true,
        AllowAutoRedirect = false
    });

    /// <summary>Completa la configuración inicial (crea el admin) si aún no está hecha y devuelve un cliente con su sesión.</summary>
    public async Task<HttpClient> AdminClientAsync()
    {
        var bootstrapper = Services.GetRequiredService<UserBootstrapper>();
        var client = NewClient();
        if (bootstrapper.SetupPending)
        {
            var setup = await client.PostAsJsonAsync("api/auth/setup", new { Code = bootstrapper.SetupCodeForTests, UserName = AdminUser, Password = AdminPassword });
            setup.StatusCode.Should().Be(HttpStatusCode.OK, await setup.Content.ReadAsStringAsync());
            return client;
        }
        await LoginAsync(client, AdminUser, AdminPassword);
        return client;
    }

    public static async Task<HttpResponseMessage> LoginAsync(HttpClient client, string user, string password, bool expectSuccess = true)
    {
        var response = await client.PostAsJsonAsync("api/auth/login", new { UserName = user, Password = password });
        if (expectSuccess) response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return response;
    }

    /// <summary>Crea un usuario desde la API de administración y devuelve su contraseña temporal.</summary>
    public static async Task<(int Id, string Password)> CreateUserAsync(HttpClient admin, string userName, string role = "Reader", DateTime? expiresAt = null)
    {
        var response = await admin.PostAsJsonAsync("api/users", new { UserName = userName, Role = role, ExpiresAt = expiresAt });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (json.GetProperty("id").GetInt32(), json.GetProperty("temporaryPassword").GetString()!);
    }

    /// <summary>Lector ya operativo: creado, con sesión y con la contraseña temporal cambiada.</summary>
    public async Task<(HttpClient Client, int Id, string Password)> ReaderClientAsync(HttpClient admin, string userName)
    {
        var (id, temp) = await CreateUserAsync(admin, userName);
        var client = NewClient();
        await LoginAsync(client, userName, temp);
        var newPassword = userName + "-password-ok";
        var change = await client.PostAsJsonAsync("api/auth/change-password", new { CurrentPassword = temp, NewPassword = newPassword });
        change.StatusCode.Should().Be(HttpStatusCode.OK, await change.Content.ReadAsStringAsync());
        return (client, id, newPassword);
    }

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await action(db);
    }

    public Task WithDbAsync(Func<AppDbContext, Task> action) => WithDbAsync(async db => { await action(db); return 0; });

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        QuimeraReader.Tests.Common.SqlitePools.Release(Path.Combine(_dir, "quimera.db"));
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
