using System.Text.Json;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

public sealed record ReadingSessionDto(int BookId, DateTime StartedAt, DateTime EndedAt, int ActiveSeconds, int WordsRead,
    double? StartPercentage, double? EndPercentage);

/// <summary>De quién es lo pendiente: el mismo número de usuario en otro servidor es otra persona, con otros libros.</summary>
public readonly record struct PendingOwner(string Server, int UserId);

public enum PendingChangeKind { Status, CreateAnnotation, EditAnnotation, DeleteAnnotation }

/// <summary>
/// Todo lo que no llegó al servidor: progreso, ratos de lectura, estados y marcas. Se guarda en el dispositivo: si el
/// sistema cierra la app antes de volver la conexión no se pierde. Cada entrada lleva su servidor y su usuario, y solo
/// se envía con esa sesión.
/// </summary>
public sealed class PendingReading
{
    /// <param name="KnownServerReadAt">Última lectura del servidor que se conocía al empezar a leer aquí (MinValue: ninguna; null: no se sabe).</param>
    /// <param name="TriedReadAt">Hora de lo último que se intentó enviar: si el servidor la tiene, llegó aunque no se recibiera la respuesta.</param>
    /// <param name="Held">Se leyó también en otro dispositivo, lejos de aquí: espera a que el usuario elija al abrir el libro.</param>
    public sealed record Position(int UserId, int BookId, UpdatePositionRequest Request, string? Server = null, string? Id = null,
        DateTime? KnownServerReadAt = null, DateTime? TriedReadAt = null, bool Held = false);
    public sealed record Session(int UserId, ReadingSessionDto Data, string? Server = null, string? Id = null);
    /// <param name="Annotation">La marca; con Id negativo si el servidor aún no la conoce.</param>
    public sealed record Change(string Id, string Server, int UserId, int BookId, DateTime At, PendingChangeKind Kind,
        string? Status = null, AnnotationDto? Annotation = null);
    private sealed record Known(string Server, int UserId, int BookId, DateTime ReadAt);

    private sealed class Contents
    {
        public List<Position> Positions { get; set; } = [];
        public List<Session> Sessions { get; set; } = [];
        public List<Change> Changes { get; set; } = [];
        public List<Known> KnownReadAt { get; set; } = [];
    }

    private readonly Dictionary<string, PendingOwner> _lastOwners = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Último usuario que entró en ese servidor: suyo es lo que se guarde justo después de caducar su sesión. Al entrar
    /// otro lo sustituye, y nunca vale para un servidor distinto.
    /// </summary>
    public PendingOwner? LastOwnerOn(string server) { lock (_lock) return _lastOwners.TryGetValue(server.TrimEnd('/'), out var owner) ? owner : null; }
    public void Remember(PendingOwner owner) { lock (_lock) _lastOwners[owner.Server.TrimEnd('/')] = owner; }

    private const int MaxSessions = 200;
    private readonly object _lock = new();
    private readonly Func<string?>? _read;
    private readonly Action<string>? _write;
    private readonly bool _shared;
    private Contents? _contents;
    private int _lastTempId;
    private readonly Dictionary<int, int> _syncedIds = [];

    /// <summary>Hay algo que se quedó sin enviar (y no solo de camino): es lo que se enseña en el indicador.</summary>
    public bool IsWaiting { get; private set; }
    /// <summary>Cambió lo pendiente. Puede llegar desde cualquier hilo.</summary>
    public event Action? Changed;
    /// <summary>Se envió todo lo que estaba esperando (cuántos cambios).</summary>
    public event Action<int>? Synced;

    public PendingReading(string? path)
    {
        if (path != null)
        {
            _read = () => File.Exists(path) ? File.ReadAllText(path) : null;
            _write = json => { File.WriteAllText(path + ".tmp", json); File.Move(path + ".tmp", path, overwrite: true); };
        }
        lock (_lock) { var c = Load(); IsWaiting = c.Positions.Count + c.Changes.Count > 0; }
    }

