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
    public string? Publisher { get; init; }
    public string? Imprint { get; init; }
    /// <summary>Grupo de series ("Batman Family"): universo si no hay editorial.</summary>
    public string? SeriesGroup { get; init; }
    /// <summary>Serie de un evento o cruce a la que también pertenece. Solo se usa si no hay Series.</summary>
    public string? AlternateSeries { get; init; }
    public string? Summary { get; init; }
    public IReadOnlyList<string> Creators { get; init; } = [];
    public IReadOnlyList<string> Genres { get; init; } = [];
    /// <summary>Etiquetas libres. Solo sirven de pista del tipo de obra: no pasan a categorías.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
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
            Publisher = Text("Publisher"),
            Imprint = Text("Imprint"),
            SeriesGroup = Text("SeriesGroup"),
            AlternateSeries = Text("AlternateSeries"),
            Summary = Text("Summary"),
            Creators = CreatorFields.SelectMany(f => List(Text(f))).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Genres = List(Text("Genre")).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Tags = List(Text("Tags")).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            LanguageIso = Text("LanguageISO"),
            Gtin = Text("GTIN"),
            PageCount = Int(Text("PageCount")),
            Manga = Text("Manga"),
            Format = Text("Format"),
            CoverPageIndex = cover,
        };
    }

    /// <summary>
    /// Se lee de derecha a izquierda (el lector deja cambiarlo): "YesAndRightToLeft", o "Yes" si no es un manhwa, un manhua
    /// ni un webtoon, que muchos editores marcan también como manga y se leen de izquierda a derecha.
    /// </summary>
    public bool IsRightToLeft => Is(Manga, "YesAndRightToLeft") || (Is(Manga, "Yes") && !IsOtherAsian);

    /// <summary>Marcado como manga y sin nada que diga que es de otro origen.</summary>
    public bool IsMarkedAsManga => Manga != null && !Is(Manga, "No") && !Is(Manga, "Unknown") && !IsOtherAsian;

    private bool IsOtherAsian => IsWebtoon || Genres.Concat(Tags).Any(g => Is(g, "Manhwa") || Is(g, "Manhua"));

    private static bool Is(string? value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>Webtoon (Format, o el género que le ponen algunos editores): se lee en cascada.</summary>
    public bool IsWebtoon =>
        Format?.Contains("webtoon", StringComparison.OrdinalIgnoreCase) == true
        || Genres.Concat(Tags).Any(g => Is(g, "Webtoon"));

    /// <summary>Número dentro de la serie: Number ("3", "3.5", el primero de "14-19") o, si no hay, Volume.</summary>
    public double? SeriesVolume => NumberRange.Start ?? (NumberRange.HasNumber ? null : Volume);

    /// <summary>Si Number trae un número (y no solo Volume).</summary>
    public bool HasNumber => NumberRange.HasNumber;

    /// <summary>Último número si Number es un rango ("14-19").</summary>
    public double? SeriesVolumeEnd => NumberRange.End;

    private (double? Start, double? End, bool HasNumber) NumberRange
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Number)) return (null, null, false);
            var parts = Number.Split(['-', '–'], 2, StringSplitOptions.TrimEntries);
            static double? Parse(string s) => double.TryParse(s.TrimStart('#'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
            var start = Parse(parts[0]);
            var end = parts.Length == 2 ? Parse(parts[1]) : null;
            return (start, end > start ? end : null, start != null);
        }
    }

    /// <summary>
    /// Nombre de la serie. Cada etapa es una serie distinta: con número y Volume, Volume distingue la etapa ("Batman
    /// (2016)" o "Batman Vol. 3"); sin número, Volume es el tomo (manga) y la serie es la de siempre.
    /// </summary>
    public string? SeriesName
    {
        get
        {
            var series = Series ?? AlternateSeries;
            if (series == null) return null;
            if (Volume is not { } volume || !NumberRange.HasNumber || volume <= 1) return series;
            if (series.Contains(volume.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) return series;
            return volume >= 1900 ? $"{series} ({volume})" : $"{series} Vol. {volume}";
        }
    }

    /// <summary>Universo: la editorial ("DC Comics" → "DC"), si no el sello y si no el grupo de series.</summary>
    public string? Universe => Metadata.ComicText.UniverseName(Publisher ?? Imprint) ?? SeriesGroup;

    /// <summary>
    /// Título de un libro que no trae el suyo. Lleva siempre su número y si es tomo o capítulo: con el nombre de la serie
    /// a secas, el tomo 2 y el tomo 3 se tomarían por el mismo libro.
    /// </summary>
    public string NumberedTitle(string series, SeriesNumberUnit unit)
    {
        // Sin Number, el número es el de Volume
        var number = Number;
        if (!HasNumber && Volume is { } volume) (number, unit) = (volume.ToString(CultureInfo.InvariantCulture), SeriesNumberUnit.Volume);
        if (number == null) return series;
        var chapter = LanguageIso?.StartsWith("es", StringComparison.OrdinalIgnoreCase) == true ? "Cap." : "Ch.";
        return unit switch
        {
            SeriesNumberUnit.Volume => $"{series} Vol. {number}",
            SeriesNumberUnit.Chapter => $"{series} {chapter} {number}",
            _ => $"{series} #{number}",
        };
    }

    public BookFileMetadata ToMetadata()
    {
        // Sin título propio, el de la serie con su número ("Akira #3"): mejor que el nombre del archivo
        var title = Title ?? (SeriesName != null ? NumberedTitle(SeriesName, SeriesNumberUnit.Unspecified) : null);
        var isbns = Gtin != null && Gtin.Count(char.IsAsciiDigit) is 10 or 13 ? new[] { new string(Gtin.Where(char.IsAsciiDigit).ToArray()) } : [];
        var categories = Genres.ToList();
        if (IsMarkedAsManga && !categories.Contains("Manga", StringComparer.OrdinalIgnoreCase))
            categories.Add("Manga");

        return new BookFileMetadata
        {
            Title = title,
            Authors = Creators,
            Description = Summary,
            Categories = categories,
            Isbns = isbns,
            SeriesName = SeriesName,
            SeriesVolume = SeriesName != null ? SeriesVolume : null,
            SeriesVolumeEnd = SeriesName != null ? SeriesVolumeEnd : null,
            Universe = Universe,
            Publisher = Publisher ?? Imprint,
            Language = LanguageIso,
            PageCount = PageCount,
            Direction = IsRightToLeft ? ReadingDirection.RightToLeft : ReadingDirection.LeftToRight,
        };
    }
}
