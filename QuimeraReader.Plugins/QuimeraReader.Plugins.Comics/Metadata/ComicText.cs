using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace QuimeraReader.Plugins.Comics.Metadata;

/// <summary>Comparar títulos de cómic y limpiar los textos que devuelven los servicios.</summary>
public static partial class ComicText
{
    /// <summary>Lo mínimo para dar un resultado por bueno: por debajo suele ser otra obra con palabras en común.</summary>
    public const double MinTitleSimilarity = 0.8;

    /// <summary>Minúsculas, sin tildes ni signos: "¡Invencible!" → "invencible".</summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return Spaces().Replace(sb.ToString(), " ").Trim();
    }

    /// <summary>
    /// Parecido entre dos títulos de 0 a 1 (Dice sobre palabras, sin artículos): 1 si son iguales sin contar mayúsculas,
    /// tildes ni signos.
    /// </summary>
    public static double Similarity(string? a, string? b)
    {
        var na = Normalize(a);
        var nb = Normalize(b);
        if (na.Length == 0 || nb.Length == 0) return 0;
        if (na == nb) return 1;
        var ta = Words(na);
        var tb = Words(nb);
        if (ta.Count == 0 || tb.Count == 0) return 0;
        var common = ta.Intersect(tb).Count();
        return 2.0 * common / (ta.Count + tb.Count);
    }

    /// <summary>
    /// Parecido letra a letra de 0 a 1 (distancia de edición): para variantes de una misma palabra en otro idioma
    /// ("invencible" e "invincible" = 0,9), que <see cref="Similarity"/>, por palabras, da por distintas.
    /// </summary>
    public static double CharSimilarity(string? a, string? b)
    {
        var x = Normalize(a);
        var y = Normalize(b);
        if (x.Length == 0 || y.Length == 0) return 0;
        if (x == y) return 1;
        var previous = new int[y.Length + 1];
        var current = new int[y.Length + 1];
        for (var j = 0; j <= y.Length; j++) previous[j] = j;
        for (var i = 1; i <= x.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= y.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (x[i - 1] == y[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return 1.0 - (double)previous[y.Length] / Math.Max(x.Length, y.Length);
    }

    /// <summary>El mejor parecido entre <paramref name="wanted"/> y cualquiera de los títulos de un resultado.</summary>
    public static double BestSimilarity(string? wanted, IEnumerable<string?> titles) =>
        titles.Select(t => Similarity(wanted, t)).DefaultIfEmpty(0).Max();

    private static readonly HashSet<string> Articles = ["the", "a", "an", "el", "la", "los", "las", "un", "una", "le", "les", "der", "die", "das"];

    private static HashSet<string> Words(string normalized) =>
        normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Articles.Contains(w)).ToHashSet();

    /// <summary>HTML de una sinopsis a texto: saltos de línea en los &lt;br&gt; y párrafos, sin etiquetas ni entidades.</summary>
    public static string? HtmlToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = LineBreaks().Replace(html, "\n");
        text = Tags().Replace(text, "");
        text = WebUtility.HtmlDecode(text);
        text = BlankLines().Replace(text, "\n\n").Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// Nombre de universo a partir de una editorial: "DC Comics" → "DC", "Marvel Comics" → "Marvel", "Image Comics, Inc."
    /// → "Image". Así los números de editoriales escritas de formas distintas acaban en el mismo universo.
    /// </summary>
    public static string? UniverseName(string? publisher)
    {
        if (string.IsNullOrWhiteSpace(publisher)) return null;
        var name = Spaces().Replace(publisher, " ").Trim();
        // Dos pasadas: "Image Comics, Inc." pierde primero ", Inc." y luego " Comics"
        for (var i = 0; i < 2; i++) name = PublisherSuffix().Replace(name, "").Trim(' ', ',', '.', '-');
        return name.Length == 0 ? publisher.Trim() : name;
    }

    [GeneratedRegex(@"(?:[\s,]+(?:Inc|LLC|Ltd|S\.?A|S\.?L)\.?)+$|\s+(?:Comics?|Entertainment|Publishing|Publications)(?:\s+(?:Group|Inc\.?))?$", RegexOptions.IgnoreCase)]
    private static partial Regex PublisherSuffix();

    /// <summary>El tipo de obra según su país o idioma de origen (para las categorías).</summary>
    public static string? KindFromOrigin(string? origin) => origin?.ToUpperInvariant() switch
    {
        "JP" or "JA" => "Manga",
        "KR" or "KO" => "Manhwa",
        "CN" or "TW" or "ZH" or "ZH-HK" => "Manhua",
        _ => null,
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"<\s*br\s*/?\s*>|</\s*p\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreaks();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\n\s*\n\s*(\n\s*)+")]
    private static partial Regex BlankLines();
}
