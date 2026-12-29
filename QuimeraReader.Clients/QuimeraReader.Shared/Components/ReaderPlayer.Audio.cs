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

// Reproductor, partes, temporizador y sincronización entre el audio y la página.
public partial class ReaderPlayer
{
    /// <summary>
    /// Alterna entre la vista de lectura EPUB y la vista de transcripción de audiolibro,
    /// sincronizando automáticamente la posición en ambas direcciones.
    /// </summary>
    private async Task ToggleAudiobookModeAsync()
    {
        bool switchingToEpub = _showAudiobookMode;
        _showAudiobookMode = !_showAudiobookMode;
        StateHasChanged();
        await UpdateAudioKeyboardModeAsync();

        await Task.Delay(60);

        if (switchingToEpub)
        {
            // Audiolibro -> Lectura EPUB: Redimensionar el visor tras salir de display:none y navegar al segmento actual del audio.
            // Son saltos programáticos: no cuentan como "el usuario pasó de página" (si no, al volver al audio
            // en pausa se rebobinaba al principio de la página, 3-4 minutos atrás)
            if (_epubJsModule != null)
            {
                MarkProgrammaticEpubMove();
                await _epubJsModule.InvokeVoidAsync("resizeEpub");
                await SyncEpubToCurrentAudioAsync();
            }
        }
        else
        {
            // Lectura EPUB -> Audiolibro: Si el usuario pasó de página y el audio está en pausa, sincronizar el audio a la página actual
            if (!_isPlaying && _pageMovedSinceAudioSync)
            {
                await SyncAudioToCurrentPageAsync(silentIfNotFound: true);
            }
            if (_transcript != null)
            {
                await _transcript.ScrollToActiveAsync();
            }
        }
    }

    // ---------- Saltos programáticos del EPUB ----------
    // epub.js avisa de la nueva ubicación de forma asíncrona (después de que termine la llamada que la provocó):
    // durante esta ventana una reubicación se atribuye a la app (sincronizar con el audio, redimensionar), no al usuario.
    private DateTime _programmaticMoveUntil = DateTime.MinValue;
    private const int ProgrammaticMoveWindowMs = 1500;

    private void MarkProgrammaticEpubMove() => _programmaticMoveUntil = DateTime.UtcNow.AddMilliseconds(ProgrammaticMoveWindowMs);

    private bool IsProgrammaticEpubMove => DateTime.UtcNow <= _programmaticMoveUntil;

    private async Task SyncEpubToCurrentAudioAsync()
    {
        if (_epubJsModule == null || _segments == null || !_segments.Any()) return;

        var activeSeg = FindSegmentAtTime(_currentTime, _currentTrackNumber);
        if (activeSeg != null)
        {
            double approxPct = GetApproximateAudioPercentage(_currentTime, _currentTrackNumber);
            MarkProgrammaticEpubMove();
            var newCfi = await _epubJsModule.InvokeAsync<string?>(
                "navigateToSegmentText",
                activeSeg.Text,
                approxPct,
                activeSeg.SpineIndex ?? -1,
                activeSeg.ChapterHref ?? "");
            if (!string.IsNullOrEmpty(newCfi) && Book != null)
            {
                Book.CurrentEpubCfi = newCfi;
                _pageMovedSinceAudioSync = false;
                MarkProgrammaticEpubMove();
            }
        }
    }

    private async Task SyncAudioFromButtonAsync() => await SyncAudioToCurrentPageAsync(false);

