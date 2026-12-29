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

// Paneles y ajustes de lectura.
public partial class ReaderPlayer
{
    private bool _showMore;

    private void ToggleMore()
    {
        _showMore = !_showMore;
        if (!_showMore) _overlayClosedAt = DateTime.UtcNow;
        else _showAppearanceMenu = _showPlaylist = _showToc = false;
    }

    private void TogglePlaylist() 
    { 
        _showPlaylist = !_showPlaylist; 
        if (_showPlaylist) _showAppearanceMenu = false;
        else _overlayClosedAt = DateTime.UtcNow;
    }

    private void ToggleAppearanceMenu()
    {
        _showAppearanceMenu = !_showAppearanceMenu;
        if (_showAppearanceMenu)
        {
            _showPlaylist = false;
            _showToc = false;
        }
    }

    private async Task ChangeTheme(string theme)
    {
        _currentTheme = theme;
        if (_epubJsModule != null)
        {
            await _epubJsModule.InvokeVoidAsync("setTheme", theme);
        }
        try { await JS.InvokeVoidAsync("window.localStorage.setItem", "quimera_reader_theme", theme); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        StateHasChanged();
    }

    private async Task ChangeFontFamily(string fontFamily)
    {
        _fontFamily = fontFamily;
        if (_epubJsModule != null)
        {
            await _epubJsModule.InvokeVoidAsync("setFontFamily", fontFamily);
        }
        try { await JS.InvokeVoidAsync("window.localStorage.setItem", "quimera_reader_fontfamily", fontFamily); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        StateHasChanged();
    }

    // Pasos de 5 % (antes 10 %). epubInterop vuelve al mismo punto del libro tras recolocar el texto.
    private async Task SetFontSizeAsync(int size)
    {
        size = Math.Clamp(size, ReaderAppearancePanel.MinFontSize, ReaderAppearancePanel.MaxFontSize);
        if (size == _fontSize) return;
        _fontSize = size;
        _layoutPrefs.FontSize = size;
        if (_epubJsModule != null)
        {
            await _epubJsModule.InvokeVoidAsync("setFontSize", _fontSize);
        }
        try { await JS.InvokeVoidAsync("window.localStorage.setItem", "quimera_reader_fontsize", _fontSize.ToString()); } catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        StateHasChanged();
    }

    private async Task ChangeLayoutPrefsAsync(ReaderLayoutPrefs prefs)
    {
        prefs.FontSize = _fontSize;
        _layoutPrefs = prefs;
        if (_epubJsModule != null)
        {
            await _epubJsModule.InvokeVoidAsync("setLayoutPrefs", _layoutPrefs);
        }
        try
        {
            await JS.InvokeVoidAsync("window.localStorage.setItem", "quimera_reader_lineheight", prefs.LineHeight.ToString(CultureInfo.InvariantCulture));
            await JS.InvokeVoidAsync("window.localStorage.setItem", "quimera_reader_measure", prefs.Measure);
            await JS.InvokeVoidAsync("window.localStorage.setItem", "quimera_reader_align", prefs.Align);
            await JS.InvokeVoidAsync("window.localStorage.setItem", "quimera_reader_hyphens", prefs.Hyphens ? "1" : "0");
            await JS.InvokeVoidAsync("window.localStorage.setItem", "quimera_reader_spread", prefs.Spread);
        }
        catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        StateHasChanged();
    }

    private async Task LoadLayoutPrefsAsync()
    {
        var prefs = new ReaderLayoutPrefs { FontSize = _fontSize };
        try
        {
            var lineHeight = await JS.InvokeAsync<string?>("window.localStorage.getItem", "quimera_reader_lineheight");
            if (double.TryParse(lineHeight, NumberStyles.Any, CultureInfo.InvariantCulture, out var lh) && ReaderLayoutPrefs.LineHeights.Any(x => Math.Abs(x - lh) < 0.01)) prefs.LineHeight = lh;

            var measure = await JS.InvokeAsync<string?>("window.localStorage.getItem", "quimera_reader_measure");
            if (measure != null && ReaderLayoutPrefs.Measures.Contains(measure)) prefs.Measure = measure;

            var align = await JS.InvokeAsync<string?>("window.localStorage.getItem", "quimera_reader_align");
            if (align != null && ReaderLayoutPrefs.Aligns.Contains(align)) prefs.Align = align;

            var hyphens = await JS.InvokeAsync<string?>("window.localStorage.getItem", "quimera_reader_hyphens");
            if (hyphens is "0" or "1") prefs.Hyphens = hyphens == "1";

            var spread = await JS.InvokeAsync<string?>("window.localStorage.getItem", "quimera_reader_spread");
            if (spread is "auto" or "none") prefs.Spread = spread;
        }
        catch (Exception ex) { ClientLog.Swallowed(ex, "[Reader] Sin efecto en la lectura"); }
        _layoutPrefs = prefs;
    }
}
