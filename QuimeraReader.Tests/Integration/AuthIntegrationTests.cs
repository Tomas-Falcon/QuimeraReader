using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.API.Security;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure.Identity;

namespace QuimeraReader.Tests.Integration;

/// <summary>Usuarios, sesiones y permisos de punta a punta, con la API real (WebApplicationFactory + SQLite).</summary>
public class AuthIntegrationTests : IClassFixture<QuimeraApiFactory>
{
    private readonly QuimeraApiFactory _factory;

    public AuthIntegrationTests(QuimeraApiFactory factory) => _factory = factory;

    private async Task<int> SeedBookAsync(string title) => await _factory.WithDbAsync(async db =>
    {
        var book = new Book { Title = title, EpubFilePath = "/library/" + Guid.NewGuid().ToString("N") + ".epub" };
        db.Books.Add(book);
        await db.SaveChangesAsync();
        return book.Id;
    });

    [Fact]
    public async Task WithoutSession_ApiIsClosed_ButHealthAndStatusArePublic()
    {
        var anonymous = _factory.NewClient();

        (await anonymous.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("api/settings")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("api/health")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await anonymous.GetAsync("api/auth/status")).StatusCode.Should().Be(HttpStatusCode.OK);
        // Ninguna credencial en la URL: el antiguo ?access_token= ya no abre nada
        (await anonymous.GetAsync("api/books?access_token=anything")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Login_SetsSecureHostCookie_AndLogoutEndsTheSession()
    {
        var admin = await _factory.AdminClientAsync();
        var client = _factory.NewClient();

        var login = await QuimeraApiFactory.LoginAsync(client, QuimeraApiFactory.AdminUser, QuimeraApiFactory.AdminPassword);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(AuthConstants.SecureCookieName));
        cookie.Should().Contain("secure").And.Contain("httponly").And.Contain("samesite=strict").And.Contain("path=/");

        (await client.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("api/auth/logout", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // La sesión del otro cliente sigue viva
        (await admin.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task NativeLogin_ReturnsBearerToken_AndRevokedTokenStopsWorking()
    {
        await _factory.AdminClientAsync();
        var client = _factory.NewClient();
        var response = await client.PostAsJsonAsync("api/auth/login", new { UserName = QuimeraApiFactory.AdminUser, Password = QuimeraApiFactory.AdminPassword, Client = "native", DeviceName = "Pixel" });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Contains("Set-Cookie").Should().BeFalse("las apps no usan cookie");
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();

        var native = _factory.NewClient();
        native.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await native.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await native.PostAsync("api/auth/logout-all", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await native.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WrongPassword_GivesGenericError_AndFiveFailuresLockTheAccount()
    {
        var admin = await _factory.AdminClientAsync();
        var (_, password) = await QuimeraApiFactory.CreateUserAsync(admin, "lockme");
        var client = _factory.NewClient();

        var unknown = await QuimeraApiFactory.LoginAsync(client, "nobody", "whatever-123", expectSuccess: false);
        var wrong = await QuimeraApiFactory.LoginAsync(client, "lockme", "wrong-password", expectSuccess: false);
        unknown.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await unknown.Content.ReadAsStringAsync()).Should().Be(await wrong.Content.ReadAsStringAsync(), "no revela si el usuario existe");

        for (var i = 0; i < 4; i++) await QuimeraApiFactory.LoginAsync(client, "lockme", "wrong-password", expectSuccess: false);

        var locked = await QuimeraApiFactory.LoginAsync(client, "lockme", password, expectSuccess: false);
        locked.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "tras 5 fallos la cuenta queda bloqueada 15 minutos");

        // El admin restablece la contraseña: desbloquea
        var users = await admin.GetFromJsonAsync<JsonElement>("api/users");
        users.EnumerateArray().Single(u => u.GetProperty("userName").GetString() == "lockme").GetProperty("isLockedOut").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ExpiredOrDisabledUser_CannotLogIn_AndOpenSessionsStopWorking()
    {
        var admin = await _factory.AdminClientAsync();
        var (reader, id, password) = await _factory.ReaderClientAsync(admin, "temporal");
        (await reader.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Caduca ahora mismo
        var expire = await admin.PutAsJsonAsync($"api/users/{id}", new { Role = "Reader", ExpiresAt = DateTime.UtcNow.AddMinutes(-1), IsDisabled = false });
        expire.StatusCode.Should().Be(HttpStatusCode.OK);
        (await reader.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await QuimeraApiFactory.LoginAsync(_factory.NewClient(), "temporal", password, expectSuccess: false)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Se le devuelve el acceso y luego se deshabilita
        await admin.PutAsJsonAsync($"api/users/{id}", new { Role = "Reader", ExpiresAt = DateTime.UtcNow.AddDays(1), IsDisabled = false });
        var again = _factory.NewClient();
        await QuimeraApiFactory.LoginAsync(again, "temporal", password);
        (await again.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.OK);

        await admin.PutAsJsonAsync($"api/users/{id}", new { Role = "Reader", ExpiresAt = (DateTime?)null, IsDisabled = true });
        (await again.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await QuimeraApiFactory.LoginAsync(_factory.NewClient(), "temporal", password, expectSuccess: false)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TemporaryPassword_OnlyAllowsChangingIt()
    {
        var admin = await _factory.AdminClientAsync();
        var (_, temp) = await QuimeraApiFactory.CreateUserAsync(admin, "nuevo");
        var client = _factory.NewClient();
        await QuimeraApiFactory.LoginAsync(client, "nuevo", temp);

        (await client.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        var tooShort = await client.PostAsJsonAsync("api/auth/change-password", new { CurrentPassword = temp, NewPassword = "short" });
        tooShort.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var ok = await client.PostAsJsonAsync("api/auth/change-password", new { CurrentPassword = temp, NewPassword = "una frase larga" });
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("GET", "api/settings")]
    [InlineData("POST", "api/settings")]
    [InlineData("GET", "api/users")]
    [InlineData("POST", "api/books/scan")]
    [InlineData("DELETE", "api/books?ids=1")]
    [InlineData("PUT", "api/books/1/metadata")]
    [InlineData("GET", "api/books/all-audios")]
    [InlineData("GET", "api/logs")]
    [InlineData("GET", "api/maintenance/backup")]
    [InlineData("POST", "api/universes")]
    [InlineData("POST", "api/settings/restart")]
    public async Task Reader_IsForbidden_OnAdminEndpoints(string method, string url)
    {
        var admin = await _factory.AdminClientAsync();
        var (reader, _, _) = await _factory.ReaderClientAsync(admin, "lector-" + Guid.NewGuid().ToString("N")[..8]);

        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method != "GET" && method != "DELETE") request.Content = JsonContent.Create(new { });
        (await reader.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Lo que sí puede hacer un lector
        (await reader.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await reader.GetAsync("api/books/authors")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await reader.GetAsync("api/series")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await reader.GetAsync("api/universes")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReadingState_IsPerUser()
    {
        var admin = await _factory.AdminClientAsync();
        var (reader, _, _) = await _factory.ReaderClientAsync(admin, "isolation");
        var bookId = await SeedBookAsync("Libro compartido");

        (await admin.PostAsJsonAsync($"api/books/{bookId}/positions", new { CurrentEpubCfi = "epubcfi(/6/4)", PercentageCompleted = 0.5 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PutAsync($"api/books/{bookId}/offline?isAvailable=true", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsJsonAsync($"api/books/{bookId}/annotations", new { CfiRange = "epubcfi(/6/4!/4/2)", SelectedText = "hola", ColorHex = "#ff0" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var adminView = await admin.GetFromJsonAsync<JsonElement>($"api/books/{bookId}");
        adminView.GetProperty("readingStatus").GetString().Should().Be("Reading");
        adminView.GetProperty("percentageCompleted").GetDouble().Should().Be(0.5);
        adminView.GetProperty("isAvailableOffline").GetBoolean().Should().BeTrue();

        var readerView = await reader.GetFromJsonAsync<JsonElement>($"api/books/{bookId}");
        readerView.GetProperty("readingStatus").ValueKind.Should().Be(JsonValueKind.Null);
        readerView.GetProperty("currentEpubCfi").ValueKind.Should().Be(JsonValueKind.Null);
        readerView.GetProperty("isAvailableOffline").GetBoolean().Should().BeFalse();
        (await reader.GetFromJsonAsync<JsonElement>($"api/books/{bookId}/annotations")).GetArrayLength().Should().Be(0);

        // El lector marca el libro como leído: no cambia el estado del admin
        (await reader.PutAsJsonAsync("api/books/bulk/status", new { BookIds = new[] { bookId }, Status = "Read" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var readList = await reader.GetFromJsonAsync<JsonElement>("api/books?readingStatus=Read");
        readList.GetProperty("data").EnumerateArray().Select(b => b.GetProperty("id").GetInt32()).Should().Contain(bookId);
        var adminReadList = await admin.GetFromJsonAsync<JsonElement>("api/books?readingStatus=Read");
        adminReadList.GetProperty("data").EnumerateArray().Select(b => b.GetProperty("id").GetInt32()).Should().NotContain(bookId);
        (await admin.GetFromJsonAsync<JsonElement>($"api/books/{bookId}")).GetProperty("readingStatus").GetString().Should().Be("Reading");

        // Y no puede tocar las anotaciones del admin
        var adminNotes = await admin.GetFromJsonAsync<JsonElement>($"api/books/{bookId}/annotations");
        var noteId = adminNotes[0].GetProperty("id").GetInt32();
        (await reader.DeleteAsync($"api/books/{bookId}/annotations/{noteId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PublicTunnel_BlocksAdmin_ButNotReaders()
    {
        var admin = await _factory.AdminClientAsync();
        var (_, _, readerPassword) = await _factory.ReaderClientAsync(admin, "amigo");

        // Sesión de admin abierta por la tailnet, usada a través del túnel
        var viaTunnel = new HttpRequestMessage(HttpMethod.Get, "api/settings");
        viaTunnel.Headers.Add(PublicTunnel.PublicHeader, "1");
        (await admin.SendAsync(viaTunnel)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var funnel = new HttpRequestMessage(HttpMethod.Get, "api/users");
        funnel.Headers.Add(PublicTunnel.FunnelHeader, "?1");
        (await admin.SendAsync(funnel)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // El login de un admin por el túnel se rechaza
        var adminPublic = _factory.NewClient();
        adminPublic.DefaultRequestHeaders.Add(PublicTunnel.PublicHeader, "1");
        (await QuimeraApiFactory.LoginAsync(adminPublic, QuimeraApiFactory.AdminUser, QuimeraApiFactory.AdminPassword, expectSuccess: false))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Un lector entra y lee con normalidad
        var readerPublic = _factory.NewClient();
        readerPublic.DefaultRequestHeaders.Add(PublicTunnel.PublicHeader, "1");
        await QuimeraApiFactory.LoginAsync(readerPublic, "amigo", readerPassword);
        (await readerPublic.GetAsync("api/books")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PublicTunnel_FailedAdminLogins_DoNotLockTheAdmin_AndLookLikeAnUnknownUser()
    {
        await _factory.AdminClientAsync();
        var tunnel = _factory.NewClient();
        tunnel.DefaultRequestHeaders.Add(PublicTunnel.PublicHeader, "1");

        var unknown = await QuimeraApiFactory.LoginAsync(tunnel, "nobody", "wrong-password", expectSuccess: false);
        for (var i = 0; i < 6; i++)
        {
            var wrong = await QuimeraApiFactory.LoginAsync(tunnel, QuimeraApiFactory.AdminUser, "wrong-password", expectSuccess: false);
            wrong.StatusCode.Should().Be(unknown.StatusCode);
            (await wrong.Content.ReadAsStringAsync()).Should().Be(await unknown.Content.ReadAsStringAsync());
        }

        await QuimeraApiFactory.LoginAsync(_factory.NewClient(), QuimeraApiFactory.AdminUser, QuimeraApiFactory.AdminPassword);
    }

    [Fact]
    public async Task CookieRequestFromAnotherOrigin_IsRejected()
    {
        var admin = await _factory.AdminClientAsync();

        var crossSite = new HttpRequestMessage(HttpMethod.Post, "api/auth/logout-all");
        crossSite.Headers.Add("Origin", "https://evil.example");
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        (await admin.SendAsync(crossSite)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var sameOrigin = new HttpRequestMessage(HttpMethod.Put, "api/books/bulk/status") { Content = JsonContent.Create(new { BookIds = Array.Empty<int>(), Status = "Read" }) };
        sameOrigin.Headers.Add("Origin", "https://localhost");
        sameOrigin.Headers.Add("Sec-Fetch-Site", "same-origin");
        (await admin.SendAsync(sameOrigin)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Responses_CarrySecurityHeaders()
    {
        var response = await _factory.NewClient().GetAsync("api/health");
        response.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        response.Headers.GetValues("Referrer-Policy").Should().Contain("no-referrer");
        response.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("frame-ancestors 'self'");
    }

    [Fact]
    public async Task UsersAdmin_CannotRemoveTheLastAdmin_NorDeleteThemselves()
    {
        var admin = await _factory.AdminClientAsync();
        var me = await admin.GetFromJsonAsync<JsonElement>("api/auth/me");
        var myId = me.GetProperty("id").GetInt32();

        (await admin.DeleteAsync($"api/users/{myId}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"api/users/{myId}", new { Role = "Reader", IsDisabled = false })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var (readerId, _) = await QuimeraApiFactory.CreateUserAsync(admin, "borrable");
        (await admin.DeleteAsync($"api/users/{readerId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Many_simultaneous_logins_of_the_same_user_all_work()
    {
        await _factory.AdminClientAsync();
        // Sesiones caducadas: cada login las limpia, y dos a la vez intentan borrar las mismas
        await _factory.WithDbAsync(async db =>
        {
            var userId = await db.Users.Where(u => u.UserName == QuimeraApiFactory.AdminUser).Select(u => u.Id).SingleAsync();
            for (var i = 0; i < 5; i++)
                db.UserSessions.Add(new UserSession { UserId = userId, TokenHash = Guid.NewGuid().ToString("N"), Kind = UserSession.KindWeb, ExpiresAt = DateTime.UtcNow.AddDays(-1) });
            await db.SaveChangesAsync();
        });

        var logins = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            QuimeraApiFactory.LoginAsync(_factory.NewClient(), QuimeraApiFactory.AdminUser, QuimeraApiFactory.AdminPassword, expectSuccess: false))));

        logins.Select(r => r.StatusCode).Should().OnlyContain(s => s == HttpStatusCode.OK);
    }

    [Fact]
    public async Task Simultaneous_wrong_passwords_never_fail_and_still_lock_the_account()
    {
        var admin = await _factory.AdminClientAsync();
        var (_, password) = await QuimeraApiFactory.CreateUserAsync(admin, "paralelo");

        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
            QuimeraApiFactory.LoginAsync(_factory.NewClient(), "paralelo", "wrong-password", expectSuccess: false))));

        attempts.Select(r => r.StatusCode).Should().OnlyContain(s => s == HttpStatusCode.Unauthorized);
        (await QuimeraApiFactory.LoginAsync(_factory.NewClient(), "paralelo", password, expectSuccess: false)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
