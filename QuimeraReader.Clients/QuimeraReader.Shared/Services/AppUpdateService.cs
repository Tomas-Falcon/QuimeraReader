using System.Net.Http.Json;

namespace QuimeraReader.Shared.Services;

public enum AppUpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    /// <summary>Falta el permiso "Instalar apps desconocidas": se abrió la pantalla del sistema para darlo.</summary>
    NeedsPermission,
    /// <summary>Se abrió el instalador del sistema; Android pide confirmar y reinicia la app.</summary>
    Installing,
    ReadOnlyFolder,
    Failed
}

public enum AppInstallResult
{
    Started,
    NeedsPermission,
    /// <summary>Escritorio: la app está en una carpeta en la que no se puede escribir.</summary>
    ReadOnlyFolder,
    Failed
}

/// <summary>
/// Busca una versión nueva de la app en las releases de GitHub, la descarga y abre el instalador.
/// Solo se registra en las apps que saben instalarse (Android, Windows y Linux); la web se actualiza con el servidor.
/// </summary>
public interface IAppUpdateService
{
    /// <summary>La build tiene canal (la generó el CI): las builds locales no buscan actualizaciones.</summary>
    bool IsEnabled { get; }
    string? Channel { get; }
    string CurrentVersion { get; }
    int CurrentVersionCode { get; }

    AppUpdateState State { get; }
    AppUpdateManifest? Available { get; }
    /// <summary>0–1 durante la descarga; null si no se conoce el tamaño.</summary>
    double? DownloadProgress { get; }

    /// <summary>Comprobar al abrir la app (como mucho cada 6 h) y avisar.</summary>
    bool AutoCheck { get; set; }

    event Action? Changed;

    /// <summary>Comprobación automática: respeta el intervalo y AutoCheck. Devuelve la versión nueva si la hay.</summary>
    Task<AppUpdateManifest?> CheckIfDueAsync();

    Task<AppUpdateManifest?> CheckAsync();

    Task<AppInstallResult> DownloadAndInstallAsync();

    /// <summary>¿Ya se avisó de esta versión en las últimas 24 h?</summary>
    bool WasNotified(AppUpdateManifest manifest);
    void MarkNotified(AppUpdateManifest manifest);
}

/// <summary>
/// Lógica común (descarga del manifiesto y del APK, estado y progreso). Cada plataforma pone la versión instalada,
/// dónde guarda preferencias y cómo lanza el instalador.
/// </summary>
public abstract class AppUpdateServiceBase : IAppUpdateService
{
    private const string LastCheckKey = "AppUpdate_LastCheck";
    private const string NotifiedKey = "AppUpdate_NotifiedVersionCode";
    private const string AutoCheckKey = "AppUpdate_AutoCheck";

    // Cliente propio (no el del servidor de QuimeraReader): GitHub redirige a su CDN y no lleva la sesión
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public abstract string? Channel { get; }
    public abstract string CurrentVersion { get; }
    public abstract int CurrentVersionCode { get; }

    protected abstract string? GetPreference(string key);
    protected abstract void SetPreference(string key, string? value);
    protected virtual string ManifestFileName => AppUpdatePolicy.AndroidManifestFileName;
    /// <summary>Carpeta donde dejar el APK descargado (debe poder compartirse con el instalador).</summary>
    protected abstract string DownloadDirectory { get; }
    protected abstract Task<AppInstallResult> LaunchInstallerAsync(string apkPath);

    public bool IsEnabled => AppUpdatePolicy.ManifestUrl(Channel, ManifestFileName) is not null;
    public AppUpdateState State { get; private set; } = AppUpdateState.Idle;
    public AppUpdateManifest? Available { get; private set; }
    public double? DownloadProgress { get; private set; }
    public event Action? Changed;

    public bool AutoCheck
    {
        get => GetPreference(AutoCheckKey) != "false";
        set { SetPreference(AutoCheckKey, value ? null : "false"); Changed?.Invoke(); }
    }

