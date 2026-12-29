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

// Selección, subrayados, notas y marca «Seguir escuchando aquí».
public partial class ReaderPlayer
{
    // ---------- Selección ----------
    // La selección del libro se vació (toque en otro sitio) o se hizo clic fuera de la cápsula: se cierra la cápsula.
    // La nota abierta no se cierra así (podría perderse lo escrito).
    [JSInvokable]
    public void OnEpubSelectionCleared()
    {
        if (!_showQuickSelectionPill || _showAnnotationDialog) return;
        _showQuickSelectionPill = false;
        StateHasChanged();
    }

    private List<QuimeraReader.Shared.Models.AnnotationDto>? _bookAnnotations;
    // "Seguir escuchando aquí" (una por libro); va aparte de las marcas normales, que se pintan con applyAllAnnotations
    private QuimeraReader.Shared.Models.AnnotationDto? _listenMarker;

    private void ExtractListenMarker()
    {
        if (_bookAnnotations == null) return;
        _listenMarker = _bookAnnotations.FirstOrDefault(a => a.IsListenMarker);
        _bookAnnotations.RemoveAll(a => a.IsListenMarker);
    }

    /// <summary>
    /// Una marca "Seguir escuchando aquí" más vieja que la última posición guardada, con el audio ya en otro punto
    /// (p. ej. se siguió escuchando en otro dispositivo), no debe llevar el audio atrás al abrir: se descarta y se borra.
    /// </summary>
    private void DiscardStaleListenMarker()
    {
        var marker = _listenMarker;
        if (marker == null || Book == null) return;
        if (AudioPlaybackRules.ShouldApplyListenMarker(marker.CreatedAt, marker.AudioPosition, marker.AudioTrackNumber,
                Book.LastReadAt, _positionAtOpen.Audio, _positionAtOpen.Track))
            return;

        Logger.LogInformation("[Reader] Marca de escucha obsoleta en el libro {BookId}: {Marker}s < posición guardada {Saved}s", BookId, marker.AudioPosition, _positionAtOpen.Audio);
        _listenMarker = null;
        _ = Task.Run(async () =>
        {
            try { await BookService.DeleteAnnotationAsync(BookId, marker.Id); }
            catch (Exception ex) { Logger.LogDebug(ex, "[Reader] No se pudo borrar la marca de escucha obsoleta"); }
        });
    }

    // Tocar la marca naranja: si es "Seguir escuchando aquí", ofrecer quitarla
    [JSInvokable]
    public Task OnAudioBookmarkClicked()
    {
        if (_listenMarker == null) return Task.CompletedTask;
        ToastService.ShowWithAction(TranslationService["Reader_ListenMarkerTapped"], TranslationService["Action_Remove"], RemoveListenMarkerAsync);
        return Task.CompletedTask;
    }

    private async Task RemoveListenMarkerAsync()
    {
        var marker = _listenMarker;
        if (marker == null) return;
        _listenMarker = null;
        if (_epubJsModule != null) await _epubJsModule.InvokeVoidAsync("clearAudioBookmark");
        try { await BookService.DeleteAnnotationAsync(BookId, marker.Id); }
        catch (Exception ex) { Logger.LogWarning(ex, "[Reader] No se pudo quitar la marca de escucha del libro {BookId}", BookId); }
        await InvokeAsync(StateHasChanged);
    }

