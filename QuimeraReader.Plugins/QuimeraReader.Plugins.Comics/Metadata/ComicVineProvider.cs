using System.Globalization;
using System.Text.Json;

namespace QuimeraReader.Plugins.Comics.Metadata;

/// <summary>
/// Comic Vine: cómic occidental (y mucho manga editado fuera de Japón), con datos de cada número. Necesita una clave de
/// API gratuita (comicvine.gamespot.com/api); sin ella no busca. Solo se piden metadatos y la portada del número.
/// </summary>
public sealed class ComicVineProvider : ComicMetadataProvider
{
    public const string ProviderId = "quimera.comics.comicvine";
    public const string ApiKeySetting = "ApiKey";
    private const string Api = "https://comicvine.gamespot.com/api";

    public ComicVineProvider(HttpClient? http = null, ComicVineLimiter? limiter = null) : base(http) =>
        _limiter = limiter ?? SharedLimiter;

    private readonly ComicVineLimiter _limiter;

    public override string Id => ProviderId;
    public override string Name => "Comic Vine";

    public override IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new PluginSetting(ApiKeySetting,
            new PluginText("Comic Vine API key", "Clave de API de Comic Vine"),
            new PluginText("Free at comicvine.gamespot.com/api. Without it, Comic Vine isn't searched.",
                           "Gratis en comicvine.gamespot.com/api. Sin ella no se busca en Comic Vine."),
            Secret: true),
    ];

    public override async Task<IReadOnlyList<MetadataResult>> SearchAsync(MetadataQuery query, CancellationToken cancellationToken = default)
    {
        if (!query.Settings.TryGetValue(ApiKeySetting, out var key) || string.IsNullOrWhiteSpace(key)) return [];
        var (series, number) = Target(query);

        // 1) Las colecciones ("volumes" en Comic Vine) con ese nombre; la de más números primero entre las igual de parecidas
        using var search = await GetJsonAsync(
            $"{Api}/search/?api_key={Uri.EscapeDataString(key)}&format=json&resources=volume&limit=10&query={Uri.EscapeDataString(series)}"
            + "&field_list=id,name,start_year,count_of_issues,publisher,image,description,deck,site_detail_url", cancellationToken);
        if (search == null) return [];

        var volumes = Items(Prop(search.RootElement, "results"))
            .Select(v => (Volume: v, Score: ComicText.Similarity(series, Str(v, "name"))))
            .Where(x => x.Score >= ComicText.MinTitleSimilarity)
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => Prop(x.Volume, "count_of_issues") is { ValueKind: JsonValueKind.Number } c ? c.GetInt32() : 0)
            .Take(Math.Clamp(query.MaxResults, 1, 5))
            .Select(x => x.Volume)
            .ToList();

        var results = new List<MetadataResult>();
        foreach (var volume in volumes)
        {
            // 2) Con número, los datos de ese número (solo para la mejor colección: Comic Vine limita las peticiones)
            if (number is double n && results.Count == 0 && Prop(volume, "id") is { ValueKind: JsonValueKind.Number } volumeId
                && await IssueAsync(key, volumeId.GetInt32(), n, volume, cancellationToken) is { } issue
                && (query.Interactive || !CollectsOtherIssues(issue.Description, n)))
            {
                results.Add(issue);
                continue;
            }
            // Al importar, un libro con número solo se completa con los datos de ese número: los de la serie entera
            // ("The Invincible series translated into Spanish", su portada) no son los del libro
            if (number != null && !query.Interactive) continue;
            results.Add(VolumeResult(volume, number));
        }
        return results;
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        var body = await _limiter.GetAsync(Http, url, cancellationToken);
        if (body == null) return null;
        var doc = JsonDocument.Parse(body);
        // status_code 1 = OK; 100 = clave no válida; 107 = límite de peticiones
        if (Prop(doc.RootElement, "status_code") is { ValueKind: JsonValueKind.Number } status && status.GetInt32() != 1)
        {
            if (status.GetInt32() == 107) _limiter.Block(url);
            _limiter.Forget(url);
            doc.Dispose();
            return null;
        }
        return doc;
    }

    /// <summary>
    /// Las condiciones de Comic Vine: 200 peticiones por hora y recurso, nada de ráfagas, y guardar las respuestas para
    /// no repetirlas. Compartido por todas las instancias (una importación grande hace muchas búsquedas seguidas).
    /// </summary>
    // Uno para todo el servidor: las condiciones de Comic Vine cuentan por clave, no por búsqueda
    private static readonly ComicVineLimiter SharedLimiter = new();

    private async Task<MetadataResult?> IssueAsync(string key, int volumeId, double number, JsonElement volume, CancellationToken cancellationToken)
    {
        var num = number.ToString(CultureInfo.InvariantCulture);
        using var list = await GetJsonAsync(
            $"{Api}/issues/?api_key={Uri.EscapeDataString(key)}&format=json&limit=1&filter=volume:{volumeId},issue_number:{Uri.EscapeDataString(num)}"
            + "&field_list=id,api_detail_url", cancellationToken);
        var detailUrl = list == null ? null : Items(Prop(list.RootElement, "results")).Select(i => Str(i, "api_detail_url")).FirstOrDefault();
        if (detailUrl == null || !detailUrl.StartsWith(Api, StringComparison.OrdinalIgnoreCase)) return null;

        using var detail = await GetJsonAsync(
            $"{detailUrl}?api_key={Uri.EscapeDataString(key)}&format=json&field_list=name,issue_number,description,deck,image,person_credits,site_detail_url",
            cancellationToken);
        if (detail == null) return null;
        var issue = Prop(detail.RootElement, "results");
        var seriesName = Str(volume, "name");

        // Quien escribe primero, después quien dibuja: es el orden en que se suele firmar un cómic
        var credits = Items(Prop(issue, "person_credits"))
            .Select(p => (Name: Str(p, "name"), Role: Str(p, "role") ?? ""))
            .Where(p => p.Name != null)
            .ToList();
        var authors = credits.Where(p => p.Role.Contains("writer", StringComparison.OrdinalIgnoreCase))
            .Concat(credits.Where(p => p.Role.Contains("artist", StringComparison.OrdinalIgnoreCase)
                                       || p.Role.Contains("penciler", StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var issueName = Str(issue, "name");
        return new MetadataResult
        {
            Title = string.IsNullOrWhiteSpace(issueName) ? $"{seriesName} #{num}" : $"{seriesName} #{num}: {issueName}",
            Publisher = Publisher(volume),
            Universe = ComicText.UniverseName(Publisher(volume)),
            Authors = authors,
            Description = ComicText.HtmlToText(Str(issue, "description")) ?? ComicText.HtmlToText(Str(issue, "deck")),
            SeriesName = seriesName,
            SeriesNumber = number,
            CoverImageUrl = Image(issue) ?? Image(volume),
            SourceUrl = Https(Str(issue, "site_detail_url")) ?? Https(Str(volume, "site_detail_url")),
        };
    }

    /// <summary>
    /// Si el número encontrado dice recopilar otros números que no empiezan por <paramref name="number"/>: las ediciones
    /// recopilatorias se numeran por tomo ("Invencible" 5 de Aleta "Collects Invincible #9-13"), así que el tomo 5 no es
    /// el archivo "Invencible #5-6".
    /// </summary>
    public static bool CollectsOtherIssues(string? description, double number)
    {
        if (string.IsNullOrWhiteSpace(description)) return false;
        var match = CollectsPattern.Match(description);
        return match.Success
            && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var first)
            && first != number;
    }

    private static readonly System.Text.RegularExpressions.Regex CollectsPattern = new(
        @"\b(?:collects|collecting|reprints|translates|recopila|re[uú]ne|contiene|incluye)\b[^#\n]{0,60}#\s*(\d+(?:\.\d+)?)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string? Publisher(JsonElement volume) => Str(Prop(volume, "publisher"), "name");

    private static MetadataResult VolumeResult(JsonElement volume, double? number) => new()
    {
        Title = Str(volume, "name"),
        Publisher = Publisher(volume),
        Universe = ComicText.UniverseName(Publisher(volume)),
        Description = ComicText.HtmlToText(Str(volume, "deck")) ?? ComicText.HtmlToText(Str(volume, "description")),
        SeriesName = Str(volume, "name"),
        SeriesNumber = number,
        CoverImageUrl = Image(volume),
        SourceUrl = Https(Str(volume, "site_detail_url")),
    };

    private static string? Image(JsonElement e)
    {
        var image = Prop(e, "image");
        return Https(Str(image, "original_url") ?? Str(image, "super_url") ?? Str(image, "medium_url"));
    }
}