    public async Task<AppUpdateManifest?> CheckIfDueAsync()
    {
        if (!IsEnabled || !AutoCheck) return null;
        DateTime? last = DateTime.TryParse(GetPreference(LastCheckKey), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : null;
        if (!AppUpdatePolicy.ShouldAutoCheck(last, DateTime.UtcNow)) return Available;
        return await CheckAsync();
    }

    public async Task<AppUpdateManifest?> CheckAsync()
    {
        var url = AppUpdatePolicy.ManifestUrl(Channel, ManifestFileName);
        if (url is null) return null;
        if (!await _gate.WaitAsync(0)) return Available; // ya hay una comprobación o descarga en curso
        try
        {
            SetState(AppUpdateState.Checking);
            AppUpdateManifest? manifest;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                manifest = await Http.GetFromJsonAsync<AppUpdateManifest>(url, cts.Token);
            }
            catch
            {
                // Sin red, GitHub caído o dev-latest a medio publicar: se reintenta en la próxima comprobación
                SetState(AppUpdateState.Failed);
                return null;
            }

            SetPreference(LastCheckKey, DateTime.UtcNow.ToString("O"));
            if (AppUpdatePolicy.IsNewer(manifest, Channel, CurrentVersionCode))
            {
                Available = manifest;
                SetState(AppUpdateState.Available);
                return manifest;
            }

            Available = null;
            CleanDownloads();
            SetState(AppUpdateState.UpToDate);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AppInstallResult> DownloadAndInstallAsync()
    {
        var manifest = Available;
        if (manifest is null) return AppInstallResult.Failed;
        if (!await _gate.WaitAsync(0)) return AppInstallResult.Failed;
        try
        {
            Directory.CreateDirectory(DownloadDirectory);
            var apkPath = Path.Combine(DownloadDirectory, manifest.Apk);

            if (!File.Exists(apkPath) || !await MatchesAsync(apkPath, manifest.Sha256))
            {
                DownloadProgress = 0;
                SetState(AppUpdateState.Downloading);
                var partial = apkPath + ".part";
                try
                {
                    using var response = await Http.GetAsync(AppUpdatePolicy.ApkUrl(manifest), HttpCompletionOption.ResponseHeadersRead);
                    response.EnsureSuccessStatusCode();
                    var total = response.Content.Headers.ContentLength;
                    await using (var source = await response.Content.ReadAsStreamAsync())
                    await using (var target = File.Create(partial))
                    {
                        var buffer = new byte[81920];
                        long read = 0;
                        int n;
                        var lastReport = DateTime.MinValue;
                        while ((n = await source.ReadAsync(buffer)) > 0)
                        {
                            await target.WriteAsync(buffer.AsMemory(0, n));
                            read += n;
                            if (total > 0 && DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(250))
                            {
                                lastReport = DateTime.UtcNow;
                                DownloadProgress = (double)read / total.Value;
                                Changed?.Invoke();
                            }
                        }
                        if (total > 0 && read != total) throw new IOException("Descarga incompleta");
                    }
                    if (!await MatchesAsync(partial, manifest.Sha256)) throw new IOException("La descarga no coincide con la publicada");
                    File.Move(partial, apkPath, overwrite: true);
                }
                catch
                {
                    TryDelete(partial);
                    DownloadProgress = null;
                    SetState(AppUpdateState.Failed);
                    return AppInstallResult.Failed;
                }
            }

            DownloadProgress = null;
            var result = await LaunchInstallerAsync(apkPath);
            SetState(result switch
            {
                AppInstallResult.Started => AppUpdateState.Installing,
                AppInstallResult.NeedsPermission => AppUpdateState.NeedsPermission,
                AppInstallResult.ReadOnlyFolder => AppUpdateState.ReadOnlyFolder,
                _ => AppUpdateState.Failed
            });
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool WasNotified(AppUpdateManifest manifest) =>
        AppUpdatePolicy.WasNotified(GetPreference(NotifiedKey), manifest.VersionCode, DateTime.UtcNow);

    public void MarkNotified(AppUpdateManifest manifest) =>
        SetPreference(NotifiedKey, AppUpdatePolicy.NotifiedMark(manifest.VersionCode, DateTime.UtcNow));

    /// <summary>Los manifiestos anteriores a la 1.0.28 no llevan sha256.</summary>
    private static async Task<bool> MatchesAsync(string path, string? sha256)
    {
        if (string.IsNullOrEmpty(sha256)) return true;
        await using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file));
        return hash.Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    private void SetState(AppUpdateState state)
    {
        State = state;
        Changed?.Invoke();
    }

    /// <summary>Ya al día: fuera los APK que quedaron de actualizaciones anteriores.</summary>
    private void CleanDownloads()
    {
        try
        {
            if (!Directory.Exists(DownloadDirectory)) return;
            Directory.Delete(DownloadDirectory, recursive: true);
        }
        catch (Exception ignored) { ClientLog.Swallowed(ignored, "Borrar las descargas de la actualización"); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ignored) { ClientLog.Swallowed(ignored, "Borrar la descarga de la actualización"); }
    }
}