    // La marca se consume cuando el audio ya pasó por ella
    private async Task ConsumeListenMarkerIfPassedAsync()
    {
        var marker = _listenMarker;
        if (marker == null || !_isPlaying || !marker.AudioPosition.HasValue) return;
        int markerTrack = marker.AudioTrackNumber ?? 1;
        bool passed = _currentTrackNumber > markerTrack || (_currentTrackNumber == markerTrack && _currentTime > marker.AudioPosition.Value + 5);
        if (!passed) return;

        _listenMarker = null;
        if (_epubJsModule != null) await _epubJsModule.InvokeVoidAsync("clearAudioBookmark");
        try { await BookService.DeleteAnnotationAsync(BookId, marker.Id); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
    }
    private bool _showQuickSelectionPill = false;
    private bool _showAnnotationDialog = false;
    private int? _editingAnnotationId = null;
    private string _selectedCfi = "";
    private string _selectedText = "";
    private string _selectedColor = "#ffeb3b";
    private string _annotationNote = "";

    [JSInvokable]
    public void OnEpubTextSelected(string cfiRange, string text)
    {
        _selectedCfi = cfiRange;
        _selectedText = text;
        _selectedColor = "#ffeb3b";
        _annotationNote = "";
        _editingAnnotationId = null;
        _showQuickSelectionPill = true;
        _showAnnotationDialog = false;
        StateHasChanged();
    }

    private void OpenFullNoteDialog()
    {
        _showQuickSelectionPill = false;
        _showAnnotationDialog = true;
        StateHasChanged();
    }

    private async Task QuickAnnotateAsync(string color)
    {
        _selectedColor = color;
        _annotationNote = "";
        _showQuickSelectionPill = false;
        await SaveAnnotationAsync();
    }

    [JSInvokable]
    public void OnAnnotationClicked(string cfiRange)
    {
        if (_bookAnnotations != null)
        {
            var match = _bookAnnotations.FirstOrDefault(a => a.CfiRange == cfiRange);
            if (match != null)
            {
                _selectedCfi = match.CfiRange;
                _selectedText = match.SelectedText;
                _selectedColor = match.ColorHex ?? "";
                _annotationNote = match.Note ?? "";
                _editingAnnotationId = match.Id;
                _showQuickSelectionPill = false;
                _showAnnotationDialog = true;
                StateHasChanged();
            }
        }
    }

    private async Task CloseAnnotationDialogAsync()
    {
        _showQuickSelectionPill = false;
        _showAnnotationDialog = false;
        _editingAnnotationId = null;
        if (_epubJsModule != null)
        {
            await _epubJsModule.InvokeVoidAsync("clearTextSelection");
        }
        StateHasChanged();
    }

    private async Task SetAudioBookmarkAsync(bool autoPlay = false)
    {
        _showQuickSelectionPill = false;
        _showAnnotationDialog = false;
        if (_epubJsModule != null)
        {
            await _epubJsModule.InvokeVoidAsync("clearTextSelection");
        }

        if (!string.IsNullOrEmpty(_selectedText) && _segments != null && _segments.Any())
        {
            // Primero cerca de la página visible: una selección corta ("control") aparece muchas veces en el audio, y el
            // porcentaje del texto no sirve para desempatar (el EPUB tiene páginas que no se narran)
            var pageAnchor = await FindSegmentAtPageStartAsync();
            var match = (pageAnchor != null ? AudioTextMatcher.FindNear(_segments, _selectedText, pageAnchor) : null)
                        ?? AudioTextMatcher.FindBest(_segments, _selectedText, _displayPercentage, _currentSpineIndex);

            if (match != null)
            {
                int targetTrack = PlayTrackForSegment(match);
                if (targetTrack != _currentTrackNumber && Book?.AudioTracks != null && Book.AudioTracks.Any(t => t.TrackNumber == targetTrack))
                {
                    _currentTrackNumber = targetTrack;
                    if (Book != null) Book.CurrentAudioTrackNumber = targetTrack;
                    StateHasChanged();
                    await Task.Delay(80);
                }

                var startOffset = Math.Max(0, match.Start - 1.5);
                _currentTime = startOffset;
                _lastActiveIndex = -1;
                _pageMovedSinceAudioSync = false;

                if (_epubJsModule != null && !string.IsNullOrEmpty(_selectedCfi))
                {
                    await _epubJsModule.InvokeVoidAsync("setAudioBookmark", _selectedCfi);
                }

                _hasReadThisSession = true; // fijar dónde seguir escuchando es una decisión de lectura
                await BookService.UpdatePositionAsync(BookId, epubCfi: _selectedCfi, audioPosition: startOffset, percentage: _displayPercentage, audioTrackNumber: _currentTrackNumber);

                // Sin reproducir: queda como marca "Seguir escuchando aquí", que sobrevive al cierre y viaja a otros dispositivos.
                // Reproduciendo ya desde aquí no hace falta marca (el audio avanza desde ese punto).
                if (!autoPlay && !string.IsNullOrEmpty(_selectedCfi))
                {
                    _listenMarker = await BookService.SetListenMarkerAsync(BookId, _selectedCfi, _selectedText ?? "", startOffset, _currentTrackNumber) ?? _listenMarker;
                }

                if (autoPlay)
                {
                    await SeekToSegmentAsync(match, startOffset);
                    ToastService.ShowSuccess(TranslationService["Reader_PlayingFromSelection"]);
                }
                else
                {
                    if (_jsModule != null)
                    {
                        await SeekAudioAsync(startOffset);
                    }
                    ToastService.ShowSuccess(TranslationService["Reader_ListenMarkerSet"]);
                }
            }
            else
            {
                ToastService.ShowError(TranslationService["Audio_SelectionNotFound"]);
            }
        }
    }

    private async Task PlayFromSelectionAsync()
    {
        await SetAudioBookmarkAsync(true);
    }

    private async Task DeleteAnnotationAsync()
    {
        if (_editingAnnotationId.HasValue && _epubJsModule != null)
        {
            try
            {
                await BookService.DeleteAnnotationAsync(BookId, _editingAnnotationId.Value);
                _bookAnnotations?.RemoveAll(a => a.Id == _editingAnnotationId.Value || a.CfiRange == _selectedCfi);
                await _epubJsModule.InvokeVoidAsync("removeAnnotation", _selectedCfi);
                ToastService.ShowSuccess(TranslationService["Annotation_Deleted"]);
            }
            catch (Exception ex)
            {
                ToastService.ShowError(TranslationService.Format("Annotation_DeleteError", TranslationService.ReportError(ex)));
            }
        }
        await CloseAnnotationDialogAsync();
    }

    private async Task SaveAnnotationAsync()
    {
        _showAnnotationDialog = false;
        if (_epubJsModule != null)
        {
            await _epubJsModule.InvokeVoidAsync("clearTextSelection");
        }

        if (_epubJsModule != null && !string.IsNullOrEmpty(_selectedCfi))
        {
            bool hasNote = !string.IsNullOrWhiteSpace(_annotationNote);
            string color = _selectedColor ?? "";
            
            if (_editingAnnotationId.HasValue)
            {
                await _epubJsModule.InvokeVoidAsync("removeAnnotation", _selectedCfi);
            }
            
            // Permitir los 5 tipos de marcado (incluyendo color == "" para "Solo subrayado" con o sin nota)
            await _epubJsModule.InvokeVoidAsync("applyAnnotation", _selectedCfi, color, hasNote);
            
            try 
            {
                if (_editingAnnotationId.HasValue)
                {
                    await BookService.UpdateAnnotationAsync(BookId, _editingAnnotationId.Value, color, _annotationNote);
                    var ann = _bookAnnotations?.FirstOrDefault(a => a.Id == _editingAnnotationId.Value || a.CfiRange == _selectedCfi);
                    if (ann != null)
                    {
                        ann.ColorHex = color;
                        ann.Note = _annotationNote;
                    }
                    ToastService.ShowSuccess(TranslationService["Annotation_Updated"]);
                }
                else
                {
                    await BookService.CreateAnnotationAsync(BookId, _selectedCfi, _selectedText, color, _annotationNote);
                    _bookAnnotations = await BookService.GetAnnotationsAsync(BookId);
                    ExtractListenMarker();
                    ToastService.ShowSuccess(TranslationService["Annotation_Saved"]);
                }

                if (_bookAnnotations != null)
                {
                    var json = System.Text.Json.JsonSerializer.Serialize(_bookAnnotations);
                    await _epubJsModule.InvokeVoidAsync("applyAllAnnotations", json);
                }
            }
            catch (Exception ex)
            {
                ToastService.ShowError(TranslationService.Format("Annotation_SaveError", TranslationService.ReportError(ex)));
            }
        }
    }
}
