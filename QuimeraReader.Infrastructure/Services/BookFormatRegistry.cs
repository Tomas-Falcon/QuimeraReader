using Microsoft.Extensions.Logging;
using QuimeraReader.Domain.Interfaces;
using QuimeraReader.Infrastructure.Providers;
using QuimeraReader.Plugins;

namespace QuimeraReader.Infrastructure.Services;

/// <summary>
/// Formatos de libro aportados por plugins (<see cref="IBookFormatHandler"/>), indexados por extensión, y sus
/// proveedores de metadatos (<see cref="IBookMetadataProvider"/>). EPUB no está aquí: lo resuelve el núcleo. Si dos
/// plugins reclaman la misma extensión gana el primero registrado.
/// </summary>
public sealed class BookFormatRegistry
{
    public const string EpubFormat = "epub";
    public const string EpubReader = "epub";

    private readonly Dictionary<string, IBookFormatHandler> _byExtension = new(StringComparer.OrdinalIgnoreCase);

    public BookFormatRegistry(IEnumerable<IBookFormatHandler> handlers, IEnumerable<IBookMetadataProvider>? metadataProviders = null)
    {
        Handlers = handlers.ToList();
        MetadataProviders = metadataProviders?.ToList() ?? [];
        foreach (var handler in Handlers)
            foreach (var ext in handler.Extensions)
                _byExtension.TryAdd(Normalize(ext), handler);
    }

    public IReadOnlyList<IBookFormatHandler> Handlers { get; }

    /// <summary>Proveedores de metadatos de todos los plugins, en el orden en que se registraron.</summary>
    public IReadOnlyList<IBookMetadataProvider> MetadataProviders { get; }

    /// <summary>Extensiones de los plugins (".cbz"…), sin ".epub".</summary>
    public IReadOnlyCollection<string> Extensions => _byExtension.Keys;

    /// <summary>Qué formato atiende cada extensión (el primero que la reclamó).</summary>
    public IReadOnlyDictionary<string, IBookFormatHandler> Owners => _byExtension;

    /// <summary>Extensiones que reclaman varios formatos: el primero gana y los demás no reciben esos archivos.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<IBookFormatHandler>> Conflicts =>
        Handlers.SelectMany(h => h.Extensions.Select(e => (Ext: Normalize(e), Handler: h)))
            .GroupBy(x => x.Ext, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(x => x.Handler).Distinct().Count() > 1)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<IBookFormatHandler>)g.Select(x => x.Handler).Distinct().ToList(), StringComparer.OrdinalIgnoreCase);

    /// <summary>El formato de un archivo por su extensión, o null si es EPUB u otro que ningún plugin reconoce.</summary>
    public IBookFormatHandler? Find(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        return _byExtension.GetValueOrDefault(Path.GetExtension(path));
    }

    /// <summary>Si el archivo se puede importar como libro: EPUB o un formato de plugin.</summary>
    public bool IsBookFile(string path) =>
        Path.GetExtension(path).Equals(".epub", StringComparison.OrdinalIgnoreCase) || Find(path) != null;

    /// <summary>Visor para un libro cuyo formato es de un plugin que no está activo: las apps no lo abren.</summary>
    public const string UnavailableReader = "unavailable";

    /// <summary>
    /// Qué plugin atendía cada extensión (".cbz" → cómics), recordado de arranques anteriores en
    /// <see cref="PluginFormatOwners"/>. Sirve para decir «necesita el plugin X» si ese plugin se desactiva o se quita.
    /// </summary>
    public IReadOnlyDictionary<string, PluginFormatOwner> KnownOwners { get; private set; } =
        new Dictionary<string, PluginFormatOwner>(StringComparer.OrdinalIgnoreCase);

    public void SetKnownOwners(IReadOnlyDictionary<string, PluginFormatOwner> owners) =>
        KnownOwners = new Dictionary<string, PluginFormatOwner>(owners, StringComparer.OrdinalIgnoreCase);

    /// <summary>Extensiones de los plugins activos y de los que lo estuvieron (para no dar sus archivos por perdidos).</summary>
    public IReadOnlyCollection<string> KnownExtensions => Extensions.Union(KnownOwners.Keys, StringComparer.OrdinalIgnoreCase).ToList();

    // Un libro sin archivo (solo audio) o un .epub lo lee el núcleo; cualquier otra extensión necesita su plugin
    private static bool IsCoreFile(string? path) =>
        string.IsNullOrEmpty(path) || Path.GetExtension(path).Equals(".epub", StringComparison.OrdinalIgnoreCase);

    /// <summary>Identificador del formato que reciben las apps ("epub", "comic"…).</summary>
    public string FormatOf(string? path) =>
        Find(path)?.FormatId ?? (IsCoreFile(path) ? EpubFormat : KnownOwners.GetValueOrDefault(Path.GetExtension(path))?.FormatId ?? "unknown");

    /// <summary>Visor que deben usar las apps: "epub", "pages" o <see cref="UnavailableReader"/> si falta su plugin.</summary>
    public string ReaderOf(string? path) =>
        Find(path) is { } handler ? ReaderName(handler.ReaderKind) : IsCoreFile(path) ? EpubReader : UnavailableReader;

    /// <summary>Nombre del plugin que hace falta para abrir el libro, si no está activo (null si se puede abrir o no se sabe).</summary>
    public string? RequiredPluginOf(string? path) =>
        Find(path) != null || IsCoreFile(path) ? null : KnownOwners.GetValueOrDefault(Path.GetExtension(path))?.PluginName;

    /// <summary>
    /// Cómo pueden las apps guardar el libro para leerlo sin conexión: "file" (EPUB y audio, del núcleo), lo que declare
    /// su plugin (<see cref="IBookFormatHandler.Offline"/>: "pages") o "none" si el plugin no lo permite o no está activo.
    /// </summary>
    public string OfflineOf(string? path) =>
        Find(path) is { } handler ? OfflineName(handler) : IsCoreFile(path) ? "file" : "none";

    public static string OfflineName(IBookFormatHandler handler) =>
        handler.Offline == OfflineMode.Pages && handler.ReaderKind == ReaderKind.Pages ? "pages" : "none";

    public static string ReaderName(ReaderKind kind) => kind switch
    {
        ReaderKind.Pages => "pages",
        _ => EpubReader,
    };

    /// <summary>
    /// Con qué proveedores se buscan los metadatos de un libro: para un formato de plugin, los de su plugin (con el
    /// contexto del libro); para un EPUB, <paramref name="coreProviders"/>. Los de libros de texto no sirven para un
    /// cómic (sin ISBN, "Akira 3" encontraba otra obra) ni los de un plugin para un EPUB.
    /// </summary>
    public IReadOnlyList<IMetadataProvider> ProvidersFor(string? path, PluginMetadataContext context,
        IEnumerable<IMetadataProvider> coreProviders, ILogger? logger = null)
    {
        if (Find(path) is not { } handler) return coreProviders.ToList();
        return MetadataProviders
            .Where(p => p.FormatIds.Contains(handler.FormatId, StringComparer.OrdinalIgnoreCase))
            .Select(p => (IMetadataProvider)new PluginMetadataProvider(p, context, logger))
            .ToList();
    }

    private static string Normalize(string ext) => ext.StartsWith('.') ? ext : "." + ext;
}
