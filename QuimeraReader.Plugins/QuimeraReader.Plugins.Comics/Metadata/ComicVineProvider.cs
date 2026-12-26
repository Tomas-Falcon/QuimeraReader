using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuimeraReader.Plugins.Comics.Metadata;

/// <summary>
/// Comic Vine: cómic occidental (y mucho manga editado fuera de Japón), con datos de cada número. Necesita una clave de
/// API gratuita (comicvine.gamespot.com/api); sin ella no busca. Solo se piden metadatos y la portada del número.
/// </summary>
/// <remarks>
/// Cómo elige el número de un archivo ("Invencible #9-13", "Invencible #51", "Marvel Team-Up 14 - Spider-Man Conoce a
/// Invencible"):
/// <list type="number">
/// <item>Busca las colecciones ("volumes") con ese nombre y añade la original que enlaza cada traducción ("Spanish
/// language collected editions of Invincible").</item>
/// <item>Un archivo con rango ("#9-13") es un tomo recopilatorio: se busca el número que dice recopilar exactamente esos
/// ("Collects Invincible #9-13"). Las ediciones recopilatorias se numeran por tomo, así que su número 9 no es "#9".</item>
/// <item>Si no, el número de la colección que no es recopilatoria (la original). Si el archivo trae más título
/// ("Spider-Man Conoce a Invencible") y hay varias colecciones con ese número, gana la que más palabras comparte.</item>
/// <item>Si se sabe qué cuenta el número: un tomo ("Akira v03") solo se busca entre los recopilatorios y los números que
/// se llaman "Volume 3", nunca en el número 3 de la revista; y un capítulo de manga no se busca, porque Comic Vine no los
/// tiene y el "21" sería el tomo 21.</item>
/// </list>
/// Las listas de números se piden una vez por colección y se guardan: importar 40 tomos de una serie cuesta unas pocas
/// peticiones más una por tomo.
/// </remarks>
public sealed partial class ComicVineProvider : ComicMetadataProvider
{
    public const string ProviderId = "quimera.comics.comicvine";
    public const string ApiKeySetting = "ApiKey";
    private const string Api = "https://comicvine.gamespot.com/api";
    private const int PageSize = 100;
    private const int MaxIssuePages = 3;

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

    /// <summary>Una colección candidata. <see cref="OriginalId"/>: la original, si esta es una traducción.</summary>
    private sealed record Volume(int Id, string Name, string? Publisher, int? OriginalId, string? SiteUrl, string? Image, string? Description);

    /// <summary>Un número de la lista de una colección (sin créditos: esos vienen en el detalle).</summary>
    private sealed record IssueRef(Volume Volume, string Number, string? Name, string? Text, string DetailUrl, (double Start, double End)? Collects)
    {
        /// <summary>Sinopsis de respaldo: la del primer número que recopila, si la suya es solo "Collects Invincible #9-13".</summary>
        public string? FallbackText { get; init; }
    }

    protected override async Task<IReadOnlyList<MetadataResult>> FindAsync(MetadataQuery query, CancellationToken cancellationToken)
    {
        if (!query.Settings.TryGetValue(ApiKeySetting, out var key) || string.IsNullOrWhiteSpace(key)) return [];
        var (series, number) = Target(query);
        var file = ComicFileName.Parse(query.FileName) ?? ComicFileName.Parse(query.Text);
        var end = file?.Number == number ? file?.NumberEnd : null;
        var unit = Unit(query);
        if (unit == SeriesNumberUnit.Chapter && !query.Interactive) return [];

        // 1) Las colecciones con ese nombre; la de más números primero entre las igual de parecidas
        using var search = await GetJsonAsync(
            $"{Api}/search/?api_key={Uri.EscapeDataString(key)}&format=json&resources=volume&limit=10&query={Uri.EscapeDataString(series)}"
            + "&field_list=id,name,start_year,count_of_issues,publisher,image,description,deck,site_detail_url", cancellationToken);
        if (search == null) return [];

        var found = Items(Prop(search.RootElement, "results"))
            .Select(v => (Volume: v, Score: ComicText.Similarity(series, Str(v, "name"))))
            .Where(x => x.Score >= ComicText.MinTitleSimilarity && Prop(x.Volume, "id").ValueKind == JsonValueKind.Number)
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => Prop(x.Volume, "count_of_issues") is { ValueKind: JsonValueKind.Number } c ? c.GetInt32() : 0)
            .Take(5)
            .Select(x => ToVolume(x.Volume))
            .ToList();
        if (found.Count == 0) return [];

