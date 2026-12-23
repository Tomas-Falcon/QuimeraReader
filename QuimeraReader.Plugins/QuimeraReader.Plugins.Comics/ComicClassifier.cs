using System.Text.RegularExpressions;

namespace QuimeraReader.Plugins.Comics;

/// <summary>De dónde es la obra. <see cref="Unknown"/> si las pistas no bastan: no se adivina.</summary>
public enum ComicKind
{
    Unknown,
    /// <summary>Cómic occidental (americano, europeo…).</summary>
    Comic,
    Manga,
    Manhwa,
    Manhua,
}

/// <summary>
/// Qué es un cómic, sacado solo del archivo. El origen (<see cref="Kind"/>) y la forma (<see cref="Vertical"/>) van por
/// separado: una tira vertical es un webtoon, pero puede ser coreana, china u occidental.
/// </summary>
public sealed record ComicClass(ComicKind Kind, bool Vertical, SeriesNumberUnit Unit)
{
    public bool IsAsian => Vertical || Kind is ComicKind.Manga or ComicKind.Manhwa or ComicKind.Manhua;

    /// <summary>Categorías que se añaden al libro. El cómic occidental y lo que está sin confirmar no llevan ninguna.</summary>
    public IEnumerable<string> Categories
    {
        get
        {
            if (Kind is ComicKind.Manga or ComicKind.Manhwa or ComicKind.Manhua) yield return Kind.ToString();
            if (Vertical) yield return "Webtoon";
        }
    }
}

/// <summary>
/// Reúne las pistas de un archivo, sin internet: ComicInfo.xml, las etiquetas del nombre, la editorial, la forma de las
/// páginas y cuántas son. Una pista segura decide sola; las débiles necesitan ser dos y no contradecirse con la forma.
/// </summary>
public static partial class ComicClassifier
{
    /// <summary>Alto/ancho desde el que una página es una tira vertical (el visor usa la misma proporción).</summary>
    public const double TallPageRatio = 2.2;

    // Un tomo de manga ronda las 180-220 páginas y un capítulo las 15-50 (los de revista mensual, hasta 70). Entre
    // medias no se decide.
    private const int MinVolumePages = 120;
    private const int MaxChapterPages = 80;
    // Menos páginas suelen ser una muestra o un archivo incompleto, no un capítulo
    private const int MinChapterPages = 8;

    public static ComicClass Classify(ComicInfo? info, string? fileName, int pageCount, IReadOnlyCollection<(int Width, int Height)> pageSizes)
    {
        var tags = NameTags(fileName);
        var vertical = info?.IsWebtoon == true || tags.Contains("webtoon") || IsVertical(pageSizes);
        var kind = KindOf(info, tags, vertical);
        return new ComicClass(kind, vertical, UnitOf(info, ComicFileName.Parse(fileName), kind, vertical, pageCount));
    }

    /// <summary>Más de la mitad de las páginas medidas son tiras. Una sola alta (un desplegable) no cuenta.</summary>
    public static bool IsVertical(IReadOnlyCollection<(int Width, int Height)> pageSizes) =>
        pageSizes.Count > 0 && pageSizes.Count(s => (double)s.Height / s.Width >= TallPageRatio) * 2 > pageSizes.Count;

    private static ComicKind KindOf(ComicInfo? info, HashSet<string> tags, bool vertical)
    {
        // 1) Lo dice con todas las letras: el género, la etiqueta o el formato. Manhwa y manhua antes que manga, porque
        // muchos editores marcan <Manga>Yes</Manga> en cualquier cómic asiático
        var words = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
        if (info != null)
        {
            words.UnionWith(info.Genres);
            words.UnionWith(info.Tags);
            if (info.Format != null) words.Add(info.Format);
        }
        if (words.Contains("manhwa")) return ComicKind.Manhwa;
        if (words.Contains("manhua")) return ComicKind.Manhua;
        if (info?.IsMarkedAsManga == true || words.Contains("manga")) return ComicKind.Manga;
        if (info == null) return ComicKind.Unknown;

        // 2) Editoriales que solo publican de un origen
        var publishers = new[] { info.Publisher, info.Imprint }.Select(PublisherKey).Where(p => p.Length > 0).ToList();
        if (publishers.Any(WesternPublishers.Contains)) return ComicKind.Comic;
        if (publishers.Any(KoreanPublishers.Contains)) return ComicKind.Manhwa;
        if (info.Manga?.Equals("No", StringComparison.OrdinalIgnoreCase) == true) return ComicKind.Unknown;
        if (publishers.Any(JapanesePublishers.Contains)) return ComicKind.Manga;

        // 3) Pistas débiles: hacen falta dos, y que no sea una tira vertical
        var hints = 0;
        if (publishers.Any(MangaImprints.Contains)) hints++;
        if (words.Overlaps(Demographics)) hints++;
        if (info.LanguageIso?.StartsWith("ja", StringComparison.OrdinalIgnoreCase) == true) hints++;
        return hints >= 2 && !vertical ? ComicKind.Manga : ComicKind.Unknown;
    }

