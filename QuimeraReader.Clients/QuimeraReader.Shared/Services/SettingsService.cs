using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

public interface ISettingsService
{
    Task<Dictionary<string, string>> GetSettingsAsync();
    Task SaveSettingAsync(SystemSetting setting);
    Task DownloadWhisperModelAsync();
    Task<bool> CheckWhisperModelStatusAsync();
    /// <summary>Alineaciones en cola, en marcha o fallidas (de un libro o de todos). null si no se pudo leer.</summary>
    Task<List<AlignmentStatus>?> GetAlignmentStatusAsync(int? bookId = null);
    /// <summary>Reintenta las alineaciones fallidas: la de un libro o todas.</summary>
    Task RetryAlignmentAsync(int? bookId = null);
    Task RestartServerAsync();
    Task UpdateContainerAsync();
    Task<PluginStatus?> GetPluginStatusAsync();
    Task<PluginStatus?> SetAllowUnsignedPluginsAsync(bool allow);
    /// <summary>Guarda un ajuste de un proveedor de plugin (vacío lo borra) y devuelve los ajustes actualizados.</summary>
    Task<List<PluginSettingInfo>?> SavePluginSettingAsync(string providerId, string key, string? value);
    /// <summary>Activa o desactiva un plugin (se aplica al reiniciar).</summary>
    Task<PluginStatus?> SetPluginEnabledAsync(string id, bool enabled);
    /// <summary>Sube un .zip de plugin para instalarlo o actualizarlo al reiniciar.</summary>
    Task<PluginStatus?> InstallPluginAsync(Stream zip, string fileName);
    Task<PluginStatus?> UninstallPluginAsync(string id);
    Task<PluginStatus?> CancelPendingPluginAsync(string id);
    /// <summary>Plugins que se pueden descargar; null si el servidor es anterior a esto o no responde.</summary>
    Task<PluginCatalogList?> GetPluginCatalogAsync();
    /// <summary>El servidor descarga e instala (o actualiza) un plugin del catálogo; se aplica al reiniciar.</summary>
    Task<PluginStatus?> InstallFromCatalogAsync(string id);
}

/// <summary>Estado de alineación de un libro: "PENDING_SYNC", "PROCESSING" o "ERROR" (con el motivo en Code y Message).</summary>
public sealed record AlignmentStatus(int BookId, string Title, string Status, string? Code = null, string? Message = null);

/// <summary>Interruptores de plugins del servidor (QUIMERA_PLUGINS / QUIMERA_PLUGINS_DEV).</summary>
public sealed record PluginStatus(bool Enabled, bool DevMode, bool AllowUnsigned, List<PluginInfo>? Plugins = null, List<PluginSettingInfo>? Settings = null,
    List<string>? Disabled = null, List<PendingPlugin>? Pending = null, List<PluginFormatInfo>? Formats = null, bool RestartRequired = false, bool CanInstall = false);

/// <summary>Catálogo de plugins descargables. Available = false: el servidor no pudo leerlo.</summary>
public sealed record PluginCatalogList(bool Available, List<PluginCatalogItem>? Plugins = null);

/// <summary>Un plugin del catálogo. InstalledVersion: la del servidor, si está. Problem: por qué no se puede instalar en él.</summary>
public sealed record PluginCatalogItem(string Id, string Name, string Version, string? Author = null, string? Description = null, string? Homepage = null,
    bool Official = false, string? InstalledVersion = null, bool UpdateAvailable = false, string? Problem = null);

/// <summary>Algo pendiente para el siguiente arranque: "install" (instalar o actualizar) o "remove".</summary>
public sealed record PendingPlugin(string Id, string Action, string? Name = null, string? Version = null);

/// <summary>Qué plugin abre una extensión. Active = false: ese plugin ya no está y sus libros no se abren. Contenders: otros que la piden.</summary>
public sealed record PluginFormatInfo(string Extension, string FormatId, string PluginId, string PluginName, bool Active, List<string>? Contenders = null);

/// <summary>El servidor rechazó un cambio de plugins; Message es su motivo.</summary>
public sealed class PluginActionException(string message) : Exception(message);

/// <summary>Un ajuste que pide un proveedor de un plugin (p. ej. una clave de API). Value es una máscara si es secreto.</summary>
public sealed record PluginSettingInfo(string ProviderId, string ProviderName, string Key, string LabelEn, string? LabelEs,
    string? DescriptionEn, string? DescriptionEs, bool Secret, bool HasValue, string? Value, string? PluginId = null);

/// <summary>Un plugin del servidor: incluido ("bundled") o externo, cargado o con el motivo por el que no.</summary>
public sealed record PluginInfo(string Id, string Name, string Version, string Author, string Source, bool Loaded, string? Error, bool Official = false,
    bool Disabled = false, string? Replaces = null, string? Description = null);

