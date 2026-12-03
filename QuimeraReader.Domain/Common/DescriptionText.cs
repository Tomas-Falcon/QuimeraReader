using System.Net;
using System.Text.RegularExpressions;

namespace QuimeraReader.Domain.Common;

/// <summary>
/// Normaliza las sinopsis que llegan de EPUBs y proveedores de metadatos: quita etiquetas HTML,
/// decodifica entidades (&amp;#160;, &amp;amp;, &amp;eacute;…) y compacta los espacios, conservando los saltos de párrafo.
/// El resultado es texto plano: la UI lo pinta escapado, nunca como HTML.
/// </summary>
public static partial class DescriptionText
{
    public static string? Clean(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;

        var text = raw;
        // Las etiquetas de bloque se convierten en saltos de línea para no pegar párrafos
        text = BlockTagRegex().Replace(text, "\n");
        // Las etiquetas en línea (<b>, <i>, <span>) se quitan sin dejar hueco: "<b>párrafo</b>." → "párrafo."
        text = AnyTagRegex().Replace(text, "");

        // Dos pasadas: algunas fuentes vienen doblemente escapadas (&amp;#160;)
        text = WebUtility.HtmlDecode(WebUtility.HtmlDecode(text));

        text = text.Replace(' ', ' ').Replace("\r\n", "\n").Replace('\r', '\n');
        text = HorizontalSpaceRegex().Replace(text, " ");
        text = SpaceAroundNewlineRegex().Replace(text, "\n");
        text = ManyNewlinesRegex().Replace(text, "\n\n");
        return text.Trim();
    }

    [GeneratedRegex(@"<\s*(br|/p|/div|/li|/h[1-6])\s*/?\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTagRegex();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex AnyTagRegex();

    [GeneratedRegex(@"[ \t\f\v]+")]
    private static partial Regex HorizontalSpaceRegex();

    [GeneratedRegex(@" *\n *")]
    private static partial Regex SpaceAroundNewlineRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyNewlinesRegex();
}
