using System.Net.Http.Headers;
using System.Text.Json;

namespace QuimeraReader.Plugins.Comics.Metadata;

/// <summary>
/// Base de los proveedores de metadatos del plugin: qué serie y número buscar y un HttpClient compartido. Solo se piden
/// metadatos y portadas: nunca páginas ni capítulos.
/// </summary>
public abstract class ComicMetadataProvider : IBookMetadataProvider
{
    private static readonly HttpClient SharedClient = CreateClient();

    protected HttpClient Http { get; }

    /// <param name="http">Para pruebas; por defecto, un cliente compartido con tiempo de espera corto.</param>
    protected ComicMetadataProvider(HttpClient? http) => Http = http ?? SharedClient;

    public abstract string Id { get; }
    public abstract string Name { get; }
    public IReadOnlyCollection<string> FormatIds { get; } = [ComicBookFormatHandler.Id];
    public virtual IReadOnlyList<PluginSetting> Settings => [];

    /// <summary>
    /// Al importar (<see cref="MetadataQuery.Interactive"/> false) los resultados van sin portada: la de un cómic es su
    /// primera página, la de la edición que tienes (la española de Aleta, no la original de Image). En el buscador de
    /// portadas sí se ofrecen, y elige el usuario.
    /// </summary>
    public async Task<IReadOnlyList<MetadataResult>> SearchAsync(MetadataQuery query, CancellationToken cancellationToken = default)
    {
        var results = await FindAsync(query, cancellationToken);
        return query.Interactive ? results : results.Select(r => r with { CoverImageUrl = null }).ToList();
    }

    /// <summary>La búsqueda de cada servicio.</summary>
    protected abstract Task<IReadOnlyList<MetadataResult>> FindAsync(MetadataQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Qué serie y qué número buscar: los que trae la consulta (de ComicInfo.xml o de la saga del libro) o, si no, los
    /// que se puedan sacar del texto o del nombre del archivo ("Invencible #14-19" → "Invencible", 14).
    /// </summary>
    public static (string Series, double? Number) Target(MetadataQuery query)
    {
        var fromText = ComicFileName.Parse(query.Text);
        var fromFile = ComicFileName.Parse(query.FileName);
        var series = FirstNonEmpty(query.SeriesName, fromText?.Series, fromFile?.Series, query.Text)!;
        var number = query.SeriesNumber ?? fromText?.Number ?? fromFile?.Number;
        return (series, number);
    }

    /// <summary>Si el número es de tomo, de capítulo o de número suelto: lo que sabe el servidor o, si no, lo que diga el nombre.</summary>
    public static SeriesNumberUnit Unit(MetadataQuery query)
    {
        if (query.SeriesNumberUnit != SeriesNumberUnit.Unspecified) return query.SeriesNumberUnit;
        var number = Target(query).Number;
        return new[] { ComicFileName.Parse(query.Text), ComicFileName.Parse(query.FileName) }
            .FirstOrDefault(f => f?.Number != null && f.Number == number && f.Unit != SeriesNumberUnit.Unspecified)?.Unit ?? SeriesNumberUnit.Unspecified;
    }

    /// <summary>El tomo del que son los datos: el número si no es un capítulo, o el tomo que lo contiene si el nombre lo trae.</summary>
    public static double? VolumeNumber(MetadataQuery query) =>
        Unit(query) != SeriesNumberUnit.Chapter
            ? Target(query).Number
            : ComicFileName.Parse(query.Text)?.Volume ?? ComicFileName.Parse(query.FileName)?.Volume;

    /// <summary>
    /// Si un servicio que solo tiene manga, manhwa y manhua (AniList, MangaDex) puede aplicar su resultado sin que nadie lo
    /// revise. Solo si el archivo dice que es de ese tipo o si se conoce el autor (y así se descartan los de otro): por el
    /// título, un cómic occidental como "Invincible" encontraba un manhwa coreano que se llama igual. En el buscador
    /// (consulta interactiva) el usuario elige, así que siempre se busca.
    /// </summary>
    public static bool MayMatchAsianCatalog(MetadataQuery query) =>
        query.Interactive
        || query.Authors.Any(a => !string.IsNullOrWhiteSpace(a))
        || query.Categories.Any(c => AsianKinds.Contains(c.Trim()));

    private static readonly HashSet<string> AsianKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Manga", "Manhwa", "Manhua", "Webtoon", "Webcomic", "Light Novel",
    };

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    protected static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    protected static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    protected static IEnumerable<JsonElement> Items(JsonElement e) =>
        e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];

    protected static string? Https(string? url) =>
        string.IsNullOrWhiteSpace(url) ? null : url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "https://" + url[7..] : url;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        // MangaDex y Comic Vine rechazan las peticiones sin User-Agent propio
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("QuimeraReader-Comics", "1.1"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }
}