public class SettingsService : ISettingsService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<SettingsService> _logger;
    private static Dictionary<string, string>? _cachedSettings;
    private static DateTime _settingsCacheTime = DateTime.MinValue;

    public SettingsService(HttpClient httpClient, ILogger<SettingsService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<Dictionary<string, string>> GetSettingsAsync()
    {
        if (_cachedSettings != null && (DateTime.UtcNow - _settingsCacheTime) < TimeSpan.FromMinutes(2))
        {
            return _cachedSettings;
        }

        try
        {
            _logger.LogInformation("[SettingsService] Obteniendo configuraciones del servidor.");
            var settings = await _httpClient.GetFromJsonAsync<Dictionary<string, string>>("api/Settings");
            if (settings != null && settings.Count > 0)
            {
                _cachedSettings = settings;
                _settingsCacheTime = DateTime.UtcNow;
                return settings;
            }
            return _cachedSettings ?? new Dictionary<string, string>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SettingsService] Error obteniendo configuraciones.");
            return _cachedSettings ?? new Dictionary<string, string>();
        }
    }

    public async Task SaveSettingAsync(SystemSetting setting)
    {
        try
        {
            _logger.LogInformation("[SettingsService] Guardando configuración: {Key}", setting.Key);
            var response = await _httpClient.PostAsJsonAsync("api/Settings", setting);
            response.EnsureSuccessStatusCode();
            if (_cachedSettings != null && !string.IsNullOrEmpty(setting.Key))
            {
                _cachedSettings[setting.Key] = setting.Value ?? "";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SettingsService] Error guardando configuración: {Key}", setting.Key);
            throw;
        }
    }

    public async Task DownloadWhisperModelAsync()
    {
        try
        {
            _logger.LogInformation("[SettingsService] Solicitando descarga del modelo Whisper.");
            var response = await _httpClient.PostAsync("api/Settings/whisper/download", null);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SettingsService] Error solicitando descarga del modelo Whisper.");
            throw;
        }
    }

    public async Task<bool> CheckWhisperModelStatusAsync()
    {
        try
        {
            var response = await _httpClient.GetAsync("api/Settings/whisper/status");
            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>();
                return result?["isDownloaded"]?.GetValue<bool>() ?? false;
            }
        }
        catch (Exception ignored) { ClientLog.Swallowed(ignored, "Consultar el modelo de Whisper"); }
        return false;
    }

    public async Task<List<AlignmentStatus>?> GetAlignmentStatusAsync(int? bookId = null)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<List<AlignmentStatus>>("api/settings/whisper/books" + (bookId is { } id ? $"?bookId={id}" : ""));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SettingsService] No se pudo leer el estado de las alineaciones.");
            return null;
        }
    }

    public async Task RetryAlignmentAsync(int? bookId = null)
    {
        using var response = await _httpClient.PostAsync("api/settings/whisper/retry" + (bookId is { } id ? $"?bookId={id}" : ""), null);
        response.EnsureSuccessStatusCode();
    }

    public async Task RestartServerAsync()
    {
        try
        {
            _logger.LogInformation("[SettingsService] Solicitando reinicio del servidor.");
            await _httpClient.PostAsync("api/settings/restart", null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SettingsService] Error al intentar reiniciar el servidor.");
            throw;
        }
    }
    
    public async Task UpdateContainerAsync()
    {
        try
        {
            _logger.LogInformation("[SettingsService] Solicitando actualización y reinicio del contenedor.");
            await _httpClient.PostAsync("api/settings/update-container", null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SettingsService] Error al intentar actualizar el contenedor.");
            throw;
        }
    }

    public async Task<PluginStatus?> GetPluginStatusAsync()
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<PluginStatus>("api/settings/plugins");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SettingsService] No se pudo leer el estado de los plugins.");
            return null;
        }
    }

    public async Task<PluginStatus?> SetAllowUnsignedPluginsAsync(bool allow)
    {
        var response = await _httpClient.PutAsJsonAsync("api/settings/plugins/allow-unsigned", allow);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PluginStatus>();
    }

    public async Task<List<PluginSettingInfo>?> SavePluginSettingAsync(string providerId, string key, string? value)
    {
        var response = await _httpClient.PutAsJsonAsync("api/settings/plugins/settings", new { providerId, key, value });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<PluginSettingInfo>>();
    }

    public async Task<PluginStatus?> SetPluginEnabledAsync(string id, bool enabled) =>
        await ReadStatusAsync(await _httpClient.PutAsJsonAsync($"api/settings/plugins/{Uri.EscapeDataString(id)}/enabled", enabled));

    public async Task<PluginStatus?> InstallPluginAsync(Stream zip, string fileName)
    {
        using var content = new MultipartFormDataContent();
        var file = new StreamContent(zip);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", fileName);
        return await ReadStatusAsync(await _httpClient.PostAsync("api/settings/plugins/install", content));
    }

    public async Task<PluginStatus?> UninstallPluginAsync(string id) =>
        await ReadStatusAsync(await _httpClient.DeleteAsync($"api/settings/plugins/{Uri.EscapeDataString(id)}"));

    public async Task<PluginStatus?> CancelPendingPluginAsync(string id) =>
        await ReadStatusAsync(await _httpClient.PostAsync($"api/settings/plugins/{Uri.EscapeDataString(id)}/cancel", null));

    public async Task<PluginCatalogList?> GetPluginCatalogAsync()
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<PluginCatalogList>("api/settings/plugins/catalog");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SettingsService] No se pudo leer el catálogo de plugins.");
            return null;
        }
    }

    public async Task<PluginStatus?> InstallFromCatalogAsync(string id) =>
        await ReadStatusAsync(await _httpClient.PostAsync($"api/settings/plugins/catalog/{Uri.EscapeDataString(id)}/install", null));

    // El servidor explica los rechazos en {"error": "..."}: se pasan tal cual a la interfaz
    private static async Task<PluginStatus?> ReadStatusAsync(HttpResponseMessage response)
    {
        using (response)
        {
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<PluginStatus>();
            var body = await response.Content.ReadAsStringAsync();
            string? error = null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Name.Equals("error", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == System.Text.Json.JsonValueKind.String) error = p.Value.GetString();
            }
            catch (System.Text.Json.JsonException ignored) { ClientLog.Swallowed(ignored, "Leer el error del servidor"); }
            throw new PluginActionException(error ?? $"HTTP {(int)response.StatusCode}");
        }
    }
}
