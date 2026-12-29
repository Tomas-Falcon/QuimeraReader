using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using QuimeraReader.Clients.Common;
using QuimeraReader.Shared.Components.Reader;
using QuimeraReader.Shared.Models;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Shared.Components;

/// <summary>Estado, apertura del libro y cierre del lector.</summary>
public partial class ReaderPlayer
{
    /// <summary>El libro que ya pidió la página, para no pedirlo dos veces al abrir.</summary>
    [Parameter]
    public QuimeraReader.Shared.Services.OpenedBook? Opened { get; set; }

    [Parameter]
    public int BookId { get; set; }

    // "Volver a leer": abrir desde la primera página sin tocar el estado ni la posición guardada
    // (el libro solo pasa a "Leyendo" si se pasa de página)
    [Parameter]
    public bool FromStart { get; set; }

    [Inject]
    public NavigationManager NavManager { get; set; } = default!;

    public Book? Book { get; set; }

    private string? StartCfi => FromStart ? null : Book?.CurrentEpubCfi;

    // Posición guardada al abrir el lector, para poder deshacer una relectura iniciada sin querer
    private (string? Cfi, double? Percentage, double? Audio, int? Track) _positionAtOpen;

    private bool _isLoading = true;
    private bool _showAudiobookMode = false;
    private bool _isNavigationLocked = false;
    private bool _isImmersiveMode = false;
    private bool _pageMovedSinceAudioSync = false;

    private ElementReference _audioElement;
    private IJSObjectReference? _jsModule;
    private DotNetObjectReference<ReaderPlayer>? _dotNetRef;
    private double _currentTime = 0;
    private int _currentPage = 0;
    private int _totalPages = 0;
    // Página dentro del capítulo actual: a diferencia de _currentPage (bloques de "locations"), cambia en cada pantalla
    private int _chapterPage = 0;
    private int _chapterPages = 0;
    // Abrir no es leer: solo se guarda progreso cuando en esta sesión se pasó de página o sonó el audio
    private bool _hasReadThisSession = false;

    // ---------- Carga ----------
    // Mientras llegan los datos: portada (su URL solo depende del id) y título si el libro ya estaba en caché
    private string _coverPreviewUrl = "";
    private string? _titlePreview;
    private bool _epubDisplayed = false;
    private string? _epubLoadError;
    private bool _epubDownloading;       // no hay copia en el dispositivo: se baja del servidor
    private bool _epubNeedsConnection;   // no hay copia ni conexión
    private bool _openingEpub;

    private async Task RetryEpubAsync()
    {
        if (_openingEpub || _epubDisplayed || Book == null) return;
        _epubLoadError = null;
        StateHasChanged();
        if (_epubJsModule != null) await _epubJsModule.InvokeVoidAsync("destroyEpub");
        await OpenEpubAsync(retry: true);
        StateHasChanged();
    }

    [JSInvokable]
    public async Task OnEpubDisplayed()
    {
        _epubDisplayed = true;
        StateHasChanged();
        // Velocidad de lectura del usuario (para "quedan X min del capítulo"); sin conexión se usa la última conocida
        _ = LoadReadingStatsAsync();
        if (_checkRemoteWhenPossible) _ = CheckRemotePositionAsync();
        // El índice se carga ya: el pie y la franja inmersiva muestran el capítulo actual
        await LoadTocAsync();
    }

    [JSInvokable]
    public void OnEpubLoadFailed(string message)
    {
        Logger.LogWarning("[Reader] No se pudo abrir el EPUB del libro {BookId}: {Message}", BookId, message);
        _epubLoadError = string.IsNullOrWhiteSpace(message) ? "error" : message;
        StateHasChanged();
    }

    // Arranca la descarga del EPUB en paralelo a GET api/Books/{id}, si no hay copia local
    private async Task StartEpubPrefetchAsync(Book? cached)
    {
        try
        {
            if (cached != null && (!cached.HasEpub || !string.IsNullOrEmpty(cached.LocalEpubPath))) return;
            var local = await TryGetLocalFileUrlAsync("epub");
            if (!string.IsNullOrEmpty(local)) return;
            _epubJsModule ??= await JS.InvokeAsync<IJSObjectReference>("import", QuimeraReader.Shared.Helpers.AssetVersion.SharedModule("epubInterop.js"));
            await _epubJsModule.InvokeVoidAsync("prefetchEpub", BookService.GetMediaUrl($"api/media/books/{BookId}/file.epub"));
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[Reader] Sin descarga anticipada del EPUB {BookId}", BookId);
        }
    }

