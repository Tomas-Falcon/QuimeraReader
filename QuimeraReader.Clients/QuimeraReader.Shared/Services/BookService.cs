using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using QuimeraReader.Shared.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

public interface IBookService
{
    Task<PaginatedResult<Book>> GetBooksAsync(int page = 1, int pageSize = 50, string? search = null, int[]? categoryIds = null, string? readingStatus = null, int? skip = null, int? take = null, bool? isAvailableOffline = null, string? sortBy = null, string? author = null, string? category = null);
    Task<Book?> GetBookAsync(int id);
    /// <summary>
    /// Para el lector: un libro descargado se abre enseguida aunque la conexión vaya mal (se espera al servidor solo un momento).
    /// </summary>
    Task<OpenedBook> GetBookForReadingAsync(int id);
    /// <summary>El libro está descargado en este dispositivo y se puede leer sin conexión.</summary>
    Task<bool> IsOnDeviceAsync(int id);
    /// <summary>Termina cuando ya se pueden consultar las descargas (al abrir la app tarda unos segundos).</summary>
    Task DownloadsReady { get; }
    Book? GetCachedBook(int id);
    List<Book>? GetCachedStatusBooks(string readingStatus);
    List<Book>? GetCachedRecommendations();
    IEnumerable<Category>? GetCachedCategories();
    Task<IEnumerable<Category>> GetCategoriesAsync(bool forceRefresh = false);
    Task<IEnumerable<Author>> GetAuthorsAsync(string? search = null, int offset = 0, int limit = 100);
    Task<string> GetSyncMapAsync(int id);
    Task<Book> UploadEpubAsync(Stream fileStream, string fileName);
    Task UpdatePositionAsync(int bookId, string? epubCfi = null, double? audioPosition = null, double? percentage = null, int? audioTrackNumber = null);
    Task<List<Book>> GetRecommendationsAsync(bool forceRefresh = false);
    Task DeleteEpubAsync(int bookId);
    Task DeleteBooksAsync(int[] ids);
    Task DeleteAudioAsync(int bookId);
    Task DeleteCategoriesAsync(int[] ids);
    Task DeleteAuthorsAsync(int[] ids);
    Task BulkUpdateStatusAsync(List<int> bookIds, string status);
    Task UpdateMetadataAsync(int bookId, UpdateMetadataRequest request);
    Task ToggleOfflineAvailabilityAsync(int bookId, bool isAvailable);
    Task CreateAnnotationAsync(int bookId, string cfiRange, string selectedText, string colorHex, string note);
    Task UpdateAnnotationAsync(int bookId, int annotationId, string colorHex, string note);
    Task DeleteAnnotationAsync(int bookId, int annotationId);
    Task<List<AnnotationDto>> GetAnnotationsAsync(int bookId);
    /// <summary>Crea la marca "Seguir escuchando aquí" (sustituye a la anterior del libro). null si no hay conexión.</summary>
    Task<AnnotationDto?> SetListenMarkerAsync(int bookId, string cfiRange, string selectedText, double audioPosition, int audioTrackNumber);
    Task<List<CoverSearchResult>> SearchCoversAsync(int bookId, string? title, string? author, string? provider);
    Task UpdateCoverAsync(int bookId, UpdateCoverRequest request);
    Task SaveEpubLocationsAsync(int bookId, string locationsJson);
    void InvalidateCache();
    void ClearAllCaches();
    string BaseAddress { get; }

    /// <summary>
    /// URL para recursos que carga el navegador/WebView directamente (img, audio, epub.js). Nunca lleva la credencial:
    /// en la web va la cookie y en las apps un proxy local añade la cabecera Authorization.
    /// </summary>
    string GetMediaUrl(string? url);

    /// <summary>Índice de páginas de un libro de imágenes (cómic): cuántas tiene y su sentido de lectura.</summary>
    Task<PageManifestDto?> GetPageManifestAsync(int bookId);
}

/// <summary>Un libro para abrirlo en el lector. FromDevice: el servidor no contestó a tiempo y su posición aún puede ser más nueva.</summary>
public sealed record OpenedBook(Book? Book, bool FromDevice);

