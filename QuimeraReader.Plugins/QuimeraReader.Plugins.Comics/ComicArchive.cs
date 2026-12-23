using System.Security.Cryptography;
using System.Text;
using SharpCompress.Archives;

namespace QuimeraReader.Plugins.Comics;

/// <summary>
/// Un CBZ/CBR/CB7 abierto. El tipo real se detecta por el contenido, no por la extensión: muchos ".cbr" son zips.
/// Las páginas son las imágenes del archivo en orden natural de ruta, sin carpetas ocultas ni restos de macOS.
/// </summary>
public sealed class ComicArchive : IPageSource
{
    private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".bmp"] = "image/bmp",
    };

    private readonly IArchive _archive;
    private readonly List<IArchiveEntry> _pages;
    private readonly IArchiveEntry? _comicInfo;
    // Archivos sólidos: las páginas se sirven desde una copia descomprimida (ver EnsureExtracted)
    private readonly string? _extractedDir;
    // Un cerrojo por archivo y no por instancia: el servidor abre un ComicArchive por petición y el visor pide varias
    // páginas a la vez, así que la primera lectura de un RAR sólido lo descomprimía entero varias veces en paralelo
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> ExtractLocks = new(StringComparer.OrdinalIgnoreCase);

    private ComicArchive(IArchive archive, string? extractedDir)
    {
        _archive = archive;
        _extractedDir = extractedDir;
        var files = archive.Entries.Where(e => !e.IsDirectory && e.Key != null).ToList();
        _pages = files.Where(e => IsPage(e.Key!)).OrderBy(e => e.Key!.Replace('\\', '/'), NaturalSortComparer.Instance).ToList();
        _comicInfo = files.FirstOrDefault(e => string.Equals(Path.GetFileName(e.Key!), "ComicInfo.xml", StringComparison.OrdinalIgnoreCase));
    }

    public static ComicArchive Open(string path, string cacheRoot)
    {
        var archive = ArchiveFactory.OpenArchive(path, new SharpCompress.Readers.ReaderOptions());
        try
        {
            string? extracted = null;
            if (archive.IsSolid)
            {
                var file = new FileInfo(path);
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")))[..24];
                extracted = Path.Combine(cacheRoot, key);
            }
            return new ComicArchive(archive, extracted);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    /// <summary>Si la ruta de una entrada es una página: imagen conocida y fuera de carpetas ocultas o __MACOSX.</summary>
    public static bool IsPage(string entryPath)
    {
        var parts = entryPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        if (parts.Any(p => p.StartsWith('.') || p.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase))) return false;
        return ImageTypes.ContainsKey(Path.GetExtension(parts[^1]));
    }

    public int PageCount => _pages.Count;

    /// <summary>Rutas de las páginas dentro del archivo, en orden de lectura.</summary>
    public IReadOnlyList<string> PageNames => _pages.Select(p => p.Key!).ToList();

    /// <summary>Si el archivo trae ComicInfo.xml.</summary>
    public bool HasComicInfo => _comicInfo != null;

    /// <summary>
    /// Lee de una pasada ComicInfo.xml, el tamaño de unas pocas páginas (en <paramref name="sizes"/>, si se pide) y la página <paramref name="pageIndex"/>, sin descomprimir el resto: es lo que
    /// necesita la importación y así un archivo sólido no deja una copia completa en la caché.
    /// </summary>
    public (string? ComicInfoXml, byte[]? Page) ReadForImport(int pageIndex, ICollection<(int Width, int Height)>? sizes = null)
    {
        var sample = sizes != null ? SampleIndexes(_pages.Count) : [];
        var page = pageIndex >= 0 && pageIndex < _pages.Count ? _pages[pageIndex] : null;
        if (!_archive.IsSolid)
        {
            foreach (var index in sample)
                if (ReadSize(_pages[index]) is { } size) sizes!.Add(size);
            return (_comicInfo != null ? Text(ReadAll(_comicInfo)) : null, page != null ? ReadAll(page) : null);
        }

        string? xml = null;
        byte[]? bytes = null;
        // Aquí las páginas salen en el orden del archivo y saltar una cuesta como leerla: se miden las primeras que pasan
        var pageKeys = _pages.Select(p => p.Key!).ToHashSet();
        var toMeasure = sample.Count;
        void Measure(byte[] image)
        {
            toMeasure--;
            if (ImageSize.Read(image) is { } size) sizes!.Add(size);
        }
        using var reader = _archive.ExtractAllEntries();
        while ((xml == null && _comicInfo != null || bytes == null && page != null || toMeasure > 0) && reader.MoveToNextEntry())
        {
            var key = reader.Entry.Key;
            if (reader.Entry.IsDirectory || key == null) continue;
            if (page != null && key == page.Key)
            {
                using var buffer = new MemoryStream();
                reader.WriteEntryTo(buffer);
                bytes = buffer.ToArray();
                // La portada solo cuenta si es la única página
                if (toMeasure > 0 && _pages.Count == 1) Measure(bytes);
            }
            else if (_comicInfo != null && key == _comicInfo.Key)
            {
                using var buffer = new MemoryStream();
                reader.WriteEntryTo(buffer);
                xml = Text(buffer.ToArray());
            }
            else if (toMeasure > 0 && pageKeys.Contains(key))
            {
                using var buffer = new MemoryStream();
                reader.WriteEntryTo(buffer);
                Measure(buffer.ToArray());
            }
        }
        return (xml, bytes);
    }

    /// <summary>
    /// Qué páginas se miden: hasta seis repartidas por el libro, sin la primera ni la última (portada y créditos, que
    /// en un webtoon suelen tener forma de página normal).
    /// </summary>
    public static IReadOnlyList<int> SampleIndexes(int pageCount)
    {
        if (pageCount <= 0) return [];
        var (first, last) = pageCount >= 4 ? (1, pageCount - 2) : (0, pageCount - 1);
        var count = Math.Min(6, last - first + 1);
        return count == 1 ? [first] : Enumerable.Range(0, count).Select(i => first + i * (last - first) / (count - 1)).ToList();
    }

    // Una página ilegible no impide importar el libro: simplemente no cuenta para saber su forma
    private static (int Width, int Height)? ReadSize(IArchiveEntry entry)
    {
        try
        {
            using var source = entry.OpenEntryStream();
            var buffer = new byte[ImageSize.HeaderBytes];
            var read = source.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return ImageSize.Read(buffer.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SharpCompress.Common.SharpCompressException)
        {
            return null;
        }
    }

    private static byte[] ReadAll(IArchiveEntry entry)
    {
        using var source = entry.OpenEntryStream();
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string Text(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private bool _infoRead;
    private ComicInfo? _info;

    private ComicInfo? Info
    {
        get
        {
            if (_infoRead) return _info;
            _infoRead = true;
            return _info = _comicInfo != null ? ComicInfo.Parse(Text(ReadEntryBytes(_comicInfo))) : null;
        }
    }

    /// <summary>Derecha a izquierda si ComicInfo.xml lo marca como manga.</summary>
    public ReadingDirection Direction => Info?.IsRightToLeft == true ? ReadingDirection.RightToLeft : ReadingDirection.LeftToRight;

    /// <summary>En cascada si ComicInfo.xml lo marca como webtoon; si no, decide el lector.</summary>
    public PageFlow Flow => Info?.IsWebtoon == true ? PageFlow.Continuous : PageFlow.Unspecified;

    private byte[] ReadEntryBytes(IArchiveEntry entry)
    {
        using var stream = OpenEntry(entry, _pages.Count);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public (Stream Content, string ContentType) OpenPage(int index)
    {
        if (index < 0 || index >= _pages.Count) throw new ArgumentOutOfRangeException(nameof(index), index, $"El cómic tiene {_pages.Count} páginas");
        var entry = _pages[index];
        return (OpenEntry(entry, index), ImageTypes[Path.GetExtension(entry.Key!)]);
    }

    // Siempre se devuelve una copia en memoria o un archivo: el flujo de una entrada de SharpCompress depende del
    // archivo abierto y no se puede leer en paralelo ni después de cerrarlo.
    private Stream OpenEntry(IArchiveEntry entry, int index)
    {
        if (_extractedDir != null)
        {
            EnsureExtracted();
            var file = ExtractedPath(index, entry);
            if (File.Exists(file)) return File.OpenRead(file);
        }

        using var source = entry.OpenEntryStream();
        var buffer = new MemoryStream(entry.Size > 0 && entry.Size < int.MaxValue ? (int)entry.Size : 0);
        source.CopyTo(buffer);
        buffer.Position = 0;
        return buffer;
    }

    /// <summary>Las copias descomprimidas que nadie leyó en este tiempo se borran (la siguiente lectura las rehace).</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(14);

    private static void Touch(string dir)
    {
        try { Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static void PruneCache(string cacheRoot)
    {
        if (!Directory.Exists(cacheRoot)) return;
        foreach (var dir in Directory.GetDirectories(cacheRoot))
        {
            try
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) > CacheLifetime) Directory.Delete(dir, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private string ExtractedPath(int index, IArchiveEntry entry) =>
        Path.Combine(_extractedDir!, index == _pages.Count ? "ComicInfo.xml" : $"{index:D5}{Path.GetExtension(entry.Key)}");

    // Un archivo sólido se lee de principio a fin una sola vez y se guarda cada página con su número de orden.
    // Se escribe en una carpeta temporal y se renombra al final: una extracción a medias nunca parece completa.
    private void EnsureExtracted()
    {
        if (Directory.Exists(_extractedDir))
        {
            Touch(_extractedDir!);
            return;
        }
        lock (ExtractLocks.GetOrAdd(_extractedDir!, _ => new object()))
        {
            if (Directory.Exists(_extractedDir)) return;
            PruneCache(Path.GetDirectoryName(_extractedDir)!);
            var order = _pages.Select((e, i) => (e.Key!, i)).ToDictionary(p => p.Item1, p => p.i);
            var partial = _extractedDir + ".partial-" + Guid.NewGuid().ToString("N")[..8];
            Directory.CreateDirectory(partial);
            try
            {
                using (var reader = _archive.ExtractAllEntries())
                {
                    while (reader.MoveToNextEntry())
                    {
                        var key = reader.Entry.Key;
                        if (reader.Entry.IsDirectory || key == null) continue;
                        string? target = null;
                        if (order.TryGetValue(key, out var i)) target = Path.Combine(partial, $"{i:D5}{Path.GetExtension(key)}");
                        else if (_comicInfo != null && key == _comicInfo.Key) target = Path.Combine(partial, "ComicInfo.xml");
                        if (target == null) continue;
                        using var output = File.Create(target);
                        reader.WriteEntryTo(output);
                    }
                }
                try { Directory.Move(partial, _extractedDir!); }
                catch (IOException) when (Directory.Exists(_extractedDir)) { Directory.Delete(partial, recursive: true); } // otro proceso ganó
            }
            catch
            {
                try { Directory.Delete(partial, recursive: true); } catch (IOException) { }
                throw;
            }
        }
    }

    public void Dispose() => _archive.Dispose();
}
