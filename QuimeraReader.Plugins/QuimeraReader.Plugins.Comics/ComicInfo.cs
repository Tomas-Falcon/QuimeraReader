using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace QuimeraReader.Plugins.Comics;

/// <summary>
/// ComicInfo.xml (el esquema de ComicRack, que usan Komga, Kavita, Mylar y casi todos los editores de cómics).
/// Solo se leen los campos que QuimeraReader puede guardar; todos son opcionales.
/// </summary>
public sealed record ComicInfo
{
    public string? Title { get; init; }
    public string? Series { get; init; }
    public string? Number { get; init; }
    public int? Volume { get; init; }
    public string? Summary { get; init; }
    public IReadOnlyList<string> Creators { get; init; } = [];
    public IReadOnlyList<string> Genres { get; init; } = [];
    public string? LanguageIso { get; init; }
    public string? Gtin { get; init; }
    public int? PageCount { get; init; }
    public string? Manga { get; init; }
    /// <summary>Formato de la edición ("Webtoon", "TPB", "Digital"…).</summary>
    public string? Format { get; init; }
    /// <summary>Índice de la página marcada como portada (Pages/Page[@Type='FrontCover']), si no es la primera.</summary>
    public int? CoverPageIndex { get; init; }

    // Orden de importancia de los créditos: el guionista primero, que es quien suele firmar la obra
    private static readonly string[] CreatorFields = ["Writer", "Penciller", "Inker", "Colorist", "Letterer", "CoverArtist", "Editor"];

    public static ComicInfo? Parse(string xml)
    {
        XDocument doc;
        try
        {
            // Sin DTD: un ComicInfo.xml no la necesita y así no se resuelven entidades externas
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            doc = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
        var root = doc.Root;
        if (root == null) return null;

        string? Text(string name)
        {
            var value = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        static IEnumerable<string> List(string? value) =>
            (value ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        static int? Int(string? value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

        int? cover = null;
        var pages = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Pages")?.Elements().ToList();
        var front = pages?.FirstOrDefault(p => string.Equals((string?)p.Attribute("Type"), "FrontCover", StringComparison.OrdinalIgnoreCase));
        if (front != null) cover = Int((string?)front.Attribute("Image"));

        return new ComicInfo
        {
            Title = Text("Title"),
            Series = Text("Series"),
            Number = Text("Number"),
            Volume = Int(Text("Volume")),
            Summary = Text("Summary"),
            Creators = CreatorFields.SelectMany(f => List(Text(f))).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Genres = List(Text("Genre")).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            LanguageIso = Text("LanguageISO"),
            Gtin = Text("GTIN"),
            PageCount = Int(Text("PageCount")),
            Manga = Text("Manga"),
            Format = Text("Format"),
            CoverPageIndex = cover,
        };
    }

    /// <summary>"Yes" y "YesAndRightToLeft": se lee de derecha a izquierda (el lector deja cambiarlo).</summary>
    public bool IsRightToLeft => Manga is { } m && (m.Equals("YesAndRightToLeft", StringComparison.OrdinalIgnoreCase) || m.Equals("Yes", StringComparison.OrdinalIgnoreCase));

    /// <summary>Webtoon (Format, o el género que le ponen algunos editores): se lee en cascada.</summary>
    public bool IsWebtoon =>
        Format?.Contains("webtoon", StringComparison.OrdinalIgnoreCase) == true
        || Genres.Any(g => g.Equals("Webtoon", StringComparison.OrdinalIgnoreCase));

    /// <summary>Número dentro de la serie: Number ("3", "3.5") o, si no hay, Volume.</summary>
    public double? SeriesVolume =>
        double.TryParse(Number, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : Volume;

    public BookFileMetadata ToMetadata()
    {
        // Sin título propio, el de la serie con su número ("Akira 3"): mejor que el nombre del archivo
        var title = Title ?? (Series != null ? (Number != null ? $"{Series} {Number}" : Series) : null);
        var isbns = Gtin != null && Gtin.Count(char.IsAsciiDigit) is 10 or 13 ? new[] { new string(Gtin.Where(char.IsAsciiDigit).ToArray()) } : [];
        var categories = Genres.ToList();
        if (Manga != null && !Manga.Equals("No", StringComparison.OrdinalIgnoreCase) && !Manga.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            && !categories.Contains("Manga", StringComparer.OrdinalIgnoreCase))
            categories.Add("Manga");

        return new BookFileMetadata
        {
            Title = title,
            Authors = Creators,
            Description = Summary,
            Categories = categories,
            Isbns = isbns,
            SeriesName = Series,
            SeriesVolume = Series != null ? SeriesVolume : null,
            Language = LanguageIso,
            PageCount = PageCount,
            Direction = IsRightToLeft ? ReadingDirection.RightToLeft : ReadingDirection.LeftToRight,
        };
    }
}
