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

// Posición guardada, continuidad entre dispositivos y ritmo de lectura.
public partial class ReaderPlayer
{
    private async Task SavePositionAsync(double? audioPosition, double? percentage)
    {
        try
        {
            await BookService.UpdatePositionAsync(BookId, epubCfi: Book?.CurrentEpubCfi, audioPosition: audioPosition, percentage: percentage, audioTrackNumber: _currentTrackNumber);
        }
        catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
    }

    // ---------- Guardado de posición con retardo ----------
    // Cada paso de página guardaba al momento (un POST /positions por página). Ahora se espera a que el lector se
    // quede quieto y se guarda la última; al salir del lector u ocultar la pestaña se guarda lo pendiente.
    private const int PositionSaveDelayMs = 1500;
    private System.Threading.CancellationTokenSource? _positionSaveCts;
    private (string Cfi, double? Percentage)? _pendingPageSave;

    private void SchedulePagePositionSave(string cfi, double? percentage)
    {
        _pendingPageSave = (cfi, percentage);
        _positionSaveCts?.Cancel();
        var cts = _positionSaveCts = new System.Threading.CancellationTokenSource();
        _ = Task.Delay(PositionSaveDelayMs, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) _ = InvokeAsync(FlushPendingPageSaveAsync);
        }, TaskScheduler.Default);
    }

    private async Task FlushPendingPageSaveAsync()
    {
        _positionSaveCts?.Cancel();
        var pending = _pendingPageSave;
        _pendingPageSave = null;
        // Tras "Deshacer" una relectura lo pasado de página ya no cuenta
        if (pending != null && _hasReadThisSession) await SavePagePositionAsync(pending.Value.Cfi, pending.Value.Percentage);
    }

    // ---------- Continuidad entre dispositivos ----------
    // Hora (UTC) de la última posición que este lector conoce como suya: al abrir el libro o al guardar. Una posición
    // del servidor posterior y distinta es de otro dispositivo (leíste en la web y vuelves al teléfono).
    private DateTime _positionBaselineUtc = DateTime.UtcNow;
    private bool _checkingRemotePosition;
    private bool _checkRemoteWhenPossible;

    private void OnConnectionChanged()
    {
        _ = InvokeAsync(StateHasChanged); // aviso "Sin conexión" de la cabecera
        if (NetworkStateService.IsOffline) return;
        if (_epubLoadError != null && !_epubDisplayed) _ = InvokeAsync(RetryEpubAsync);
        if (_checkRemoteWhenPossible && _epubDisplayed && !NetworkStateService.IsOffline) _ = InvokeAsync(CheckRemotePositionAsync);
    }

    [JSInvokable]
    public async Task OnPageVisible()
    {
        _readingTracker.Restart(DateTime.UtcNow);
        await CheckRemotePositionAsync();
    }

    /// <summary>
    /// Si mientras la app estaba en segundo plano se avanzó en otro dispositivo, no se pisa ese progreso: deja de
    /// contar como leído aquí hasta que el usuario pase de página, y ofrece ir a donde lo dejó.
    /// </summary>
    private async Task CheckRemotePositionAsync()
    {
        if (Book == null || _checkingRemotePosition || NetworkStateService.IsOffline) return;
        _checkingRemotePosition = true;
        var opening = _checkRemoteWhenPossible;
        try
        {
            var remote = await BookService.GetBookAsync(BookId);
            if (!NetworkStateService.IsOffline) _checkRemoteWhenPossible = false;
            if (remote?.LastReadAt is not { } remoteReadAt || string.IsNullOrEmpty(remote.CurrentEpubCfi)) return;
            var remoteUtc = remoteReadAt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(remoteReadAt, DateTimeKind.Utc) : remoteReadAt.ToUniversalTime();
            if (!QuimeraReader.Shared.Services.ReadingContinuity.IsRemoteProgressNewer(remote.CurrentEpubCfi, remoteUtc, Book.CurrentEpubCfi, _positionBaselineUtc)) return;

            // Recién abierto con la copia del dispositivo y sin nada leído aquí que perder: se va directo, sin preguntar
            var goNow = opening && !_hasReadThisSession
                && (ServiceProvider.GetService(typeof(PendingReadingSender)) as PendingReadingSender)?.HasUnsentPosition(BookId) != true;

            // Que salir del lector (o un guardado pendiente) no vuelva a escribir la posición vieja encima
            _pendingPageSave = null;
            _hasReadThisSession = false;
            _positionBaselineUtc = remoteUtc;
            var remoteCfi = remote.CurrentEpubCfi;
            var remotePercentage = remote.PercentageCompleted;
            var pctText = remotePercentage is { } p ? p.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) : "?";
            async Task GoThereAsync()
            {
                if (_epubJsModule == null || Book == null) return;
                MarkProgrammaticEpubMove();
                if (await _epubJsModule.InvokeAsync<bool>("displayCfi", remoteCfi))
                {
                    Book.CurrentEpubCfi = remoteCfi;
                    if (remotePercentage.HasValue) Book.PercentageCompleted = remotePercentage;
                }
            }
            var text = string.Format(TranslationService["Reader_RemoteProgress"], pctText);
            if (goNow)
            {
                await InvokeAsync(GoThereAsync);
                await InvokeAsync(() => ToastService.ShowInfo(text));
            }
            else await InvokeAsync(() => ToastService.ShowWithAction(text, TranslationService["Reader_RemoteProgressGo"], GoThereAsync));
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[Reader] No se pudo comprobar la posición del servidor del libro {BookId}", BookId);
        }
        finally
        {
            _checkingRemotePosition = false;
        }
    }

    [JSInvokable]
    public async Task OnPageHidden()
    {
        await FlushPendingPageSaveAsync();
        // Lo leído hasta aquí se guarda ya: puede que la app no vuelva (la cierra el sistema)
        _readingTracker.Pause();
        await SaveReadingSessionAsync(showSummary: false);
    }

    // ---------- Ritmo de lectura ----------
    // Se mide cuánto tarda el usuario en cada página para estimar lo que le queda con SU velocidad, no con una media.
    private readonly QuimeraReader.Shared.Components.Reader.ReadingSessionTracker _readingTracker = new(DateTime.UtcNow);
    private string? _trackedCfi;

    private async Task LoadReadingStatsAsync()
    {
        await ReadingService.GetStatsAsync();
        await InvokeAsync(StateHasChanged);
    }

    private void TrackPage(string cfi, double? percentage, bool userTurned)
    {
        if (cfi == _trackedCfi) return; // el mismo aviso repetido de epub.js
        _trackedCfi = cfi;
        if (userTurned) _readingTracker.UserTurnedPage(DateTime.UtcNow, percentage);
        else _readingTracker.PageShown(DateTime.UtcNow, percentage);
        _ = MeasurePageWordsAsync(cfi);
    }

    private async Task MeasurePageWordsAsync(string cfi)
    {
        try
        {
            if (_epubJsModule == null) return;
            var text = await _epubJsModule.InvokeAsync<string>("getVisiblePageText");
            if (cfi != _trackedCfi) return; // ya pasó a otra página
            _readingTracker.SetPageWords(QuimeraReader.Shared.Components.Reader.ReadingSessionTracker.CountWords(text));
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex) { Logger.LogDebug(ex, "[Reader] Sin texto visible: esta página no cuenta"); }
    }

    /// <summary>Palabras por minuto: las del usuario (servidor), si no las de este rato, si no una media de adulto.</summary>
    private int EffectiveWordsPerMinute =>
        ReadingService.CachedStats?.WordsPerMinute
        ?? _readingTracker.SessionWordsPerMinute
        ?? QuimeraReader.Shared.Components.Reader.ReadingSessionTracker.DefaultWordsPerMinute;

    private double? ChapterMinutesLeft
    {
        get
        {
            if (_chapterPages <= 0) return null;
            var pageWords = _readingTracker.AveragePageWords > 0 ? _readingTracker.AveragePageWords : _readingTracker.CurrentPageWords;
            if (pageWords < QuimeraReader.Shared.Components.Reader.ReadingSessionTracker.MinPageWords) return null;
            var pagesLeft = Math.Max(0, _chapterPages - Math.Max(1, _chapterPage));
            // De la página actual se cuenta la mitad: probablemente ya va por el medio
            var words = pagesLeft * (double)pageWords + _readingTracker.CurrentPageWords * 0.5;
            return QuimeraReader.Shared.Components.Reader.ReadingSessionTracker.MinutesFor(words, EffectiveWordsPerMinute);
        }
    }

    // Las "páginas" de epub.js (_totalPages) son bloques de 1600 caracteres: sirven para medir lo que falta del libro
    private double? BookMinutesLeft => _totalPages > 0
        ? QuimeraReader.Shared.Components.Reader.ReadingSessionTracker.MinutesFor(
            (1 - Math.Clamp(_displayPercentage, 0, 100) / 100.0) * _totalPages * 1600 / QuimeraReader.Shared.Components.Reader.ReadingSessionTracker.CharsPerWord,
            EffectiveWordsPerMinute)
        : null;

    private string FormatMinutes(double minutes)
    {
        if (minutes < 1) return TranslationService["Reader_LessThanAMinute"];
        var total = (int)Math.Round(minutes);
        return total < 60
            ? string.Format(TranslationService["Reader_Minutes"], total)
            : string.Format(TranslationService["Reader_HoursMinutes"], total / 60, total % 60);
    }

    private string? ChapterTimeLeftLabel => ChapterMinutesLeft is { } m
        ? string.Format(TranslationService["Reader_ChapterTimeLeft"], FormatMinutes(m))
        : null;

    /// <summary>Envía el rato de lectura al servidor y, al salir del libro, enseña un resumen de lo leído.</summary>
    private async Task SaveReadingSessionAsync(bool showSummary)
    {
        var t = _readingTracker;
        if (t.ActiveSeconds < 20) return; // abrir y cerrar no es un rato de lectura
        var session = new QuimeraReader.Shared.Services.ReadingSessionDto(BookId, t.StartedAt, DateTime.UtcNow, t.ActiveSeconds, t.WordsRead,
            t.StartPercentage, t.EndPercentage);
        var progress = t.EndPercentage.HasValue && t.StartPercentage.HasValue ? t.EndPercentage.Value - t.StartPercentage.Value : 0;
        var readFor = FormatMinutes(t.ActiveSeconds / 60.0);
        t.Restart(DateTime.UtcNow);
        try { await ReadingService.SaveSessionAsync(session); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }

        if (!showSummary || session.ActiveSeconds < 60) return;
        var summary = progress >= 0.1
            ? string.Format(TranslationService["Reader_SessionSummary"], readFor, progress.ToString("0.#", CultureInfo.CurrentCulture))
            : string.Format(TranslationService["Reader_SessionSummaryShort"], readFor);
        if (BookMinutesLeft is { } left && _displayPercentage < 99.5)
            summary += " " + string.Format(TranslationService["Reader_BookTimeLeft"], FormatMinutes(left));
        ToastService.ShowSuccess(summary);
    }

    [JSInvokable]
    public async Task SaveLocationsCache(string locationsJson)
    {
        if (Book != null)
        {
            Book.EpubLocationsCache = locationsJson;
            await BookService.SaveEpubLocationsAsync(BookId, locationsJson);
        }
    }

    [JSInvokable]
    public void OnEpubLocationChanged(string cfi, double percentage, int currentPage = 0, int totalPages = 0, int chapterPage = 0, int chapterPages = 0, bool userNavigated = false, int spineIndex = -1)
    {
        _currentSpineIndex = spineIndex;
        if (userNavigated && !_hasReadThisSession)
        {
            _hasReadThisSession = true;
            _ = StartRereadingIfReadAsync();
        }
        _chapterPage = chapterPage;
        _chapterPages = chapterPages;
        double? scaledPercentage = percentage >= 0 ? (percentage * 100.0) : null;
        TrackPage(cfi, scaledPercentage, userNavigated && !IsProgrammaticEpubMove && !_isPlaying);
        
        if (Book != null)
        {
            bool cfiChanged = Book.CurrentEpubCfi != cfi;
            Book.CurrentEpubCfi = cfi;
            // Solo un paso de página del usuario desincroniza el audio parado: no la colocación inicial, ni los saltos
            // que hace la propia app (seguir al audio, volver de la vista de audio, redimensionar)
            if (cfiChanged && !_isPlaying && userNavigated && !IsProgrammaticEpubMove && !_showAudiobookMode)
            {
                _pageMovedSinceAudioSync = true;
            }

            if (scaledPercentage.HasValue) 
            {
                Book.PercentageCompleted = scaledPercentage.Value;
                if (!_isDraggingProgress)
                {
                    _displayPercentage = Math.Clamp(scaledPercentage.Value, 0.0, 100.0);
                }
            }
            if (totalPages > 0)
            {
                Book.TotalPages = totalPages;
                _totalPages = totalPages;
            }
            if (currentPage >= 0 && totalPages > 0)
            {
                _currentPage = Math.Max(1, currentPage);
            }
            StateHasChanged();
        }

        // Abrir no es leer: el posicionamiento inicial no se guarda (no debe pisar lo leído en otro dispositivo)
        if (!_hasReadThisSession) return;

        SchedulePagePositionSave(cfi, scaledPercentage);
    }

    /// <summary>
    /// Guarda la página leída. En libros sincronizados con audio (SyncMap) y con el audio parado, guarda también la
    /// posición de audio del principio de esa página: libro y audio comparten posición, así cualquier dispositivo
    /// reanuda el audio donde se llegó leyendo. Si el audio suena, la posición la marca el propio audio.
    /// </summary>
    private async Task SavePagePositionAsync(string cfi, double? percentage)
    {
        try
        {
            double? audioPosition = null;
            int? audioTrack = Book?.HasAudio == true ? _currentTrackNumber : null;
            // Solo si el usuario pasó de página desde la última sincronización: un salto programático no debe guardar
            // una posición de audio anterior a la actual (rebobinaba 3-4 minutos al ir a lectura y volver)
            if (Book?.HasAudio == true && _segments.Any()
                && AudioPlaybackRules.ShouldDeriveAudioFromPage(_isPlaying, _listenMarker != null, _pageMovedSinceAudioSync))
            {
                var segment = await FindSegmentAtPageStartAsync();
                if (segment != null)
                {
                    audioPosition = segment.Start;
                    audioTrack = segment.TrackNumber > 0 ? segment.TrackNumber : 1;
                    Book.CurrentAudioPosition = audioPosition;
                    Book.CurrentAudioTrackNumber = audioTrack;
                }
            }
            await BookService.UpdatePositionAsync(BookId, epubCfi: cfi, audioPosition: audioPosition, percentage: percentage, audioTrackNumber: audioTrack);
            _positionBaselineUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[Reader] No se pudo guardar la posición del libro {BookId}", BookId);
        }
    }

    /// <summary>
    /// Un libro "Leído" que se vuelve a leer (se pasa de página) pasa a "Leyendo", con la opción de deshacerlo
    /// por si fue sin querer: Deshacer devuelve el estado y la posición anteriores y sale del lector.
    /// </summary>
    private async Task StartRereadingIfReadAsync()
    {
        if (Book == null || Book.ReadingStatus != "Read") return;

        // La posición guardada al abrir: la de ahora ya la movió el posicionamiento inicial (p. ej. al principio)
        var (previousCfi, previousPercentage, previousAudio, previousTrack) = _positionAtOpen;
        Book.ReadingStatus = "Reading";
        try
        {
            await BookService.BulkUpdateStatusAsync(new List<int> { BookId }, "Reading");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[Reader] No se pudo marcar como Leyendo el libro {BookId}", BookId);
        }

        ToastService.ShowWithAction(string.Format(TranslationService["Reader_Rereading"], Book.Title), TranslationService["Action_Undo"], async () =>
        {
            _hasReadThisSession = false; // lo que se haya pasado de página no cuenta
            _positionSaveCts?.Cancel();
            _pendingPageSave = null;
            Book.ReadingStatus = "Read";
            Book.CurrentEpubCfi = previousCfi;
            Book.PercentageCompleted = previousPercentage;
            Book.CurrentAudioPosition = previousAudio;
            Book.CurrentAudioTrackNumber = previousTrack;
            await BookService.UpdatePositionAsync(BookId, previousCfi, previousAudio, previousPercentage, previousTrack);
            await BookService.BulkUpdateStatusAsync(new List<int> { BookId }, "Read");
            await InvokeAsync(GoBack);
        });
    }
}
