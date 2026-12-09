using System.Globalization;
using System.Text.RegularExpressions;

namespace QuimeraReader.Plugins.Comics;

/// <summary>
/// Serie y número sacados del nombre de un archivo de cómic, para cuando no hay ComicInfo.xml. Entiende las formas más
/// comunes: "Invencible #14-19", "Batman 012 (2016) (Digital)", "Akira v03", "Berserk Tomo 5", "One Piece - Chapter
/// 1050", "[Grupo] Solo Leveling c120".
/// </summary>
public sealed partial record ComicFileName(string Series, double? Number, double? NumberEnd, int? Year)
{
    public static ComicFileName? Parse(string? fileNameOrTitle)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrTitle)) return null;
        var name = fileNameOrTitle.Trim();
        var ext = Path.GetExtension(name);
        if (ext is { Length: > 1 and <= 5 } && !ext.Skip(1).All(char.IsDigit)) name = Path.GetFileNameWithoutExtension(name);
        name = name.Replace('_', ' ');

        int? year = YearPattern().Match(name) is { Success: true } y ? int.Parse(y.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        // Lo que va entre paréntesis o corchetes son etiquetas (año, grupo, "Digital"), no parte del título
        name = Collapse(BracketPattern().Replace(name, " "));
        if (name.Length == 0) return null;

        foreach (var pattern in new[] { HashNumber(), VolumeWord(), ChapterWord(), NumberThenSubtitle(), TrailingNumber() })
        {
            var m = pattern.Match(name);
            if (!m.Success) continue;
            var series = CleanSeries(m.Groups["series"].Value);
            if (series.Length == 0) continue;
            return new ComicFileName(series, ParseNumber(m.Groups["num"].Value), m.Groups["end"].Success ? ParseNumber(m.Groups["end"].Value) : null, year);
        }
        return new ComicFileName(CleanSeries(name), null, null, year);
    }

    private static double? ParseNumber(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string CleanSeries(string value) => Collapse(value).Trim(' ', '-', '–', '—', ':', ',', '.');

    private static string Collapse(string value) => Spaces().Replace(value, " ").Trim();

    [GeneratedRegex(@"\((19\d{2}|20\d{2})\)")]
    private static partial Regex YearPattern();

    [GeneratedRegex(@"[\(\[\{][^\)\]\}]*[\)\]\}]")]
    private static partial Regex BracketPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // "Invencible #14-19", "Spawn Nº 3", "Spirou No. 12"
    [GeneratedRegex(@"^(?<series>.+?)\s*(?:#|n[ºo°]\.?\s*|no\.\s*)(?<num>\d+(?:\.\d+)?)(?:\s*-\s*(?<end>\d+(?:\.\d+)?))?\b", RegexOptions.IgnoreCase)]
    private static partial Regex HashNumber();

    // "Akira v03", "Akira Vol. 3", "Berserk Tomo 5", "Dragon Ball T12", "Saga Book 2"
    [GeneratedRegex(@"^(?<series>.+?)[\s\-–,]+(?:vol(?:ume|umen)?\.?|tomo|libro|book|v|t)\s*\.?\s*(?<num>\d+(?:\.\d+)?)(?:\s*-\s*(?<end>\d+(?:\.\d+)?))?\b", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeWord();

    // "One Piece - Chapter 1050", "Solo Leveling c120", "Naruto Cap. 5", "Bleach Capítulo 3"
    [GeneratedRegex(@"^(?<series>.+?)[\s\-–,]+(?:chapter|ch\.?|cap(?:[ií]tulo)?\.?|c)\s*(?<num>\d+(?:\.\d+)?)(?:\s*-\s*(?<end>\d+(?:\.\d+)?))?\b", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterWord();

    // "Marvel Team-Up 14 - Spider-Man conoce a Invencible": número y, tras un guion o dos puntos, el título del número
    [GeneratedRegex(@"^(?<series>.*?\D)\s+#?(?<num>\d{1,4}(?:\.\d+)?)(?:\s*-\s*(?<end>\d{1,4}(?:\.\d+)?))?\s+[-–—:]\s+\S.*$")]
    private static partial Regex NumberThenSubtitle();

    // "Batman 012", "Saga - 54", "Watchmen 1-12"
    [GeneratedRegex(@"^(?<series>.*?\D)\s*[-–]?\s*(?<num>\d{1,4}(?:\.\d+)?)(?:\s*-\s*(?<end>\d{1,4}(?:\.\d+)?))?\s*$")]
    private static partial Regex TrailingNumber();
}
