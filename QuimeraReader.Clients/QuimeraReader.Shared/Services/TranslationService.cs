using Microsoft.JSInterop;
using Microsoft.Extensions.Logging;
using QuimeraReader.Shared.Interfaces;
using System.Collections.Generic;
using System.Threading.Tasks;
using System;
using System.Text.Json;
using System.IO;
using System.Linq;

namespace QuimeraReader.Shared.Services;

/// <summary>
/// Única fuente de verdad del idioma de la interfaz: el selector de la cabecera y el de Ajustes leen
/// <see cref="CurrentLanguage"/> y cambian el idioma con <see cref="LoadLanguageAsync"/>.
/// </summary>
public class TranslationService : ITranslationService
{
    private const string DefaultLanguage = "es";
    private const string StorageKey = "preferredLanguage";

    private Dictionary<string, string> _translations = new();
    // Si a un idioma le falta una clave se muestra la de español en lugar del nombre de la clave
    private Dictionary<string, string> _fallback = new();
    private List<LanguageOption>? _availableLanguages;
    private readonly IJSRuntime _jsRuntime;
    private readonly ILogger<TranslationService> _logger;
    private string _currentLanguage = DefaultLanguage;
    private string? _loadedLanguage;

    public event Action? OnTranslationsLoaded;
    public event Action? OnLanguageChanged;

    public string CurrentLanguage => _currentLanguage;

    public TranslationService(IJSRuntime jsRuntime, ILogger<TranslationService> logger)
    {
        _jsRuntime = jsRuntime;
        _logger = logger;
        // Cargar el idioma por defecto de forma síncrona: los textos están disponibles desde el primer render (sin spinner ni re-render)
        var data = ReadEmbedded(DefaultLanguage);
        if (data != null)
        {
            _translations = data;
            _fallback = data;
            _loadedLanguage = DefaultLanguage;
        }
    }

    private static Dictionary<string, string>? ReadEmbedded(string langCode)
    {
        try
        {
            var assembly = typeof(TranslationService).Assembly;
            using var stream = assembly.GetManifestResourceStream($"QuimeraReader.Shared.wwwroot.Translations.{langCode}.json");
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd());
        }
        catch { return null; }
    }

    public async Task InitializeAsync()
    {
        try
        {
            var storedLang = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", StorageKey);
            if (!string.IsNullOrWhiteSpace(storedLang))
            {
                await LoadLanguageInternalAsync(storedLang);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[TranslationService] No se pudo leer el idioma de LocalStorage. Usando por defecto: {Lang}", _currentLanguage);
        }
    }

    public async Task LoadLanguageAsync(string langCode)
    {
        if (string.IsNullOrWhiteSpace(langCode)) return;
        var loaded = await LoadLanguageInternalAsync(langCode);
        if (!loaded) return;
        try
        {
            await _jsRuntime.InvokeVoidAsync("localStorage.setItem", StorageKey, _currentLanguage);
        }
        catch (Exception ignored) { ClientLog.Swallowed(ignored, "Guardar el idioma"); }
    }

    public List<LanguageOption> GetAvailableLanguages()
    {
        if (_availableLanguages != null) return _availableLanguages;

        var list = new List<LanguageOption>();
        var assembly = typeof(TranslationService).Assembly;
        var prefix = "QuimeraReader.Shared.wwwroot.Translations.";
        var suffix = ".json";

        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (resource.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                resource.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var code = resource.Substring(prefix.Length, resource.Length - prefix.Length - suffix.Length);
                string name = code.ToUpperInvariant();

                try
                {
                    using var stream = assembly.GetManifestResourceStream(resource);
                    if (stream != null)
                    {
                        using var reader = new StreamReader(stream);
                        var json = reader.ReadToEnd();
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("Language_Name", out var langProp) && !string.IsNullOrWhiteSpace(langProp.GetString()))
                        {
                            name = langProp.GetString()!;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[TranslationService] Error leyendo Language_Name para {Code}", code);
                }

                list.Add(new LanguageOption { Code = code, Name = name });
            }
        }

        _availableLanguages = list.OrderBy(l => l.Name).ToList();
        return _availableLanguages;
    }

    /// <returns>true si el idioma existe y quedó activo.</returns>
    private async Task<bool> LoadLanguageInternalAsync(string langCode)
    {
        langCode = langCode.Trim().ToLowerInvariant();
        // Si ya está cargado ese idioma no notificar: evita un re-render global del layout en el arranque
        if (_loadedLanguage == langCode && _translations.Count > 0)
        {
            _currentLanguage = langCode;
            return true;
        }

        var data = ReadEmbedded(langCode);
        if (data == null)
        {
            // Idioma guardado que ya no existe (antes se ofrecían de/fr/it/pt sin traducción): se queda el actual
            _logger.LogWarning("[TranslationService] Idioma no disponible: {Lang}. Se mantiene {Current}", langCode, _currentLanguage);
            return false;
        }

        _translations = data;
        _loadedLanguage = langCode;
        _currentLanguage = langCode;

        await SetDocumentLanguageAsync(langCode);
        OnTranslationsLoaded?.Invoke();
        OnLanguageChanged?.Invoke();
        return true;
    }

    // <html lang> para lectores de pantalla, guionado CSS y traducción del navegador
    private async Task SetDocumentLanguageAsync(string langCode)
    {
        try
        {
            // qrDocument viene de theme.js (cargado en el <head> de los tres hosts) y valida el código
            await _jsRuntime.InvokeVoidAsync("qrDocument.setLanguage", langCode);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[TranslationService] No se pudo fijar <html lang>");
        }
    }

    public string this[string key] =>
        _translations.TryGetValue(key, out var value) ? value
        : _fallback.TryGetValue(key, out var fallback) ? fallback
        : key;
}