    /// <summary>Lleva el audio al principio de la página visible. false si no se encontró a qué frase corresponde.</summary>
    private async Task<bool> SyncAudioToCurrentPageAsync(bool silentIfNotFound)
    {
        if (_epubJsModule == null || _segments == null || !_segments.Any()) return false;

        try
        {
            var visibleText = await _epubJsModule.InvokeAsync<string>("getVisiblePageText");
            SyncSegment? matchedSegment = null;

            if (!string.IsNullOrWhiteSpace(visibleText))
            {
                // El audio ya está en esta página: no se rebobina a su principio
                if (silentIfNotFound && _currentTime > 0 && FindSegmentAtTime(_currentTime, _currentTrackNumber) is { } playing)
                {
                    var playingText = AudioTextMatcher.Normalize(playing.Text);
                    if (playingText.Length >= 14 && AudioTextMatcher.Normalize(visibleText).Contains(playingText))
                    {
                        _pageMovedSinceAudioSync = false;
                        return true;
                    }
                }
                // Por el comienzo de la página: con el texto entero ganaba la frase más larga, a mitad de página
                matchedSegment = await FindSegmentAtPageStartAsync()
                                 ?? AudioTextMatcher.FindBest(_segments, visibleText, _displayPercentage, _currentSpineIndex);
            }

            // Fallback por porcentaje si la página tiene solo imágenes o texto muy corto
            if (matchedSegment == null && _displayPercentage > 0)
            {
                var trackSegs = GetCurrentTrackSegments();
                if (trackSegs.Count > 0)
                {
                    // Sobre todas las partes: el porcentaje es del libro entero, no de la parte que suena
                    matchedSegment = _segments[Math.Clamp((int)(_segments.Count * _displayPercentage / 100.0), 0, _segments.Count - 1)];
                }
            }

            if (matchedSegment != null)
            {
                int targetTrack = PlayTrackForSegment(matchedSegment);
                bool trackChanged = targetTrack != _currentTrackNumber && Book?.AudioTracks != null && Book.AudioTracks.Any(t => t.TrackNumber == targetTrack);
                if (trackChanged)
                {
                    _currentTrackNumber = targetTrack;
                    if (Book != null) Book.CurrentAudioTrackNumber = targetTrack;
                    StateHasChanged();
                    await Task.Delay(80);
                }

                _currentTime = Math.Max(0, matchedSegment.Start);
                _lastActiveIndex = -1;
                _pageMovedSinceAudioSync = false;

                if (_jsModule != null)
                {
                    await SeekAudioAsync(_currentTime);
                }

                await _epubJsModule.InvokeVoidAsync("highlightKaraokePhrase", matchedSegment.Text, false);
                _ = SavePositionAsync(_currentTime, _displayPercentage);

                if (!silentIfNotFound)
                {
                    ToastService.ShowSuccess(TranslationService["Audio_Synced"]);
                }
                StateHasChanged();
                return true;
            }
            else if (!silentIfNotFound)
            {
                ToastService.ShowError(TranslationService["Audio_SyncNotFound"]);
            }
        }
        catch (Exception ex)
        {
            ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura");
            if (!silentIfNotFound)
            {
                ToastService.ShowError(TranslationService["Audio_SyncFailed"]);
            }
        }
        return false;
    }

    /// <summary>Coloca el audio en la pista actual (espera a que el reproductor ya la tenga) y, si se pide, lo reproduce.</summary>
    private async Task SeekAudioAsync(double time, bool play = false)
    {
        if (_jsModule != null) await _jsModule.InvokeVoidAsync("seekInTrack", _audioElement, GetCurrentTrackUrl(), time, play);
    }

    /// <summary>"Escuchar desde aquí": reproduce desde la página que se está leyendo.</summary>
    private async Task PlayFromCurrentPageAsync()
    {
        if (Book?.HasEpub == true && !_showAudiobookMode && _segments.Any())
        {
            if (!await SyncAudioToCurrentPageAsync(silentIfNotFound: true))
            {
                ToastService.ShowError(TranslationService["Audio_SyncNotFound"]);
                return;
            }
        }
        _playerExpanded = true;
        if (_jsModule != null) await _jsModule.InvokeVoidAsync("playAudio", _audioElement);
    }

    // Frases de la pista que suena. Se guarda la lista (misma referencia mientras no cambie la pista): el texto
    // sincronizado solo se vuelve a pintar cuando cambia la lista.
    private List<SyncSegment>? _trackSegmentsCache;
    private int _trackSegmentsKey = int.MinValue;

    private List<SyncSegment> GetCurrentTrackSegments()
    {
        if (_segments == null || !_segments.Any()) return _emptySegments;
        if (_trackSegmentsCache != null && _trackSegmentsKey == _currentTrackNumber) return _trackSegmentsCache;

        var segmentTrack = SegmentTrackFor(_currentTrackNumber);
        var byTrack = _segments.Where(s => NormalizeTrack(s.TrackNumber) == segmentTrack).ToList();
        _trackSegmentsCache = byTrack.Count > 0 ? byTrack : _segments;
        _trackSegmentsKey = _currentTrackNumber;
        return _trackSegmentsCache;
    }

    private static readonly List<SyncSegment> _emptySegments = new();

    private static int NormalizeTrack(int trackNumber) => trackNumber <= 0 ? 1 : trackNumber;

