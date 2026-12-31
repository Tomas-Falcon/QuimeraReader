using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace QuimeraReader.Shared.Services;

public enum AuthStatus
{
    /// <summary>Todavía no se ha preguntado al servidor.</summary>
    Unknown,
    /// <summary>El servidor no tiene usuarios: hay que crear el administrador con el código del log.</summary>
    SetupRequired,
    LoggedOut,
    /// <summary>Entró con una contraseña temporal: solo puede cambiarla.</summary>
    MustChangePassword,
    LoggedIn,
    /// <summary>Sin servidor: se sigue con la biblioteca local (modo sin conexión).</summary>
    Offline
}

public sealed class CurrentUser
{
    public int Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string Role { get; set; } = "Reader";
    public bool MustChangePassword { get; set; }
    public DateTime? ExpiresAt { get; set; }

    public bool IsAdmin => string.Equals(Role, "Admin", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Resultado de una operación de cuenta: OK o la clave de traducción del error (o el texto del servidor).</summary>
public sealed record AuthResult(bool Success, string? ErrorKey = null, string? ServerMessage = null);

/// <summary>
/// Estado de la sesión en el cliente (todas las plataformas): quién es el usuario y su rol, para ocultar lo que un
/// Lector no puede usar. La autorización de verdad la hace el servidor; esto solo evita enseñar botones inútiles.
/// </summary>
public sealed class AuthStateService
{
    public const int MinPasswordLength = 8;

    private readonly HttpClient _http;
    private readonly IServerConfigService _config;
    private readonly IServiceProvider _services;

    public AuthStateService(HttpClient http, IServerConfigService config, IServiceProvider services)
    {
        _http = http;
        _config = config;
        _services = services;
        AuthEvents.SessionExpired += OnSessionExpired;
    }

    public AuthStatus Status { get; private set; } = AuthStatus.Unknown;
    public CurrentUser? User { get; private set; }
    /// <summary>La app se está usando a través del túnel público (allí no hay administración).</summary>
    public bool PublicAccess { get; private set; }

    public bool IsAdmin => User?.IsAdmin == true && Status == AuthStatus.LoggedIn;
    public bool IsAuthenticated => Status is AuthStatus.LoggedIn or AuthStatus.MustChangePassword;

    public event Action? Changed;

    /// <summary>Una pantalla pide volver a elegir servidor (la dirección se escribe en el layout, sin sesión ni conexión).</summary>
    public event Action? ServerChangeRequested;
    public void RequestServerChange() => ServerChangeRequested?.Invoke();

    private sealed class StatusResponse
    {
        public bool SetupRequired { get; set; }
        public bool Authenticated { get; set; }
        public CurrentUser? User { get; set; }
        public bool PublicAccess { get; set; }
    }

    private sealed class SessionResponse
    {
        public CurrentUser? User { get; set; }
        public string? Token { get; set; }
    }

    private void Set(AuthStatus status, CurrentUser? user)
    {
        // Sin servidor se enseñan los datos guardados del último usuario ("Mi cuenta" sin conexión)
        if (status == AuthStatus.Offline && user == null) user = LoadCachedUser();
        Status = status;
        User = user;
        if (status is AuthStatus.LoggedIn or AuthStatus.MustChangePassword && user != null) SaveCachedUser(user);
        else if (status is AuthStatus.LoggedOut or AuthStatus.SetupRequired) SaveCachedUser(null);
        Changed?.Invoke();
    }

    /// <summary>true si <see cref="User"/> son los datos guardados en el dispositivo y no los del servidor.</summary>
    public bool UserIsCached => Status == AuthStatus.Offline && User != null;

    /// <summary>Último usuario guardado en el dispositivo (para enseñarlo mientras se comprueba la sesión).</summary>
    public CurrentUser? CachedUser => LoadCachedUser();

    private CurrentUser? LoadCachedUser()
    {
        try
        {
            var json = _config.CachedUserJson;
            return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<CurrentUser>(json);
        }
        catch { return null; }
    }

    private void SaveCachedUser(CurrentUser? user)
    {
        try { _config.SaveCachedUser(user == null ? null : JsonSerializer.Serialize(user)); }
        catch (Exception ignored) { ClientLog.Swallowed(ignored, "Guardar el usuario para usarlo sin conexión"); }
    }

    private void OnSessionExpired()
    {
        if (Status is AuthStatus.LoggedIn or AuthStatus.MustChangePassword)
        {
            if (_config.UsesBearerToken) _config.SaveAuthToken(null);
            Set(AuthStatus.LoggedOut, null);
        }
    }

    /// <summary>Pregunta al servidor si hay sesión. Sin red no bloquea: la app sigue en modo sin conexión.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Sin servidor (VPN apagada) cada dirección del nombre espera su propio timeout de conexión y se iba a
            // ~40 s: la comprobación de sesión se corta antes y la app pasa a los datos guardados
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var status = await _http.GetFromJsonAsync<StatusResponse>("api/auth/status", timeout.Token);
            if (status == null) { SetUnreachable(); return; }
            PublicAccess = status.PublicAccess;

            if (status.SetupRequired) Set(AuthStatus.SetupRequired, null);
            else if (!status.Authenticated || status.User == null) Set(AuthStatus.LoggedOut, null);
            else Set(status.User.MustChangePassword ? AuthStatus.MustChangePassword : AuthStatus.LoggedIn, status.User);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            SetUnreachable();
        }
    }