    private int _currentTrackNumber = 1;
    private bool _showPlaylist = false;
    private bool _showAppearanceMenu = false;
    private string _currentTheme = "dark";
    private int _fontSize = 100;
    // "original" (la del libro), "serif", "classic" o "sans"
    private string _fontFamily = "original";
    private static readonly string[] FontFamilies = { "original", "serif", "classic", "sans" };
    private ReaderLayoutPrefs _layoutPrefs = new();
    private double _displayPercentage = 0;
    private bool _isDraggingProgress = false;
    private System.Threading.CancellationTokenSource? _sliderDebounceCts;

    // La copia offline es opcional: si la base local falla (p. ej. esquema roto) se sigue leyendo desde el servidor
    private async Task<string?> TryGetLocalFileUrlAsync(string fileType)
    {
        var localRepo = ServiceProvider.GetService(typeof(QuimeraReader.Shared.Interfaces.ILocalBookRepository)) as QuimeraReader.Shared.Interfaces.ILocalBookRepository;
        if (localRepo == null) return null;
        try
        {
            return await localRepo.GetBookFileUrlAsync(BookId, fileType);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[Reader] No se pudo consultar la copia local ({FileType}) del libro {BookId}", fileType, BookId);
            return null;
        }
    }

    protected override async Task OnInitializedAsync()
    {
        _backRegistration = NavManager.RegisterLocationChangingHandler(OnLocationChangingAsync);
        NetworkStateService.OnNetworkStateChanged += OnConnectionChanged;
        var cachedBook = BookService.GetCachedBook(BookId);
        _titlePreview = cachedBook?.Title;
        _coverPreviewUrl = BookService.GetMediaUrl(cachedBook?.CoverUrl ?? $"api/media/books/{BookId}/cover");
        // La descarga del EPUB (lo más lento al abrir en frío) arranca ya, en paralelo a los datos del libro
        var prefetchTask = StartEpubPrefetchAsync(cachedBook);

        var opened = Opened?.Book?.Id == BookId ? Opened : await BookService.GetBookForReadingAsync(BookId);
        Book = opened.Book;
        await prefetchTask;
        if (opened.FromDevice && Book != null)
        {
            // Se abrió la copia descargada sin esperar al servidor: si allí hay algo leído después, se ofrecerá ir
            _positionBaselineUtc = Book.LastReadAt is { } readAt ? QuimeraReader.Shared.Services.ReadingContinuity.AsUtc(readAt) : DateTime.MinValue;
            _checkRemoteWhenPossible = true;
        }

        if (Book != null)
        {
            _positionAtOpen = (Book.CurrentEpubCfi, Book.PercentageCompleted, Book.CurrentAudioPosition, Book.CurrentAudioTrackNumber);
            // Inicializar el número de pista antes del primer renderizado para evitar cargar la Pista 1 por error
            if (!FromStart && Book.CurrentAudioTrackNumber.HasValue && Book.CurrentAudioTrackNumber.Value > 0)
            {
                _currentTrackNumber = Book.CurrentAudioTrackNumber.Value;
            }
            if (!FromStart && Book.CurrentAudioPosition.HasValue && Book.CurrentAudioPosition.Value > 0)
            {
                _currentTime = Book.CurrentAudioPosition.Value;
            }

            // Si la pista guardada ya no existe (pistas borradas/reasignadas) se empieza por la primera en vez de pedir un 404
            if (Book.AudioTracks != null && Book.AudioTracks.Count > 0 && !Book.AudioTracks.Any(t => t.TrackNumber == _currentTrackNumber))
            {
                _currentTrackNumber = Book.AudioTracks.Min(t => t.TrackNumber);
                _currentTime = 0;
            }

            await LoadLocalTrackUrlsAsync();
        }
        
        if (Book != null)
        {
            try
            {
                // Sin audio no hay mapa que pedir: era una espera más antes de enseñar la primera página
                var syncMapJson = !string.IsNullOrEmpty(Book.SyncMapJson) ? Book.SyncMapJson : Book.HasAudio ? await BookService.GetSyncMapAsync(BookId) : null;
                if (!string.IsNullOrEmpty(syncMapJson))
                {
                    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    _segments = JsonSerializer.Deserialize<List<SyncSegment>>(syncMapJson, options) ?? new();
                }
            }
            catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
            BuildTrackGroups();
        }

        if (Book?.PercentageCompleted.HasValue == true)
        {
            _displayPercentage = Math.Clamp(Book.PercentageCompleted.Value, 0.0, 100.0);
        }

        _isLoading = false;
    }

