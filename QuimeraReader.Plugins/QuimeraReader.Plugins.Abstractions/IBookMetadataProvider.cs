namespace QuimeraReader.Plugins;

/// <summary>
/// Busca metadatos en internet para los libros de un formato de plugin (contrato 1.1). Los proveedores del núcleo
/// (Google Books, Open Library, Hardcover…) son de libros de texto; un formato nuevo trae los suyos. Registrarlo (en
/// <see cref="IQuimeraPlugin.ConfigureServices"/>, como singleton de IBookMetadataProvider) basta para que el servidor
/// lo use, solo con los libros de <see cref="FormatIds"/>:
/// <list type="bullet">
/// <item>al importar un libro sin metadatos en caché, para completar lo que no trae el archivo;</item>
/// <item>en «Buscar metadatos» y en el buscador de portadas del libro.</item>
/// </list>
/// El servidor descarta los resultados de otro autor, igual que con sus proveedores.
/// </summary>
public interface IBookMetadataProvider
{
    /// <summary>Identificador estable (p. ej. "quimera.comics.anilist"): también es el prefijo de sus ajustes.</summary>
    string Id { get; }

    /// <summary>Nombre que ve el usuario (p. ej. "AniList").</summary>
    string Name { get; }

    /// <summary>Formatos (<see cref="IBookFormatHandler.FormatId"/>) para los que busca.</summary>
    IReadOnlyCollection<string> FormatIds { get; }

    /// <summary>
    /// Ajustes que necesita (p. ej. una clave de API). Aparecen en Ajustes → Plugins y le llegan en
    /// <see cref="MetadataQuery.Settings"/>; el proveedor no ve ningún otro ajuste del servidor.
    /// </summary>
    IReadOnlyList<PluginSetting> Settings => [];

    /// <summary>
    /// Resultados de la búsqueda, el más probable primero. Lista vacía si no hay nada o si falta un ajuste obligatorio;
    /// los errores de red se pueden lanzar: el servidor los registra y sigue con el siguiente proveedor.
    /// </summary>
    Task<IReadOnlyList<MetadataResult>> SearchAsync(MetadataQuery query, CancellationToken cancellationToken = default);
}

/// <summary>Un ajuste de un proveedor. Los textos van en inglés y, opcionalmente, en español.</summary>
/// <param name="Key">Clave dentro del proveedor (p. ej. "ApiKey").</param>
/// <param name="Secret">Se guarda pero nunca se devuelve a las apps (claves de API).</param>
public sealed record PluginSetting(string Key, PluginText Label, PluginText? Description = null, bool Secret = false);

/// <summary>Un texto para la interfaz en inglés y, si se quiere, en español (las apps eligen según su idioma).</summary>
public sealed record PluginText(string En, string? Es = null)
{
    public string For(string? language) => language?.StartsWith("es", StringComparison.OrdinalIgnoreCase) == true && Es != null ? Es : En;
}

/// <summary>Lo que se sabe del libro al buscar. Todo es opcional salvo el texto de búsqueda.</summary>
public sealed record MetadataQuery
{
    /// <summary>Lo que se busca: el título del libro o lo que escribió el usuario en el buscador.</summary>
    public required string Text { get; init; }

    /// <summary>Saga o serie, si se conoce (de ComicInfo.xml o del nombre del archivo).</summary>
    public string? SeriesName { get; init; }

    /// <summary>Número dentro de la saga (tomo, número del cómic…).</summary>
    public double? SeriesNumber { get; init; }

    /// <summary>Si <see cref="SeriesNumber"/> es un tomo, un número suelto o un capítulo, si se sabe. Contrato 1.4.</summary>
    public SeriesNumberUnit SeriesNumberUnit { get; init; }

    public IReadOnlyList<string> Authors { get; init; } = [];
    public IReadOnlyList<string> Isbns { get; init; } = [];

    /// <summary>Nombre del archivo original (p. ej. "Invencible #14-19.cbr"), por si el título no basta.</summary>
    public string? FileName { get; init; }

    /// <summary>Idioma preferido de los textos (código ISO, p. ej. "es").</summary>
    public string? Language { get; init; }

    /// <summary>Los valores de <see cref="IBookMetadataProvider.Settings"/> que el administrador rellenó.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();

    /// <summary>Lo que el archivo ya dice que es el libro (géneros de ComicInfo.xml, "Manga"…). Sirve de pista.</summary>
    public IReadOnlyList<string> Categories { get; init; } = [];

    /// <summary>
    /// true si el usuario elige entre los resultados (buscador de portadas y metadatos); false si se aplican solos (al
    /// importar o completar datos). Sin interacción conviene devolver solo coincidencias seguras: un resultado de otra
    /// obra con el mismo título se guardaría sin que nadie lo revise.
    /// </summary>
    public bool Interactive { get; init; }

    /// <summary>Máximo de resultados que interesan.</summary>
    public int MaxResults { get; init; } = 10;
}

/// <summary>Un resultado: los datos de una obra o de un número concreto. Solo metadatos y portada.</summary>
public sealed record MetadataResult
{
    public string? Title { get; init; }
    public IReadOnlyList<string> Authors { get; init; } = [];
    public string? Description { get; init; }
    public IReadOnlyList<string> Categories { get; init; } = [];
    public string? SeriesName { get; init; }
    public double? SeriesNumber { get; init; }
    /// <summary>URL https de la portada.</summary>
    public string? CoverImageUrl { get; init; }
    /// <summary>Puntuación media de 0 a 5.</summary>
    public double? Rating { get; init; }
    /// <summary>Votos de <see cref="Rating"/>: sin ellos no se sabe si la puntuación es fiable.</summary>
    public int? RatingsCount { get; init; }
    public IReadOnlyList<string> Isbns { get; init; } = [];
    /// <summary>Universo de la serie ("DC", "Marvel"): el núcleo lo usa si la saga aún no tiene uno.</summary>
    public string? Universe { get; init; }
    /// <summary>Editorial tal como la da el servicio ("DC Comics").</summary>
    public string? Publisher { get; init; }
    /// <summary>
    /// (Contrato 1.2) Página https del resultado en el servicio. Si se aplica, la ficha del libro enlaza ahí con el
    /// nombre del proveedor: algunos servicios (Comic Vine) exigen citarlos donde se muestran sus datos.
    /// </summary>
    public string? SourceUrl { get; init; }
}
