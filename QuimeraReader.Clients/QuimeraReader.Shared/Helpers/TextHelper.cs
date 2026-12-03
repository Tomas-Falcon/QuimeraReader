using System.Net;

namespace QuimeraReader.Shared.Helpers;

public static class TextHelper
{
    /// <summary>
    /// Sinopsis guardadas antes de que el importador decodificara entidades ("11 de&amp;#160;junio").
    /// Devuelve texto plano: Blazor lo escapa al pintarlo, así que no se inyecta HTML.
    /// </summary>
    public static string DecodeEntities(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('&')) return text ?? string.Empty;
        // Dos pasadas para las fuentes doblemente escapadas (&amp;#160;)
        return WebUtility.HtmlDecode(WebUtility.HtmlDecode(text)).Replace(' ', ' ');
    }
}
