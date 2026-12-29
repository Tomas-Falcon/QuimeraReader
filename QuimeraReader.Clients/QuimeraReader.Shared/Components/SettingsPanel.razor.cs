using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using QuimeraReader.Shared.Models;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Shared.Components;

public partial class SettingsPanel : ComponentBase
{
    [Inject] public IBookService BookService { get; set; } = default!;
    [Inject] public IScanService ScanService { get; set; } = default!;
    [Inject] public ISettingsService SettingsService { get; set; } = default!;
    [Inject] public ToastService ToastService { get; set; } = default!;
    [Inject] public IServerConfigService ServerConfig { get; set; } = default!;
    [Inject] public NavigationManager NavManager { get; set; } = default!;
    [Inject] public HttpClient HttpClient { get; set; } = default!;
    [Inject] public ILogger<SettingsPanel> Logger { get; set; } = default!;

    private bool _isLoading = true;
    private bool _isSaving = false;
    private bool _isTestingClientConnection = false;
    private bool _isSendingLogs = false;
    private string _message = string.Empty;
    private string _clientServerUrl = string.Empty;

    private bool _isSuccess = false;
    private bool _isScanning = false;
    private ScanStatus? _scanStatus;
    private CancellationTokenSource _cts = new();

    private string _libraryRootPath = "/media";
    // /library es el volumen de Docker; el valor anterior (/app/media/books) estaba dentro del contenedor y se perdía al actualizar
    private string _outgoingLibraryPath = "/library";
    private bool _serverSettingsLoaded;
    private string _ingestionMode = "Move";
    private string _openAiKey = string.Empty;
    private string _googleBooksKey = string.Empty;
    private string _hardcoverKey = string.Empty;
    private bool _hardcoverSyncEnabled = false;
    private string _whisperModelPath = "ggml-base.bin";
    private string _whisperMode = "LocalServer";
    private string _openAiEndpoint = "https://api.openai.com/v1/";
    private bool _isDownloadingWhisper = false;
    private bool _isWhisperDownloaded = false;

    private bool IsMobileClient => ServerConfig?.GetType().Name.Contains("Mobile", StringComparison.OrdinalIgnoreCase) == true;
    // La página ya es solo para administradores (AdminOnly): el admin gestiona el servidor (plugins incluidos) desde
    // cualquier dispositivo, sin un interruptor escondido en la app
    private bool ShowServerAdminTabs => true;

