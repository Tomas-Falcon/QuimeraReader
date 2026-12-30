using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

public enum UploadStatus { Queued, Uploading, Processing, Done, Failed, Cancelled }

/// <summary>Un archivo que otra app compartió; el buzón se entera de cómo acaba su subida.</summary>
public sealed class SharedUploadFile(SharedFileInbox inbox, SharedFile file) : IBrowserFile
{
    public string Name => file.Name;
    public DateTimeOffset LastModified => file.ReceivedAt;
    public long Size => file.Size;
    public string ContentType => "application/octet-stream";

    public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) =>
        new FileStream(inbox.PathOf(file), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);

    internal void Finished(bool keep)
    {
        if (keep) inbox.Release(file.Id);
        else inbox.Remove(file.Id);
    }
}

/// <summary>El servidor rechazó el archivo y explicó por qué: ese motivo sí se enseña al usuario.</summary>
internal sealed class UploadRejectedException(string reason, HttpStatusCode status) : HttpRequestException(reason, null, status);

/// <summary>Un archivo en la cola de subida.</summary>
public sealed class UploadItem
{
    public int Id { get; init; }
    public string FileName { get; init; } = string.Empty;
    public long Size { get; init; }
    public long Sent { get; internal set; }
    public UploadStatus Status { get; internal set; }
    public string? Error { get; internal set; }

    public double Progress => Status is UploadStatus.Processing or UploadStatus.Done ? 1 : Size > 0 ? Math.Clamp((double)Sent / Size, 0, 1) : 0;
    public bool IsFinished => Status is UploadStatus.Done or UploadStatus.Failed or UploadStatus.Cancelled;

    // Origen del archivo: en la web, el índice dentro de la instantánea JS de la selección; en las apps, el IBrowserFile
    internal IBrowserFile? File { get; init; }
    internal string? WebSnapshot { get; init; }
    internal int WebIndex { get; init; }
    internal CancellationTokenSource Cancellation { get; } = new();
}

/// <summary>
/// Cola de subidas de la app (libros y audios). Vive lo mismo que la app, no lo que la biblioteca: se puede navegar
/// mientras sube, y el progreso se ve en cualquier pantalla (<c>UploadPanel</c>).
/// <list type="bullet">
/// <item>Web: el navegador sube el <c>File</c> con XMLHttpRequest, que informa del progreso real de red y no
/// tiene el límite de 25 s del HttpClient de la app (antes un archivo grande se cortaba).</item>
/// <item>Apps (MAUI/Escritorio): HttpClient propio sin límite de tiempo que manda el archivo en streaming y cuenta
/// los bytes enviados.</item>
/// </list>
/// </summary>
public sealed class UploadService : IAsyncDisposable
{
    public const string InputId = "qr-upload-input";
    public const long MaxFileSize = 1073741824; // el mismo límite que el servidor (1 GB)

    /// <summary>Valores de <see cref="UploadItem.Error"/> que el panel traduce (el resto ya es texto para el usuario).</summary>
    public const string UnsupportedError = "unsupported";
    public const string TooLargeError = "too-large";
    /// <summary>Un archivo compartido no llegó al servidor: sigue guardado y se reintenta.</summary>
    public const string WaitingError = "waiting";

    /// <summary>
    /// Formatos que se aceptan si el servidor no dice los suyos (uno antiguo o sin conexión): EPUB, los cómics del
    /// plugin incluido y los audios. El servidor decide al final; esto evita subir lo que rechazaría.
    /// </summary>
    public static readonly string[] DefaultExtensions = { ".epub", ".cbz", ".cbr", ".cb7", ".mp3", ".m4b", ".m4a", ".wav", ".ogg" };

    /// <summary>
    /// Formatos que acepta el selector: los que dice el servidor (EPUB, los de sus plugins y los audios) o, hasta
    /// saberlo, <see cref="DefaultExtensions"/>. Así un formato de plugin nuevo se sube sin una versión de las apps.
    /// </summary>
    public IReadOnlyList<string> Extensions { get; private set; } = DefaultExtensions;

    /// <summary>Los formatos para el usuario ("EPUB, CBZ, CBR…"), para el aviso de formato no admitido.</summary>
    public string ExtensionList => string.Join(", ", Extensions.Select(e => e.TrimStart('.').ToUpperInvariant()));

