namespace QuimeraReader.Plugins;

/// <summary>Cómo se lee un formato en las apps.</summary>
public enum ReaderKind
{
    /// <summary>Texto reflujable con epub.js (lo resuelve el núcleo; ningún plugin lo usa hoy).</summary>
    Epub,
    /// <summary>Una imagen por página (cómic, manga, escaneos): las apps usan su visor de páginas.</summary>
    Pages,
}

/// <summary>
/// Un formato de libro que el núcleo no conoce. Registrarlo (en <see cref="IQuimeraPlugin.ConfigureServices"/>, como
/// singleton de IBookFormatHandler) basta para que el servidor:
/// <list type="bullet">
/// <item>recoja sus archivos al escanear la carpeta de entrada y al subirlos;</item>
/// <item>los importe con el mismo flujo que un EPUB (duplicados, caché de metadatos, proveedores, organización);</item>
/// <item>sirva sus páginas en <c>GET api/media/books/{id}/pages</c> y <c>/pages/{n}</c>;</item>
/// <item>si lo declara (<see cref="Offline"/>), deje a las apps guardarlo para leer sin conexión.</item>
/// </list>
/// Las apps no cargan código de plugins: abren estos libros con su visor de páginas (<see cref="ReaderKind.Pages"/>).
/// </summary>
public interface IBookFormatHandler
{
    /// <summary>Identificador corto del formato, que las apps reciben en el libro (p. ej. "comic").</summary>
    string FormatId { get; }

    /// <summary>Extensiones que reconoce, en minúsculas y con punto (".cbz").</summary>
    IReadOnlyCollection<string> Extensions { get; }

    ReaderKind ReaderKind { get; }

    /// <summary>Lee los metadatos incrustados y la portada. Lanza si el archivo está dañado o no es del formato.</summary>
    Task<BookFileMetadata> ReadMetadataAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Igual, sabiendo el nombre con el que llegó el archivo (al subirlo, <paramref name="path"/> es un temporal): sirve
    /// para sacar del nombre lo que no traen los metadatos ("Invencible #14-19.cbr"). Contrato 1.1; por defecto lo
    /// ignora.
    /// </summary>
    Task<BookFileMetadata> ReadMetadataAsync(string path, string? originalFileName, CancellationToken cancellationToken = default) =>
        ReadMetadataAsync(path, cancellationToken);

    /// <summary>Abre el archivo para servir sus páginas. Quien llama libera el resultado.</summary>
    IPageSource OpenPages(string path);

    /// <summary>
    /// Si sus libros se pueden leer sin conexión y cómo (contrato 1.3). Lo decide el plugin: por defecto
    /// <see cref="OfflineMode.None"/>, así un formato no se descarga a los dispositivos sin que su plugin lo pida.
    /// </summary>
    OfflineMode Offline => OfflineMode.None;
}

/// <summary>Las páginas de un libro de imágenes, en orden de lectura.</summary>
public interface IPageSource : IDisposable
{
    int PageCount { get; }

    /// <summary>Sentido de lectura que declara el archivo (p. ej. manga). Las apps dejan cambiarlo.</summary>
    ReadingDirection Direction { get; }

    /// <summary>
    /// Cómo prefiere leerse el libro si el lector no eligió (p. ej. un webtoon, en cascada). Por defecto no opina y
    /// las apps usan la última forma que eligió el lector.
    /// </summary>
    PageFlow Flow => PageFlow.Unspecified;

    /// <summary>Abre la imagen de la página <paramref name="index"/> (desde 0) y devuelve también su tipo MIME.</summary>
    (Stream Content, string ContentType) OpenPage(int index);

    /// <summary>
    /// La página que se guarda en el dispositivo para leer sin conexión (contrato 1.3, con <see cref="OfflineMode.Pages"/>).
    /// Por defecto la misma que <see cref="OpenPage"/>; un plugin puede entregar otra (más ligera, recomprimida…).
    /// </summary>
    (Stream Content, string ContentType) OpenOfflinePage(int index) => OpenPage(index);
}