    private class OptionItem
    {
        public string Text { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    // Solo idiomas con archivo de traducción (antes se ofrecían de/fr/it/pt sin traducir); misma fuente que la cabecera
    private List<OptionItem> _languageOptions => TranslationService.GetAvailableLanguages()
        .Select(l => new OptionItem { Text = $"{l.Name} ({l.Code.ToUpperInvariant()})", Value = l.Code })
        .ToList();

    private List<OptionItem> _ingestionModes => new()
    {
        new OptionItem { Text = TranslationService["Settings_ImportModeMove"], Value = "Move" },
        new OptionItem { Text = TranslationService["Settings_ImportModeLeaveInPlace"], Value = "LeaveInPlace" }
    };

    private void HandleLanguageChanged() => _ = InvokeAsync(StateHasChanged);

    private List<OptionItem> _whisperModes => new()
    {
        new OptionItem { Text = TranslationService["Settings_WhisperModeLocal"], Value = "LocalServer" },
        new OptionItem { Text = TranslationService["Settings_WhisperModeExternal"], Value = "ExternalApi" }
    };

    private void OnForceOfflineChanged(bool value)
    {
        NetworkStateService.SetForceOffline(value);
        ToastService.ShowSuccess(value ? TranslationService["Settings_OfflineEnabled"] : TranslationService["Settings_OnlineRestored"]);
        StateHasChanged();
    }

    private async Task OnLanguageChanged(object value)
    {
        if (value is string lang && !string.IsNullOrEmpty(lang))
        {
            await TranslationService.LoadLanguageAsync(lang);
        }
    }

    protected override async Task OnInitializedAsync()
    {
        // El idioma puede cambiarse también desde la cabecera mientras esta pantalla está abierta
        TranslationService.OnLanguageChanged += HandleLanguageChanged;

        if (ServerConfig?.ServerUrl != null)
        {
            _clientServerUrl = ServerConfig.ServerUrl;

        }

        // En móvil, mostrar las preferencias del cliente de inmediato sin esperar al servidor
        if (IsMobileClient)
        {
            _isLoading = false;
            StateHasChanged();
        }

        try
        {
            var settings = await SettingsService.GetSettingsAsync();
            if (settings.TryGetValue("IncomingScanFolder", out var incoming)) _libraryRootPath = incoming;
            if (settings.TryGetValue("LibraryRootPath", out var outgoing)) _outgoingLibraryPath = outgoing;
            if (settings.TryGetValue("IngestionMode", out var mode)) _ingestionMode = mode;
            if (settings.TryGetValue("OpenAIApiKey", out var openai)) _openAiKey = openai;
            if (settings.TryGetValue("GoogleBooksApiKey", out var gbooks)) _googleBooksKey = gbooks;
            if (settings.TryGetValue("HardcoverApiKey", out var hardcover)) _hardcoverKey = hardcover;
            if (settings.TryGetValue("HardcoverSyncEnabled", out var hSync)) _hardcoverSyncEnabled = bool.TryParse(hSync, out var b) && b;
            if (settings.TryGetValue("WhisperModelPath", out var whisper)) _whisperModelPath = whisper;
            if (settings.TryGetValue("WhisperMode", out var wMode)) _whisperMode = wMode;
            if (settings.TryGetValue("OpenAIEndpoint", out var wEndpoint)) _openAiEndpoint = wEndpoint;
            _serverSettingsLoaded = true;

            if (ShowServerAdminTabs)
            {
                _isWhisperDownloaded = await SettingsService.CheckWhisperModelStatusAsync();
                _pluginStatus = await SettingsService.GetPluginStatusAsync();
            }
        }
        catch (Exception ex)
        {
            if (!IsMobileClient)
            {
                ShowMessage(TranslationService.Format("Settings_LoadError", TranslationService.ReportError(ex)), false);
            }
            else ClientLog.Swallowed(ex, "Cargar los ajustes del servidor");
        }
        finally
        {
            _isLoading = false;
            StateHasChanged();
        }

        _ = PollStatusAsync();
    }

    private async Task SendDiagnosticLogAsync()
    {
        _isSendingLogs = true;
        StateHasChanged();

        try
        {
            Logger.LogInformation("Reporte de diagnóstico manual enviado desde el cliente móvil. ServerUrl={Url}", _clientServerUrl);
            var payload = new List<ClientLogDto>
            {
                new ClientLogDto
                {
                    Level = "Information",
                    Message = $"[DiagnosticReport] Ping manual desde Ajustes del Cliente Android (ServerUrl={_clientServerUrl}, ForceOffline={NetworkStateService.IsForceOffline})",
                    CreatedAt = DateTime.UtcNow
                }
            };
            var response = await HttpClient.PostAsJsonAsync("api/Logs", payload);
            if (response.IsSuccessStatusCode)
            {
                ToastService.ShowSuccess(TranslationService["Settings_LogsSent"]);
            }
            else
            {
                ToastService.ShowError(TranslationService.Format("Settings_LogsServerStatus", (int)response.StatusCode));
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error al enviar reporte de diagnóstico manual.");
            ToastService.ShowError(TranslationService["Settings_LogsFailed"]);
        }
        finally
        {
            _isSendingLogs = false;
            StateHasChanged();
        }
    }

    private async Task PollStatusAsync()
    {
        try
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                await Task.Delay(2000, _cts.Token);
                if (ShowServerAdminTabs && !NetworkStateService.IsOffline)
                {
                    _scanStatus = await ScanService.GetScanStatusAsync();
                    StateHasChanged();
                }
            }
        }
        catch (Exception ignored) { ClientLog.Swallowed(ignored, "Consultar el estado del escaneo"); }
    }

