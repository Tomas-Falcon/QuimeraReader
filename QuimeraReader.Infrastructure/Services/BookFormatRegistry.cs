using QuimeraReader.Plugins;

namespace QuimeraReader.Infrastructure.Services;

/// <summary>
/// Formatos de libro aportados por plugins (<see cref="IBookFormatHandler"/>), indexados por extensión. EPUB no está
/// aquí: lo resuelve el núcleo. Si dos plugins reclaman la misma extensión gana el primero registrado.
/// </summary>
public sealed class BookFormatRegistry
{
    public const string EpubFormat = "epub";
    public const string EpubReader = "epub";

    private readonly Dictionary<string, IBookFormatHandler> _byExtension = new(StringComparer.OrdinalIgnoreCase);

    public BookFormatRegistry(IEnumerable<IBookFormatHandler> handlers)
    {
        Handlers = handlers.ToList();
        foreach (var handler in Handlers)
            foreach (var ext in handler.Extensions)
                _byExtension.TryAdd(Normalize(ext), handler);
    }

    public IReadOnlyList<IBookFormatHandler> Handlers { get; }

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

    private static string Normalize(string ext) => ext.StartsWith('.') ? ext : "." + ext;
}