    /// <summary>
    /// Sin servidor se sigue con lo guardado, salvo en un navegador donde nadie tiene la sesión abierta: puede ser
    /// compartido, y enseñaría los libros descargados de quien la cerró.
    /// </summary>
    private void SetUnreachable() =>
        Set(!_config.UsesBearerToken && (User ?? LoadCachedUser()) == null ? AuthStatus.LoggedOut : AuthStatus.Offline, User);

    public Task<AuthResult> LoginAsync(string userName, string password) =>
        SendCredentialsAsync("api/auth/login", new
        {
            UserName = userName.Trim(),
            Password = password,
            Client = _config.UsesBearerToken ? "native" : "web",
            DeviceName = DeviceName()
        });

    public Task<AuthResult> SetupAsync(string code, string userName, string password) =>
        SendCredentialsAsync("api/auth/setup", new
        {
            Code = code.Trim(),
            UserName = userName.Trim(),
            Password = password,
            Client = _config.UsesBearerToken ? "native" : "web",
            DeviceName = DeviceName()
        });

    private async Task<AuthResult> SendCredentialsAsync(string url, object body)
    {
        try
        {
            using var response = await _http.PostAsJsonAsync(url, body);
            if (response.IsSuccessStatusCode)
            {
                var session = await response.Content.ReadFromJsonAsync<SessionResponse>();
                if (_config.UsesBearerToken) _config.SaveAuthToken(session?.Token);
                var user = session?.User;
                ClearClientCaches();
                Set(user?.MustChangePassword == true ? AuthStatus.MustChangePassword : AuthStatus.LoggedIn, user);
                return new AuthResult(true);
            }

            return response.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => new AuthResult(false, "Auth_TooManyAttempts"),
                HttpStatusCode.Unauthorized => new AuthResult(false, "Auth_InvalidCredentials"),
                _ => new AuthResult(false, "Auth_Error", await ReadErrorAsync(response))
            };
        }
        catch
        {
            return new AuthResult(false, "Auth_ServerUnreachable");
        }
    }

    public async Task<AuthResult> ChangePasswordAsync(string currentPassword, string newPassword)
    {
        if (newPassword.Length < MinPasswordLength) return new AuthResult(false, "Auth_PasswordTooShort");
        try
        {
            using var response = await _http.PostAsJsonAsync("api/auth/change-password", new { CurrentPassword = currentPassword, NewPassword = newPassword });
            if (!response.IsSuccessStatusCode) return new AuthResult(false, "Auth_Error", await ReadErrorAsync(response));

            if (User != null) User.MustChangePassword = false;
            Set(AuthStatus.LoggedIn, User);
            return new AuthResult(true);
        }
        catch
        {
            return new AuthResult(false, "Auth_ServerUnreachable");
        }
    }

    /// <summary>Cierra la sesión (o todas las del usuario) y borra lo que el cliente tenía cacheado de él.</summary>
    public async Task LogoutAsync(bool everywhere = false)
    {
        try
        {
            using var response = await _http.PostAsync(everywhere ? "api/auth/logout-all" : "api/auth/logout", null);
        }
        catch (Exception ignored) { ClientLog.Swallowed(ignored, "Cerrar la sesión en el servidor (en local se cierra igual)"); }
        if (_config.UsesBearerToken) _config.SaveAuthToken(null);
        ClearClientCaches();
        Set(AuthStatus.LoggedOut, null);
    }

    private void ClearClientCaches()
    {
        // Los libros cacheados llevan el estado de lectura del usuario anterior
        (_services.GetService(typeof(IBookService)) as IBookService)?.ClearAllCaches();
    }

    private static async Task<string?> ReadErrorAsync(HttpResponseMessage response)
    {
        try
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            return json.TryGetProperty("error", out var error) ? error.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string DeviceName()
    {
        if (OperatingSystem.IsBrowser()) return "Web";
        try { return $"{Environment.MachineName} ({Environment.OSVersion.Platform})"; }
        catch { return "App"; }
    }
}
