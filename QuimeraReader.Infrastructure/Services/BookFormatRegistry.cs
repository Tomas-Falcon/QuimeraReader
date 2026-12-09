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

    /// <summary>El formato de un archivo por su extensión, o null si es EPUB u otro que ningún plugin reconoce.</summary>
    public IBookFormatHandler? Find(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        return _byExtension.GetValueOrDefault(Path.GetExtension(path));
    }

    /// <summary>Si el archivo se puede importar como libro: EPUB o un formato de plugin.</summary>
    public bool IsBookFile(string path) =>
        Path.GetExtension(path).Equals(".epub", StringComparison.OrdinalIgnoreCase) || Find(path) != null;

    /// <summary>Identificador del formato que reciben las apps ("epub", "comic"…).</summary>
    public string FormatOf(string? path) => Find(path)?.FormatId ?? EpubFormat;

    /// <summary>Visor que deben usar las apps: "epub" o "pages".</summary>
    public string ReaderOf(string? path) => Find(path) is { } handler ? ReaderName(handler.ReaderKind) : EpubReader;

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
