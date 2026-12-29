using System.Text.RegularExpressions;

namespace QuimeraReader.Shared.Services;

/// <summary>
/// Portadas ya vistas, guardadas en el dispositivo. La URL lleva la versión de la portada (?v=), así que una guardada
/// no caduca: se sirve siempre de aquí y las pantallas la enseñan también sin conexión.
/// </summary>
public sealed partial class CoverDiskCache(string directory, long maxBytes = 150 * 1024 * 1024)
{
    private const int PruneEvery = 100;
    private int _writes;

    [GeneratedRegex(@"^api/media/books/(\d+)/cover(?:\?(.*))?$", RegexOptions.IgnoreCase)]
    private static partial Regex CoverPath();

    private sealed record Key(string Id, string? Version, string Width)
    {
        public string FileName => $"{Id}_{Version ?? "0"}_{Width}.img";
    }

    private static Key? Parse(string relativeUrl)
    {
        var match = CoverPath().Match(relativeUrl.TrimStart('/'));
        if (!match.Success) return null;
        string? Query(string name) => match.Groups[2].Value.Split('&')
            .Select(p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == name && p[1].All(char.IsAsciiDigit))?[1];
        return new Key(match.Groups[1].Value, Query("v"), Query("w") ?? "full");
    }

    public static bool IsCover(string relativeUrl) => Parse(relativeUrl) != null;

    /// <summary>
    /// Archivo de esa portada. Con conexión solo vale la misma versión y tamaño; sin ella, cualquiera de ese libro
    /// (el navegador elige el ancho según la pantalla y puede pedir justo el que no se guardó).
    /// </summary>
    public string? Find(string relativeUrl, bool offline)
    {
        if (Parse(relativeUrl) is not { } key) return null;
        try
        {
            var exact = Path.Combine(directory, key.FileName);
            if (File.Exists(exact) && (offline || key.Version != null)) return exact;
            if (!offline || !Directory.Exists(directory)) return null;
            return new DirectoryInfo(directory).GetFiles($"{key.Id}_*.img").OrderByDescending(f => f.Length).FirstOrDefault()?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public async Task SaveAsync(string relativeUrl, byte[] image)
    {
        if (Parse(relativeUrl) is not { } key || ContentType(image) == null) return;
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, key.FileName);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temp, image).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            if (Interlocked.Increment(ref _writes) % PruneEvery == 0) DiskFiles.Prune(directory, int.MaxValue, maxBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ClientLog.Swallowed(ex, "Guardar una portada en caché"); }
    }

    public void Clear() => DiskFiles.Prune(directory, 0, 0);

    /// <summary>Tipo real de la imagen por sus primeros bytes, o null si no es una (p. ej. una página de error).</summary>
    public static string? ContentType(ReadOnlySpan<byte> data) => data switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => "image/png",
        [(byte)'G', (byte)'I', (byte)'F', ..] => "image/gif",
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => "image/webp",
        _ => null,
    };
}