    /// <summary>
    /// Pista cuyas frases sirven para la que suena: la suya, o si es una variante sin texto propio (voice/mix), la de
    /// otra versión del mismo audio (mismos tiempos).
    /// </summary>
    private int SegmentTrackFor(int playTrack)
    {
        if (_segments.Any(s => NormalizeTrack(s.TrackNumber) == playTrack)) return playTrack;
        var group = GroupOf(playTrack);
        if (group != null)
        {
            foreach (var member in group.Members)
            {
                if (_segments.Any(s => NormalizeTrack(s.TrackNumber) == member)) return member;
            }
        }
        return playTrack;
    }

    /// <summary>Pista a reproducir para una frase: si es de otra versión de la parte que suena, se sigue en la versión elegida.</summary>
    private int PlayTrackForSegment(SyncSegment segment)
    {
        int segTrack = NormalizeTrack(segment.TrackNumber);
        var group = GroupOf(segTrack);
        if (group == null) return segTrack;
        if (group.Contains(_currentTrackNumber)) return _currentTrackNumber;
        return PreferredMember(group);
    }

    private SyncSegment? FindSegmentAtTime(double timeSeconds, int trackNumber = 1)
    {
        var trackSegs = GetCurrentTrackSegments();
        if (trackSegs.Count == 0) return null;
        var exact = trackSegs.FirstOrDefault(s => timeSeconds >= s.Start && timeSeconds <= s.End);
        if (exact != null) return exact;
        return trackSegs.OrderBy(s => Math.Abs(s.Start - timeSeconds)).FirstOrDefault();
    }

    private double GetApproximateAudioPercentage(double timeSeconds, int trackNumber = 1)
    {
        var trackSegs = GetCurrentTrackSegments();
        if (trackSegs.Count == 0) return -1;
        double maxEnd = trackSegs.Max(s => s.End);
        if (maxEnd <= 0) return -1;
        double trackFraction = Math.Clamp(timeSeconds / maxEnd, 0.0, 1.0);
        int totalTracks = Math.Max(1, Book?.AudioTracks?.Count ?? 1);
        if (totalTracks > 1)
        {
            return Math.Clamp(((trackNumber - 1) + trackFraction) / totalTracks, 0.0, 1.0);
        }
        return trackFraction;
    }

    private string GetCurrentTrackUrl()
    {
        // Cada pista usa su propia copia offline si la hay (antes la de la pista 1 sonaba en todas)
        var trackKey = Book?.AudioTracks == null || Book.AudioTracks.Count == 0 ? 1 : _currentTrackNumber;
        if (_localTrackUrls.TryGetValue(trackKey, out var localUrl))
        {
            return localUrl;
        }

        if (Book?.AudioTracks == null || Book.AudioTracks.Count == 0)
            return BookService.GetMediaUrl(Book?.AudioUrl);

        return BookService.GetMediaUrl($"api/media/books/{BookId}/tracks/{_currentTrackNumber}");
    }

    private async Task ChangeTrackAsync(int trackNumber, double startAt = 0, bool play = true)
    {
        _hasReadThisSession = true; // elegir una pista para escucharla es lectura
        _currentTrackNumber = trackNumber;
        _currentTime = startAt;
        _lastSavedTime = -1;
        _lastActiveIndex = -1;
        _showPlaylist = false;
        if (Book != null) Book.CurrentAudioTrackNumber = trackNumber;
        StateHasChanged();
        await Task.Delay(80);
        if (_jsModule != null)
        {
            await _jsModule.InvokeVoidAsync("setPlaybackRate", _audioElement, _playbackRate);
            await SeekAudioAsync(startAt, play);
        }
        _ = SavePositionAsync(startAt, Book?.PercentageCompleted);
    }

    // ---------- Partes y variantes ----------
    // Cada "parte" es un grupo de pistas: la principal y sus versiones alternativas del mismo audio (Project2_voice.mp3 /
    // Project2_mix.mp3). Se calcula al abrir, sin tocar los datos guardados: el reproductor encadena partes, no versiones.
    private IReadOnlyList<AudioPlaybackRules.TrackGroup> _trackGroups = Array.Empty<AudioPlaybackRules.TrackGroup>();
    // Posición de la versión elegida dentro de su grupo (0 = principal); se mantiene al pasar a la parte siguiente
    private int _variantSlot = 0;

    private void BuildTrackGroups()
    {
        if (Book?.AudioTracks == null || Book.AudioTracks.Count == 0)
        {
            _trackGroups = Array.Empty<AudioPlaybackRules.TrackGroup>();
            return;
        }
        _trackGroups = AudioPlaybackRules.GroupTracks(Book.AudioTracks.Select(t =>
            new AudioPlaybackRules.TrackInfo(t.TrackNumber, t.FileName, t.DurationSeconds ?? SegmentsDuration(t.TrackNumber))));
        var current = GroupOf(_currentTrackNumber);
        _variantSlot = current == null ? 0 : Math.Max(0, IndexOf(current.Members, _currentTrackNumber));
        _trackSegmentsCache = null;
    }