    /// <summary>Con otro almacén (la web). Lo comparten varias pestañas: se vuelve a leer cada vez.</summary>
    public PendingReading(Func<string?> read, Action<string> write)
    {
        (_read, _write, _shared) = (read, write, true);
        lock (_lock) { var c = Load(); IsWaiting = c.Positions.Count + c.Changes.Count > 0; }
    }

    private Contents Load()
    {
        if (_contents != null && !_shared) return _contents;
        Contents? loaded = null;
        try
        {
            if (_read?.Invoke() is { Length: > 0 } json) loaded = JsonSerializer.Deserialize<Contents>(json);
        }
        catch (Exception ex)
        {
            ClientLog.Swallowed(ex, "Leer los cambios pendientes de enviar");
            return _contents ??= new Contents();
        }
        if (loaded != null)
        {
            // Lo guardado por versiones anteriores no llevaba identificador
            loaded.Positions = (loaded.Positions ?? []).Select(p => p.Id == null ? p with { Id = NewId() } : p).ToList();
            loaded.Sessions = (loaded.Sessions ?? []).Select(s => s.Id == null ? s with { Id = NewId() } : s).ToList();
            loaded.Changes ??= [];
            loaded.KnownReadAt ??= [];
        }
        return _contents = loaded ?? new Contents();
    }

