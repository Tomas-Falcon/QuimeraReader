using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace QuimeraReader.Shared.Services;

/// <summary>Últimas respuestas del servidor guardadas en el dispositivo, para enseñarlas sin conexión.</summary>
public interface IResponseCache
{
    Task<byte[]?> GetAsync(string key);
    Task SetAsync(string key, byte[] body);
    void Remove(string key);
    /// <summary>Al cambiar de usuario: lo guardado (estado de lectura, progreso) era del anterior.</summary>
    void Clear();
}

/// <summary>Web: dura lo que la pestaña.</summary>
public sealed class MemoryResponseCache : IResponseCache
{
    private readonly ConcurrentDictionary<string, byte[]> _entries = new();
    public Task<byte[]?> GetAsync(string key) => Task.FromResult(_entries.TryGetValue(key, out var body) ? body : null);
    public Task SetAsync(string key, byte[] body) { _entries[key] = body; return Task.CompletedTask; }
    public void Remove(string key) => _entries.TryRemove(key, out _);
    public void Clear() => _entries.Clear();
}

/// <summary>Android, Windows y Desktop: un archivo por respuesta en una carpeta propia. Un fallo de disco nunca es un error de la app.</summary>
public sealed class FileResponseCache(string directory, int maxFiles = 600, long maxBytes = 60 * 1024 * 1024) : IResponseCache
{
    private const int PruneEvery = 40;
    private int _writes;

    private string PathFor(string key) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..40] + ".json");

    public async Task<byte[]?> GetAsync(string key)
    {
        try
        {
            var path = PathFor(key);
            return File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public async Task SetAsync(string key, byte[] body)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var path = PathFor(key);
            // Nombre temporal único: dos pantallas pueden guardar la misma respuesta a la vez
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temp, body);
            File.Move(temp, path, overwrite: true);
            if (Interlocked.Increment(ref _writes) % PruneEvery == 0) DiskFiles.Prune(directory, maxFiles, maxBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ClientLog.Swallowed(ex, "Guardar una respuesta en caché"); }
    }

    public void Remove(string key) => DiskFiles.TryDelete(PathFor(key));
    public void Clear() => DiskFiles.Prune(directory, 0, 0);
}

internal static class DiskFiles
{
    /// <summary>Borra los archivos menos recientes hasta quedar dentro de los límites.</summary>
    public static void Prune(string directory, int maxFiles, long maxBytes)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            long bytes = 0;
            var count = 0;
            foreach (var file in new DirectoryInfo(directory).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc))
            {
                count++;
                bytes += file.Length;
                if (count > maxFiles || bytes > maxBytes) TryDelete(file.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ClientLog.Swallowed(ex, "Podar la caché"); }
    }

    public static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ClientLog.Swallowed(ex, "Borrar un archivo de caché"); }
    }
}