    private bool _playerInitialized = false;
    private IJSObjectReference? _epubJsModule;

    private bool? _renderedPlayerCompact;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // El reproductor pasó de recogido a completo: el visor encogió y hay que volver a maquetar en el mismo punto
        if (Book?.HasAudio == true && _renderedPlayerCompact != PlayerCompact)
        {
            var wasCompact = _renderedPlayerCompact;
            _renderedPlayerCompact = PlayerCompact;
            if (wasCompact.HasValue && _epubJsModule != null && !_showAudiobookMode)
            {
                MarkProgrammaticEpubMove();
                try { await _epubJsModule.InvokeVoidAsync("resizeEpub"); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
            }
        }

        if (!_playerInitialized && Book != null && !_isLoading)
        {
            _playerInitialized = true;

            // Cargar preferencias de lectura guardadas (Tema, Tamaño de fuente y Velocidad de audio)
            try
            {
                var savedTheme = await JS.InvokeAsync<string?>("window.localStorage.getItem", "quimera_reader_theme");
                if (!string.IsNullOrWhiteSpace(savedTheme)) _currentTheme = savedTheme;

                var savedFontFamily = await JS.InvokeAsync<string?>("window.localStorage.getItem", "quimera_reader_fontfamily");
                if (savedFontFamily != null && FontFamilies.Contains(savedFontFamily)) _fontFamily = savedFontFamily;

                var savedFontSize = await JS.InvokeAsync<string?>("window.localStorage.getItem", "quimera_reader_fontsize");
                if (int.TryParse(savedFontSize, out int parsedSize) && parsedSize >= ReaderAppearancePanel.MinFontSize && parsedSize <= ReaderAppearancePanel.MaxFontSize)
                {
                    _fontSize = parsedSize;
                }

                await LoadLayoutPrefsAsync();

                var savedSpeed = await JS.InvokeAsync<string?>("window.localStorage.getItem", "quimera_reader_playbackrate");
                if (double.TryParse(savedSpeed, NumberStyles.Any, CultureInfo.InvariantCulture, out double parsedSpeed) && parsedSpeed >= 0.5 && parsedSpeed <= 3.0)
                {
                    _playbackRate = parsedSpeed;
                }
            }
            catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
            
            if (Book.HasAudio)
            {
                _jsModule = await JS.InvokeAsync<IJSObjectReference>("import", QuimeraReader.Shared.Helpers.AssetVersion.SharedModule("playerInterop.js"));
                _dotNetRef = DotNetObjectReference.Create(this);
                await _jsModule.InvokeVoidAsync("initializePlayer", _audioElement, _dotNetRef);
                await _jsModule.InvokeVoidAsync("setPlaybackRate", _audioElement, _playbackRate);

                if (!FromStart && Book.CurrentAudioPosition.HasValue && Book.CurrentAudioPosition.Value > 0)
                {
                    await _jsModule.InvokeVoidAsync("seekAudio", _audioElement, Book.CurrentAudioPosition.Value);
                }

                // Pantalla de bloqueo / notificación: título, autor, portada y controles
                try
                {
                    await _jsModule.InvokeVoidAsync("setMediaSession", _audioElement, new
                    {
                        title = Book.Title,
                        artist = Book.Authors != null ? string.Join(", ", Book.Authors) : "",
                        album = Book.Series ?? "",
                        artwork = BookService.GetMediaUrl(Book.CoverUrl)
                    });
                }
                catch (Exception ex) { Logger.LogDebug(ex, "[Reader] Media Session no disponible"); }

                if (OpenInAudioMode && Book.HasEpub && _segments.Any()) _showAudiobookMode = true;
                await UpdateAudioKeyboardModeAsync();
                if (_showAudiobookMode) StateHasChanged();
            }

            if (Book.HasEpub)
            {
                if (_dotNetRef == null) _dotNetRef = DotNetObjectReference.Create(this);
                _epubJsModule ??= await JS.InvokeAsync<IJSObjectReference>("import", QuimeraReader.Shared.Helpers.AssetVersion.SharedModule("epubInterop.js"));

                await OpenEpubAsync();

                // Cargar y pintar anotaciones guardadas en el hilo de UI una vez inicializado el visor
                try
                {
                    _bookAnnotations = await BookService.GetAnnotationsAsync(BookId);
                    ExtractListenMarker();
                    DiscardStaleListenMarker();
                    if (_bookAnnotations.Any() && _epubJsModule != null)
                    {
                        var json = System.Text.Json.JsonSerializer.Serialize(_bookAnnotations);
                        await _epubJsModule.InvokeVoidAsync("applyAllAnnotations", json);
                    }
                }
                catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }

                // "Seguir escuchando aquí" manda sobre la posición automática: el audio arranca en la marca
                if (_listenMarker != null && !FromStart && _epubJsModule != null)
                {
                    await _epubJsModule.InvokeVoidAsync("setAudioBookmark", _listenMarker.CfiRange);
                    if (_listenMarker.AudioPosition.HasValue)
                    {
                        int markerTrack = _listenMarker.AudioTrackNumber ?? 1;
                        if (markerTrack != _currentTrackNumber && Book.AudioTracks != null && Book.AudioTracks.Any(t => t.TrackNumber == markerTrack))
                        {
                            _currentTrackNumber = markerTrack;
                            StateHasChanged();
                            await Task.Delay(80);
                        }
                        _currentTime = _listenMarker.AudioPosition.Value;
                        await SeekAudioAsync(_currentTime);
                    }
                }
                // Si el usuario tenía posición de audio activa, resaltar o situar la marca de audio inicial
                else if (_currentTime > 0 && _segments.Any())
                {
                    var currentSeg = FindSegmentAtTime(_currentTime, _currentTrackNumber);
                    if (currentSeg != null && _epubJsModule != null)
                    {
                        var cfi = await _epubJsModule.InvokeAsync<string?>("highlightKaraokePhrase", currentSeg.Text, string.IsNullOrWhiteSpace(Book.CurrentEpubCfi));
                        if (!string.IsNullOrEmpty(cfi))
                        {
                            await _epubJsModule.InvokeVoidAsync("convertKaraokeToHardMark");
                        }
                    }
                }
            }
        }
    }

    private async Task OpenEpubAsync(bool retry = false)
    {
        if (_epubJsModule == null || Book == null) return;
        _openingEpub = true;
        try
        {
            // Si no hay CFI guardado pero sí hay posición de audio y mapa de sincronización, calcular porcentaje inicial
            double initialPct = FromStart ? 0 : (Book.PercentageCompleted ?? 0);
            if (string.IsNullOrWhiteSpace(StartCfi) && initialPct <= 0 && _currentTime > 0 && _segments.Any())
            {
                var approx = GetApproximateAudioPercentage(_currentTime, _currentTrackNumber);
                if (approx > 0) initialPct = approx * 100.0;
            }

            // Antes de cargar el libro, para que el primer capítulo ya salga con la fuente elegida
            try { await _epubJsModule.InvokeVoidAsync("setFontFamily", _fontFamily); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }

            var epubFileUrl = await TryGetLocalFileUrlAsync("epub");

            if (!string.IsNullOrEmpty(epubFileUrl) && (epubFileUrl.StartsWith("blob:") || System.IO.File.Exists(epubFileUrl)))
            {
                if (epubFileUrl.StartsWith("blob:")) 
                {
                    await _epubJsModule.InvokeVoidAsync("initializeEpub", "epub-viewer", epubFileUrl, _dotNetRef, StartCfi, Book.EpubLocationsCache, initialPct, _currentTheme, _fontSize, _layoutPrefs);
                }
                else
                {
                    try 
                    {
                        using var fileStream = System.IO.File.OpenRead(epubFileUrl);
                        using var streamRef = new DotNetStreamReference(stream: fileStream);
                        await _epubJsModule.InvokeVoidAsync("initializeEpubFromStream", "epub-viewer", streamRef, _dotNetRef, StartCfi, Book.EpubLocationsCache, initialPct, _currentTheme, _fontSize, _layoutPrefs);
                    }
                    catch (Exception ex)
                    {
                        ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura");
                        _epubLoadError = ex.Message;
                    }
                }
            }
            else if (!string.IsNullOrEmpty(Book.LocalEpubPath) && System.IO.File.Exists(Book.LocalEpubPath))
            {
                try 
                {
                    using var fileStream = System.IO.File.OpenRead(Book.LocalEpubPath);
                    using var streamRef = new DotNetStreamReference(stream: fileStream);
                    await _epubJsModule.InvokeVoidAsync("initializeEpubFromStream", "epub-viewer", streamRef, _dotNetRef, StartCfi, Book.EpubLocationsCache, initialPct, _currentTheme, _fontSize, _layoutPrefs);
                }
                catch (Exception ex)
                {
                    ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura");
                    _epubLoadError = ex.Message;
                }
            }
            else
            {
                _epubDownloading = true;
                _epubNeedsConnection = NetworkStateService.IsOffline;
                if (_epubNeedsConnection && !retry)
                {
                    // Sin copia ni conexión no hay nada que descargar: se dice, en vez de dejar la barra girando
                    _epubLoadError = "offline";
                    return;
                }
                StateHasChanged();
                var epubApiUrl = BookService.GetMediaUrl(Book.EpubUrl);
                await _epubJsModule.InvokeVoidAsync("initializeEpub", "epub-viewer", epubApiUrl, _dotNetRef, StartCfi, Book.EpubLocationsCache, initialPct, _currentTheme, _fontSize, _layoutPrefs);
            }
            StateHasChanged();
        }
        finally { _openingEpub = false; }
    }

    public async ValueTask DisposeAsync()
    {
        NetworkStateService.OnNetworkStateChanged -= OnConnectionChanged;
        _backRegistration?.Dispose();
        _immersiveControlsHideCts?.Cancel();
        // La última página pasada aún no se había guardado (guardado con retardo)
        try { await FlushPendingPageSaveAsync(); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        try { await SaveReadingSessionAsync(showSummary: true); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        _positionSaveCts?.Dispose();
        if (_hasReadThisSession && Book != null && (!string.IsNullOrEmpty(Book.CurrentEpubCfi) || _currentTime > 0 || Book.PercentageCompleted.HasValue))
        {
            try
            {
                await BookService.UpdatePositionAsync(
                    BookId,
                    epubCfi: Book.CurrentEpubCfi,
                    audioPosition: Book.HasAudio ? _currentTime : null,
                    percentage: Book.PercentageCompleted,
                    audioTrackNumber: Book.HasAudio ? _currentTrackNumber : null);
                
                var syncWorker = ServiceProvider.GetService(typeof(QuimeraReader.Shared.Interfaces.IOfflineSyncWorker)) as QuimeraReader.Shared.Interfaces.IOfflineSyncWorker;
                if (syncWorker != null)
                {
                    _ = syncWorker.SyncNowAsync();
                }
            }
            catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        }

        _sliderDebounceCts?.Cancel();
        _sliderDebounceCts?.Dispose();
        CancelSleepTimer();
        if (_jsModule != null)
        {
            // Quita oyentes, atajos y Media Session, y libera las URL blob: de la copia offline (~90 MB por libro)
            try { await _jsModule.InvokeVoidAsync("disposePlayer", _audioElement); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
            try { await _jsModule.InvokeVoidAsync("releaseOfflineUrls", BookId); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
            try { await _jsModule.DisposeAsync(); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        }
        else
        {
            // Libro sin audio: la URL blob: del EPUB offline también se libera
            try
            {
                await using var module = await JS.InvokeAsync<IJSObjectReference>("import", QuimeraReader.Shared.Helpers.AssetVersion.SharedModule("playerInterop.js"));
                await module.InvokeVoidAsync("releaseOfflineUrls", BookId);
            }
            catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        }
        _dotNetRef?.Dispose();
        if (_epubJsModule != null)
        {
            try { await _epubJsModule.InvokeVoidAsync("destroyEpub"); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
            try { await _epubJsModule.DisposeAsync(); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        }
    }
}
