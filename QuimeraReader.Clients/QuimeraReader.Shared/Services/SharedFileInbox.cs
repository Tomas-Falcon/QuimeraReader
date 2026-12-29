using System.Globalization;
using System.Text;
using System.Text.Json;

namespace QuimeraReader.Shared.Services;

/// <summary>Un archivo que otra app compartió, ya copiado y a la espera de subirse.</summary>
public sealed record SharedFile
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public long Size { get; init; }
    public DateTime ReceivedAt { get; init; }
    /// <summary>Servidor y usuario para los que se confirmó la subida; null si aún no se ha preguntado.</summary>
    public string? ConfirmedFor { get; init; }
}

public enum ShareRejection { TooLarge, Unreadable, NoSpace }

public enum SharedFilesStep
{
    /// <summary>Todavía no se sabe quién es el usuario, o no ha entrado.</summary>
    Wait,
    NoPermission,
    /// <summary>Se puede preguntar, pero la subida espera a que vuelva la conexión.</summary>
    Offline,
    Ready,
}

/// <summary>
/// Buzón de "Compartir con QuimeraReader": guarda una copia de cada archivo (el permiso de lectura que da la otra app
/// caduca) hasta que se sube o se descarta. Está en disco, así que lo pendiente sobrevive a cerrar la app.
/// En disco cada archivo es una carpeta con nombre propio: el que manda la otra app solo se usa como texto.
/// </summary>
public sealed class SharedFileInbox
{
    public const int MaxNameLength = 150;
    private const string ContentName = "content";
    private const string EntryName = "entry.json";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    private readonly string _root;
    private readonly long _maxSize;
    private readonly Func<long> _freeSpace;
    private readonly object _gate = new();
    private readonly Dictionary<string, SharedFile> _files = new();
    private readonly HashSet<string> _uploading = new();
    private readonly HashSet<string> _held = new();
    private readonly List<(string Name, ShareRejection Reason)> _rejected = new();
    private int _receiving;

    public SharedFileInbox(string root, long maxSize, Func<long>? freeSpace = null)
    {
        _root = Path.GetFullPath(root);
        _maxSize = maxSize;
        _freeSpace = freeSpace ?? FreeSpace;
        Load();
    }

    /// <summary>Llegó, cambió o se fue un archivo. Puede llegar desde cualquier hilo.</summary>
    public event Action? Changed;

    /// <summary>Se está copiando algo que acaban de compartir.</summary>
    public bool IsReceiving => Volatile.Read(ref _receiving) > 0;

    public IReadOnlyList<SharedFile> Files { get { lock (_gate) return Sorted(_files.Values); } }

    /// <summary>Lo que falta preguntar para este servidor y usuario.</summary>
    public IReadOnlyList<SharedFile> Unconfirmed(string target)
    {
        lock (_gate) return Sorted(_files.Values.Where(f => f.ConfirmedFor != target && !_uploading.Contains(f.Id)));
    }

    /// <summary>Lo confirmado que no se está subiendo.</summary>
    public IReadOnlyList<SharedFile> Waiting(string target)
    {
        lock (_gate) return Sorted(_files.Values.Where(f => f.ConfirmedFor == target && !_uploading.Contains(f.Id)));
    }

    public bool HasHeld { get { lock (_gate) return _held.Count > 0; } }

    public string PathOf(SharedFile file) => Path.Combine(FolderOf(file.Id), ContentName);