    private bool _extensionsLoaded;

    private readonly HttpClient _appHttp;
    private readonly IServerConfigService _config;
    private readonly IBookService _books;
    private readonly IJSRuntime _js;
    private readonly ILogger<UploadService> _logger;
    private readonly ITranslationService _translation;
    private readonly List<UploadItem> _items = new();
    private readonly object _gate = new();
    private IJSObjectReference? _module;
    private DotNetObjectReference<UploadService>? _selfRef;
    private HttpClient? _uploadHttp;
    private bool _running;
    private bool _disposed;
    private int _nextId;
    private int _uploadedInBatch;

    public UploadService(HttpClient appHttp, IServerConfigService config, IBookService books, IJSRuntime js, ILogger<UploadService> logger, ITranslationService translation)
    {
        _appHttp = appHttp;
        _config = config;
        _books = books;
        _js = js;
        _logger = logger;
        _translation = translation;
    }

    /// <summary>Cambió la cola o el progreso (para repintar el panel).</summary>
    public event Action? Changed;

    /// <summary>Se terminó una tanda: cuántos archivos se subieron bien (la biblioteca se recarga).</summary>
    public event Action<int>? BatchCompleted;

    /// <summary>Un archivo falló: nombre y motivo.</summary>
    public event Action<string, string>? ItemFailed;

    public IReadOnlyList<UploadItem> Items { get { lock (_gate) return _items.ToList(); } }
    public bool IsActive { get { lock (_gate) return _items.Any(i => !i.IsFinished); } }

    /// <summary>Progreso de la tanda en curso (0-1), por bytes.</summary>
    public double OverallProgress
    {
        get
        {
            lock (_gate)
            {
                var total = _items.Sum(i => i.Size);
                return total <= 0 ? 0 : _items.Sum(i => i.Progress * i.Size) / total;
            }
        }
    }