    private static int IndexOf(IReadOnlyList<int> list, int value)
    {
        for (int i = 0; i < list.Count; i++) if (list[i] == value) return i;
        return -1;
    }

    // Duración aproximada de una pista por su texto sincronizado (fin de la última frase)
    private double? SegmentsDuration(int trackNumber)
    {
        double max = 0;
        foreach (var s in _segments)
        {
            if (NormalizeTrack(s.TrackNumber) == trackNumber && s.End > max) max = s.End;
        }
        return max > 0 ? max : null;
    }

    private double? TrackDuration(int trackNumber)
    {
        var dto = Book?.AudioTracks?.FirstOrDefault(t => t.TrackNumber == trackNumber);
        if (dto?.DurationSeconds is > 0) return dto.DurationSeconds;
        if (trackNumber == _currentTrackNumber && _audioDuration > 0) return _audioDuration;
        return null;
    }

    private AudioPlaybackRules.TrackGroup? GroupOf(int trackNumber) => _trackGroups.FirstOrDefault(g => g.Contains(trackNumber));

    private bool HasTrackChoices => _trackGroups.Count > 1 || _trackGroups.Any(g => g.HasVariants);

    private int CurrentPartNumber
    {
        get
        {
            for (int i = 0; i < _trackGroups.Count; i++) if (_trackGroups[i].Contains(_currentTrackNumber)) return i + 1;
            return 1;
        }
    }

    private int PreferredMember(AudioPlaybackRules.TrackGroup group) =>
        group.Members[Math.Min(_variantSlot, group.Members.Count - 1)];

    private string TrackLabel(int trackNumber, int partNumber)
    {
        var name = Book?.AudioTracks?.FirstOrDefault(t => t.TrackNumber == trackNumber)?.FileName;
        return string.IsNullOrWhiteSpace(name) ? string.Format(TranslationService["Audio_Part"], partNumber) : name;
    }

    // Nombre corto de la versión: el sufijo del archivo (voice, mix...) o el número de pista
    private string VariantLabel(int trackNumber)
    {
        var name = Book?.AudioTracks?.FirstOrDefault(t => t.TrackNumber == trackNumber)?.FileName;
        if (!string.IsNullOrWhiteSpace(name))
        {
            var withoutExt = System.IO.Path.GetFileNameWithoutExtension(name);
            var (baseName, hasSuffix) = AudioPlaybackRules.SplitVariantName(name);
            if (hasSuffix)
            {
                var cut = withoutExt.LastIndexOfAny(new[] { '_', '-', ' ', '.', '(', '[' });
                if (cut >= 0 && cut < withoutExt.Length - 1) return withoutExt.Substring(cut + 1).Trim(')', ']', ' ');
            }
            return withoutExt;
        }
        return string.Format(TranslationService["Audio_TrackN"], trackNumber);
    }

    private async Task ChangePartAsync(AudioPlaybackRules.TrackGroup group)
    {
        if (group.Contains(_currentTrackNumber))
        {
            _showPlaylist = false;
            if (!_isPlaying) await ToggleAudioPlayPauseAsync();
            return;
        }
        await ChangeTrackAsync(PreferredMember(group));
    }

    /// <summary>Otra versión del mismo audio: se sigue en el mismo segundo (las versiones duran lo mismo).</summary>
    private async Task SelectVariantAsync(AudioPlaybackRules.TrackGroup group, int trackNumber)
    {
        _variantSlot = Math.Max(0, IndexOf(group.Members, trackNumber));
        if (trackNumber == _currentTrackNumber) return;
        if (!group.Contains(_currentTrackNumber))
        {
            StateHasChanged();
            return; // solo se recuerda la preferencia; suena al llegar a esa parte
        }
        bool wasPlaying = _isPlaying;
        var keepTime = _currentTime;
        await ChangeTrackAsync(trackNumber, keepTime, wasPlaying);
        _showPlaylist = true;
        StateHasChanged();
    }