    /// <summary>Copia lo compartido. Lo que no se puede guardar queda en <see cref="TakeRejected"/> para avisar.</summary>
    /// <param name="declaredSize">Tamaño que dice la otra app; no es de fiar, se vuelve a contar al copiar.</param>
    public async Task<SharedFile?> AddAsync(string? displayName, string? mimeType, long? declaredSize, Func<Stream?> open, CancellationToken cancellationToken = default)
    {
        var name = SafeName(displayName, mimeType);
        var id = Guid.NewGuid().ToString("N");
        var folder = FolderOf(id);
        Interlocked.Increment(ref _receiving);
        try
        {
            Changed?.Invoke();
            if (declaredSize > _maxSize) return Reject(name, ShareRejection.TooLarge);
            if (declaredSize > _freeSpace()) return Reject(name, ShareRejection.NoSpace);

            Directory.CreateDirectory(folder);
            long size = 0;
            await using (var source = open() ?? throw new IOException("Sin contenido"))
            await using (var copy = new FileStream(Path.Combine(folder, ContentName), FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    size += read;
                    if (size > _maxSize)
                    {
                        copy.Close();
                        DeleteFolder(folder);
                        return Reject(name, ShareRejection.TooLarge);
                    }
                    await copy.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }
            if (size == 0) throw new IOException("Archivo vacío");

            var file = new SharedFile { Id = id, Name = name, Size = size, ReceivedAt = DateTime.UtcNow };
            SaveEntry(file);
            lock (_gate) _files[id] = file;
            return file;
        }
        catch (Exception)
        {
            // La otra app puede fallar de cualquier manera (permiso retirado, archivo en la nube sin conexión…)
            DeleteFolder(folder);
            return Reject(name, _freeSpace() < 1024 * 1024 ? ShareRejection.NoSpace : ShareRejection.Unreadable);
        }
        finally
        {
            Interlocked.Decrement(ref _receiving);
            Changed?.Invoke();
        }
    }

    /// <summary>Lo que no se pudo guardar desde la última vez que se preguntó.</summary>
    public IReadOnlyList<(string Name, ShareRejection Reason)> TakeRejected()
    {
        lock (_gate)
        {
            var taken = _rejected.ToList();
            _rejected.Clear();
            return taken;
        }
    }

    public void Confirm(IEnumerable<SharedFile> files, string target)
    {
        foreach (var file in files)
        {
            lock (_gate)
            {
                if (!_files.ContainsKey(file.Id)) continue;
                var confirmed = file with { ConfirmedFor = target };
                SaveEntry(confirmed);
                _files[file.Id] = confirmed;
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Reserva lo confirmado para subirlo ahora: no se vuelve a entregar hasta <see cref="Release"/>.</summary>
    public IReadOnlyList<SharedFile> TakeForUpload(string target)
    {
        lock (_gate)
        {
            var ready = Sorted(_files.Values.Where(f => f.ConfirmedFor == target && !_uploading.Contains(f.Id) && !_held.Contains(f.Id)));
            foreach (var file in ready) _uploading.Add(file.Id);
            return ready;
        }
    }

    /// <summary>La subida no llegó al servidor: el archivo se queda y espera a <see cref="RetryHeld"/>.</summary>
    public void Release(string id)
    {
        lock (_gate)
        {
            _uploading.Remove(id);
            if (_files.ContainsKey(id)) _held.Add(id);
        }
        Changed?.Invoke();
    }

    /// <summary>Volvió la conexión o la sesión: lo que falló se puede volver a intentar.</summary>
    public void RetryHeld()
    {
        lock (_gate)
        {
            if (_held.Count == 0) return;
            _held.Clear();
        }
        Changed?.Invoke();
    }

    /// <summary>Subido, rechazado o descartado: la copia ya no hace falta.</summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            _uploading.Remove(id);
            _held.Remove(id);
            if (!_files.Remove(id)) return;
        }
        DeleteFolder(FolderOf(id));
        Changed?.Invoke();
    }

    /// <summary>Qué toca hacer con lo compartido según la sesión y la conexión.</summary>
    /// <param name="isAdmin">null mientras no se sepa quién es el usuario.</param>
    public static SharedFilesStep NextStep(bool? isAdmin, bool isOffline) => isAdmin switch
    {
        null => SharedFilesStep.Wait,
        false => SharedFilesStep.NoPermission,
        true => isOffline ? SharedFilesStep.Offline : SharedFilesStep.Ready,
    };

    /// <summary>
    /// Nombre presentable de lo que dice la otra app: sin carpetas, sin caracteres de control ni invisibles (los que
    /// dan la vuelta al texto disfrazan la extensión) y con extensión, deducida del tipo si no la trae.
    /// </summary>
    public static string SafeName(string? displayName, string? mimeType)
    {
        var name = (displayName ?? string.Empty).Split('/', '\\')[^1];
        var clean = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
            clean.Append("<>:\"|?*".Contains(c) ? '_' : c);
        }
        name = clean.ToString().Trim(' ', '.');
        if (name.Length == 0) name = "QuimeraReader";

        var extension = Path.GetExtension(name);
        // "Vol. 2 de la saga" no tiene extensión aunque tenga un punto
        if (extension.Length is < 2 or > 6 || extension.Contains(' '))
        {
            extension = ExtensionOf(mimeType);
            name += extension;
        }
        if (name.Length <= MaxNameLength) return name;
        var end = MaxNameLength - extension.Length;
        if (char.IsHighSurrogate(name[end - 1])) end--;
        return name[..end] + extension;
    }

    private static string ExtensionOf(string? mimeType) => mimeType?.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "application/epub+zip" => ".epub",
        "application/vnd.comicbook+zip" or "application/x-cbz" => ".cbz",
        "application/vnd.comicbook-rar" or "application/x-cbr" => ".cbr",
        "application/x-cb7" => ".cb7",
        "audio/mpeg" or "audio/mp3" => ".mp3",
        "audio/mp4" or "audio/m4a" or "audio/x-m4a" => ".m4a",
        "audio/x-m4b" or "audio/m4b" => ".m4b",
        "audio/wav" or "audio/x-wav" => ".wav",
        "audio/ogg" or "application/ogg" => ".ogg",
        _ => string.Empty,
    };

    private SharedFile? Reject(string name, ShareRejection reason)
    {
        lock (_gate) _rejected.Add((name, reason));
        return null;
    }

    private static List<SharedFile> Sorted(IEnumerable<SharedFile> files) =>
        files.OrderBy(f => f.ReceivedAt).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    private string FolderOf(string id) => Path.Combine(_root, id);

    private void SaveEntry(SharedFile file)
    {
        var path = Path.Combine(FolderOf(file.Id), EntryName);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(file));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    // Una carpeta sin ficha es una copia que se quedó a medias al cerrarse la app
    private void Load()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var folder in Directory.GetDirectories(_root))
        {
            SharedFile? file = null;
            try { file = JsonSerializer.Deserialize<SharedFile>(File.ReadAllText(Path.Combine(folder, EntryName))); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { /* sin ficha válida: se borra debajo */ }

            if (file != null && file.Id == Path.GetFileName(folder) && DateTime.UtcNow - file.ReceivedAt < MaxAge && File.Exists(PathOf(file)))
                _files[file.Id] = file;
            else
                DeleteFolder(folder);
        }
    }

    private static void DeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* se borra al volver a abrir la app */ }
    }

    private long FreeSpace()
    {
        try { return new DriveInfo(_root).AvailableFreeSpace; }
        catch { return long.MaxValue; }
    }
}
