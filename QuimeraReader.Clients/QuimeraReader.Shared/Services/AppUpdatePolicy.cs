using System.Text.Json.Serialization;

namespace QuimeraReader.Shared.Services;

/// <summary>
/// android-update.json, windows-update.json o linux-update.json: los publica el CI junto al paquete de cada plataforma
/// (ver build-clients.yml). El campo se llama "apk" en todos porque las apps Android ya instaladas lo leen así.
/// </summary>
public sealed record AppUpdateManifest(
    [property: JsonPropertyName("versionCode")] int VersionCode,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("apk")] string Apk,
    [property: JsonPropertyName("commit")] string? Commit = null,
    [property: JsonPropertyName("publishedAt")] DateTime? PublishedAt = null,
    [property: JsonPropertyName("sha256")] string? Sha256 = null);

/// <summary>
/// Reglas puras de la actualización desde la app: de dónde se lee el manifiesto, si es más nuevo que lo instalado
/// y desde dónde se descarga el APK. Sin dependencias de plataforma para poder probarlas.
/// </summary>
public static class AppUpdatePolicy
{
    public const string Repository = "Tomas-Falcon/QuimeraReader";
    public const string AndroidManifestFileName = "android-update.json";
    public const string WindowsManifestFileName = "windows-update.json";
    public const string LinuxManifestFileName = "linux-update.json";
    public const string DevChannel = "dev";
    public const string StableChannel = "stable";

    /// <summary>Entre comprobaciones automáticas (al abrir la app). La manual desde "Mi cuenta" no espera.</summary>
    public static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(6);

    /// <summary>
    /// dev sigue la pre-release rodante dev-latest; stable, la última release estable. Un canal desconocido
    /// (o vacío: build local) no busca actualizaciones.
    /// </summary>
    public static string? ManifestUrl(string? channel, string fileName = AndroidManifestFileName) => channel switch
    {
        DevChannel => $"https://github.com/{Repository}/releases/download/dev-latest/{fileName}",
        StableChannel => $"https://github.com/{Repository}/releases/latest/download/{fileName}",
        _ => null
    };

    /// <summary>
    /// Hay actualización si el manifiesto es del mismo canal y su versionCode supera al instalado.
    /// Con versionCode 1 (build local o anterior a numerarlas) cualquier build del CI es más nueva.
    /// </summary>
    public static bool IsNewer(AppUpdateManifest? manifest, string? channel, int installedVersionCode) =>
        manifest is not null
        && string.Equals(manifest.Channel, channel, StringComparison.OrdinalIgnoreCase)
        && manifest.VersionCode > installedVersionCode
        && IsSafeAssetName(manifest.Apk)
        && IsSafeAssetName(manifest.Tag);

    public static string ApkUrl(AppUpdateManifest manifest) =>
        $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(manifest.Tag)}/{Uri.EscapeDataString(manifest.Apk)}";

    /// <summary>¿El paquete descargado es el publicado? Sin sha256 en el manifiesto no se puede verificar: no vale.</summary>
    public static async Task<bool> MatchesAsync(string path, string? sha256)
    {
        if (string.IsNullOrEmpty(sha256)) return false;
        await using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file));
        return hash.Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldAutoCheck(DateTime? lastCheckUtc, DateTime nowUtc) =>
        lastCheckUtc is null || nowUtc - lastCheckUtc.Value >= AutoCheckInterval || lastCheckUtc.Value > nowUtc;

    /// <summary>Cada cuánto se repite el aviso de la misma versión: dura unos segundos y es fácil no verlo.</summary>
    public static readonly TimeSpan NotifyAgainAfter = TimeSpan.FromHours(24);

    /// <summary>¿Ya se avisó de esta versión hace poco? <paramref name="notified"/> es lo que guardó <see cref="NotifiedMark"/>.</summary>
    public static bool WasNotified(string? notified, int versionCode, DateTime nowUtc)
    {
        var parts = notified?.Split('|');
        if (parts is not { Length: 2 } || !int.TryParse(parts[0], out var code) || code < versionCode) return false;
        return DateTime.TryParse(parts[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
               && at <= nowUtc && nowUtc - at < NotifyAgainAfter;
    }

    public static string NotifiedMark(int versionCode, DateTime nowUtc) => $"{versionCode}|{nowUtc:O}";

    /// <summary>Nombre de archivo sin rutas ni caracteres raros (el manifiesto llega de la red).</summary>
    public static bool IsSafeAssetName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.Length <= 200
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        && !name.Contains("..");
}