    /// <summary>Parte anterior o siguiente (botones de la pantalla de bloqueo y de los auriculares).</summary>
    [JSInvokable]
    public async Task OnMediaSessionTrack(int delta)
    {
        int index = CurrentPartNumber - 1 + delta;
        if (index < 0 || index >= _trackGroups.Count)
        {
            if (delta < 0 && _jsModule != null) await _jsModule.InvokeVoidAsync("seekAudio", _audioElement, 0);
            return;
        }
        await ChangeTrackAsync(PreferredMember(_trackGroups[index]));
    }

    private bool _isPlaying = false;
    private List<SyncSegment> _segments = new();
    // URL reproducible de la copia offline de cada pista (número de pista => blob: de IndexedDB o URL del servidor local nativo)
    private readonly Dictionary<int, string> _localTrackUrls = new();

    private async Task LoadLocalTrackUrlsAsync()
    {
        if (Book == null || !Book.HasAudio) return;
        var localMedia = ServiceProvider.GetService(typeof(QuimeraReader.Shared.Interfaces.ILocalMediaServer)) as QuimeraReader.Shared.Interfaces.ILocalMediaServer;
        var trackNumbers = Book.AudioTracks.Count > 0 ? Book.AudioTracks.Select(t => t.TrackNumber).Distinct().ToList() : new List<int> { 1 };

        foreach (var trackNumber in trackNumbers)
        {
            var local = await TryGetLocalFileUrlAsync(OfflineAudio.FileType(Book, trackNumber));
            if (string.IsNullOrEmpty(local)) continue;

            if (local.StartsWith("blob:") || local.StartsWith("data:"))
            {
                _localTrackUrls[trackNumber] = local;
            }
            else if (localMedia != null && System.IO.File.Exists(local))
            {
                // El WebView no carga rutas del disco: el host nativo sirve el archivo con soporte de Range
                var url = localMedia.GetUrl(local);
                if (!string.IsNullOrEmpty(url)) _localTrackUrls[trackNumber] = url;
            }
        }
    }

    // Frase de audio con la que empieza la página visible (el principio del texto, no la mejor coincidencia de toda la página)
    private async Task<SyncSegment?> FindSegmentAtPageStartAsync()
    {
        if (_epubJsModule == null) return null;
        var visibleText = await _epubJsModule.InvokeAsync<string>("getVisiblePageText");
        if (string.IsNullOrWhiteSpace(visibleText)) return null;
        var pageStart = visibleText.Length > 160 ? visibleText.Substring(0, 160) : visibleText;
        var best = AudioTextMatcher.FindBest(_segments, pageStart, _displayPercentage, _currentSpineIndex);
        return best == null ? null : AudioTextMatcher.WithPageOpening(_segments, best, visibleText) ?? best;
    }

    private int _lastActiveIndex = -1;
    private double _lastSavedTime = -1;
    private bool _syncingAudioToPage;