public class BookService : IBookService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<BookService> _logger;
    private readonly INetworkStateService _networkState;
    private readonly IServiceProvider _serviceProvider;
    private readonly IServerConfigService _serverConfig;
    private readonly CachedReads _reads;
    private readonly PendingReadingSender _pending;

    private static readonly ConcurrentDictionary<int, Book> _bookCache = new();
    private static readonly ConcurrentDictionary<string, (PaginatedResult<Book> Result, DateTime Timestamp)> _queryCache = new();
    private static readonly ConcurrentDictionary<string, List<Book>> _statusRowCache = new();
    private static List<Category>? _categoriesCache;
    private static DateTime _categoriesCacheTime = DateTime.MinValue;
    private static List<Author>? _authorsCache;
    private static DateTime _authorsCacheTime = DateTime.MinValue;
    private static List<Book>? _recommendationsCache;
    private static DateTime _recommendationsCacheTime = DateTime.MinValue;

    public BookService(HttpClient httpClient, ILogger<BookService> logger, INetworkStateService networkState, IServiceProvider serviceProvider, IServerConfigService serverConfig, CachedReads reads, PendingReadingSender pending)
    {
        _reads = reads;
        _pending = pending;
        _httpClient = httpClient;
        _logger = logger;
        _networkState = networkState;
        _serviceProvider = serviceProvider;
        _serverConfig = serverConfig;
    }

    private ILocalBookRepository? GetLocalRepo() => _serviceProvider.GetService<ILocalBookRepository>();

    public Task DownloadsReady => GetLocalRepo()?.Ready ?? Task.CompletedTask;

    public string BaseAddress => _httpClient.BaseAddress?.ToString() ?? "";

    public async Task<PageManifestDto?> GetPageManifestAsync(int bookId) =>
        await _httpClient.GetFromJsonAsync<PageManifestDto>($"api/media/books/{bookId}/pages");

    public string GetMediaUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return string.Empty;

        var baseAddress = BaseAddress.TrimEnd('/');
        bool isAbsolute = url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || url.StartsWith("data:") || url.StartsWith("blob:");
        var resolved = isAbsolute ? url : $"{baseAddress}/{url.TrimStart('/')}";

        bool fromServer = baseAddress.Length > 0 && resolved.StartsWith(baseAddress + "/", StringComparison.OrdinalIgnoreCase);
        if (!fromServer) return resolved;

        // MAUI Android/Windows: los recursos del servidor se piden por una ruta del propio origen que el host intercepta
        // y reenvía con la cabecera Authorization. La credencial nunca va en la URL.
        if (_serverConfig.UseNativeMediaProxy)
        {
            return MediaProxy.PathPrefix + resolved.Substring(baseAddress.Length + 1);
        }

        // Desktop (Photino): el servidor local de loopback hace de proxy y añade el Bearer
        if (_serverConfig.UsesBearerToken && _serviceProvider.GetService<ILocalMediaServer>()?.GetRemoteUrl(resolved.Substring(baseAddress.Length + 1)) is string proxied)
        {
            return proxied;
        }

        // Web: la cookie de sesión acompaña a <img>, <audio> y epub.js
        return resolved;
    }

    public Book? GetCachedBook(int id) => _bookCache.TryGetValue(id, out var b) ? b : null;

    public List<Book>? GetCachedStatusBooks(string readingStatus) =>
        _statusRowCache.TryGetValue(readingStatus, out var list) ? list : null;

    public List<Book>? GetCachedRecommendations() => _recommendationsCache;

    public IEnumerable<Category>? GetCachedCategories() => _categoriesCache;

    /// <summary>Al cambiar de usuario: nada de lo cacheado (estado, progreso) le pertenece al nuevo.</summary>
    public void ClearAllCaches()
    {
        InvalidateCache();
        _bookCache.Clear();
        _categoriesCache = null;
        _authorsCache = null;
        _recommendationsCache = null;
        _reads.Clear();
        _serviceProvider.GetService<CoverDiskCache>()?.Clear();
        OfflineWarmup.Reset();
    }

    public void InvalidateCache()
    {
        _queryCache.Clear();
        _statusRowCache.Clear();
        _categoriesCacheTime = DateTime.MinValue;
        _authorsCacheTime = DateTime.MinValue;
        _recommendationsCacheTime = DateTime.MinValue;
    }

    private static void CacheBookItem(Book b)
    {
        if (b == null || b.Id <= 0) return;
        if (_bookCache.TryGetValue(b.Id, out var existing))
        {
            if (string.IsNullOrEmpty(b.EpubLocationsCache) && !string.IsNullOrEmpty(existing.EpubLocationsCache))
                b.EpubLocationsCache = existing.EpubLocationsCache;
            if (string.IsNullOrEmpty(b.SyncMapJson) && !string.IsNullOrEmpty(existing.SyncMapJson))
                b.SyncMapJson = existing.SyncMapJson;
            // Las listas no traen el formato: se conserva el del detalle
            b.Format ??= existing.Format;
            b.Reader ??= existing.Reader;
            if ((b.AudioTracks == null || !b.AudioTracks.Any()) && existing.AudioTracks != null && existing.AudioTracks.Any())
                b.AudioTracks = existing.AudioTracks;
        }
        _bookCache[b.Id] = b;
    }

    public async Task<PaginatedResult<Book>> GetBooksAsync(int page = 1, int pageSize = 50, string? search = null, int[]? categoryIds = null, string? readingStatus = null, int? skip = null, int? take = null, bool? isAvailableOffline = null, string? sortBy = null, string? author = null, string? category = null)
    {
        // "Leyendo", "Leídos" y las páginas de autor y género se guardan en el dispositivo para verlas sin conexión
        bool keep = string.IsNullOrWhiteSpace(search) && categoryIds is not { Length: > 0 }
            && (!string.IsNullOrWhiteSpace(readingStatus) || !string.IsNullOrWhiteSpace(author) || !string.IsNullOrWhiteSpace(category));

        Task<PaginatedResult<Book>> FromDevice() => GetDeviceBooksAsync(keep, page, pageSize, search, categoryIds, readingStatus, skip, take, sortBy, author, category);
        if (_networkState.IsOffline) return await FromDevice();

        string catsKey = categoryIds != null && categoryIds.Length > 0 ? string.Join(",", categoryIds) : "";
        string cacheKey = $"{page}|{pageSize}|{search ?? ""}|{catsKey}|{readingStatus ?? ""}|{skip}|{take}|{isAvailableOffline}|{sortBy}|{author}|{category}";

        if (_queryCache.TryGetValue(cacheKey, out var cached) && (DateTime.UtcNow - cached.Timestamp) < TimeSpan.FromSeconds(45))
        {
            return cached.Result;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var url = BooksUrl(page, pageSize, search, categoryIds, readingStatus, skip, take, isAvailableOffline, sortBy, author, category);
            PaginatedResult<Book>? response;
            if (keep)
            {
                (response, var stored) = await _reads.GetAsync<PaginatedResult<Book>>(url);
                if (stored) return await FromDevice();
            }
            else response = await _httpClient.GetFromJsonAsync<PaginatedResult<Book>>(url);
            sw.Stop();
            if (sw.ElapsedMilliseconds > 1500)
            {
                _logger.LogWarning("[BookService] Petición lenta ({ElapsedMs}ms): GET {Url}", sw.ElapsedMilliseconds, url);
            }

            var result = response ?? new PaginatedResult<Book> { Page = page, PageSize = pageSize, Total = 0, Data = [] };
            if (result.Data != null)
            {
                foreach (var b in result.Data)
                {
                    CacheBookItem(b);
                }
                // Solo las filas de portada (pageSize pequeño) alimentan la caché de filas; ReadCatalog pide 1000 y no debe contaminarla
                if (!string.IsNullOrWhiteSpace(readingStatus) && page == 1 && pageSize <= 25 && string.IsNullOrWhiteSpace(search) && string.IsNullOrWhiteSpace(author) && string.IsNullOrWhiteSpace(category))
                {
                    _statusRowCache[readingStatus] = result.Data.ToList();
                }
            }
            _queryCache[cacheKey] = (result, DateTime.UtcNow);
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "[BookService] Error tras {ElapsedMs}ms en GET api/Books (Status={Status}, Skip={Skip}). Usando caché/local.", sw.ElapsedMilliseconds, readingStatus, skip);

            return await FromDevice();
        }
    }

    private static string BooksUrl(int page, int pageSize, string? search, int[]? categoryIds, string? readingStatus, int? skip, int? take, bool? isAvailableOffline, string? sortBy, string? author, string? category)
    {
        var url = $"api/Books?page={page}&pageSize={pageSize}";
        if (skip.HasValue) url += $"&skip={skip.Value}";
        if (take.HasValue) url += $"&take={take.Value}";
        if (!string.IsNullOrWhiteSpace(search)) url += $"&search={Uri.EscapeDataString(search)}";
        foreach (var cid in categoryIds ?? []) url += $"&categoryIds={cid}";
        if (!string.IsNullOrWhiteSpace(readingStatus)) url += $"&readingStatus={readingStatus}";
        if (isAvailableOffline.HasValue) url += $"&isAvailableOffline={isAvailableOffline.Value.ToString().ToLowerInvariant()}";
        if (!string.IsNullOrWhiteSpace(sortBy)) url += $"&sortBy={Uri.EscapeDataString(sortBy)}";
        if (!string.IsNullOrWhiteSpace(author)) url += $"&author={Uri.EscapeDataString(author)}";
        if (!string.IsNullOrWhiteSpace(category)) url += $"&category={Uri.EscapeDataString(category)}";
        return url;
    }

    /// <summary>Tamaño con el que se piden todos los libros de un estado ("Leídos").</summary>
    public const int FullStatusPageSize = 1000;

    /// <summary>
    /// La misma consulta sin servidor. La lista entera se arma cada vez (guardado + descargado) y de ahí sale la página
    /// pedida: así "cargar más" nunca repite libros.
    /// </summary>
    private async Task<PaginatedResult<Book>> GetDeviceBooksAsync(bool keep, int page, int pageSize, string? search, int[]? categoryIds, string? readingStatus, int? skip, int? take, string? sortBy, string? author, string? category)
    {
        PaginatedResult<Book>? stored = null;
        if (keep)
        {
            int? first = skip.HasValue ? 0 : null;
            stored = await _reads.GetStoredAsync<PaginatedResult<Book>>(BooksUrl(1, pageSize, null, null, readingStatus, first, take, null, sortBy, author, category))
                ?? await _reads.GetStoredAsync<PaginatedResult<Book>>(BooksUrl(1, pageSize, null, null, readingStatus, first, take, null, null, author, category));
            // La lista completa del estado (la de "Leídos", que se guarda al sincronizar) si esta fila no se llegó a ver
            if (stored == null && !string.IsNullOrWhiteSpace(readingStatus) && string.IsNullOrWhiteSpace(author) && string.IsNullOrWhiteSpace(category))
                stored = await _reads.GetStoredAsync<PaginatedResult<Book>>(BooksUrl(1, FullStatusPageSize, null, null, readingStatus, null, null, null, null, null, null));
        }
        foreach (var b in stored?.Data ?? []) _pending.WithPending(b);

        // Recién abierta la app la base local tarda: si hay una lista guardada se enseña ya y las descargas se suman
        // cuando está lista (ver DownloadsReady)
        List<Book> local = new();
        try { if ((stored == null || DownloadsReady.IsCompleted) && GetLocalRepo() is { } repo) local = await repo.GetOfflineBooksAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "[BookService] No se pudieron leer los libros descargados"); }

        List<string>? categoryNames = null;
        if (categoryIds is { Length: > 0 })
            categoryNames = (await GetCategoriesAsync()).Where(c => categoryIds.Contains(c.Id)).Select(c => c.Name).ToList();

        var books = OfflineCatalog.Merge(stored?.Data ?? [], local, b => OfflineCatalog.Matches(b, search, readingStatus, author, category, categoryNames));
        if (sortBy == "Title") books = books.OrderBy(b => b.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        else if (sortBy == "Author") books = books.OrderBy(b => b.Authors.FirstOrDefault(), StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var b in books) CacheBookItem(b);

        return new PaginatedResult<Book>
        {
            Page = page,
            PageSize = pageSize,
            Total = books.Count,
            Data = books.Skip(skip ?? ((page - 1) * pageSize)).Take(take ?? pageSize).ToArray(),
            ServerUnreachable = true
        };
    }

    public async Task<Book?> GetBookAsync(int id) =>
        (_networkState.IsOffline ? null : await FetchBookAsync(id)) ?? await GetDeviceBookAsync(id);

    /// <summary>El libro según el servidor (con lo leído aquí que aún no sabe), o null si no contesta.</summary>
    private async Task<Book?> FetchBookAsync(int id)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var (book, stored) = await _reads.GetAsync<Book>($"api/Books/{id}");
            if (stored || book == null) return null;
            if (sw.ElapsedMilliseconds > 1500)
            {
                _logger.LogWarning("[BookService] Petición lenta ({ElapsedMs}ms): GET api/Books/{BookId}", sw.ElapsedMilliseconds, id);
            }
            book = _pending.WithPending(book);
            CacheBookItem(book);
            return book;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] Error tras {ElapsedMs}ms obteniendo libro ID: {BookId}. Usando versión en caché/local.", sw.ElapsedMilliseconds, id);
            return null;
        }
    }

    private async Task<Book?> GetDeviceBookAsync(int id)
    {
        if (await GetDownloadedBookAsync(id) is { } downloaded)
        {
            CacheBookItem(downloaded);
            return downloaded;
        }
        // Las listas no traen el formato: si solo se vio en una, el detalle guardado es más completo
        var cached = GetCachedBook(id);
        if (cached?.Format != null) return cached;
        if (await _reads.GetStoredAsync<Book>($"api/Books/{id}") is not { } stored) return cached;
        stored = _pending.WithPending(stored);
        CacheBookItem(stored);
        return stored;
    }

    private async Task<Book?> GetDownloadedBookAsync(int id)
    {
        if (GetLocalRepo() is not { } repo) return null;
        try
        {
            return await repo.GetBookByIdAsync(id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] No se pudo leer la copia local del libro {BookId}", id);
            return null;
        }
    }

    public async Task<bool> IsOnDeviceAsync(int id) => await GetDownloadedBookAsync(id) is { } book && await HasReadableCopyAsync(book);

    private async Task<bool> HasReadableCopyAsync(Book book)
    {
        if (book.IsPageBook) return _serviceProvider.GetService<IOfflinePageStore>() is { } pages && await pages.GetAsync(book.Id) != null;
        // En la web la copia está en IndexedDB y la ruta es solo un marcador
        static bool Exists(string? path) => !string.IsNullOrEmpty(path) && (OperatingSystem.IsBrowser() || File.Exists(path));
        return Exists(book.LocalEpubPath) || Exists(book.LocalAudioPath);
    }

    // Lo que se espera al servidor antes de abrir un libro que ya está en el dispositivo
    private static readonly TimeSpan OpenPatience = TimeSpan.FromMilliseconds(1200);

    public async Task<OpenedBook> GetBookForReadingAsync(int id)
    {
        var downloaded = await GetDownloadedBookAsync(id);
        if (downloaded == null || !await HasReadableCopyAsync(downloaded)) return new OpenedBook(await GetBookAsync(id), false);

        Book? book = null;
        if (!_networkState.IsOffline)
        {
            var fetch = FetchBookAsync(id);
            await Task.WhenAny(fetch, Task.Delay(OpenPatience));
            if (fetch.IsCompleted) book = await fetch;
        }
        if (book == null)
        {
            CacheBookItem(downloaded);
            return new OpenedBook(downloaded, true);
        }

        // Leído aquí después que en el servidor (sin conexión, aún sin sincronizar): se sigue por lo de aquí
        if (downloaded.LastReadAt is { } here && (book.LastReadAt is not { } there || ReadingContinuity.AsUtc(here) > ReadingContinuity.AsUtc(there)))
        {
            book.CurrentEpubCfi = downloaded.CurrentEpubCfi;
            book.PercentageCompleted = downloaded.PercentageCompleted;
            book.CurrentAudioPosition = downloaded.CurrentAudioPosition;
            book.CurrentAudioTrackNumber = downloaded.CurrentAudioTrackNumber;
            book.LastReadAt = downloaded.LastReadAt;
        }
        return new OpenedBook(book, false);
    }

    public async Task<IEnumerable<Category>> GetCategoriesAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && _categoriesCache != null && (DateTime.UtcNow - _categoriesCacheTime) < TimeSpan.FromMinutes(3))
        {
            return _categoriesCache;
        }

        try
        {
            var (list, stored) = await _reads.GetAsync<List<Category>>("api/Books/categories");
            if (list is { Count: > 0 })
            {
                _categoriesCache = list;
                if (!stored) _categoriesCacheTime = DateTime.UtcNow;
                return list;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] Error obteniendo categorías del servidor. Usando caché/local.");
        }

        if (_categoriesCache != null && _categoriesCache.Count > 0)
        {
            return _categoriesCache;
        }

        // Fallback desde libros en caché o SQLite local
        var localRepo = GetLocalRepo();
        if (localRepo != null)
        {
            try
            {
                var offlineBooks = await localRepo.GetOfflineBooksAsync();
                var localCats = offlineBooks
                    .SelectMany(b => b.Categories ?? Enumerable.Empty<string>(), (b, c) => new { Book = b, Cat = c })
                    .Where(x => !string.IsNullOrWhiteSpace(x.Cat))
                    .GroupBy(x => x.Cat)
                    .Select((g, idx) => new Category
                    {
                        Id = idx + 1,
                        Name = g.Key,
                        BookCount = g.Count(),
                        SampleCoverUrl = g.Select(x => x.Book.CoverUrl).FirstOrDefault()
                    })
                    .OrderBy(c => c.Name)
                    .ToList();
                if (localCats.Count > 0) return localCats;
            }
            catch (Exception ignored) { ClientLog.Swallowed(ignored, "Categorías de los libros descargados"); }
        }

        return _categoriesCache ?? Enumerable.Empty<Category>();
    }

    public async Task<IEnumerable<Author>> GetAuthorsAsync(string? search = null, int offset = 0, int limit = 100)
    {
        // Sin búsqueda, la primera página se cachea unos minutos (es lo que se ve al entrar en Autores)
        bool cacheable = string.IsNullOrWhiteSpace(search) && offset == 0;
        if (cacheable && _authorsCache != null && _authorsCache.Count == limit && (DateTime.UtcNow - _authorsCacheTime) < TimeSpan.FromMinutes(3))
        {
            return _authorsCache;
        }

        // La búsqueda se hace en el servidor: hay decenas de miles de autores y no caben en el cliente
        var url = $"api/Books/authors?offset={offset}&limit={limit}";
        List<Author>? stored = null;
        try
        {
            if (string.IsNullOrWhiteSpace(search))
            {
                var (list, fromDevice) = await _reads.GetAsync<List<Author>>(url);
                if (!fromDevice)
                {
                    if (cacheable)
                    {
                        _authorsCache = list;
                        _authorsCacheTime = DateTime.UtcNow;
                    }
                    return list ?? new List<Author>();
                }
                stored = list;
            }
            else
            {
                return await _httpClient.GetFromJsonAsync<List<Author>>($"{url}&search={Uri.EscapeDataString(search.Trim())}") ?? new List<Author>();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] Error obteniendo autores. Usando lo guardado.");
        }

        if (offset > 0) return stored ?? Enumerable.Empty<Author>();
        stored ??= await _reads.GetStoredAsync<List<Author>>(url) ?? new List<Author>();
        // Sin servidor: los guardados y los de los libros descargados (con Id negativo, que no choca con los reales)
        var known = stored.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<Book> downloaded = new();
        try { if (DownloadsReady.IsCompleted && GetLocalRepo() is { } repo) downloaded = await repo.GetOfflineBooksAsync(); } catch (Exception ignored) { ClientLog.Swallowed(ignored, "Autores de los libros descargados"); }
        var local = downloaded.SelectMany(b => b.Authors, (b, name) => (Book: b, Name: name))
            .Where(x => !string.IsNullOrWhiteSpace(x.Name) && !known.Contains(x.Name))
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select((g, i) => new Author { Id = -(i + 1), Name = g.Key, BookCount = g.Count(), SampleCoverUrl = g.First().Book.CoverUrl });
        return stored.Concat(local)
            .Where(a => string.IsNullOrWhiteSpace(search) || a.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<string> GetSyncMapAsync(int id)
    {
        try 
        {
            if (_networkState.IsOffline)
            {
                var localRepo = GetLocalRepo();
                if (localRepo != null)
                {
                    var localBook = await localRepo.GetBookByIdAsync(id);
                    if (!string.IsNullOrEmpty(localBook?.SyncMapJson))
                    {
                        return localBook.SyncMapJson;
                    }
                }
                return string.Empty;
            }
            using var resp = await _httpClient.GetAsync($"api/Books/{id}/syncmap");
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound || resp.StatusCode == System.Net.HttpStatusCode.NoContent)
            {
                // El libro no tiene SyncMap (sin audio o sin alinear): no es un error
                return string.Empty;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] SyncMap no encontrado o error para libro ID: {BookId}", id);
            var localRepo = GetLocalRepo();
            if (localRepo != null)
            {
                try
                {
                    var localBook = await localRepo.GetBookByIdAsync(id);
                    if (!string.IsNullOrEmpty(localBook?.SyncMapJson))
                    {
                        return localBook.SyncMapJson;
                    }
                }
                catch (Exception ignored) { ClientLog.Swallowed(ignored, "Leer el mapa de sincronización local"); }
            }
            return string.Empty;
        }
    }

    public async Task<Book> UploadEpubAsync(Stream fileStream, string fileName)
    {
        try
        {
            _logger.LogInformation("[BookService] Subiendo nuevo libro EPUB: {FileName}", fileName);
            using var content = new MultipartFormDataContent();
            using var streamContent = new StreamContent(fileStream);
            content.Add(streamContent, "file", fileName);

            var response = await _httpClient.PostAsync("api/Books/upload", content);
            response.EnsureSuccessStatusCode();

            return await response.Content.ReadFromJsonAsync<Book>() ?? throw new InvalidOperationException("Respuesta inválida del servidor");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BookService] Error subiendo libro: {FileName}", fileName);
            throw;
        }
    }

    public async Task UpdatePositionAsync(int bookId, string? epubCfi = null, double? audioPosition = null, double? percentage = null, int? audioTrackNumber = null)
    {
        // Hora del cambio, no la de llegada: si un guardado anterior llega tarde, el servidor lo descarta en vez de pisar el nuevo
        var readAt = DateTime.UtcNow;
        if (_bookCache.TryGetValue(bookId, out var cached))
        {
            if (!string.IsNullOrEmpty(epubCfi)) cached.CurrentEpubCfi = epubCfi;
            if (audioPosition.HasValue) cached.CurrentAudioPosition = audioPosition.Value;
            if (percentage.HasValue) cached.PercentageCompleted = percentage.Value;
            if (audioTrackNumber.HasValue) cached.CurrentAudioTrackNumber = audioTrackNumber.Value;
            cached.LastReadAt = DateTime.UtcNow;
        }
        _queryCache.Clear();
        _statusRowCache.Clear();

        try
        {
            var localRepo = GetLocalRepo();
            if (localRepo != null)
            {
                try
                {
                    await localRepo.UpdateProgressAsync(bookId, epubCfi ?? "", audioPosition, percentage, audioTrackNumber);
                }
                catch (Exception ignored) { ClientLog.Swallowed(ignored, "Guardar el progreso en local"); }
            }

            var request = new UpdatePositionRequest { CurrentEpubCfi = epubCfi, CurrentAudioPosition = audioPosition, PercentageCompleted = percentage, CurrentAudioTrackNumber = audioTrackNumber, ReadAt = readAt };
            // Primero a la lista de pendientes (en disco): si se va la conexión o se cierra la app no se pierde, también
            // en los libros que se leen sin haberlos descargado
            await _pending.SavePositionAsync(bookId, request, sendNow: !_networkState.IsOffline);
        }
        catch (Exception ex)
        { 
            _logger.LogError(ex, "[BookService] Error actualizando posición para libro ID: {BookId}. Guardado localmente.", bookId);
        }
    }

    public async Task<List<Book>> GetRecommendationsAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && _recommendationsCache != null && (DateTime.UtcNow - _recommendationsCacheTime) < TimeSpan.FromMinutes(3))
        {
            return _recommendationsCache;
        }

        try
        {
            var (results, stored) = await _reads.GetAsync<List<Book>>("api/Books/recommendations");
            if (results is { Count: > 0 })
            {
                foreach (var b in results) CacheBookItem(b);
                _recommendationsCache = results;
                if (!stored) _recommendationsCacheTime = DateTime.UtcNow;
            }
            return results ?? new List<Book>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] Error obteniendo recomendaciones.");
        }
        return _recommendationsCache ?? new List<Book>();
    }

    public async Task DeleteBooksAsync(int[] ids)
    {
        var queryString = string.Join("&", ids.Select(id => $"ids={id}"));
        var response = await _httpClient.DeleteAsync($"api/Books?{queryString}");
        response.EnsureSuccessStatusCode();
        foreach (var id in ids) _bookCache.TryRemove(id, out _);
        InvalidateCache();
    }

    public async Task DeleteEpubAsync(int bookId)
    {
        try
        {
            _logger.LogInformation("[BookService] Solicitando eliminar EPUB del libro ID: {BookId}", bookId);
            var response = await _httpClient.DeleteAsync($"api/Books/{bookId}/epub");
            response.EnsureSuccessStatusCode();
            InvalidateCache();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BookService] Error eliminando EPUB del libro ID: {BookId}", bookId);
            throw;
        }
    }

    public async Task DeleteCategoriesAsync(int[] ids)
    {
        var queryString = string.Join("&", ids.Select(id => $"ids={id}"));
        await _httpClient.DeleteAsync($"api/Books/categories?{queryString}");
        InvalidateCache();
    }

    public async Task DeleteAuthorsAsync(int[] ids)
    {
        var queryString = string.Join("&", ids.Select(id => $"ids={id}"));
        await _httpClient.DeleteAsync($"api/Books/authors?{queryString}");
        InvalidateCache();
    }

    public async Task DeleteAudioAsync(int bookId)
    {
        try
        {
            _logger.LogInformation("[BookService] Solicitando eliminar Audio del libro ID: {BookId}", bookId);
            var response = await _httpClient.DeleteAsync($"api/Books/{bookId}/audio");
            response.EnsureSuccessStatusCode();
            InvalidateCache();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BookService] Error eliminando Audio del libro ID: {BookId}", bookId);
            throw;
        }
    }

    public async Task BulkUpdateStatusAsync(List<int> bookIds, string status)
    {
        var request = new BulkStatusUpdateRequest { BookIds = bookIds, Status = status };
        var response = await _httpClient.PutAsJsonAsync("api/Books/bulk/status", request);
        response.EnsureSuccessStatusCode();
        InvalidateCache();
    }

    public async Task ToggleOfflineAvailabilityAsync(int bookId, bool isAvailable)
    {
        var response = await _httpClient.PutAsync($"api/Books/{bookId}/offline?isAvailable={isAvailable}", null);
        response.EnsureSuccessStatusCode();
        if (_bookCache.TryGetValue(bookId, out var cached)) cached.IsAvailableOffline = isAvailable;
        InvalidateCache();
    }

    public async Task CreateAnnotationAsync(int bookId, string cfiRange, string selectedText, string colorHex, string note)
    {
        try
        {
            if (_networkState.IsOffline)
            {
                var localRepo = GetLocalRepo();
                if (localRepo != null) 
                {
                    await localRepo.QueueAnnotationAsync(bookId, cfiRange, selectedText, colorHex, note);
                    return;
                }
            }

            var payload = new { CfiRange = cfiRange, SelectedText = selectedText, ColorHex = colorHex, Note = note };
            var response = await _httpClient.PostAsJsonAsync($"api/Books/{bookId}/annotations", payload);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] Error creating annotation online. Queueing locally.");
            var localRepo = GetLocalRepo();
            if (localRepo != null) 
            {
                await localRepo.QueueAnnotationAsync(bookId, cfiRange, selectedText, colorHex, note);
            }
        }
    }

    public async Task<AnnotationDto?> SetListenMarkerAsync(int bookId, string cfiRange, string selectedText, double audioPosition, int audioTrackNumber)
    {
        // Sin conexión no se crea: la posición de audio ya se guardó en local con UpdatePositionAsync
        if (_networkState.IsOffline) return null;
        try
        {
            var payload = new
            {
                CfiRange = cfiRange,
                SelectedText = selectedText,
                Kind = AnnotationDto.ListenKind,
                AudioPosition = audioPosition,
                AudioTrackNumber = audioTrackNumber
            };
            var response = await _httpClient.PostAsJsonAsync($"api/Books/{bookId}/annotations", payload);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<AnnotationDto>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] No se pudo crear la marca de audio del libro {BookId}", bookId);
            return null;
        }
    }

    public async Task<List<AnnotationDto>> GetAnnotationsAsync(int bookId)
    {
        try
        {
            if (_networkState.IsOffline)
            {
                var localRepo = GetLocalRepo();
                if (localRepo != null) 
                {
                    return await localRepo.GetAnnotationsAsync(bookId);
                }
            }
            _logger.LogInformation("[BookService] Obteniendo anotaciones del libro ID: {BookId}", bookId);
            var list = await _httpClient.GetFromJsonAsync<List<AnnotationDto>>($"api/Books/{bookId}/annotations") ?? new();
            var repo = GetLocalRepo();
            if (repo != null)
            {
                try { await repo.SyncAnnotationsAsync(bookId, list); } catch (Exception ignored) { ClientLog.Swallowed(ignored, "Guardar las anotaciones en local"); }
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] Error obteniendo anotaciones del libro ID: {BookId}. Intentando recuperar versión local.", bookId);
            var localRepo = GetLocalRepo();
            if (localRepo != null) 
            {
                try { return await localRepo.GetAnnotationsAsync(bookId); } catch (Exception ignored) { ClientLog.Swallowed(ignored, "Leer las anotaciones locales"); }
            }
            return new();
        }
    }

    public async Task UpdateAnnotationAsync(int bookId, int annotationId, string colorHex, string note)
    {
        try
        {
            if (_networkState.IsOffline || annotationId <= 0)
            {
                var localRepo = GetLocalRepo();
                if (localRepo != null)
                {
                    var anns = await localRepo.GetAnnotationsAsync(bookId);
                    var target = anns.FirstOrDefault(a => a.Id == annotationId);
                    if (target != null)
                    {
                        target.ColorHex = colorHex;
                        target.Note = note;
                        await localRepo.SyncAnnotationsAsync(bookId, anns);
                        await localRepo.QueueAnnotationAsync(bookId, target.CfiRange, target.SelectedText, colorHex, note);
                    }
                }
                return;
            }

            _logger.LogInformation("[BookService] Actualizando anotación {AnnotationId} del libro {BookId}", annotationId, bookId);
            var payload = new { colorHex, note };
            var response = await _httpClient.PutAsJsonAsync($"api/Books/{bookId}/annotations/{annotationId}", payload);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] Error actualizando anotación online. Guardando localmente.");
            var localRepo = GetLocalRepo();
            if (localRepo != null)
            {
                var anns = await localRepo.GetAnnotationsAsync(bookId);
                var target = anns.FirstOrDefault(a => a.Id == annotationId);
                if (target != null)
                {
                    target.ColorHex = colorHex;
                    target.Note = note;
                    await localRepo.SyncAnnotationsAsync(bookId, anns);
                }
            }
        }
    }

    public async Task DeleteAnnotationAsync(int bookId, int annotationId)
    {
        try
        {
            if (_networkState.IsOffline || annotationId <= 0)
            {
                var localRepo = GetLocalRepo();
                if (localRepo != null)
                {
                    var anns = await localRepo.GetAnnotationsAsync(bookId);
                    var target = anns.FirstOrDefault(a => a.Id == annotationId);
                    if (target != null)
                    {
                        anns.Remove(target);
                        await localRepo.SyncAnnotationsAsync(bookId, anns);
                    }
                    var queued = await localRepo.GetQueuedAnnotationsAsync();
                    var qMatch = queued.FirstOrDefault(q => q.BookId == bookId && q.CfiRange == target?.CfiRange);
                    if (qMatch != null)
                    {
                        await localRepo.RemoveQueuedAnnotationAsync(qMatch.Id);
                    }
                }
                return;
            }

            _logger.LogInformation("[BookService] Eliminando anotación {AnnotationId} del libro {BookId}", annotationId, bookId);
            var response = await _httpClient.DeleteAsync($"api/Books/{bookId}/annotations/{annotationId}");
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BookService] Error eliminando anotación online. Eliminando localmente.");
            var localRepo = GetLocalRepo();
            if (localRepo != null)
            {
                var anns = await localRepo.GetAnnotationsAsync(bookId);
                anns.RemoveAll(a => a.Id == annotationId);
                await localRepo.SyncAnnotationsAsync(bookId, anns);
            }
        }
    }

    public async Task UpdateMetadataAsync(int bookId, UpdateMetadataRequest request)
    {
        var response = await _httpClient.PutAsJsonAsync($"api/Books/{bookId}/metadata", request);
        response.EnsureSuccessStatusCode();
        InvalidateCache();
    }

    public async Task<List<CoverSearchResult>> SearchCoversAsync(int bookId, string? title, string? author, string? provider)
    {
        var url = $"api/Books/{bookId}/cover/search?title={Uri.EscapeDataString(title ?? "")}&author={Uri.EscapeDataString(author ?? "")}";
        if (!string.IsNullOrEmpty(provider)) url += $"&provider={Uri.EscapeDataString(provider)}";
        return await _httpClient.GetFromJsonAsync<List<CoverSearchResult>>(url) ?? new List<CoverSearchResult>();
    }

    public async Task UpdateCoverAsync(int bookId, UpdateCoverRequest request)
    {
        var response = await _httpClient.PutAsJsonAsync($"api/Books/{bookId}/cover", request);
        response.EnsureSuccessStatusCode();
        InvalidateCache();
    }

    public async Task SaveEpubLocationsAsync(int bookId, string locationsJson)
    {
        if (_bookCache.TryGetValue(bookId, out var cached))
        {
            cached.EpubLocationsCache = locationsJson;
        }
        var localRepo = GetLocalRepo();
        if (localRepo != null)
        {
            try
            {
                var localBook = await localRepo.GetBookByIdAsync(bookId);
                if (localBook != null)
                {
                    localBook.EpubLocationsCache = locationsJson;
                    await localRepo.SaveBookAsync(localBook);
                }
            }
            catch (Exception ignored) { ClientLog.Swallowed(ignored, "Guardar las posiciones del EPUB en local"); }
        }

        if (_networkState.IsOffline) return;

        try
        {
            using var response = await _httpClient.PostAsJsonAsync($"api/Books/{bookId}/epub-locations", locationsJson);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            // Solo ahorra calcular las páginas la próxima vez: no es motivo para un error en el lector
            _logger.LogWarning(ex, "[BookService] No se pudieron guardar las páginas calculadas del libro {BookId}", bookId);
        }
    }
}
