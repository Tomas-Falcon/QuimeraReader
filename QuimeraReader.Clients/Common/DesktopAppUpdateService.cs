using System.Globalization;
using System.Reflection;

namespace QuimeraReader.Shared.Services;

/// <summary>
/// Actualización desde la propia app en Windows y Linux: descarga el paquete de la release de GitHub, sustituye los
/// archivos de la carpeta de la app y la vuelve a abrir (ver <see cref="FolderUpdate"/>).
/// </summary>
public sealed class DesktopAppUpdateService(Func<string, string?> getPreference, Action<string, string?> setPreference, string downloadDirectory, Action quit)
    : AppUpdateServiceBase
{
    private static readonly Assembly App = typeof(DesktopAppUpdateService).Assembly;

    private static string? Metadata(string key) =>
        App.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;

    protected override string ManifestFileName =>
        OperatingSystem.IsWindows() ? AppUpdatePolicy.WindowsManifestFileName : AppUpdatePolicy.LinuxManifestFileName;

    public override string? Channel { get; } = Metadata("QuimeraUpdateChannel");
    public override int CurrentVersionCode { get; } =
        int.TryParse(Metadata("QuimeraBuildNumber"), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;
    public override string CurrentVersion { get; } =
        App.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    protected override string? GetPreference(string key) => getPreference(key) is { Length: > 0 } value ? value : null;
    protected override void SetPreference(string key, string? value) => setPreference(key, value);
    protected override string DownloadDirectory => downloadDirectory;

    protected override async Task<AppInstallResult> LaunchInstallerAsync(string package)
    {
        try
        {
            var target = AppContext.BaseDirectory;
            if (!FolderUpdate.CanWrite(target)) return AppInstallResult.ReadOnlyFolder;

            var staged = Path.Combine(DownloadDirectory, "new");
            await Task.Run(() => FolderUpdate.Extract(package, staged));
            var executable = Path.Combine(staged, Path.GetFileName(Environment.ProcessPath!));
            if (!File.Exists(executable) || !FolderUpdate.Launch(executable, target)) return AppInstallResult.Failed;

            // La nueva ya espera a que esta se cierre. Un momento para que se vea el aviso
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                try { quit(); } catch (Exception ex) { Console.WriteLine($"[AppUpdate] {ex.Message}"); }
                await Task.Delay(5000);
                Environment.Exit(0);
            });
            return AppInstallResult.Started;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AppUpdate] {ex.Message}");
            return AppInstallResult.Failed;
        }
    }
}
