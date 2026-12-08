#if ANDROID
using System.Reflection;
using Android.Content;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Mobile.Services;

/// <summary>
/// Actualización desde la propia app en Android: descarga el APK de la release de GitHub y abre el instalador del
/// sistema. Android solo lo instala encima si está firmado con la misma clave y su versionCode es mayor.
/// </summary>
public sealed class AndroidAppUpdateService : AppUpdateServiceBase
{
    private const string ApkMimeType = "application/vnd.android.package-archive";

    public override string? Channel { get; } = typeof(AndroidAppUpdateService).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "QuimeraUpdateChannel")?.Value;

    // La versión de MinVer (p. ej. 1.0.21-preview.0.3): versionName del APK se queda en 1.0.0 porque se fija antes
    public override string CurrentVersion { get; } =
        typeof(AndroidAppUpdateService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] is { Length: > 0 } v ? v : AppInfo.Current.VersionString;

    // En Android BuildString es el versionCode
    public override int CurrentVersionCode => int.TryParse(AppInfo.Current.BuildString, out var code) ? code : 0;

    protected override string? GetPreference(string key)
    {
        var value = Preferences.Default.Get(key, string.Empty);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    protected override void SetPreference(string key, string? value)
    {
        if (value is null) Preferences.Default.Remove(key);
        else Preferences.Default.Set(key, value);
    }

    // Dentro de la caché: la ruta que comparte el FileProvider de MAUI (cache-path ".")
    protected override string DownloadDirectory => Path.Combine(FileSystem.CacheDirectory, "updates");

    protected override Task<AppInstallResult> LaunchInstallerAsync(string apkPath)
    {
        try
        {
            var context = Platform.CurrentActivity ?? Platform.AppContext;
            var packageName = context.PackageName!;

            // Android 8+: el usuario tiene que permitir que QuimeraReader instale apps (una sola vez)
            if (OperatingSystem.IsAndroidVersionAtLeast(26) && context.PackageManager?.CanRequestPackageInstalls() != true)
            {
                var settings = new Intent(Android.Provider.Settings.ActionManageUnknownAppSources,
                    Android.Net.Uri.Parse("package:" + packageName));
                settings.AddFlags(ActivityFlags.NewTask);
                context.StartActivity(settings);
                return Task.FromResult(AppInstallResult.NeedsPermission);
            }

            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, packageName + ".fileProvider", new Java.IO.File(apkPath));
            var install = new Intent(Intent.ActionView);
            install.SetDataAndType(uri, ApkMimeType);
            install.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            context.StartActivity(install);
            return Task.FromResult(AppInstallResult.Started);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AppUpdate] No se pudo abrir el instalador: {ex}");
            return Task.FromResult(AppInstallResult.Failed);
        }
    }
}
#endif