    public void Dispose()
    {
        TranslationService.OnLanguageChanged -= HandleLanguageChanged;
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task SaveSettingsAsync()
    {
        // Guardar sin haber leído los ajustes del servidor pisaría las rutas y claves reales con los valores por defecto
        if (!_serverSettingsLoaded)
        {
            ShowMessage(TranslationService["Settings_ReadBeforeSaveFailed"], false);
            return;
        }

        _isSaving = true;
        _message = string.Empty;
        StateHasChanged();

        try
        {
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "IncomingScanFolder", Value = _libraryRootPath });
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "LibraryRootPath", Value = _outgoingLibraryPath });
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "IngestionMode", Value = _ingestionMode });
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "OpenAIApiKey", Value = _openAiKey });
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "GoogleBooksApiKey", Value = _googleBooksKey });
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "HardcoverApiKey", Value = _hardcoverKey });
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "HardcoverSyncEnabled", Value = _hardcoverSyncEnabled.ToString() });
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "WhisperModelPath", Value = _whisperModelPath });
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "WhisperMode", Value = _whisperMode });
            await SettingsService.SaveSettingAsync(new SystemSetting { Key = "OpenAIEndpoint", Value = _openAiEndpoint });
            
            ShowMessage(TranslationService["Settings_Saved"], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_SaveError", TranslationService.ReportError(ex)), false);
        }
        finally
        {
            _isSaving = false;
            StateHasChanged();
        }
    }

    private async Task SaveClientConfig()
    {
        if (string.IsNullOrWhiteSpace(_clientServerUrl)) return;

        if (ServerAddress.Normalize(_clientServerUrl) is not { } url)
        {
            ToastService.ShowError(TranslationService["Settings_InvalidUrl"]);
            return;
        }

        _isTestingClientConnection = true;
        StateHasChanged();
        var found = await ServerAddress.FindAsync(url);
        _isTestingClientConnection = false;
        if (found == null)
        {
            ToastService.ShowError(TranslationService["Settings_ConnectionFailed"]);
            return;
        }

        // El token es de la sesión en el servidor anterior: con otro servidor hay que volver a entrar
        var changed = !ServerAddress.Same(ServerConfig.ServerUrl, found);
        if (changed) ServerConfig.SaveAuthToken(null);
        ServerConfig.SaveServerUrl(found);
        ToastService.ShowSuccess(TranslationService["Settings_ConnectionSuccess"]);
        await Task.Delay(1500);
        _reloading = true;
        if (changed && NetworkStateService.IsForceOffline) NetworkStateService.SetForceOffline(false);
        NavManager.NavigateTo(NavManager.Uri, forceLoad: true);
    }

    // Igual que en MainLayout: lo que se pinte durante la recarga puede romper la página nueva
    private bool _reloading;

    protected override bool ShouldRender() => !_reloading;

    private async Task DownloadWhisperModelAsync()
    {
        _isDownloadingWhisper = true;
        _message = string.Empty;
        StateHasChanged();
        
        try
        {
            await SettingsService.DownloadWhisperModelAsync();
            _isWhisperDownloaded = true;
            ShowMessage(TranslationService["Settings_ModelDownloaded"], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_DownloadError", TranslationService.ReportError(ex)), false);
        }
        finally
        {
            _isDownloadingWhisper = false;
            StateHasChanged();
        }
    }

    private async Task TriggerScanAsync()
    {
        _isScanning = true;
        _message = string.Empty;
        StateHasChanged();

        try
        {
            var response = await ScanService.TriggerScanAsync(new { FolderPath = _libraryRootPath });
            ShowMessage(TranslationService["Settings_ScanStarted"], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_ScanStartError", TranslationService.ReportError(ex)), false);
        }
        finally
        {
            _isScanning = false;
            StateHasChanged();
        }
    }

    private async Task CancelScanAsync()
    {
        try
        {
            await ScanService.CancelScanAsync();
            ShowMessage(TranslationService["Settings_ScanCancelled"], true);
            if (_scanStatus != null) _scanStatus.IsScanning = false;
            _isScanning = false;
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_ScanCancelError", TranslationService.ReportError(ex)), false);
        }
    }

    private async Task RescanMetadataAsync()
    {
        try
        {
            await ScanService.RescanMetadataAsync();
            ShowMessage(TranslationService["Settings_MetadataStarted"], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_MetadataError", TranslationService.ReportError(ex)), false);
        }
    }

    private async Task MergeDuplicatesAsync()
    {
        try
        {
            await ScanService.MergeDuplicatesAsync();
            ShowMessage(TranslationService["Settings_DuplicatesDone"], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_DuplicatesError", TranslationService.ReportError(ex)), false);
        }
    }

    private bool _isRestoring;
    private bool _dedupRunning;
    private bool _dedupAnalyzed;
    private string? _dedupStatus;

    private async Task RestoreBackupAsync(Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs e)
    {
        _isRestoring = true;
        try
        {
            using var content = new MultipartFormDataContent();
            // Un ZIP completo puede pesar varios GB
            var stream = e.File.OpenReadStream(maxAllowedSize: 20L * 1024 * 1024 * 1024);
            content.Add(new StreamContent(stream), "file", e.File.Name);
            // El cliente general corta a los 25 s: subir y restaurar un ZIP grande lleva más
            using var uploadClient = new HttpClient { BaseAddress = HttpClient.BaseAddress, Timeout = Timeout.InfiniteTimeSpan };
            if (!string.IsNullOrEmpty(ServerConfig.AuthToken)) uploadClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ServerConfig.AuthToken);
            var response = await uploadClient.PostAsync("api/maintenance/backup/restore", content);
            var report = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            if (!response.IsSuccessStatusCode)
            {
                ShowMessage(report.TryGetProperty("error", out var error) ? error.GetString() ?? TranslationService["Settings_RestoreError"] : TranslationService["Settings_RestoreError"], false);
                return;
            }

            int Get(string name) => report.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : 0;
            int Count(string name) => report.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Array ? v.GetArrayLength() : 0;
            int found = Get("matchedByHash") + Get("matchedByIsbn") + Get("matchedByTitle");
            ShowMessage(TranslationService.Format("Settings_Restored", found, Get("imported"), Get("annotationsAdded"), Get("audioTracksAdded"), Count("notFound")), Count("errors") == 0);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_RestoreException", TranslationService.ReportError(ex)), false);
        }
        finally
        {
            _isRestoring = false;
        }
    }

    private PluginStatus? _pluginStatus;
    private bool _pluginBusy;

    private async Task ToggleAllowUnsignedAsync(bool allow)
    {
        _pluginBusy = true;
        try
        {
            _pluginStatus = await SettingsService.SetAllowUnsignedPluginsAsync(allow) ?? _pluginStatus;
            ShowMessage(TranslationService[allow ? "Settings_PluginsUnsignedOn" : "Settings_PluginsUnsignedOff"], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_PluginsSaveError", TranslationService.ReportError(ex)), false);
        }
        finally
        {
            _pluginBusy = false;
        }
    }


    private bool IsPluginDisabled(string id) =>
        _pluginStatus?.Disabled?.Any(d => d.Equals(id, StringComparison.OrdinalIgnoreCase)) == true;

    private PendingPlugin? PendingFor(string id) =>
        _pluginStatus?.Pending?.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private string PendingText(PendingPlugin pending) => pending.Action == "remove"
        ? TranslationService["Settings_PluginWillUninstall"]
        : string.Format(TranslationService["Settings_PluginWillInstall"], pending.Version ?? "");

    private async Task RunPluginActionAsync(Func<Task<PluginStatus?>> action, string successKey)
    {
        _pluginBusy = true;
        try
        {
            _pluginStatus = await action() ?? _pluginStatus;
            ShowMessage(TranslationService[successKey], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_PluginsSaveError", TranslationService.ReportError(ex)), false);
        }
        finally
        {
            _pluginBusy = false;
        }
    }

    private Task SetPluginEnabledAsync(PluginInfo plugin, bool enabled) =>
        RunPluginActionAsync(() => SettingsService.SetPluginEnabledAsync(plugin.Id, enabled),
            enabled ? "Settings_PluginEnabledSaved" : "Settings_PluginDisabledSaved");

    private Task UninstallPluginAsync(PluginInfo plugin) =>
        RunPluginActionAsync(() => SettingsService.UninstallPluginAsync(plugin.Id), "Settings_PluginUninstallSaved");

    private Task CancelPendingPluginAsync(string id) =>
        RunPluginActionAsync(() => SettingsService.CancelPendingPluginAsync(id), "Settings_PluginPendingCancelled");

    private const long MaxPluginPackage = 64L * 1024 * 1024;

    private async Task InstallPluginAsync(Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs e)
    {
        var file = e.File;
        if (!file.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ShowMessage(TranslationService["Settings_PluginInstallNotZip"], false);
            return;
        }
        await RunPluginActionAsync(async () =>
        {
            await using var stream = file.OpenReadStream(MaxPluginPackage);
            return await SettingsService.InstallPluginAsync(stream, file.Name);
        }, "Settings_PluginInstallSaved");
    }
    // Lo que se está escribiendo en cada ajuste de plugin (clave: proveedor + ajuste)
    private readonly Dictionary<string, string> _pluginSettingDrafts = new();

    private static string PluginSettingId(PluginSettingInfo s) => $"{s.ProviderId}:{s.Key}";

    private string PluginText(string en, string? es) =>
        TranslationService.CurrentLanguage.StartsWith("es", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(es) ? es : en;

    private async Task SavePluginSettingAsync(PluginSettingInfo setting, bool clear = false)
    {
        if (_pluginStatus == null) return;
        _pluginBusy = true;
        try
        {
            var value = clear ? "" : _pluginSettingDrafts.GetValueOrDefault(PluginSettingId(setting), "");
            var settings = await SettingsService.SavePluginSettingAsync(setting.ProviderId, setting.Key, value);
            _pluginStatus = _pluginStatus with { Settings = settings ?? _pluginStatus.Settings };
            _pluginSettingDrafts.Remove(PluginSettingId(setting));
            ShowMessage(TranslationService[clear ? "Settings_PluginSettingCleared" : "Settings_PluginSettingSaved"], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_PluginsSaveError", TranslationService.ReportError(ex)), false);
        }
        finally
        {
            _pluginBusy = false;
        }
    }

    private bool _resetBusy;
    private bool _resetPlanReady;
    private string _resetConfirm = "";
    private string? _resetStatus;

    /// <summary>Lanza un trabajo de mantenimiento y espera a que termine, mostrando fase y progreso.</summary>
    private async Task<System.Text.Json.JsonElement?> RunJobAsync(string startUrl, string statusUrl, Func<System.Text.Json.JsonElement, System.Text.Json.JsonElement> pick, string label)
    {
        var start = await HttpClient.PostAsync(startUrl, null);
        if (!start.IsSuccessStatusCode && start.StatusCode != System.Net.HttpStatusCode.Conflict)
        {
            var body = await start.Content.ReadAsStringAsync();
            _resetStatus = TranslationService.Format("Common_Error", body);
            return null;
        }
        while (true)
        {
            await Task.Delay(3000, _cts.Token);
            var status = pick(await HttpClient.GetFromJsonAsync<System.Text.Json.JsonElement>(statusUrl, _cts.Token));
            if (!status.GetProperty("running").GetBoolean()) return status;
            var phase = status.TryGetProperty("phase", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String ? p.GetString() : label;
            var count = status.GetProperty("progress").GetInt32();
            var elapsed = status.TryGetProperty("startedAt", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.String ? DateTime.UtcNow - s.GetDateTime().ToUniversalTime() : TimeSpan.Zero;
            _resetStatus = $"{phase}...{(count > 0 ? " " + TranslationService.Count(count, "Count_Books") : "")} ({(int)elapsed.TotalMinutes}:{elapsed.Seconds:D2})";
            StateHasChanged();
        }
    }

    private async Task PlanResetAsync()
    {
        _resetBusy = true;
        _resetPlanReady = false;
        _resetStatus = TranslationService["Settings_ResetChecking"];
        try
        {
            var status = await RunJobAsync("api/maintenance/reset/plan", "api/maintenance/reset", s => s.GetProperty("plan"), TranslationService["Settings_ResetPhaseChecking"]);
            if (status == null) return;
            if (status.Value.TryGetProperty("error", out var err) && err.ValueKind == System.Text.Json.JsonValueKind.String) { _resetStatus = TranslationService.Format("Common_Error", err.GetString()); return; }

            var r = status.Value.GetProperty("result");
            int Get(string name) => r.GetProperty(name).GetInt32();
            var blockers = r.GetProperty("blockers").EnumerateArray().Select(b => "⚠ " + b.GetString()).ToList();
            _resetStatus =
                TranslationService.Format("Settings_ResetPlan", Get("totalBooks"), Get("booksWithFile"), Get("booksWithoutFile"), Get("booksWithHash"),
                    Get("booksWithUserData"), Get("universes"), Get("libraryOnlyEpubs"), Get("settingsKept"), Get("unmatchedAudiosKept")) +
                (blockers.Count > 0 ? "\n" + string.Join("\n", blockers) : "");
            _resetPlanReady = r.GetProperty("canRun").GetBoolean();
        }
        catch (OperationCanceledException ignored) { ClientLog.Swallowed(ignored, "Plan de reinicio cancelado"); }
        catch (Exception ex) { _resetStatus = TranslationService.Format("Common_Error", TranslationService.ReportError(ex)); }
        finally
        {
            _resetBusy = false;
            StateHasChanged();
        }
    }

    private async Task RunResetAsync()
    {
        _resetBusy = true;
        _resetStatus = TranslationService["Settings_ResetStarting"];
        try
        {
            var status = await RunJobAsync($"api/maintenance/reset/run?confirm={_resetConfirm}", "api/maintenance/reset", s => s.GetProperty("reset"), TranslationService["Settings_ResetPhaseEmptying"]);
            if (status == null) return;
            if (status.Value.TryGetProperty("error", out var err) && err.ValueKind == System.Text.Json.JsonValueKind.String) { _resetStatus = TranslationService.Format("Common_Error", err.GetString()); return; }

            var r = status.Value.GetProperty("result");
            var restore = r.GetProperty("restore");
            int found = restore.GetProperty("matchedByHash").GetInt32() + restore.GetProperty("imported").GetInt32();
            _resetStatus =
                TranslationService.Format("Settings_ResetDone", r.GetProperty("booksDeleted").GetInt32(), r.GetProperty("metadataCached").GetInt32(),
                    found, r.GetProperty("libraryOnlyImported").GetInt32(), r.GetProperty("databaseSnapshot").GetString());
            _resetPlanReady = false;
            _resetConfirm = "";
        }
        catch (OperationCanceledException ignored) { ClientLog.Swallowed(ignored, "Reinicio cancelado"); }
        catch (Exception ex) { _resetStatus = TranslationService.Format("Common_Error", TranslationService.ReportError(ex)); }
        finally
        {
            _resetBusy = false;
            StateHasChanged();
        }
    }

    private bool _coversRunning;
    private string? _coversStatus;

    private async Task RepairCoversAsync()
    {
        _coversRunning = true;
        _coversStatus = TranslationService["Settings_RepairingCovers"];
        try
        {
            await HttpClient.PostAsync("api/maintenance/covers/run?online=true", null);
            System.Text.Json.JsonElement status;
            while (true)
            {
                await Task.Delay(3000, _cts.Token);
                status = await HttpClient.GetFromJsonAsync<System.Text.Json.JsonElement>("api/maintenance/covers", _cts.Token);
                if (!status.GetProperty("running").GetBoolean()) break;
                _coversStatus = TranslationService.Format("Settings_RepairingCoversProgress", status.GetProperty("progress").GetInt32());
                StateHasChanged();
            }

            if (status.TryGetProperty("error", out var error) && error.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                _coversStatus = TranslationService.Format("Common_Error", error.GetString());
                return;
            }
            var r = status.GetProperty("result");
            int Get(string name) => r.GetProperty(name).GetInt32();
            _coversStatus = TranslationService.Format("Settings_RepairCoversDone", Get("fromEpub"), Get("fromOnline"), Get("notFound"), Get("alreadyOk"), Get("skippedMissingEpub"));
        }
        catch (OperationCanceledException ignored) { ClientLog.Swallowed(ignored, "Reparar portadas cancelado"); }
        catch (Exception ex)
        {
            _coversStatus = TranslationService.Format("Common_Error", TranslationService.ReportError(ex));
        }
        finally
        {
            _coversRunning = false;
            StateHasChanged();
        }
    }

    private async Task RunDuplicatesAsync(bool apply)
    {
        _dedupRunning = true;
        _dedupStatus = apply ? TranslationService["Settings_DedupJoining"] : TranslationService["Settings_DedupAnalyzing"];
        try
        {
            await HttpClient.PostAsync($"api/maintenance/duplicates/run?apply={apply.ToString().ToLowerInvariant()}", null);
            System.Text.Json.JsonElement status;
            do
            {
                await Task.Delay(2000, _cts.Token);
                status = await HttpClient.GetFromJsonAsync<System.Text.Json.JsonElement>("api/maintenance/duplicates", _cts.Token);
            } while (status.GetProperty("running").GetBoolean());

            if (status.TryGetProperty("error", out var error) && error.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                _dedupStatus = TranslationService.Format("Common_Error", error.GetString());
                return;
            }

            var r = status.GetProperty("result");
            int Get(string name) => r.GetProperty(name).GetInt32();
            int same = Get("hashDuplicates"), missing = Get("missingMergedIntoCopy");
            int kept = r.GetProperty("missingKeptWithUserData").GetArrayLength();
            _dedupStatus = apply
                ? TranslationService.Format("Settings_DedupApplied", Get("deleted"), Get("transferredUserData"))
                : TranslationService.Format("Settings_DedupAnalysis", same, missing, Get("transferredUserData"), Get("missingOrphans"), kept, Get("booksWithHash"), Get("totalBooks"));
            _dedupAnalyzed = !apply;
        }
        catch (OperationCanceledException ignored) { ClientLog.Swallowed(ignored, "Duplicados cancelado"); }
        catch (Exception ex)
        {
            _dedupStatus = TranslationService.Format("Common_Error", TranslationService.ReportError(ex));
        }
        finally
        {
            _dedupRunning = false;
            StateHasChanged();
        }
    }

    private void ShowMessage(string message, bool isSuccess)
    {
        if (isSuccess)
        {
            ToastService.ShowSuccess(message);
        }
        else
        {
            ToastService.ShowError(message);
        }
    }

    private async Task RestartContainerAsync()
    {
        try
        {
            await SettingsService.RestartServerAsync();
            ShowMessage(TranslationService["Settings_RestartSent"], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_RestartError", TranslationService.ReportError(ex)), false);
        }
    }

    private async Task UpdateContainerAsync()
    {
        try
        {
            await SettingsService.UpdateContainerAsync();
            ShowMessage(TranslationService["Settings_UpdateSent"], true);
        }
        catch (Exception ex)
        {
            ShowMessage(TranslationService.Format("Settings_UpdateError", TranslationService.ReportError(ex)), false);
        }
    }
}
