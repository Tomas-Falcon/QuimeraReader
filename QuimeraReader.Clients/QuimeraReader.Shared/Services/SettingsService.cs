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
    Task RestartServerAsync();
    Task UpdateContainerAsync();
    Task<PluginStatus?> GetPluginStatusAsync();
    Task<PluginStatus?> SetAllowUnsignedPluginsAsync(bool allow);
    /// <summary>Guarda un ajuste de un proveedor de plugin (vacío lo borra) y devuelve los ajustes actualizados.</summary>
    Task<List<PluginSettingInfo>?> SavePluginSettingAsync(string providerId, string key, string? value);
}

/// <summary>Interruptores de plugins del servidor (QUIMERA_PLUGINS / QUIMERA_PLUGINS_DEV).</summary>
public sealed record PluginStatus(bool Enabled, bool DevMode, bool AllowUnsigned, List<PluginInfo>? Plugins = null, List<PluginSettingInfo>? Settings = null);

/// <summary>Un ajuste que pide un proveedor de un plugin (p. ej. una clave de API). Value es una máscara si es secreto.</summary>
public sealed record PluginSettingInfo(string ProviderId, string ProviderName, string Key, string LabelEn, string? LabelEs,
    string? DescriptionEn, string? DescriptionEs, bool Secret, bool HasValue, string? Value);

/// <summary>Un plugin del servidor: incluido ("bundled") o externo, cargado o con el motivo por el que no.</summary>
public sealed record PluginInfo(string Id, string Name, string Version, string Author, string Source, bool Loaded, string? Error, bool Official = false);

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
        catch { }
        return false;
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
}
