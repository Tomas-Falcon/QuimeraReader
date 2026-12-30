using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Services;

/// <summary>Reglas para armar las listas sin conexión con lo último que mandó el servidor y lo descargado.</summary>
public static class OfflineCatalog
{
    /// <summary>
    /// La copia del dispositivo tiene algo que leer. De un cómic se guardan sus páginas y no el archivo: sin mirar el
    /// visor, su ficha decía "Archivo no disponible" sin conexión aunque estuviera descargado.
    /// </summary>
    public static bool HasReadingFile(string? epubPath, string? reader) => !string.IsNullOrEmpty(epubPath) || reader == "pages";

    public static bool Matches(Book book, string? search, string? readingStatus, string? author, string? category, IReadOnlyCollection<string>? categories)
    {
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(search)
            && !book.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
            && !book.Authors.Any(a => a.Contains(search, StringComparison.OrdinalIgnoreCase))) return false;
        if (!string.IsNullOrWhiteSpace(readingStatus) && !Same(book.ReadingStatus ?? "", readingStatus)) return false;
        if (!string.IsNullOrWhiteSpace(author) && !book.Authors.Any(a => Same(a, author))) return false;
        if (!string.IsNullOrWhiteSpace(category) && !book.Categories.Any(c => Same(c, category))) return false;
        return categories == null || book.Categories.Any(c => categories.Any(x => Same(c, x)));
    }

    /// <summary>
    /// Une la lista guardada con los descargados: de un libro descargado manda su copia local, que tiene el progreso
    /// hecho sin conexión (uno terminado en el avión sale en "Leídos" y ya no en "Leyendo").
    /// </summary>
    public static List<Book> Merge(IEnumerable<Book> stored, IEnumerable<Book> local, Func<Book, bool> matches)
    {
        var onDevice = local.GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First());
        var merged = new List<Book>();
        var seen = new HashSet<int>();
        foreach (var book in stored)
        {
            if (!seen.Add(book.Id)) continue;
            if (!onDevice.TryGetValue(book.Id, out var copy)) merged.Add(book);
            else if (matches(copy)) merged.Add(copy);
        }
        merged.InsertRange(0, onDevice.Values.Where(b => !seen.Contains(b.Id) && matches(b)));
        return merged;
    }
}