        var results = new List<MetadataResult>();
        if (number is double n && unit != SeriesNumberUnit.Chapter && await ChooseIssueAsync(key, found, n, end, unit, ExtraWords(query, series), cancellationToken) is { } chosen
            && await IssueResultAsync(key, chosen, n, end, cancellationToken) is { } issue)
        {
            results.Add(issue);
        }

        // Al importar, un libro con número solo se completa con los datos de ese número: los de la serie entera
        // ("The Invincible series translated into Spanish", su portada) no son los del libro. En el buscador sí se
        // ofrecen las series, para que el usuario elija.
        if (number == null || query.Interactive)
            results.AddRange(found.Take(Math.Clamp(query.MaxResults, 1, 5)).Select(v => VolumeResult(v, number)));
        return results;
    }

    private async Task<IssueRef?> ChooseIssueAsync(string key, List<Volume> found, double number, double? end,
        SeriesNumberUnit unit, IReadOnlyList<string> extraWords, CancellationToken cancellationToken)
    {
        // Las candidatas y, detrás de cada traducción, su original (que la búsqueda no encuentra si el nombre cambia:
        // "Invencible" no devuelve "Invincible")
        var candidates = new List<Volume>();
        foreach (var volume in found)
        {
            if (candidates.All(c => c.Id != volume.Id)) candidates.Add(volume);
            if (volume.OriginalId is int originalId && candidates.All(c => c.Id != originalId)
                && await VolumeAsync(key, originalId, cancellationToken) is { } original)
            {
                candidates.Add(original);
            }
        }

        var lists = new List<(Volume Volume, List<IssueRef> Issues, bool Collected)>();
        foreach (var volume in candidates)
        {
            var issues = await IssuesAsync(key, volume, cancellationToken);
            lists.Add((volume, issues, issues.Any(i => i.Collects != null)));
        }

        // 2) Un tomo con rango: el número que recopila exactamente ese rango
        if (end is double last && unit != SeriesNumberUnit.Volume)
        {
            var exact = lists.SelectMany(l => l.Issues)
                .FirstOrDefault(i => i.Collects is var (s, e) && s == number && e == last);
            if (exact != null)
            {
                // "Collects Invincible #9-13. Introduction by…" no es una sinopsis: la del #9 de la original sí
                var first = exact.Volume.OriginalId is int originalId
                    ? lists.Where(l => l.Volume.Id == originalId).SelectMany(l => l.Issues).FirstOrDefault(i => SameNumber(i.Number, number))
                    : null;
                return exact with { FallbackText = first?.Text };
            }
        }

        // 3) El número en una colección que no sea recopilatoria; o al revés si se busca un tomo
        var matches = lists
            .SelectMany(l => l.Issues.Where(i => SameNumber(i.Number, number)
                && (unit == SeriesNumberUnit.Volume ? l.Collected || VolumeName().IsMatch(i.Name ?? "") : !l.Collected)))
            .ToList();
        if (matches.Count <= 1 || extraWords.Count == 0) return matches.FirstOrDefault();

        return matches
            .Select((issue, order) => (Issue: issue, Order: order, Score: WordsShared(extraWords, $"{issue.Name} {issue.Text}")))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Order)
            .First().Issue;
    }

    private async Task<Volume?> VolumeAsync(string key, int id, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync(
            $"{Api}/volume/4050-{id}/?api_key={Uri.EscapeDataString(key)}&format=json&field_list=id,name,publisher,image,description,deck,site_detail_url",
            cancellationToken);
        var volume = doc == null ? default : Prop(doc.RootElement, "results");
        return volume.ValueKind == JsonValueKind.Object && Prop(volume, "id").ValueKind == JsonValueKind.Number ? ToVolume(volume) : null;
    }

    /// <summary>Los números de una colección, con lo que dicen recopilar. Hasta 300 (las series más largas).</summary>
    private async Task<List<IssueRef>> IssuesAsync(string key, Volume volume, CancellationToken cancellationToken)
    {
        var issues = new List<IssueRef>();
        for (var page = 0; page < MaxIssuePages; page++)
        {
            using var doc = await GetJsonAsync(
                $"{Api}/issues/?api_key={Uri.EscapeDataString(key)}&format=json&filter=volume:{volume.Id}&sort=issue_number:asc"
                + $"&limit={PageSize}&offset={page * PageSize}&field_list=issue_number,name,deck,description,api_detail_url",
                cancellationToken);
            if (doc == null) break;
            var items = Items(Prop(doc.RootElement, "results")).ToList();
            foreach (var item in items)
            {
                var detail = Str(item, "api_detail_url");
                var num = Str(item, "issue_number");
                if (detail == null || num == null || !detail.StartsWith(Api, StringComparison.OrdinalIgnoreCase)) continue;
                var text = ComicText.HtmlToText(Str(item, "description")) ?? ComicText.HtmlToText(Str(item, "deck"));
                issues.Add(new IssueRef(volume, num, Str(item, "name"), text, detail, CollectedRange(text)));
            }
            var total = Prop(doc.RootElement, "number_of_total_results") is { ValueKind: JsonValueKind.Number } t ? t.GetInt32() : 0;
            if (items.Count < PageSize || issues.Count >= total) break;
        }
        return issues;
    }

    private async Task<MetadataResult?> IssueResultAsync(string key, IssueRef chosen, double number, double? end, CancellationToken cancellationToken)
    {
        using var detail = await GetJsonAsync(
            $"{chosen.DetailUrl}?api_key={Uri.EscapeDataString(key)}&format=json&field_list=name,issue_number,description,deck,image,person_credits,site_detail_url",
            cancellationToken);
        if (detail == null) return null;
        var issue = Prop(detail.RootElement, "results");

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

        // El universo es el de la historia (Image, Marvel), no el de quien la traduce (Aleta, Panini España)
        var volume = chosen.Volume;
        var original = volume.OriginalId is int originalId ? await VolumeAsync(key, originalId, cancellationToken) : null;
        var universeFrom = original?.Publisher ?? volume.Publisher;

        var issueName = Str(issue, "name");
        var shown = end is double last ? $"{Num(number)}-{Num(last)}" : chosen.Number;
        return new MetadataResult
        {
            Title = string.IsNullOrWhiteSpace(issueName) ? $"{volume.Name} #{shown}" : $"{volume.Name} #{shown}: {issueName}",
            Publisher = volume.Publisher,
            Universe = ComicText.UniverseName(universeFrom),
            Authors = authors,
            Description = OnlyCollectsNote(ComicText.HtmlToText(Str(issue, "description")) ?? ComicText.HtmlToText(Str(issue, "deck")), chosen.FallbackText),
            SeriesName = volume.Name,
            SeriesNumber = number,
            CoverImageUrl = Image(issue) ?? volume.Image,
            SourceUrl = Https(Str(issue, "site_detail_url")) ?? volume.SiteUrl,
        };
    }

    private static Volume ToVolume(JsonElement v)
    {
        var description = Str(v, "description");
        return new Volume(
            Prop(v, "id").GetInt32(),
            Str(v, "name") ?? "",
            Str(Prop(v, "publisher"), "name"),
            OriginalOf(description, Str(v, "deck")),
            Https(Str(v, "site_detail_url")),
            Image(v),
            ComicText.HtmlToText(Str(v, "deck")) ?? ComicText.HtmlToText(description));
    }

    /// <summary>
    /// La colección original de una traducción, por el enlace que pone Comic Vine en su descripción ("Spanish language
    /// collected editions of &lt;a data-ref-id="4050-17993"&gt;Invincible&lt;/a&gt;"). Null si no lo dice.
    /// </summary>
    public static int? OriginalOf(string? descriptionHtml, string? deck)
    {
        if (string.IsNullOrWhiteSpace(descriptionHtml)) return null;
        var head = $"{deck} {ComicText.HtmlToText(descriptionHtml)}";
        if (!TranslationWords().IsMatch(head)) return null;
        var link = VolumeLink().Match(descriptionHtml);
        return link.Success ? int.Parse(link.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// El rango de números que dice recopilar o traducir un número ("Collects Invincible #9-13", "#7 &amp; 8"). Null si
    /// no lo dice.
    /// </summary>
    public static (double Start, double End)? CollectedRange(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = CollectsPattern().Match(text);
        if (!m.Success) return null;
        var start = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var last = m.Groups[2].Success ? double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : start;
        return (start, last);
    }

    /// <summary>
    /// La sinopsis de un tomo, salvo que sea solo la nota de lo que recopila ("Collects Invincible #9-13. Introduction
    /// by Tom Brevoort."): entonces la de respaldo, si la hay.
    /// </summary>
    public static string? OnlyCollectsNote(string? text, string? fallback)
    {
        if (string.IsNullOrWhiteSpace(fallback) || string.IsNullOrWhiteSpace(text)) return text ?? fallback;
        return CollectedRange(text) != null && text.Length < 160 ? fallback : text;
    }

    /// <summary>Si un número dice recopilar otros que no empiezan por <paramref name="number"/>.</summary>
    public static bool CollectsOtherIssues(string? description, double number) =>
        CollectedRange(description) is var (start, _) && start != number;

    /// <summary>
    /// Las palabras del título que no son la serie ni el número ("Marvel Team-Up 14 - Spider-Man Conoce a Invencible" →
    /// spider, man, conoce, invencible): sirven para elegir entre colecciones que tienen el mismo número.
    /// </summary>
    public static IReadOnlyList<string> ExtraWords(MetadataQuery query, string series)
    {
        var title = string.IsNullOrWhiteSpace(query.FileName) ? query.Text : Path.GetFileNameWithoutExtension(query.FileName);
        var seriesWords = ComicText.Normalize(series).Split(' ').ToHashSet();
        return ComicText.Normalize(title).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3 && !w.All(char.IsDigit) && !seriesWords.Contains(w) && !CommonWords.Contains(w))
            .Distinct()
            .ToList();
    }

    /// <summary>Cuántas de <paramref name="words"/> aparecen en el texto, admitiendo variantes ("invencible" ≈ "invincible").</summary>
    public static int WordsShared(IReadOnlyList<string> words, string? text)
    {
        var textWords = ComicText.Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        return words.Count(w => textWords.Contains(w) || (w.Length >= 5 && textWords.Any(t => t.Length >= 5 && ComicText.CharSimilarity(w, t) >= 0.8)));
    }

    private static readonly HashSet<string> CommonWords = ["the", "and", "los", "las", "del", "con", "por", "para", "una", "uno", "vol", "tomo", "issue"];

    private static bool SameNumber(string issueNumber, double number) =>
        double.TryParse(issueNumber, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n == number;

    private static string Num(double n) => n.ToString(CultureInfo.InvariantCulture);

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
    /// no repetirlas. Uno para todo el servidor: cuentan por clave, no por búsqueda.
    /// </summary>
    private static readonly ComicVineLimiter SharedLimiter = new();

    private static MetadataResult VolumeResult(Volume volume, double? number) => new()
    {
        Title = volume.Name,
        Publisher = volume.Publisher,
        Universe = ComicText.UniverseName(volume.Publisher),
        Description = volume.Description,
        SeriesName = volume.Name,
        SeriesNumber = number,
        CoverImageUrl = volume.Image,
        SourceUrl = volume.SiteUrl,
    };

    private static string? Image(JsonElement e)
    {
        var image = Prop(e, "image");
        return Https(Str(image, "original_url") ?? Str(image, "super_url") ?? Str(image, "medium_url"));
    }

    [GeneratedRegex(@"\b(?:collects|collecting|collected|reprints|translates|translated|recopila|re[uú]ne|contiene|incluye|traduce)\b[^#\n]{0,60}#\s*(\d+(?:\.\d+)?)(?:\s*(?:-|–|&|and|y|a|al)\s*#?\s*(\d+(?:\.\d+)?))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CollectsPattern();

    // Los tomos de manga se llaman "Volume 3", "Vol. 3", "Tomo 3" en su propia colección
    [GeneratedRegex(@"\b(?:volume|vol\.?|tomo|book|tpb|band)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumeName();

    [GeneratedRegex(@"\b(?:translat\w*|collected editions?|edition of|edición|traducci\w*|spanish|french|italian|german|portuguese|español|castellano)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TranslationWords();

    [GeneratedRegex(@"data-ref-id=""4050-(\d+)""")]
    private static partial Regex VolumeLink();
}