/// <summary>
/// Cómo se lleva un libro de un formato a un dispositivo para leerlo sin conexión (contrato 1.3). Las apps no ejecutan
/// código de plugins: ofrecen maneras genéricas de guardar un libro y el plugin elige cuál usa su formato.
/// </summary>
public enum OfflineMode
{
    /// <summary>No se puede leer sin conexión: las apps no ofrecen descargarlo.</summary>
    None,
    /// <summary>
    /// Las apps guardan las páginas que entrega el plugin (<see cref="IPageSource.OpenOfflinePage"/>) y su índice, y
    /// las leen con su visor de páginas. Solo para formatos con <see cref="ReaderKind.Pages"/>.
    /// </summary>
    Pages,
}

/// <summary>Sentido de lectura de las páginas.</summary>
public enum ReadingDirection
{
    LeftToRight,
    /// <summary>Manga: la página siguiente está a la izquierda.</summary>
    RightToLeft,
}

/// <summary>Forma de pasar las páginas.</summary>
public enum PageFlow
{
    /// <summary>El archivo no lo indica.</summary>
    Unspecified,
    /// <summary>Página a página, en horizontal (cómic y manga tradicionales).</summary>
    Paged,
    /// <summary>En cascada: las páginas una debajo de otra y se baja con el dedo (webtoon, manhwa).</summary>
    Continuous,
}

/// <summary>
/// Qué cuenta el número de un libro dentro de su serie (contrato 1.4). Las apps lo escriben ("Tomo 3", "Cap. 120") y
/// ordenan los capítulos sueltos detrás de los tomos: el tomo 3 y el capítulo 3 no son lo mismo.
/// </summary>
public enum SeriesNumberUnit
{
    /// <summary>No se sabe: las apps enseñan solo el número ("#3").</summary>
    Unspecified,
    Volume,
    /// <summary>Un número suelto de una serie periódica ("#3").</summary>
    Issue,
    Chapter,
}

/// <summary>Metadatos incrustados en el archivo. Todo es opcional: lo que falte lo completan los proveedores.</summary>
public sealed record BookFileMetadata
{
    public string? Title { get; init; }
    public IReadOnlyList<string> Authors { get; init; } = [];
    public string? Description { get; init; }
    public IReadOnlyList<string> Categories { get; init; } = [];
    public IReadOnlyList<string> Isbns { get; init; } = [];
    /// <summary>Saga o serie. Cada edición o línea distinta es su propia serie ("Flash" y "Flash: Earth-X").</summary>
    public string? SeriesName { get; init; }
    /// <summary>Número dentro de la serie (tomo, número, capítulo). Ordena la serie: 2 va antes que 10.</summary>
    public double? SeriesVolume { get; init; }
    /// <summary>Último número si el archivo reúne varios ("#14-19": <see cref="SeriesVolume"/> 14 y este 19). Contrato 1.1.</summary>
    public double? SeriesVolumeEnd { get; init; }
    /// <summary>Si <see cref="SeriesVolume"/> es un tomo, un número suelto o un capítulo. Contrato 1.4.</summary>
    public SeriesNumberUnit SeriesNumberUnit { get; init; }
    /// <summary>
    /// Universo de la serie ("DC", "Marvel", "Image"): agrupa series. El núcleo se lo pone a la saga si aún no tiene
    /// uno, o al libro si no tiene saga. Contrato 1.1.
    /// </summary>
    public string? Universe { get; init; }
    /// <summary>Editorial tal como viene en el archivo ("DC Comics"). Contrato 1.1.</summary>
    public string? Publisher { get; init; }
    public string? Language { get; init; }
    public int? PageCount { get; init; }
    public ReadingDirection Direction { get; init; } = ReadingDirection.LeftToRight;
    /// <summary>Portada (JPEG, PNG, WebP…), normalmente la primera página.</summary>
    public byte[]? CoverImage { get; init; }
}