    private void Save()
    {
        try { _write?.Invoke(JsonSerializer.Serialize(_contents)); }
        catch (Exception ex) { ClientLog.Swallowed(ex, "Guardar los cambios pendientes de enviar"); } // sigue en memoria
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
    private static bool Of(PendingOwner owner, string? server, int userId) => userId == owner.UserId && ServerAddress.Same(server, owner.Server);

    /// <summary>Lo guardado antes de apuntar el servidor es del que estaba configurado entonces: el primero que se usa al actualizar.</summary>
    public void ClaimUnowned(string server)
    {
        lock (_lock)
        {
            var c = Load();
            if (c.Positions.All(p => p.Server != null) && c.Sessions.All(s => s.Server != null)) return;
            c.Positions = c.Positions.Select(p => p.Server == null ? p with { Server = server } : p).ToList();
            c.Sessions = c.Sessions.Select(s => s.Server == null ? s with { Server = server } : s).ToList();
            Save();
        }
    }

    // ---------- Posiciones ----------

    /// <summary>Una entrada por libro: se queda lo último de cada dato (leer y escuchar se guardan por separado).</summary>
    /// <param name="fallbackKnown">Lectura del servidor conocida por la copia del libro, si no hay otra más fiable.</param>
    public void AddPosition(PendingOwner owner, int bookId, UpdatePositionRequest request, DateTime? fallbackKnown = null)
    {
        lock (_lock)
        {
            var c = Load();
            var index = c.Positions.FindIndex(p => Of(owner, p.Server, p.UserId) && p.BookId == bookId);
            if (index < 0)
            {
                var known = c.KnownReadAt.FirstOrDefault(k => Of(owner, k.Server, k.UserId) && k.BookId == bookId)?.ReadAt ?? fallbackKnown;
                c.Positions.Add(new Position(owner.UserId, bookId, request, owner.Server, NewId(), known));
            }
            else
            {
                var before = c.Positions[index].Request;
                c.Positions[index] = c.Positions[index] with
                {
                    Id = NewId(),
                    Request = new UpdatePositionRequest
                    {
                        CurrentEpubCfi = string.IsNullOrEmpty(request.CurrentEpubCfi) ? before.CurrentEpubCfi : request.CurrentEpubCfi,
                        PercentageCompleted = request.PercentageCompleted ?? before.PercentageCompleted,
                        CurrentAudioPosition = request.CurrentAudioPosition ?? before.CurrentAudioPosition,
                        CurrentAudioTrackNumber = request.CurrentAudioTrackNumber ?? before.CurrentAudioTrackNumber,
                        ReadAt = request.ReadAt,
                    }
                };
            }
            Save();
        }
        Changed?.Invoke();
    }

    public List<Position> Positions(PendingOwner owner) { lock (_lock) return Load().Positions.Where(p => Of(owner, p.Server, p.UserId)).ToList(); }
    public Position? PositionOf(PendingOwner owner, int bookId) => Positions(owner).FirstOrDefault(p => p.BookId == bookId);

    /// <summary>Quita lo enviado. Si mientras tanto se guardó una posición más nueva del mismo libro, esa se queda.</summary>
    public bool Remove(Position position)
    {
        bool removed;
        lock (_lock) { removed = Load().Positions.RemoveAll(p => p.Id == position.Id) > 0; if (removed) Save(); }
        if (removed) Changed?.Invoke();
        return removed;
    }

    public void MarkTried(Position position) => Replace(position.Id, p => p with { TriedReadAt = position.Request.ReadAt });
    public void Hold(Position position) => Replace(position.Id, p => p with { Held = true });

    /// <summary>Gana lo leído aquí: se envía con la hora de la decisión para que el servidor no lo descarte por antiguo.</summary>
    public void KeepLocal(Position position, DateTime? serverReadAt, DateTime now) => Replace(position.Id, p =>
    {
        var r = p.Request;
        return p with
        {
            Held = false,
            KnownServerReadAt = serverReadAt,
            Request = new UpdatePositionRequest
            {
                CurrentEpubCfi = r.CurrentEpubCfi, PercentageCompleted = r.PercentageCompleted,
                CurrentAudioPosition = r.CurrentAudioPosition, CurrentAudioTrackNumber = r.CurrentAudioTrackNumber, ReadAt = now
            }
        };
    });

    private void Replace(string? id, Func<Position, Position> update)
    {
        lock (_lock)
        {
            var positions = Load().Positions;
            var index = positions.FindIndex(p => p.Id == id);
            if (index < 0) return;
            positions[index] = update(positions[index]);
            Save();
        }
        Changed?.Invoke();
    }

    /// <summary>Lo que el servidor tenía la última vez que se supo de él.</summary>
    public void SetKnown(PendingOwner owner, int bookId, DateTime? serverReadAt)
    {
        var readAt = serverReadAt is { } at ? ReadingContinuity.AsUtc(at) : DateTime.MinValue;
        lock (_lock)
        {
            var c = Load();
            var index = c.KnownReadAt.FindIndex(k => Of(owner, k.Server, k.UserId) && k.BookId == bookId);
            if (index >= 0 && c.KnownReadAt[index].ReadAt == readAt) return;
            var known = new Known(owner.Server, owner.UserId, bookId, readAt);
            if (index < 0) c.KnownReadAt.Add(known); else c.KnownReadAt[index] = known;
            Save();
        }
    }

    // ---------- Ratos de lectura ----------

    public void AddSession(PendingOwner owner, ReadingSessionDto session)
    {
        lock (_lock)
        {
            var sessions = Load().Sessions;
            sessions.Add(new Session(owner.UserId, session, owner.Server, NewId()));
            if (sessions.Count > MaxSessions) sessions.RemoveRange(0, sessions.Count - MaxSessions);
            Save();
        }
    }

    public List<Session> Sessions(PendingOwner owner) { lock (_lock) return Load().Sessions.Where(s => Of(owner, s.Server, s.UserId)).ToList(); }
    public void Remove(Session session) { lock (_lock) { if (Load().Sessions.RemoveAll(s => s.Id == session.Id) > 0) Save(); } }

    // ---------- Estados y marcas ----------

    public List<Change> Changes(PendingOwner owner) { lock (_lock) return Load().Changes.Where(c => Of(owner, c.Server, c.UserId)).ToList(); }

    public void Remove(Change change)
    {
        lock (_lock) { if (Load().Changes.RemoveAll(c => c.Id == change.Id) == 0) return; Save(); }
        Changed?.Invoke();
    }

    /// <summary>Solo cuenta el último estado de cada libro.</summary>
    public void SetStatus(PendingOwner owner, IEnumerable<int> bookIds, string status, DateTime at) => Edit(owner, changes =>
    {
        foreach (var bookId in bookIds.Distinct().ToList())
        {
            changes.RemoveAll(c => IsStatus(owner, c, bookId));
            changes.Add(new Change(NewId(), owner.Server, owner.UserId, bookId, at, PendingChangeKind.Status, Status: status));
        }
    });

    /// <summary>Un cambio de estado que sí llegó deja sin sentido el que esperaba.</summary>
    public void ForgetStatus(PendingOwner owner, IReadOnlyCollection<int> bookIds)
    {
        if (Changes(owner).Any(c => c.Kind == PendingChangeKind.Status && bookIds.Contains(c.BookId)))
            Edit(owner, changes => changes.RemoveAll(c => bookIds.Contains(c.BookId) && IsStatus(owner, c, c.BookId)));
    }

    private static bool IsStatus(PendingOwner owner, Change c, int bookId) => c.Kind == PendingChangeKind.Status && c.BookId == bookId && Of(owner, c.Server, c.UserId);

    /// <summary>Marca nueva. Devuelve la que se enseña mientras tanto, con un Id provisional (negativo).</summary>
    public AnnotationDto AddAnnotation(PendingOwner owner, int bookId, AnnotationDto annotation)
    {
        var added = Copy(annotation);
        Edit(owner, changes =>
        {
            // "Seguir escuchando aquí" hay una por libro
            if (added.IsListenMarker)
                changes.RemoveAll(c => c.Kind == PendingChangeKind.CreateAnnotation && c.BookId == bookId && c.Annotation?.IsListenMarker == true && Of(owner, c.Server, c.UserId));
            added.Id = NextTempId();
            changes.Add(new Change(NewId(), owner.Server, owner.UserId, bookId, added.CreatedAt, PendingChangeKind.CreateAnnotation, Annotation: Copy(added)));
        });
        return added;
    }

    /// <summary>Editar una marca que aún no se envió cambia la propia marca pendiente: nunca se convierte en otra.</summary>
    public void EditAnnotation(PendingOwner owner, int bookId, AnnotationDto annotation, DateTime at) => Edit(owner, changes =>
    {
        var id = ServerIdOf(annotation.Id);
        var index = changes.FindIndex(c => c.Kind != PendingChangeKind.DeleteAnnotation && c.BookId == bookId && c.Annotation?.Id == id && Of(owner, c.Server, c.UserId));
        if (index >= 0)
        {
            var edited = Copy(changes[index].Annotation!);
            (edited.ColorHex, edited.Note) = (annotation.ColorHex, annotation.Note);
            // Otro identificador: si la versión anterior va de camino, al llegar no se lleva esta por delante
            changes[index] = changes[index] with { Id = NewId(), Annotation = edited };
        }
        else if (id > 0)
        {
            var edited = Copy(annotation);
            edited.Id = id;
            changes.Add(new Change(NewId(), owner.Server, owner.UserId, bookId, at, PendingChangeKind.EditAnnotation, Annotation: edited));
        }
    });

    /// <summary>Borrar una marca que nunca se envió la quita de la lista; el servidor no llega a saber de ella.</summary>
    public void DeleteAnnotation(PendingOwner owner, int bookId, AnnotationDto annotation, DateTime at) => Edit(owner, changes =>
    {
        var id = ServerIdOf(annotation.Id);
        changes.RemoveAll(c => c.BookId == bookId && c.Annotation?.Id == id && Of(owner, c.Server, c.UserId));
        if (id <= 0) return;
        var deleted = Copy(annotation);
        deleted.Id = id;
        changes.Add(new Change(NewId(), owner.Server, owner.UserId, bookId, at, PendingChangeKind.DeleteAnnotation, Annotation: deleted));
    });

    /// <summary>La marca ya está en el servidor. Si mientras se enviaba se borró aquí, hay que borrarla también allí.</summary>
    public void CompleteCreate(PendingOwner owner, Change change, int serverId)
    {
        var tempId = change.Annotation!.Id;
        Edit(owner, changes =>
        {
            _syncedIds[tempId] = serverId;
            if (changes.RemoveAll(c => c.Id == change.Id) > 0) return;
            var index = changes.FindIndex(c => c.Kind == PendingChangeKind.CreateAnnotation && c.Annotation?.Id == tempId);
            var annotation = Copy(index >= 0 ? changes[index].Annotation! : change.Annotation);
            annotation.Id = serverId;
            if (index >= 0) changes[index] = changes[index] with { Kind = PendingChangeKind.EditAnnotation, Annotation = annotation };
            else changes.Add(new Change(NewId(), owner.Server, owner.UserId, change.BookId, DateTime.UtcNow, PendingChangeKind.DeleteAnnotation, Annotation: annotation));
        });
    }

    /// <summary>El Id del servidor de una marca que el lector conoció con uno provisional.</summary>
    public int ServerIdOf(int id) { lock (_lock) return _syncedIds.GetValueOrDefault(id, id); }

    /// <summary>Las marcas del libro con lo que aún no se envió.</summary>
    public List<AnnotationDto> WithPending(PendingOwner owner, int bookId, IEnumerable<AnnotationDto> annotations)
    {
        var result = annotations.Where(a => a.Id > 0).Select(Copy).ToList();
        foreach (var change in Changes(owner).Where(c => c.BookId == bookId && c.Annotation != null))
        {
            var annotation = change.Annotation!;
            switch (change.Kind)
            {
                case PendingChangeKind.CreateAnnotation:
                    if (annotation.IsListenMarker) result.RemoveAll(a => a.IsListenMarker);
                    result.Add(Copy(annotation));
                    break;
                case PendingChangeKind.EditAnnotation:
                    foreach (var a in result.Where(a => a.Id == annotation.Id)) (a.ColorHex, a.Note) = (annotation.ColorHex, annotation.Note);
                    break;
                case PendingChangeKind.DeleteAnnotation:
                    result.RemoveAll(a => a.Id == annotation.Id);
                    break;
            }
        }
        return result;
    }

    private void Edit(PendingOwner owner, Action<List<Change>> edit)
    {
        lock (_lock) { edit(Load().Changes); Save(); }
        Changed?.Invoke();
    }

    private int NextTempId()
    {
        var id = -(int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond % 2_000_000_000) - 1;
        return _lastTempId = _lastTempId != 0 && id >= _lastTempId ? _lastTempId - 1 : id;
    }

    private static AnnotationDto Copy(AnnotationDto a) => new()
    {
        Id = a.Id, CfiRange = a.CfiRange, SelectedText = a.SelectedText, ColorHex = a.ColorHex, Note = a.Note, CreatedAt = a.CreatedAt,
        Kind = a.Kind, AudioPosition = a.AudioPosition, AudioTrackNumber = a.AudioTrackNumber
    };

    // ---------- Aviso ----------

    /// <summary>Cambios por enviar. Los que esperan una respuesta del usuario no cuentan: no dependen de la conexión.</summary>
    public int Count(PendingOwner owner) => Positions(owner).Count(p => !p.Held) + Changes(owner).Count;

    public void MarkWaiting()
    {
        if (IsWaiting) return;
        IsWaiting = true;
        Changed?.Invoke();
    }

    public void MarkSent(int sent)
    {
        if (!IsWaiting) return;
        IsWaiting = false;
        Changed?.Invoke();
        if (sent > 0) Synced?.Invoke(sent);
    }
}
