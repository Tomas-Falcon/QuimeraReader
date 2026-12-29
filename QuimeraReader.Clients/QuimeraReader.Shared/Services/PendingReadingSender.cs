using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

/// <summary>Envía al servidor lo hecho sin conexión (<see cref="PendingReading"/>) en cuanto vuelve.</summary>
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

    /// <summary>
    /// Dueño de lo pendiente. El servidor es al que va de verdad este cliente HTTP, no el configurado: al cambiar de
    /// servidor puede quedar un envío en marcha con la dirección anterior.
    /// </summary>
    public PendingOwner? Owner
    {
        get
        {
            if (SessionOwner is { } owner) return owner;
            // Lo hecho justo después de caducar la sesión sigue siendo de quien leía; se envía cuando vuelva a entrar
            return http.BaseAddress?.AbsoluteUri is { } address ? pending.LastOwnerOn(address) : null;
        }
    }

    private PendingOwner? SessionOwner
    {
        get
        {
            if (http.BaseAddress?.AbsoluteUri is not { } address || UserId is not { } user) return null;
            pending.ClaimUnowned(address);
            var owner = new PendingOwner(address, user);
            pending.Remember(owner);
            return owner;
        }
    }

    public PendingReading Pending => pending;

    /// <summary>Cambios que esperan conexión, para el indicador. 0 si todo va al día (lo que está de camino no cuenta).</summary>
    public int WaitingCount => pending.IsWaiting && Owner is { } owner ? pending.Count(owner) : 0;

    /// <summary>Guarda la posición en el dispositivo y, si se puede, la envía ya.</summary>
    public async Task SavePositionAsync(int bookId, UpdatePositionRequest request, bool sendNow, DateTime? knownServerReadAt = null)
    {
        if (Owner is { } owner) pending.AddPosition(owner, bookId, request, knownServerReadAt);
        else if (sendNow) await SendAsync(PositionUrl(bookId), request);
        if (sendNow) await FlushAsync();
        else pending.MarkWaiting();
    }

    public async Task SaveSessionAsync(ReadingSessionDto session)
    {
        if (Owner is { } owner) pending.AddSession(owner, session);
        else await SendAsync(SessionsUrl, session);
        await FlushAsync();
    }

    private const string SessionsUrl = "api/reading/sessions";
    private static string PositionUrl(int bookId) => $"api/Books/{bookId}/positions";
    private static string AnnotationsUrl(int bookId) => $"api/Books/{bookId}/annotations";

    /// <summary>El libro con lo hecho aquí que el servidor todavía no sabe.</summary>
    public Book WithPending(Book book)
    {
        if (Owner is not { } owner) return book;
        if (pending.PositionOf(owner, book.Id)?.Request is { ReadAt: { } readAt } request
            && (book.LastReadAt is not { } known || ReadingContinuity.AsUtc(known) < readAt))
        {
            if (!string.IsNullOrEmpty(request.CurrentEpubCfi)) book.CurrentEpubCfi = request.CurrentEpubCfi;
            book.PercentageCompleted = request.PercentageCompleted ?? book.PercentageCompleted;
            book.CurrentAudioPosition = request.CurrentAudioPosition ?? book.CurrentAudioPosition;
            book.CurrentAudioTrackNumber = request.CurrentAudioTrackNumber ?? book.CurrentAudioTrackNumber;
            book.LastReadAt = readAt;
        }
        if (pending.Changes(owner).LastOrDefault(c => c.Kind == PendingChangeKind.Status && c.BookId == book.Id) is { } status) book.ReadingStatus = status.Status;
        return book;
    }

    public bool HasPendingStatus(int bookId) => Owner is { } owner && pending.Changes(owner).Any(c => c.Kind == PendingChangeKind.Status && c.BookId == bookId);

    /// <summary>Hay lectura de este dispositivo que el servidor no tiene: antes de abrir el libro hay que comparar.</summary>
    public bool HasUnsentPosition(int bookId) => Owner is { } owner && pending.PositionOf(owner, bookId) != null;

    /// <summary>
    /// Compara el libro recién pedido al servidor con lo leído aquí sin sincronizar. Resuelve lo que se puede resolver
    /// solo; si se leyó en los dos sitios y están lejos, devuelve el conflicto para preguntar.
    /// </summary>
    public PositionConflict? Reconcile(Book server)
    {
        if (Owner is not { } owner) return null;
        if (pending.PositionOf(owner, server.Id) is not { } position)
        {
            pending.SetKnown(owner, server.Id, server.LastReadAt);
            return null;
        }
        var here = new KnownPosition(position.Request.CurrentEpubCfi, position.Request.PercentageCompleted, position.Request.ReadAt);
        var there = new KnownPosition(server.CurrentEpubCfi, server.PercentageCompleted, server.LastReadAt);
        switch (PositionConflictPolicy.Decide(here, there, position.KnownServerReadAt, position.TriedReadAt))
        {
            case PositionChoice.Server:
                if (pending.Remove(position)) pending.SetKnown(owner, server.Id, server.LastReadAt);
                return null;
            case PositionChoice.Ask:
                if (!position.Held) pending.Hold(position);
                return new PositionConflict(server.Id, here, there);
            default:
                var serverIsLater = server.LastReadAt is { } at && here.ReadAt is { } readAt && ReadingContinuity.AsUtc(at) > readAt;
                if (serverIsLater || position.Held)
                    pending.KeepLocal(position, server.LastReadAt, serverIsLater ? DateTime.UtcNow : here.ReadAt ?? DateTime.UtcNow);
                return null;
        }
    }

    /// <summary>La respuesta del usuario. Lo de aquí se envía como leído ahora; lo de allí ya está en el servidor.</summary>
    public async Task ResolveConflictAsync(PositionConflict conflict, bool keepHere)
    {
        if (Owner is not { } owner || pending.PositionOf(owner, conflict.BookId) is not { } position) return;
        if (keepHere) pending.KeepLocal(position, conflict.There.ReadAt, DateTime.UtcNow);
        else if (pending.Remove(position)) pending.SetKnown(owner, conflict.BookId, conflict.There.ReadAt);
        await FlushAsync();
    }

    /// <summary>Marcas que la versión anterior dejó en su propia cola: pasan a esta, que las envía en orden y sin repetir.</summary>
    public async Task ImportQueuedAnnotationsAsync(ILocalBookRepository? repo)
    {
        if (repo == null || Owner is not { } owner) return;
        foreach (var item in await repo.GetQueuedAnnotationsAsync())
        {
            pending.AddAnnotation(owner, item.BookId, new AnnotationDto
            {
                CfiRange = item.CfiRange, SelectedText = item.SelectedText, ColorHex = item.ColorHex, Note = item.Note, CreatedAt = ReadingContinuity.AsUtc(item.CreatedAt)
            });
            pending.MarkWaiting();
            await repo.RemoveQueuedAnnotationAsync(item.Id);
        }
    }

    public async Task FlushAsync()
    {
        if (SessionOwner is not { } user)
        {
            if (Owner is { } away && pending.Count(away) > 0) pending.MarkWaiting();
            return;
        }
        if (network.IsOffline)
        {
            if (pending.Count(user) > 0) pending.MarkWaiting();
            return;
        }
        // Si ya hay un envío en marcha, él mismo da otra vuelta y se lleva lo que se acaba de guardar
        Interlocked.Increment(ref _requests);
        if (!await Gate.WaitAsync(0)) return;
        var sent = 0;
        try
        {
            int attended;
            do
            {
                attended = Volatile.Read(ref _requests);
                if (!await SendAllRetryingAsync(user, () => sent++))
                {
                    pending.MarkWaiting();
                    return;
                }
            }
            while (attended != Volatile.Read(ref _requests));
            pending.MarkSent(sent);
        }
        catch (Exception ex)
        {
            pending.MarkWaiting();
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
    private async Task<bool> SendAllRetryingAsync(PendingOwner user, Action onSent)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendAllAsync(user, onSent);
            }
            catch (Exception ex) when (ServerReachability.IsConnectionFailure(ex))
            {
                if (!await server.CheckAsync() || attempt == MaxTries) throw;
            }
        }
    }

    private async Task<bool> SendAllAsync(PendingOwner user, Action onSent)
    {
        // En el orden en que se hicieron: marcar como leído y seguir leyendo no es lo mismo que al revés
        var queue = pending.Positions(user).Where(p => !p.Held).Select(p => (At: p.Request.ReadAt ?? DateTime.MinValue, Item: (object)p))
            .Concat(pending.Changes(user).Select(c => (c.At, Item: (object)c)))
            .OrderBy(x => x.At).Select(x => x.Item).ToList();
        for (var i = 0; i < queue.Count; i++)
        {
            if (queue[i] is PendingReading.Position position)
            {
                if (!await SendPositionAsync(user, position, onSent)) return false;
                continue;
            }
            var change = (PendingReading.Change)queue[i];
            if (change.Kind != PendingChangeKind.Status)
            {
                if (!await SendAnnotationAsync(user, change)) return false;
                onSent();
                continue;
            }
            // Un cambio en bloque va en una sola petición
            var group = new List<PendingReading.Change> { change };
            while (i + 1 < queue.Count && queue[i + 1] is PendingReading.Change { Kind: PendingChangeKind.Status } next && next.Status == change.Status && next.At == change.At)
            {
                group.Add(next);
                i++;
            }
            var body = new BulkStatusUpdateRequest { BookIds = group.Select(c => c.BookId).ToList(), Status = change.Status!, ChangedAt = change.At };
            if (!Settled(await RequestAsync(HttpMethod.Put, "api/Books/bulk/status", body))) return false;
            foreach (var c in group)
            {
                pending.Remove(c);
                onSent();
            }
        }
        foreach (var session in pending.Sessions(user))
        {
            if (!await SendAsync(SessionsUrl, session.Data)) return false;
            pending.Remove(session);
        }
        return true;
    }

    private async Task<bool> SendPositionAsync(PendingOwner user, PendingReading.Position position, Action onSent)
    {
        // Lo que estuvo esperando puede haberse quedado atrás: se mira antes de pisar lo leído en otro dispositivo
        if (pending.IsWaiting && position.KnownServerReadAt != null)
        {
            var answer = await RequestAsync(HttpMethod.Get, $"api/Books/{position.BookId}");
            if (!Settled(answer)) return false;
            if (Parse<Book>(answer.Json) is { Id: > 0 } server)
            {
                Reconcile(server);
                if (pending.PositionOf(user, position.BookId) is not { Held: false } kept) return true;
                position = kept;
            }
        }
        // Lleva la hora real de lectura: el servidor descarta la que sea más antigua que la suya
        pending.MarkTried(position);
        if (!await SendAsync(PositionUrl(position.BookId), position.Request)) return false;
        pending.SetKnown(user, position.BookId, position.Request.ReadAt);
        pending.Remove(position);
        onSent();
        return true;
    }

    /// <summary>
    /// Antes de tocar una marca se miran las que tiene el servidor: así repetir un envío cuya respuesta se perdió no la
    /// duplica, y una marca borrada en otro dispositivo no vuelve.
    /// </summary>
    private async Task<bool> SendAnnotationAsync(PendingOwner user, PendingReading.Change change)
    {
        var annotation = change.Annotation!;
        var url = AnnotationsUrl(change.BookId);
        var isNew = change.Kind == PendingChangeKind.CreateAnnotation;
        AnnotationDto? target = null;
        // "Seguir escuchando aquí" sustituye siempre a la anterior: no hace falta mirar
        if (!isNew || !annotation.IsListenMarker)
        {
            var list = await RequestAsync(HttpMethod.Get, url);
            if (!Settled(list)) return false;
            var existing = Parse<List<AnnotationDto>>(list.Json) ?? [];
            // Las copias locales antiguas no guardaban el Id del servidor: si no cuadra con el sitio, manda el sitio
            var hasPlace = annotation.CfiRange.Length > 0;
            if (annotation.Id > 0) target = existing.FirstOrDefault(a => a.Id == annotation.Id && (!hasPlace || a.CfiRange == annotation.CfiRange));
            if (target == null && hasPlace)
                target = existing.FirstOrDefault(a => a.Kind == annotation.Kind && a.CfiRange == annotation.CfiRange && a.SelectedText == annotation.SelectedText);
        }

        if (isNew && target == null)
        {
            var created = await RequestAsync(HttpMethod.Post, url, new
            {
                annotation.CfiRange, annotation.SelectedText, annotation.ColorHex, annotation.Note,
                annotation.Kind, annotation.AudioPosition, annotation.AudioTrackNumber, annotation.CreatedAt
            });
            if (!Settled(created)) return false;
            target = Parse<AnnotationDto>(created.Json);
        }
        else if (target != null)
        {
            var done = change.Kind == PendingChangeKind.DeleteAnnotation
                ? await RequestAsync(HttpMethod.Delete, $"{url}/{target.Id}")
                : await RequestAsync(HttpMethod.Put, $"{url}/{target.Id}", new { annotation.ColorHex, annotation.Note });
            if (!Settled(done)) return false;
        }

        if (isNew && target is { Id: > 0 }) pending.CompleteCreate(user, change, target.Id);
        else pending.Remove(change);
        return true;
    }

    private static T? Parse<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    private async Task<bool> SendAsync<T>(string url, T body) => Settled(await RequestAsync(HttpMethod.Post, url, body));

    // false = reintentar más tarde (servidor averiado o sesión caducada). Un 400/404 no se arregla reintentando
    private static bool Settled((int Status, string Json) answer) => answer.Status is not (401 or 403 or 408 or 429) && answer.Status < 500;

    private async Task<(int Status, string Json)> RequestAsync(HttpMethod method, string url, object? body = null)
    {
        using var limit = new CancellationTokenSource(SendTimeout);
        using var request = new HttpRequestMessage(method, url) { Content = body == null ? null : JsonContent.Create(body, body.GetType()) };
        using var response = await http.SendAsync(request, limit.Token);
        var status = (int)response.StatusCode;
        // Lo contesta el proxy mientras el servidor se reinicia: es un corte, y como tal se repite o se espera a que vuelva
        if (status is 502 or 503 or 504) throw new ServerUnreachableException();
        return (status, response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(limit.Token) : "");
    }
}