    private static SeriesNumberUnit UnitOf(ComicInfo? info, ComicFileName? file, ComicKind kind, bool vertical, int pageCount)
    {
        var asian = new ComicClass(kind, vertical, default).IsAsian;
        if (info is { SeriesName: not null } && info.SeriesVolume is { } number)
        {
            if (!info.HasNumber) return SeriesNumberUnit.Volume;                        // solo trae Volume
            if (info.Format != null && VolumeFormat().IsMatch(info.Format)) return SeriesNumberUnit.Volume;
            // En los cómics asiáticos Volume es el tomo que contiene el capítulo; en los occidentales, la etapa
            if (asian && info.Volume is > 0 and < 1900 && info.Volume != number) return SeriesNumberUnit.Chapter;
            if (file?.Number == number && file.Unit != SeriesNumberUnit.Unspecified) return file.Unit;
            if (kind == ComicKind.Comic) return SeriesNumberUnit.Issue;
        }
        else if (file?.Number == null) return SeriesNumberUnit.Unspecified;
        else if (file.Unit != SeriesNumberUnit.Unspecified) return file.Unit;

        // Solo hay un número: lo que ocupa el archivo distingue un tomo de un capítulo
        if (vertical) return SeriesNumberUnit.Chapter;
        if (kind != ComicKind.Manga) return SeriesNumberUnit.Unspecified;
        return pageCount switch
        {
            >= MinVolumePages => SeriesNumberUnit.Volume,
            >= MinChapterPages and <= MaxChapterPages => SeriesNumberUnit.Chapter,
            _ => SeriesNumberUnit.Unspecified,
        };
    }

    // "(Manga)", "[Webtoon]": etiquetas entre paréntesis o corchetes. Fuera de ellas puede ser parte del título
    private static HashSet<string> NameTags(string? fileName) =>
        BracketWords().Matches(fileName ?? "").Select(m => m.Groups[1].Value.ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string PublisherKey(string? name) => Metadata.ComicText.Normalize(Metadata.ComicText.UniverseName(name));

    // Nombres ya normalizados (minúsculas, sin "Comics", "Publishing", "Inc."…). Quedan fuera las que publican de todo:
    // Dark Horse, Panini, Norma, Planeta, ECC, Yen Press…
    private static readonly HashSet<string> WesternPublishers =
        ["marvel", "dc", "image", "idw", "boom studios", "dynamite", "valiant", "vertigo", "archie", "oni press", "top cow", "wildstorm", "aftershock", "dargaud", "dupuis", "lombard", "le lombard", "bruguera"];
    private static readonly HashSet<string> JapanesePublishers =
        ["shueisha", "kodansha", "shogakukan", "hakusensha", "square enix", "kadokawa", "kadokawa shoten", "akita shoten", "futabasha", "houbunsha", "shonen gahosha"];
    private static readonly HashSet<string> KoreanPublishers =
        ["naver", "naver webtoon", "kakaopage", "kakao", "lezhin", "d c media", "redice studio", "ize press"];
    private static readonly HashSet<string> MangaImprints =
        ["viz", "viz media", "shonen jump", "tokyopop", "seven seas", "vertical", "ivrea", "editorial ivrea", "milky way", "milky way ediciones", "distrito manga", "arechi manga", "kitsune manga", "planeta manga", "panini manga", "norma manga"];
    private static readonly HashSet<string> Demographics = new(StringComparer.OrdinalIgnoreCase)
        { "Shounen", "Shonen", "Shōnen", "Seinen", "Shoujo", "Shojo", "Shōjo", "Josei", "Kodomo" };

    [GeneratedRegex(@"[\(\[\{]\s*(manga|manhwa|manhua|webtoon)s?\s*[\)\]\}]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BracketWords();

    [GeneratedRegex(@"\b(?:tpb|trade paperback|volume|tankobon|tank[oō]bon|omnibus|collected|graphic novel|hardcover)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumeFormat();
}