    [JSInvokable]
    public async Task OnTimeUpdate(double time)
    {
        // Al cambiar de pista el reproductor recarga y avisa con 0 antes de colocarse: no es una posición real.
        // Sin este filtro, fijar una marca en otra pista llevaba la página al principio del libro.
        if (!_isPlaying && time < 0.5 && _currentTime > 1) return;
        // Se está buscando a qué frase corresponde la página: la posición vieja no debe mover el libro mientras tanto
        if (_syncingAudioToPage) return;

        _currentTime = time;
        if (Book != null)
        {
            Book.CurrentAudioPosition = time;
            Book.CurrentAudioTrackNumber = _currentTrackNumber;
        }

        // Índice dentro de las frases de la pista que suena (las que pinta el texto sincronizado)
        var trackSegments = GetCurrentTrackSegments();
        var currentIndex = trackSegments.FindIndex(s => time >= s.Start && time <= s.End);

        // Reloj y barra: una vez por segundo (antes solo al cambiar de frase; sin texto sincronizado no avanzaban).
        // Redibuja el reproductor, no las miles de frases: AudioTranscript no se repinta si su lista no cambió.
        var second = (int)Math.Floor(time);
        if (second != _lastRenderedSecond)
        {
            _lastRenderedSecond = second;
            StateHasChanged();
        }

        if (currentIndex != -1 && currentIndex != _lastActiveIndex)
        {
            // Avanza frase a frase (sin saltos del usuario): se busca después de la anterior, no desde el inicio de la página
            bool advancing = _lastActiveIndex >= 0 && currentIndex > _lastActiveIndex && currentIndex - _lastActiveIndex <= 3;
            _lastActiveIndex = currentIndex;
            var activeSegment = trackSegments[currentIndex];
            if (_transcript != null)
            {
                await _transcript.SetActiveAsync(currentIndex, scroll: IsAudioMode);
            }

            if (_epubJsModule != null)
            {
                // Solo el audio sonando mueve la página; en pausa manda la lectura (el audio la sigue a ella)
                bool followAudio = !_showAudiobookMode && _isPlaying;
                var karaokeCfi = await _epubJsModule.InvokeAsync<string?>("highlightKaraokePhrase", activeSegment.Text, followAudio, advancing);
                // Si la frase no estaba en el capítulo actual del EPUB y el segmento conoce su capítulo, saltar automáticamente al nuevo capítulo
                // (en el capítulo que toca, una frase que no coincide se deja sin resaltar: ir por porcentaje saltaba a otra página)
                if (string.IsNullOrEmpty(karaokeCfi) && followAudio && activeSegment.SpineIndex != _currentSpineIndex && (activeSegment.SpineIndex.HasValue || !string.IsNullOrEmpty(activeSegment.ChapterHref)))
                {
                    karaokeCfi = await _epubJsModule.InvokeAsync<string?>(
                        "navigateToSegmentText",
                        activeSegment.Text,
                        -1,
                        activeSegment.SpineIndex ?? -1,
                        activeSegment.ChapterHref ?? "");
                }

                if (followAudio && !string.IsNullOrEmpty(karaokeCfi) && Book != null)
                {
                    Book.CurrentEpubCfi = karaokeCfi;
                    _pageMovedSinceAudioSync = false;
                    MarkProgrammaticEpubMove();
                }
            }
        }

        // Reproducir es leer; colocar el audio en la posición guardada al abrir el libro no lo es
        if (_isPlaying) _hasReadThisSession = true;
        _ = ConsumeListenMarkerIfPassedAsync();

        // Guardar progreso cada 5 segundos incluyendo tanto audio como CFI y porcentaje calculado
        if (_hasReadThisSession && (_lastSavedTime == -1 || Math.Abs(time - _lastSavedTime) > 5))
        {
            _lastSavedTime = time;
            double? pctToSave = Book?.PercentageCompleted;
            if ((!pctToSave.HasValue || !Book!.HasEpub) && _segments.Any())
            {
                var approx = GetApproximateAudioPercentage(time, _currentTrackNumber);
                if (approx >= 0) pctToSave = approx * 100.0;
            }
            _ = SavePositionAsync(time, pctToSave);
        }
    }

    [JSInvokable]
    public async Task OnAudioEnded()
    {
        // Temporizador "al final de la parte": se para aquí
        if (_sleepMode == SleepMode.EndOfPart)
        {
            CancelSleepTimer();
            ToastService.ShowInfo(TranslationService["Audio_SleepStopped"]);
            StateHasChanged();
            return;
        }

        // Siguiente parte (no la siguiente pista: una versión alternativa del mismo audio volvía a sonar el libro entero)
        int index = CurrentPartNumber; // índice de la parte siguiente
        if (index < _trackGroups.Count)
        {
            await ChangeTrackAsync(PreferredMember(_trackGroups[index]));
        }
    }

    [JSInvokable]
    public async Task OnPlayStateChanged(bool isPlaying)
    {
        _isPlaying = isPlaying;
        if (_isPlaying) _hasReadThisSession = true;
        if (!_isPlaying)
        {
            // Pausa sin haber reproducido en esta sesión (p. ej. al cargar): no hay nada que guardar
            if (!_hasReadThisSession)
            {
                StateHasChanged();
                return;
            }
            if (_epubJsModule != null)
            {
                var pausedCfi = await _epubJsModule.InvokeAsync<string?>("convertKaraokeToHardMark");
                if (!string.IsNullOrEmpty(pausedCfi) && Book != null)
                {
                    Book.CurrentEpubCfi = pausedCfi;
                }
            }
            // Guardar inmediatamente la posición al pausar
            if (Book != null)
            {
                _ = SavePositionAsync(_currentTime, Book.PercentageCompleted);
            }
        }
        else
        {
            // Si el usuario estuvo pasando páginas en modo lectura y luego pulsa Play, ofrecer/sincronizar el audio a la página actual
            _syncingAudioToPage = _pageMovedSinceAudioSync && Book?.HasEpub == true && !_showAudiobookMode && _segments.Any();
            try
            {
                if (_epubJsModule != null)
                {
                    await _epubJsModule.InvokeVoidAsync("clearAudioBookmark");
                }
                if (_syncingAudioToPage) await SyncAudioToCurrentPageAsync(silentIfNotFound: true);
            }
            finally { _syncingAudioToPage = false; }
        }
        StateHasChanged();
    }

