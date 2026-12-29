using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Shared.Components;

/// <summary>Ajustes → Plugins: estado, ajustes, actualizaciones y catálogo de los plugins del servidor.</summary>
public partial class PluginsPanel : ComponentBase, IDisposable
{
    private const long MaxPackage = 64L * 1024 * 1024;

    /// <summary>Un aviso para el usuario: el texto y si salió bien.</summary>
    [Parameter] public Action<string, bool>? OnMessage { get; set; }
    [Parameter] public EventCallback OnRestart { get; set; }

    private PluginStatus? _status;
    private PluginCatalogList? _catalog;
    private bool _loading = true;
    private bool _busy;
    private string? _openSettings;
    // Lo que se está escribiendo en cada ajuste (clave: proveedor + ajuste)
    private readonly Dictionary<string, string> _drafts = new();

    protected override async Task OnInitializedAsync()
    {
        TranslationService.OnLanguageChanged += Refresh;
        _status = await SettingsService.GetPluginStatusAsync();
        _loading = false;
        if (_status?.CanInstall != true) return;
        StateHasChanged(); // el catálogo se pide a internet: lo demás no lo espera
        _catalog = await SettingsService.GetPluginCatalogAsync();
    }

    public void Dispose() => TranslationService.OnLanguageChanged -= Refresh;

    private void Refresh() => _ = InvokeAsync(StateHasChanged);

    private IEnumerable<PluginInfo> Plugins => (_status?.Plugins ?? []).OrderByDescending(p => p.Official);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private bool IsDisabled(string id) => _status?.Disabled?.Any(d => Same(d, id)) == true;
    private bool IsKnown(string id) => _status?.Plugins?.Any(p => Same(p.Id, id)) == true;
    private PendingPlugin? PendingFor(string id) => _status?.Pending?.FirstOrDefault(p => Same(p.Id, id));
    private PluginCatalogItem? UpdateFor(string id) => _catalog?.Plugins?.FirstOrDefault(p => p.UpdateAvailable && Same(p.Id, id));

    /// <summary>Lo que se puede descargar y aún no está instalado ni esperando al reinicio.</summary>
    private List<PluginCatalogItem> Available => (_catalog?.Plugins ?? []).Where(p => !IsKnown(p.Id) && PendingFor(p.Id) == null).ToList();

    private List<PluginSettingInfo> SettingsOf(PluginInfo plugin) =>
        plugin.Loaded ? (_status?.Settings ?? []).Where(s => Same(s.PluginId, plugin.Id)).ToList() : [];

    private List<PluginSettingInfo> OrphanSettings =>
        (_status?.Settings ?? []).Where(s => s.PluginId == null || !IsKnown(s.PluginId)).ToList();

    private string PendingText(PendingPlugin pending) => pending.Action == "remove"
        ? TranslationService["Settings_PluginWillUninstall"]
        : TranslationService.Format("Settings_PluginWillInstall", pending.Version ?? "");

    private static string SettingId(PluginSettingInfo s) => $"{s.ProviderId}:{s.Key}";

    private string Localized(string en, string? es) =>
        TranslationService.CurrentLanguage.StartsWith("es", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(es) ? es : en;

    private async Task RunAsync(Func<Task<PluginStatus?>> action, string successKey)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            _status = await action() ?? _status;
            OnMessage?.Invoke(TranslationService[successKey], true);
        }
        catch (Exception ex)
        {
            OnMessage?.Invoke(TranslationService.Format("Settings_PluginsSaveError", TranslationService.ReportError(ex)), false);
        }
        finally
        {
            _busy = false;
        }
    }

    private Task SetAllowUnsignedAsync(bool allow) =>
        RunAsync(() => SettingsService.SetAllowUnsignedPluginsAsync(allow), allow ? "Settings_PluginsUnsignedOn" : "Settings_PluginsUnsignedOff");

    private Task SetEnabledAsync(PluginInfo plugin, bool enabled) =>
        RunAsync(() => SettingsService.SetPluginEnabledAsync(plugin.Id, enabled), enabled ? "Settings_PluginEnabledSaved" : "Settings_PluginDisabledSaved");

    private Task UninstallAsync(PluginInfo plugin) =>
        RunAsync(() => SettingsService.UninstallPluginAsync(plugin.Id), "Settings_PluginUninstallSaved");

    private Task CancelAsync(string id) =>
        RunAsync(() => SettingsService.CancelPendingPluginAsync(id), "Settings_PluginPendingCancelled");

    private Task InstallFromCatalogAsync(PluginCatalogItem item) =>
        RunAsync(() => SettingsService.InstallFromCatalogAsync(item.Id), "Settings_PluginInstallSaved");

    private Task InstallAsync(InputFileChangeEventArgs e)
    {
        if (!e.File.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            OnMessage?.Invoke(TranslationService["Settings_PluginInstallNotZip"], false);
            return Task.CompletedTask;
        }
        return RunAsync(async () =>
        {
            await using var stream = e.File.OpenReadStream(MaxPackage);
            return await SettingsService.InstallPluginAsync(stream, e.File.Name);
        }, "Settings_PluginInstallSaved");
    }

    private Task SaveSettingAsync(PluginSettingInfo setting, bool clear = false) =>
        RunAsync(async () =>
        {
            var value = clear ? "" : _drafts.GetValueOrDefault(SettingId(setting), "");
            var settings = await SettingsService.SavePluginSettingAsync(setting.ProviderId, setting.Key, value);
            _drafts.Remove(SettingId(setting));
            return _status! with { Settings = settings ?? _status.Settings };
        }, clear ? "Settings_PluginSettingCleared" : "Settings_PluginSettingSaved");
}
