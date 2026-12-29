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

// Moverse por el libro y por la pantalla: Atrás, índice, barra de progreso y modo inmersivo.
public partial class ReaderPlayer
{
    private bool _leaving;
    private IDisposable? _backRegistration;

    /// <summary>Atrás (del teléfono o del navegador) con algo abierto lo cierra en vez de salir del libro.</summary>
    private async ValueTask OnLocationChangingAsync(Microsoft.AspNetCore.Components.Routing.LocationChangingContext context)
    {
        if (_leaving || context.IsNavigationIntercepted) return;
        // En Android el mismo Atrás puede llegar dos veces: por el puente de la app (que cierra el panel) y por el historial
        if (DateTime.UtcNow - _overlayClosedAt < BackEchoWindow)
        {
            context.PreventNavigation();
            return;
        }
        if (await CloseTopOverlayAsync())
        {
            context.PreventNavigation();
        }
        else if (_isImmersiveMode)
        {
            context.PreventNavigation();
            _overlayClosedAt = DateTime.UtcNow;
            await SetImmersiveModeAsync(false);
        }
    }

    private DateTime _overlayClosedAt = DateTime.MinValue;
    private static readonly TimeSpan BackEchoWindow = TimeSpan.FromMilliseconds(600);

    private void GoBack()
    {
        _leaving = true;
        NavManager.NavigateTo($"/book/{BookId}");
    }

    // Modo inmersivo: se entra solo con su botón. Dentro, tocar el centro muestra una barra flotante (Volver, página,
    // audio, Salir) que se oculta sola y no recoloca el texto. Antes cualquier clic en el centro de la página
    // entraba o salía del modo, y para salir había que volver a acertar al centro.
    private bool _showImmersiveControls = false;
    private System.Threading.CancellationTokenSource? _immersiveControlsHideCts;
    private const int ImmersiveControlsSeconds = 4;