    public bool IsSupported(string fileName) =>
        Extensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase);

    /// <summary>Pide al servidor los formatos que acepta (una vez; si falla, se queda con los de siempre).</summary>
    public async Task LoadExtensionsAsync()
    {
        if (_extensionsLoaded) return;
        try
        {
            var fromServer = await _appHttp.GetFromJsonAsync<List<string>>("api/books/upload/formats");
            if (fromServer is { Count: > 0 })
            {
                Extensions = fromServer.Where(e => e.StartsWith('.')).Select(e => e.ToLowerInvariant()).Distinct().ToList();
                _extensionsLoaded = true;
                Changed?.Invoke();
            }
        }
        catch (Exception ex)
        {
            // Sin permiso (no es administrador), sin conexión o un servidor antiguo: valen los formatos de siempre
            _logger.LogDebug(ex, "[Upload] No se pudieron leer los formatos que acepta el servidor");
        }
    }

    /// <summary>Pone en cola lo que el usuario eligió en el selector y empieza a subir si no estaba ya.</summary>
    public async Task<IReadOnlyList<UploadItem>> EnqueueAsync(IReadOnlyList<IBrowserFile> files)
    {
        if (files.Count == 0) return Array.Empty<UploadItem>();
        string? snapshot = null;
        if (OperatingSystem.IsBrowser())
        {
            // Se guardan los File de esta selección antes de que el usuario elija otros con el mismo input
            _module ??= await _js.InvokeAsync<IJSObjectReference>("import", Helpers.AssetVersion.SharedModule("uploadInterop.js"));
            snapshot = await _module.InvokeAsync<string?>("snapshot", InputId);
            if (snapshot == null) throw new InvalidOperationException("No se pudieron leer los archivos elegidos.");
        }

        // Después de guardar la selección: si al abrir la app no se pudieron leer los formatos (aún sin sesión)
        await LoadExtensionsAsync();

        var rejected = new List<UploadItem>();
        var added = new List<UploadItem>();
        lock (_gate)
        {
            // Lo terminado de una tanda anterior ya se vio: se limpia al empezar otra
            if (!_running) { _items.RemoveAll(i => i.IsFinished); _uploadedInBatch = 0; }
            for (var index = 0; index < files.Count; index++)
            {
                var file = files[index];
                var item = new UploadItem
                {
                    Id = ++_nextId,
                    FileName = file.Name,
                    Size = file.Size,
                    File = snapshot == null ? file : null,
                    WebSnapshot = snapshot,
                    WebIndex = index,
                };
                if (!IsSupported(file.Name) || file.Size > MaxFileSize)
                {
                    item.Status = UploadStatus.Failed;
                    item.Error = file.Size > MaxFileSize ? TooLargeError : UnsupportedError;
                    rejected.Add(item);
                }
                _items.Add(item);
                added.Add(item);
            }
        }
        Changed?.Invoke();
        foreach (var item in rejected)
        {
            (item.File as SharedUploadFile)?.Finished(keep: false);
            ItemFailed?.Invoke(item.FileName, item.Error!);
        }
        StartWorker();
        return added;
    }

    public void Cancel(int id)
    {
        UploadItem? item;
        lock (_gate) item = _items.FirstOrDefault(i => i.Id == id);
        if (item == null || item.IsFinished) return;
        item.Cancellation.Cancel();
        if (item.Status == UploadStatus.Queued)
        {
            item.Status = UploadStatus.Cancelled;
            (item.File as SharedUploadFile)?.Finished(keep: _disposed);
        }
        Changed?.Invoke();
    }

    public void CancelAll()
    {
        foreach (var item in Items.Where(i => !i.IsFinished)) Cancel(item.Id);
    }

    /// <summary>Quita de la lista lo terminado (el panel se cierra si no queda nada).</summary>
    public void ClearFinished()
    {
        lock (_gate) _items.RemoveAll(i => i.IsFinished);
        Changed?.Invoke();
    }

    private void StartWorker()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
        }
        _ = RunAsync();
    }

    // De uno en uno: el servidor procesa cada libro al recibirlo (metadatos, portada) y así no compiten por la red
    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                UploadItem? next;
                lock (_gate)
                {
                    next = _items.FirstOrDefault(i => i.Status == UploadStatus.Queued);
                    if (next == null)
                    {
                        _running = false;
                        break;
                    }
                    next.Status = UploadStatus.Uploading;
                }
                Changed?.Invoke();
                await UploadOneAsync(next);
                Changed?.Invoke();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Upload] La cola de subidas se detuvo");
            lock (_gate) _running = false;
        }

        int uploaded;
        lock (_gate) { uploaded = _uploadedInBatch; _uploadedInBatch = 0; }
        if (uploaded > 0)
        {
            _books.InvalidateCache();
            BatchCompleted?.Invoke(uploaded);
        }
        Changed?.Invoke();
    }

    private async Task UploadOneAsync(UploadItem item)
    {
        var shared = item.File as SharedUploadFile;
        try
        {
            if (item.WebSnapshot != null) await UploadFromBrowserAsync(item);
            else await UploadFromAppAsync(item);
            item.Status = UploadStatus.Done;
            lock (_gate) _uploadedInBatch++;
            shared?.Finished(keep: false);
        }
        catch (OperationCanceledException) when (item.Cancellation.IsCancellationRequested)
        {
            item.Status = UploadStatus.Cancelled;
            // Al recargar la app (cambio de servidor) se cortan las subidas, pero nadie las ha cancelado
            shared?.Finished(keep: _disposed);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Upload] Falló la subida de {FileName}", item.FileName);
            item.Status = UploadStatus.Failed;
            var keep = shared != null && NeverArrived(ex);
            item.Error = keep ? WaitingError : ex is UploadRejectedException ? ex.Message : _translation.ReportError(ex);
            shared?.Finished(keep);
            ItemFailed?.Invoke(item.FileName, item.Error);
        }
    }

    // Se cortó la conexión, caducó la sesión o contestó el proxy de delante: el servidor no ha rechazado el archivo
    private static bool NeverArrived(Exception ex) => ex is HttpRequestException { StatusCode: { } status }
        ? status is HttpStatusCode.Unauthorized or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
        : ex is not (FileNotFoundException or DirectoryNotFoundException) && ServerReachability.IsConnectionFailure(ex);

    // ---- Web: XMLHttpRequest desde el navegador ----

    private async Task UploadFromBrowserAsync(UploadItem item)
    {
        _selfRef ??= DotNetObjectReference.Create(this);
        var url = new Uri(_appHttp.BaseAddress!, "api/Books/upload").ToString();
        using var registration = item.Cancellation.Token.Register(() => _ = _module!.InvokeVoidAsync("abort", item.Id).AsTask());
        var result = await _module!.InvokeAsync<WebUploadResult>("upload", item.WebSnapshot, item.WebIndex, url, _selfRef, item.Id);
        item.Cancellation.Token.ThrowIfCancellationRequested();
        if (result.Aborted) throw new OperationCanceledException(item.Cancellation.Token);
        if (result.Status == 401) AuthEvents.RaiseSessionExpired();
        if (result.Status is < 200 or >= 300) throw Failure(result.Status, result.Body);
    }

    private sealed record WebUploadResult(int Status, string? Body, bool Aborted);

    /// <summary>Progreso de red que informa el navegador (XMLHttpRequest.upload.onprogress).</summary>
    [JSInvokable]
    public void OnWebUploadProgress(int id, double loaded, double total, bool sent)
    {
        UploadItem? item;
        lock (_gate) item = _items.FirstOrDefault(i => i.Id == id);
        if (item == null || item.IsFinished) return;
        item.Sent = (long)loaded;
        // Todo enviado: el servidor está guardando el libro y leyendo sus metadatos
        if (sent) item.Status = UploadStatus.Processing;
        Changed?.Invoke();
    }

    // ---- Apps: HttpClient propio en streaming ----

    private async Task UploadFromAppAsync(UploadItem item)
    {
        var http = _uploadHttp ??= CreateUploadClient();
        await using var source = item.File!.OpenReadStream(MaxFileSize, item.Cancellation.Token);
        var lastReport = DateTime.MinValue;
        var progress = new ProgressStream(source, sent =>
        {
            item.Sent = sent;
            if (sent >= item.Size) item.Status = UploadStatus.Processing;
            // El panel no necesita más de ~5 repintados por segundo
            if ((DateTime.UtcNow - lastReport).TotalMilliseconds < 200 && sent < item.Size) return;
            lastReport = DateTime.UtcNow;
            Changed?.Invoke();
        });

        using var content = new MultipartFormDataContent();
        var fileContent = new StreamContent(progress, 81920);
        fileContent.Headers.ContentLength = item.Size;
        content.Add(fileContent, "file", item.FileName);

        using var response = await http.PostAsync("api/Books/upload", content, item.Cancellation.Token);
        if (!response.IsSuccessStatusCode)
            throw Failure((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    // Sin el límite de 25 s del cliente de la app: subir 500 MB por una VPN lleva minutos
    private HttpClient CreateUploadClient()
    {
        var baseAddress = _appHttp.BaseAddress ?? new Uri(_config.ServerUrl ?? "http://localhost/");
        return new HttpClient(new AuthHeaderHandler(() => _config.AuthToken, new HttpClientHandler()))
        {
            BaseAddress = baseAddress,
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    // Estado 0: el navegador no llegó al servidor
    private static HttpRequestException Failure(int status, string? body) =>
        status > 0 && ServerReason(body) is { } reason
            ? new UploadRejectedException(reason, (HttpStatusCode)status)
            : new HttpRequestException($"HTTP {status}", null, status > 0 ? (HttpStatusCode)status : null);

    private static string? ServerReason(string? body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error))
                    return error.GetString();
            }
            catch (JsonException)
            {
                // Texto plano (p. ej. un BadRequest con mensaje)
                if (body.Length <= 300 && !body.TrimStart().StartsWith('<')) return body.Trim('"');
            }
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        CancelAll();
        _uploadHttp?.Dispose();
        if (_module != null)
        {
            try { await _module.DisposeAsync(); } catch (JSDisconnectedException ignored) { ClientLog.Swallowed(ignored, "Soltar el módulo de subidas"); }
        }
        _selfRef?.Dispose();
    }

    /// <summary>Envuelve el archivo y cuenta los bytes que HttpClient va leyendo para mandarlos.</summary>
    private sealed class ProgressStream(Stream inner, Action<long> onProgress) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Report(inner.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Report(await inner.ReadAsync(buffer, cancellationToken));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Report(int read)
        {
            _read += read;
            onProgress(_read);
            return read;
        }
    }
}
