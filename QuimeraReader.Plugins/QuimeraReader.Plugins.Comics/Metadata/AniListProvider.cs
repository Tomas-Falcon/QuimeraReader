using System.Net.Http.Json;
using System.Text.Json;

namespace QuimeraReader.Plugins.Comics.Metadata;

/// <summary>
/// AniList (API GraphQL pública, sin clave): manga, manhwa y manhua. Da datos de la obra (sinopsis, géneros, autores,
/// portada y nota), no de cada tomo.
/// </summary>
public sealed class AniListProvider : ComicMetadataProvider
{
    public const string ProviderId = "quimera.comics.anilist";
    private const string Endpoint = "https://graphql.anilist.co";

    private const string Query = """
        query ($search: String, $perPage: Int) {
          Page(perPage: $perPage) {
            media(search: $search, type: MANGA, sort: SEARCH_MATCH, isAdult: false) {
              title { romaji english native }
              synonyms
              description(asHtml: false)
              genres
              countryOfOrigin
              averageScore
              stats { scoreDistribution { amount } }
              coverImage { extraLarge large }
              staff(perPage: 8) { edges { role node { name { full } } } }
            }
          }
        }
        """;

    public AniListProvider(HttpClient? http = null) : base(http) { }

    public override string Id => ProviderId;
    public override string Name => "AniList";

    public override async Task<IReadOnlyList<MetadataResult>> SearchAsync(MetadataQuery query, CancellationToken cancellationToken = default)
    {
        if (!MayMatchAsianCatalog(query)) return [];
        var (series, number) = Target(query);
        using var response = await Http.PostAsJsonAsync(Endpoint,
            new { query = Query, variables = new { search = series, perPage = Math.Clamp(query.MaxResults, 1, 15) } }, cancellationToken);
        if (!response.IsSuccessStatusCode) return [];
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));

        var media = Items(Prop(Prop(Prop(doc.RootElement, "data"), "Page"), "media"));
        return media
            .Select(m => (Media: m, Score: ComicText.BestSimilarity(series, Titles(m))))
            .Where(x => x.Score >= ComicText.MinTitleSimilarity)
            .OrderByDescending(x => x.Score)
            .Select(x => ToResult(x.Media, number))
            .ToList();
    }

    private static IEnumerable<string?> Titles(JsonElement media)
    {
        var title = Prop(media, "title");
        yield return Str(title, "english");
        yield return Str(title, "romaji");
        yield return Str(title, "native");
        foreach (var s in Items(Prop(media, "synonyms"))) yield return s.GetString();
    }

    private static MetadataResult ToResult(JsonElement media, double? number)
    {
        var title = Prop(media, "title");
        var name = Str(title, "english") ?? Str(title, "romaji") ?? Str(title, "native");

        // Autores: quien escribe y quien dibuja ("Story & Art", "Story", "Art"); no traductores ni rotulistas
        var authors = Items(Prop(Prop(media, "staff"), "edges"))
            .Where(e => Str(e, "role") is { } role && (role.StartsWith("Story", StringComparison.OrdinalIgnoreCase)
                                                         || role.StartsWith("Art", StringComparison.OrdinalIgnoreCase)
                                                         || role.StartsWith("Original Creator", StringComparison.OrdinalIgnoreCase)))
            .Select(e => Str(Prop(Prop(e, "node"), "name"), "full"))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var categories = Items(Prop(media, "genres")).Select(g => g.GetString()).OfType<string>().ToList();
        if (ComicText.KindFromOrigin(Str(media, "countryOfOrigin")) is { } kind) categories.Insert(0, kind);

        int? votes = Items(Prop(Prop(media, "stats"), "scoreDistribution"))
            .Sum(d => Prop(d, "amount") is { ValueKind: JsonValueKind.Number } a ? a.GetInt32() : 0);
        double? rating = Prop(media, "averageScore") is { ValueKind: JsonValueKind.Number } s ? Math.Round(s.GetDouble() / 20.0, 2) : null;

        var cover = Prop(media, "coverImage");
        return new MetadataResult
        {
            Title = name,
            Authors = authors,
            Description = ComicText.HtmlToText(Str(media, "description")),
            Categories = categories,
            SeriesName = name,
            SeriesNumber = number,
            CoverImageUrl = Https(Str(cover, "extraLarge") ?? Str(cover, "large")),
            Rating = rating,
            RatingsCount = rating != null && votes > 0 ? votes : null,
        };
    }
}
