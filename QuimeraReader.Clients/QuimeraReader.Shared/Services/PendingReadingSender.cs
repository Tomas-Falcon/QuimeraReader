using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

/// <summary>Envía al servidor lo leído sin conexión (<see cref="PendingReading"/>) en cuanto vuelve.</summary>
public sealed class PendingReadingSender(HttpClient http, PendingReading pending, INetworkStateService network, IServerConfigService config, ServerReachability server, IServiceProvider services, ILogger<PendingReadingSender> logger)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private const int MaxTries = 3;
    private static int _requests;

    /// <summary>Son unos pocos bytes: si tarda más, la conexión murió con el cambio de red.</summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Usuario de este dispositivo; null si nadie ha entrado (entonces no se guarda nada pendiente).</summary>
    public int? UserId
    {
        get
        {
            try
            {
                if (config.CachedUserJson is { Length: > 0 } json) return JsonSerializer.Deserialize<CurrentUser>(json)?.Id;
            }
            catch (JsonException ignored) { ClientLog.Swallowed(ignored, "Leer el usuario guardado"); }
            // La web no guarda el usuario en el dispositivo. En las apps no se resuelve aquí: el sincronizador crea un
            // ámbito nuevo cada vez y AuthStateService se queda suscrito a un evento estático
            return config.UsesBearerToken ? null : (services.GetService(typeof(AuthStateService)) as AuthStateService)?.User?.Id;
        }
    }

    private int? OwnerId
    {
        get
        {
            if (UserId is { } user) pending.LastUserId = user;
            return pending.LastUserId;
        }
    }

    /// <summary>Guarda la posición en el dispositivo y, si se puede, la envía ya.</summary>
    public async Task SavePositionAsync(int bookId, UpdatePositionRequest request, bool sendNow)
    {
        if (OwnerId is { } user) pending.AddPosition(user, bookId, request);
        else if (sendNow) await SendAsync(PositionUrl(bookId), request);
        if (sendNow) await FlushAsync();
    }

    public async Task SaveSessionAsync(ReadingSessionDto session)
    {
        if (OwnerId is { } user) pending.AddSession(user, session);
        else await SendAsync(SessionsUrl, session);
        await FlushAsync();
    }

    private const string SessionsUrl = "api/reading/sessions";
    private static string PositionUrl(int bookId) => $"api/Books/{bookId}/positions";

    /// <summary>El libro con lo leído aquí que el servidor todavía no sabe.</summary>
    public Book WithPending(Book book)
    {
        if (UserId is not { } user || pending.Positions(user).FirstOrDefault(p => p.BookId == book.Id)?.Request is not { ReadAt: { } readAt } request) return book;
        if (book.LastReadAt is { } known && ReadingContinuity.AsUtc(known) >= readAt) return book;
        if (!string.IsNullOrEmpty(request.CurrentEpubCfi)) book.CurrentEpubCfi = request.CurrentEpubCfi;
        book.PercentageCompleted = request.PercentageCompleted ?? book.PercentageCompleted;
        book.CurrentAudioPosition = request.CurrentAudioPosition ?? book.CurrentAudioPosition;
        book.CurrentAudioTrackNumber = request.CurrentAudioTrackNumber ?? book.CurrentAudioTrackNumber;
        book.LastReadAt = readAt;
        return book;
    }

    public async Task FlushAsync()
    {
        if (network.IsOffline || UserId is not { } user) return;
        // Si ya hay un envío en marcha, él mismo da otra vuelta y se lleva lo que se acaba de guardar
        Interlocked.Increment(ref _requests);
        if (!await Gate.WaitAsync(0)) return;
        try
        {
            int attended;
            do
            {
                attended = Volatile.Read(ref _requests);
                if (!await SendAllRetryingAsync(user)) return;
            }
            while (attended != Volatile.Read(ref _requests));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[PendingReading] Lo leído sin conexión sigue pendiente de enviar");
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Un corte breve deja el envío colgado en la conexión vieja sin que el servidor llegue a darse por caído: nadie
    /// avisaría de su vuelta y lo leído esperaría a la siguiente página. Si el servidor está, se repite ya; si no, queda
    /// marcado como caído y al volver se envía (MainLayout).
    /// </summary>
    private async Task<bool> SendAllRetryingAsync(int user)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendAllAsync(user);
            }
            catch (Exception ex) when (ServerReachability.IsConnectionFailure(ex))
            {
                if (!await server.CheckAsync() || attempt == MaxTries) throw;
            }
        }
    }

    private async Task<bool> SendAllAsync(int user)
    {
        foreach (var position in pending.Positions(user))
        {
            // Lleva la hora real de lectura: el servidor descarta la que sea más antigua que la suya
            if (!await SendAsync(PositionUrl(position.BookId), position.Request)) return false;
            pending.Remove(position);
        }
        foreach (var session in pending.Sessions(user))
        {
            if (!await SendAsync(SessionsUrl, session.Data)) return false;
            pending.Remove(session);
        }
        return true;
    }

    // false = reintentar más tarde (servidor averiado o sesión caducada). Un 400/404 no se arregla reintentando
    private async Task<bool> SendAsync<T>(string url, T body)
    {
        using var limit = new CancellationTokenSource(SendTimeout);
        using var response = await http.PostAsJsonAsync(url, body, limit.Token);
        var status = (int)response.StatusCode;
        // Lo contesta el proxy mientras el servidor se reinicia: es un corte, y como tal se repite o se espera a que vuelva
        if (status is 502 or 503 or 504) throw new ServerUnreachableException();
        return status is not (401 or 403 or 408 or 429) && status < 500;
    }
}