    private async Task SeekToSegmentAsync(SyncSegment segment, double? overrideTime = null)
    {
        int targetTrack = PlayTrackForSegment(segment);
        if (targetTrack != _currentTrackNumber && Book?.AudioTracks != null && Book.AudioTracks.Any(t => t.TrackNumber == targetTrack))
        {
            _currentTrackNumber = targetTrack;
            if (Book != null) Book.CurrentAudioTrackNumber = targetTrack;
            StateHasChanged();
            await Task.Delay(80);
        }

        double time = overrideTime ?? segment.Start;
        _currentTime = time;
        _lastActiveIndex = -1;
        _pageMovedSinceAudioSync = false;
        if (_jsModule != null)
        {
            await SeekAudioAsync(time, play: true);
        }
    }

    private double _audioDuration = 0;
    private double _playbackRate = 1.0;
    private static readonly double[] _playbackRates = new[] { 0.75, 1.0, 1.25, 1.5, 1.75, 2.0 };

    [JSInvokable]
    public void OnDurationChanged(double duration)
    {
        if (duration > 0 && !double.IsNaN(duration) && !double.IsInfinity(duration))
        {
            _audioDuration = duration;
            StateHasChanged();
        }
    }

    private static string FormatTime(double totalSeconds)
    {
        if (totalSeconds <= 0 || double.IsNaN(totalSeconds) || double.IsInfinity(totalSeconds))
            return "00:00";
        var ts = TimeSpan.FromSeconds(totalSeconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    // El reproductor completo aparece al escuchar (o al pedirlo) y solo se recoge con su botón, también mientras suena
    private bool _playerExpanded;
    private bool _playerCollapsed;
    private bool PlayerCompact => !_showAudiobookMode && (_playerCollapsed || (!_playerExpanded && !_isPlaying));

    private void ExpandPlayer()
    {
        _playerExpanded = true;
        _playerCollapsed = false;
    }

    private void CollapsePlayer() => _playerCollapsed = true;

    private bool CompactPlaysFromHere => !_isPlaying && Book?.HasEpub == true && _segments.Any();

    private Task OnCompactLabelAsync()
    {
        if (CompactPlaysFromHere) return PlayFromCurrentPageAsync();
        ExpandPlayer();
        return Task.CompletedTask;
    }

    private async Task ToggleAudioPlayPauseAsync()
    {
        _playerExpanded = true;
        if (_jsModule != null)
        {
            await _jsModule.InvokeVoidAsync("togglePlayPause", _audioElement);
        }
    }

    private async Task CyclePlaybackRateAsync()
    {
        int idx = Array.FindIndex(_playbackRates, r => Math.Abs(r - _playbackRate) < 0.01);
        _playbackRate = _playbackRates[(idx + 1) % _playbackRates.Length];
        if (_jsModule != null)
        {
            await _jsModule.InvokeVoidAsync("setPlaybackRate", _audioElement, _playbackRate);
        }
        try { await JS.InvokeVoidAsync("window.localStorage.setItem", "quimera_reader_playbackrate", _playbackRate.ToString(CultureInfo.InvariantCulture)); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        StateHasChanged();
    }

    // Mientras se arrastra la barra, el redibujado de cada segundo no debe devolverla a la posición del audio
    private bool _isSeeking = false;
    private double _seekPreview = 0;
    private double DisplayedTime => _isSeeking ? _seekPreview : _currentTime;

    private void OnAudioSeekInput(ChangeEventArgs e)
    {
        if (double.TryParse(e.Value?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double targetSec))
        {
            _isSeeking = true;
            _seekPreview = Math.Max(0, targetSec);
        }
    }

    private async Task OnAudioSeekChange(ChangeEventArgs e)
    {
        _isSeeking = false;
        if (double.TryParse(e.Value?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double targetSec))
        {
            _currentTime = Math.Max(0, targetSec);
            _hasReadThisSession = true;
            if (_jsModule != null)
            {
                await _jsModule.InvokeVoidAsync("seekAudio", _audioElement, _currentTime);
            }
        }
    }

    // ---------- Texto sincronizado ----------
    private AudioTranscript? _transcript;
    private int _lastRenderedSecond = -1;

    /// <summary>Se ve el texto del audio (vista de audiolibro, o libro sin EPUB).</summary>
    private bool IsAudioMode => Book != null && (!Book.HasEpub || _showAudiobookMode);

    private Task OnTranscriptSegmentClickAsync(SyncSegment segment) => SeekToSegmentAsync(segment);

    // ---------- Etiquetas ----------
    private string PlayPauseLabel => _isPlaying ? TranslationService["Audio_Pause"] : TranslationService["Audio_Play"];
    private string SpeedLabel => _playbackRate.ToString("0.##", CultureInfo.InvariantCulture) + "×";

    // ---------- Atajos de teclado ----------
    // Solo con el texto del audio a la vista: en lectura las flechas pasan de página
    private async Task UpdateAudioKeyboardModeAsync()
    {
        if (_jsModule == null) return;
        try { await _jsModule.InvokeVoidAsync("setAudioKeyboardMode", _audioElement, IsAudioMode); }
        catch (JSDisconnectedException) { /* página cerrada */ }
    }

    /// <summary>/read/{id}?listen=true: "Escuchar" desde la ficha abre directamente la vista de audio.</summary>
    [Parameter]
    public bool OpenInAudioMode { get; set; }

    // ---------- Temporizador para dormir ----------
    private enum SleepMode { Off, Minutes, EndOfPart }
    private SleepMode _sleepMode = SleepMode.Off;
    private DateTime _sleepAt;
    private System.Threading.CancellationTokenSource? _sleepCts;
    private static readonly int[] SleepSteps = { 15, 30, 45, 60 };
    private int _sleepStepIndex = -1;

    // Pulsaciones: 15 → 30 → 45 → 60 min → al final de la parte → apagado
    private void CycleSleepTimer()
    {
        CancelSleepTimer();
        if (_sleepStepIndex == -2)
        {
            _sleepStepIndex = -1;
            ToastService.ShowInfo(TranslationService["Audio_SleepCancelled"]);
        }
        else if (_sleepStepIndex + 1 < SleepSteps.Length)
        {
            _sleepStepIndex++;
            var minutes = SleepSteps[_sleepStepIndex];
            _sleepMode = SleepMode.Minutes;
            _sleepAt = DateTime.UtcNow.AddMinutes(minutes);
            var cts = _sleepCts = new System.Threading.CancellationTokenSource();
            _ = Task.Delay(TimeSpan.FromMinutes(minutes), cts.Token).ContinueWith(t =>
            {
                if (!t.IsCanceled) _ = InvokeAsync(SleepTimerElapsedAsync);
            }, TaskScheduler.Default);
            ToastService.ShowInfo(string.Format(TranslationService["Audio_SleepSet"], string.Format(TranslationService["Audio_SleepMinutes"], minutes)));
        }
        else
        {
            _sleepStepIndex = -2;
            _sleepMode = SleepMode.EndOfPart;
            ToastService.ShowInfo(TranslationService["Audio_SleepSetEnd"]);
        }
        StateHasChanged();
    }

    private void CancelSleepTimer()
    {
        _sleepCts?.Cancel();
        _sleepCts?.Dispose();
        _sleepCts = null;
        _sleepMode = SleepMode.Off;
    }

    private async Task SleepTimerElapsedAsync()
    {
        CancelSleepTimer();
        _sleepStepIndex = -1;
        if (_jsModule != null && _isPlaying) await _jsModule.InvokeVoidAsync("pauseAudio", _audioElement);
        ToastService.ShowInfo(TranslationService["Audio_SleepStopped"]);
        StateHasChanged();
    }

    private string? SleepTimerShort => _sleepMode switch
    {
        SleepMode.Minutes => Math.Max(1, (int)Math.Ceiling((_sleepAt - DateTime.UtcNow).TotalMinutes)) + "′",
        SleepMode.EndOfPart => TranslationService["Audio_SleepEndShort"],
        _ => null
    };

    private string SleepTimerLabel => _sleepMode switch
    {
        SleepMode.Minutes => $"{TranslationService["Audio_SleepTimer"]}: {string.Format(TranslationService["Audio_SleepMinutes"], Math.Max(1, (int)Math.Ceiling((_sleepAt - DateTime.UtcNow).TotalMinutes)))}",
        SleepMode.EndOfPart => $"{TranslationService["Audio_SleepTimer"]}: {TranslationService["Audio_SleepEndOfTrack"]}",
        _ => TranslationService["Audio_SleepTimer"]
    };

    private async Task SkipBackward()
    {
        if (_jsModule != null)
        {
            await _jsModule.InvokeVoidAsync("skipAudio", _audioElement, -15);
        }
    }

    private async Task SkipForward()
    {
        if (_jsModule != null)
        {
            await _jsModule.InvokeVoidAsync("skipAudio", _audioElement, 30);
        }
    }
}