    [JSInvokable]
    public Task OnCenterTap()
    {
        // Tocar el libro con el panel "Aa" abierto lo cierra (y no muestra la barra inmersiva)
        if (_showAppearanceMenu)
        {
            _showAppearanceMenu = false;
            StateHasChanged();
            return Task.CompletedTask;
        }
        if (!_isImmersiveMode || _showAnnotationDialog || _showQuickSelectionPill || _showToc) return Task.CompletedTask;
        if (_showImmersiveControls) HideImmersiveControls();
        else ShowImmersiveControls();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Esc cierra primero lo que esté abierto (nota, cápsula de selección, índice, ajustes); solo si no hay nada abierto
    /// sale del modo inmersivo. Antes, con la cápsula abierta, Esc además sacaba del inmersivo.
    /// </summary>
    [JSInvokable]
    public async Task OnEscapeKey()
    {
        if (await CloseTopOverlayAsync()) return;
        if (_isImmersiveMode)
        {
            _overlayClosedAt = DateTime.UtcNow;
            await SetImmersiveModeAsync(false);
        }
    }

    private async Task<bool> CloseTopOverlayAsync()
    {
        if (_showAnnotationDialog || _showQuickSelectionPill || _showToc || _showAppearanceMenu || _showPlaylist || _showMore)
            _overlayClosedAt = DateTime.UtcNow;
        if (_showAnnotationDialog || _showQuickSelectionPill)
        {
            await CloseAnnotationDialogAsync();
            return true;
        }
        if (_showToc)
        {
            CloseToc();
            return true;
        }
        if (_showAppearanceMenu || _showPlaylist || _showMore)
        {
            _showAppearanceMenu = _showPlaylist = _showMore = false;
            StateHasChanged();
            return true;
        }
        return false;
    }

    [JSInvokable]
    public async Task OnFullscreenExited()
    {
        // En pantalla completa el propio navegador consume el Esc y sale de ella: si había algo abierto, Esc era para
        // cerrarlo, así que se cierra y se sigue en modo inmersivo (sin pantalla completa)
        if (_isImmersiveMode && await CloseTopOverlayAsync()) return;
        if (_isImmersiveMode) await SetImmersiveModeAsync(false, exitBrowserFullscreen: false);
    }

    private Task ToggleImmersiveModeAsync() => SetImmersiveModeAsync(!_isImmersiveMode);

    private async Task SetImmersiveModeAsync(bool enabled, bool exitBrowserFullscreen = true)
    {
        if (_isImmersiveMode == enabled) return;
        _isImmersiveMode = enabled;
        if (enabled)
        {
            _showAppearanceMenu = false;
            _showPlaylist = false;
            _showToc = false;
            if (_epubJsModule != null)
            {
                // Antes un rechazo se tragaba en silencio: ahora se avisa (el modo inmersivo sigue, sin pantalla completa)
                string? result = null;
                try { result = await _epubJsModule.InvokeAsync<string>("enterFullscreen"); }
                catch (Exception ex) { result = ex.Message; }
                if (result is not ("ok" or "unsupported"))
                {
                    Logger.LogWarning("[Reader] Pantalla completa rechazada: {Reason}", result);
                    ToastService.ShowInfo(TranslationService["Reader_FullscreenUnavailable"]);
                }
            }
            // Al entrar se ve un momento la barra, para que quede claro cómo salir
            ShowImmersiveControls();
        }
        else
        {
            HideImmersiveControls();
            if (exitBrowserFullscreen && _epubJsModule != null) await _epubJsModule.InvokeVoidAsync("exitFullscreen");
        }
        StateHasChanged();
        await Task.Delay(50);
        if (_epubJsModule != null && !_showAudiobookMode)
        {
            await _epubJsModule.InvokeVoidAsync("resizeEpub");
        }
    }

    private void ShowImmersiveControls()
    {
        _showImmersiveControls = true;
        _immersiveControlsHideCts?.Cancel();
        var cts = _immersiveControlsHideCts = new System.Threading.CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(ImmersiveControlsSeconds), cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) InvokeAsync(HideImmersiveControls);
        }, TaskScheduler.Default);
        StateHasChanged();
    }

    private void HideImmersiveControls()
    {
        _immersiveControlsHideCts?.Cancel();
        if (!_showImmersiveControls) return;
        _showImmersiveControls = false;
        StateHasChanged();
    }

    private async Task ToggleNavigationLock()
    {
        _isNavigationLocked = !_isNavigationLocked;
        if (_epubJsModule != null)
        {
            await _epubJsModule.InvokeVoidAsync("setNavigationLock", _isNavigationLocked);
        }
        StateHasChanged();
    }

    // Página dentro del capítulo (la de la pantalla). Las "páginas" del libro entero (_totalPages) son bloques de 1600
    // caracteres de epub.js, no páginas reales: ya no se muestran como "294 páginas"
    private string PageLabel => _chapterPages > 0
        ? string.Format(TranslationService["Reader_PageOfChapter"], Math.Max(1, _chapterPage), _chapterPages)
        : "";

    private string PercentLabel => $"{Math.Round(_displayPercentage, 1).ToString("0.#", CultureInfo.CurrentCulture)} %";

    // Pie: "Pág. 3 de 12 del capítulo · 37,2 %"
    private string FooterPosition => string.Join(" · ", new[] { PageLabel, ChapterTimeLeftLabel, PercentLabel }.Where(x => !string.IsNullOrEmpty(x)));

    // ---------- Índice y notas ----------
    private bool _showToc = false;
    private List<ReaderTocEntry>? _toc;
    private List<QuimeraReader.Shared.Models.AnnotationDto>? _sortedAnnotations;
    private int _currentSpineIndex = -1;

    /// <summary>Entrada del índice del capítulo actual: la primera con el mayor capítulo del spine que no pasa del actual.</summary>
    private int CurrentTocIndex
    {
        get
        {
            if (_toc == null || _toc.Count == 0 || _currentSpineIndex < 0) return -1;
            int best = -1, bestSpine = -1;
            for (int i = 0; i < _toc.Count; i++)
            {
                var spine = _toc[i].SpineIndex;
                if (spine >= 0 && spine <= _currentSpineIndex && spine > bestSpine)
                {
                    best = i;
                    bestSpine = spine;
                }
            }
            return best;
        }
    }

    private string? CurrentChapterTitle
    {
        get
        {
            var index = CurrentTocIndex;
            if (index < 0 || _toc == null) return null;
            var label = _toc[index].Label;
            return string.IsNullOrWhiteSpace(label) ? null : label;
        }
    }

    private async Task LoadTocAsync()
    {
        if (_epubJsModule == null || _toc != null) return;
        try
        {
            _toc = await _epubJsModule.InvokeAsync<List<ReaderTocEntry>>("getToc") ?? new();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[Reader] No se pudo leer el índice del libro {BookId}", BookId);
            _toc = new();
        }
        StateHasChanged();
    }

    private async Task ToggleTocAsync()
    {
        if (_showToc)
        {
            CloseToc();
            return;
        }
        _showToc = true;
        _showAppearanceMenu = false;
        _showPlaylist = false;
        HideImmersiveControls();
        StateHasChanged();
        await RefreshSortedAnnotationsAsync();
        if (_toc == null) await LoadTocAsync();
    }

    private void CloseToc()
    {
        _showToc = false;
        StateHasChanged();
    }

    // Notas en orden de lectura (por CFI); si epub.js no puede ordenarlas, por fecha
    private async Task RefreshSortedAnnotationsAsync()
    {
        var list = _bookAnnotations?.Where(a => !string.IsNullOrEmpty(a.CfiRange)).ToList() ?? new();
        if (list.Count > 1 && _epubJsModule != null)
        {
            try
            {
                var order = await _epubJsModule.InvokeAsync<List<string>>("sortCfis", list.Select(a => a.CfiRange).ToList());
                var position = order.Select((cfi, i) => (cfi, i)).GroupBy(x => x.cfi).ToDictionary(g => g.Key, g => g.First().i);
                list = list.OrderBy(a => position.TryGetValue(a.CfiRange, out var p) ? p : int.MaxValue).ToList();
            }
            catch (Exception ex)
            {
                ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura");
                list = list.OrderBy(a => a.CreatedAt).ToList();
            }
        }
        _sortedAnnotations = list;
        StateHasChanged();
    }

    private async Task NavigateToTocEntryAsync(ReaderTocEntry entry)
    {
        _showToc = false;
        StateHasChanged();
        if (_epubJsModule != null) await _epubJsModule.InvokeAsync<bool>("displayHref", entry.Href, entry.SpineIndex);
    }

    private async Task NavigateToAnnotationAsync(QuimeraReader.Shared.Models.AnnotationDto annotation)
    {
        _showToc = false;
        StateHasChanged();
        if (_epubJsModule != null) await _epubJsModule.InvokeAsync<bool>("displayCfi", annotation.CfiRange);
    }

    private async Task NextPage()
    {
        if (_epubJsModule != null)
            await _epubJsModule.InvokeVoidAsync("nextEpubPage");
    }

    private async Task PrevPage()
    {
        if (_epubJsModule != null)
            await _epubJsModule.InvokeVoidAsync("prevEpubPage");
    }

    private void OnProgressSliderInput(ChangeEventArgs e)
    {
        if (double.TryParse(e.Value?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double newPct))
        {
            _isDraggingProgress = true;
            _displayPercentage = Math.Clamp(newPct, 0.0, 100.0);
            
            _sliderDebounceCts?.Cancel();
            _sliderDebounceCts = new System.Threading.CancellationTokenSource();
            var token = _sliderDebounceCts.Token;
            var targetPct = _displayPercentage;
            
            _ = InvokeAsync(async () =>
            {
                try
                {
                    await Task.Delay(120, token);
                    if (!token.IsCancellationRequested && _epubJsModule != null)
                    {
                        await _epubJsModule.InvokeVoidAsync("goToPercentage", targetPct);
                    }
                }
                catch (TaskCanceledException) { /* la barra se siguió moviendo: manda el último valor */ }
            });
        }
    }

    private async Task OnProgressSliderChange(ChangeEventArgs e)
    {
        _sliderDebounceCts?.Cancel();
        _isDraggingProgress = false;
        
        if (double.TryParse(e.Value?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double finalPct))
        {
            _displayPercentage = Math.Clamp(finalPct, 0.0, 100.0);
            if (_epubJsModule != null)
            {
                await _epubJsModule.InvokeVoidAsync("goToPercentage", _displayPercentage);
            }
        }
    }
}
