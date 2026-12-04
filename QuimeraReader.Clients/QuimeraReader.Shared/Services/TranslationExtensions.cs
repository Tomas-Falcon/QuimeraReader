using QuimeraReader.Shared.Interfaces;

namespace QuimeraReader.Shared.Services;

public static class TranslationExtensions
{
    /// <summary>
    /// Texto con número y plural correcto: <c>T.Count(1, "Count_Books")</c> → "1 libro", <c>T.Count(3, "Count_Books")</c> → "3 libros".
    /// Usa las claves <c>{baseKey}_One</c> y <c>{baseKey}_Other</c>, con <c>{0}</c> en el lugar del número.
    /// </summary>
    public static string Count(this ITranslationService t, int count, string baseKey) =>
        Format(t, PluralKey(count, baseKey), count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture));

    public static string PluralKey(int count, string baseKey) => count == 1 ? $"{baseKey}_One" : $"{baseKey}_Other";

    /// <summary><c>string.Format</c> sobre una clave traducida; si la traducción tiene un formato roto devuelve el texto sin formatear.</summary>
    public static string Format(this ITranslationService t, string key, params object?[] args)
    {
        var template = t[key];
        try { return string.Format(template, args); }
        catch (FormatException) { return template; }
    }
}
