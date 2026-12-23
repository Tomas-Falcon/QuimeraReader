using System.Globalization;
using System.Text.Json;

namespace QuimeraReader.Plugins.Comics.Metadata;

/// <summary>
/// MangaDex (API pública, sin clave): datos de la serie y, si se sabe el tomo, la portada de ese tomo. Solo se usan los
/// endpoints de series, portadas y estadísticas: nunca capítulos ni páginas.
/// </summary>
public sealed class MangaDexProvider : ComicMetadataProvider
{
    public const string ProviderId = "quimera.comics.mangadex";
    private const string Api = "https://api.mangadex.org";
    private const string Covers = "https://uploads.mangadex.org/covers";

    public MangaDexProvider(HttpClient? http = null) : base(http) { }

    public override string Id => ProviderId;
    public override string Name => "MangaDex";

    protected override async Task<IReadOnlyList<MetadataResult>> FindAsync(MetadataQuery query, CancellationToken cancellationToken)
    {
        if (!MayMatchAsianCatalog(query)) return [];
        var (series, number) = Target(query);
        // La portada es la de un tomo: el capítulo 21 no lleva la del tomo 21
        var volume = VolumeNumber(query);
        var limit = Math.Clamp(query.MaxResults, 1, 10);
        var url = $"{Api}/manga?title={Uri.EscapeDataString(series)}&limit={limit}&includes[]=author&includes[]=artist&includes[]=cover_art"
                  + "&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&order[relevance]=desc";
        using var doc = await GetJsonAsync(url, cancellationToken);
        if (doc == null) return [];

        var matches = Items(Prop(doc.RootElement, "data"))
            .Select(m => (Manga: m, Score: ComicText.BestSimilarity(series, Titles(m))))
            .Where(x => x.Score >= ComicText.MinTitleSimilarity)
            .OrderByDescending(x => x.Score)
            .ToList();

        var results = new List<MetadataResult>();
        foreach (var (manga, _) in matches)
        {
            var result = ToResult(manga, number, query.Language);
            // Solo para el mejor resultado: la portada del tomo y la nota cuestan una petición más cada una
            if (results.Count == 0 && Str(manga, "id") is { } id)
            {
                if (volume is double n && await VolumeCoverAsync(id, n, cancellationToken) is { } volumeCover)
                    result = result with { CoverImageUrl = volumeCover };
                if (await RatingAsync(id, cancellationToken) is { } stats)
                    result = result with { Rating = stats.Rating, RatingsCount = stats.Votes };
            }
            results.Add(result);
        }
        return results;
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        return JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
    }

    private static IEnumerable<string?> Titles(JsonElement manga)
    {
        var attributes = Prop(manga, "attributes");
        foreach (var t in Prop(attributes, "title").EnumerateObjectSafe()) yield return t.Value.GetString();
        foreach (var alt in Items(Prop(attributes, "altTitles")))
            foreach (var t in alt.EnumerateObjectSafe()) yield return t.Value.GetString();
    }

    private static MetadataResult ToResult(JsonElement manga, double? number, string? language)
    {
        var id = Str(manga, "id");
        var attributes = Prop(manga, "attributes");
        var titles = Prop(attributes, "title");
        var name = Str(titles, "en") ?? titles.EnumerateObjectSafe().Select(t => t.Value.GetString()).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));

        var descriptions = Prop(attributes, "description");
        var description = (language != null ? Str(descriptions, language) : null) ?? Str(descriptions, "en")
                          ?? descriptions.EnumerateObjectSafe().Select(d => d.Value.GetString()).FirstOrDefault();

        var relationships = Items(Prop(manga, "relationships")).ToList();
        var authors = relationships
            .Where(r => Str(r, "type") is "author" or "artist")
            .Select(r => Str(Prop(r, "attributes"), "name"))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var coverFile = relationships.Where(r => Str(r, "type") == "cover_art").Select(r => Str(Prop(r, "attributes"), "fileName")).FirstOrDefault();

        var categories = Items(Prop(attributes, "tags"))
            .Where(t => Str(Prop(t, "attributes"), "group") == "genre")
            .Select(t => Str(Prop(Prop(t, "attributes"), "name"), "en"))
            .OfType<string>()
            .ToList();
        if (ComicText.KindFromOrigin(Str(attributes, "originalLanguage")) is { } kind) categories.Insert(0, kind);

        return new MetadataResult
        {
            Title = name,
            Authors = authors,
            // Las sinopsis de MangaDex vienen en Markdown con enlaces al final: se quitan los enlaces
            Description = CleanMarkdown(description),
            Categories = categories,
            SeriesName = name,
            SeriesNumber = number,
            CoverImageUrl = id != null && coverFile != null ? $"{Covers}/{id}/{coverFile}" : null,
        };
    }

    private async Task<string?> VolumeCoverAsync(string mangaId, double volume, CancellationToken cancellationToken)
    {
        var vol = volume.ToString(CultureInfo.InvariantCulture);
        using var doc = await GetJsonAsync($"{Api}/cover?manga[]={mangaId}&volume[]={Uri.EscapeDataString(vol)}&limit=10", cancellationToken);
        var file = doc == null ? null : Items(Prop(doc.RootElement, "data"))
            .Select(c => Str(Prop(c, "attributes"), "fileName"))
            .FirstOrDefault(f => f != null);
        return file != null ? $"{Covers}/{mangaId}/{file}" : null;
    }

    private async Task<(double Rating, int Votes)?> RatingAsync(string mangaId, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync($"{Api}/statistics/manga/{mangaId}", cancellationToken);
        var rating = doc == null ? default : Prop(Prop(Prop(doc.RootElement, "statistics"), mangaId), "rating");
        if (Prop(rating, "average") is not { ValueKind: JsonValueKind.Number } average) return null;
        var votes = Prop(rating, "distribution").EnumerateObjectSafe().Sum(d => d.Value.ValueKind == JsonValueKind.Number ? d.Value.GetInt32() : 0);
        // MangaDex puntúa de 1 a 10
        return votes > 0 ? (Math.Round(average.GetDouble() / 2.0, 2), votes) : null;
    }

    private static string? CleanMarkdown(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // Se corta en la línea de separación tras la que MangaDex pone enlaces y créditos
        var cut = text.IndexOf("\n---", StringComparison.Ordinal);
        if (cut > 0) text = text[..cut];
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\[([^\]]+)\]\([^\)]+\)", "$1");
        text = text.Replace("**", "").Replace("__", "");
        return ComicText.HtmlToText(text);
    }
}

internal static class JsonElementExtensions
{
    public static IEnumerable<JsonProperty> EnumerateObjectSafe(this JsonElement e) =>
        e.ValueKind == JsonValueKind.Object ? e.EnumerateObject() : [];
}
