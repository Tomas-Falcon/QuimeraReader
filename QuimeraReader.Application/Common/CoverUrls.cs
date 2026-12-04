using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Application.Common;

/// <summary>
/// URLs de portada que construye el servidor (muestras de autores, géneros, sagas y universos).
/// Siempre llevan la versión de la portada (?v=): con ella la respuesta se cachea como inmutable y una portada nueva
/// es otra URL. El cliente construye las de los libros con la misma forma (Shared/Models/CoverUrls.cs).
/// </summary>
public static class CoverUrls
{
    /// <summary>Anchos de miniatura que genera el servidor (cualquier otro se rechaza para no llenar la caché).</summary>
    public static readonly int[] ThumbnailWidths = { 200, 300, 600 };

    /// <summary>Ancho de las muestras (fondos desenfocados y tarjetas de colección).</summary>
    public const int SampleWidth = 300;

    public static bool IsAllowedWidth(int width) => Array.IndexOf(ThumbnailWidths, width) >= 0;

    public static string For(int bookId, long version, int? width = null) =>
        width is int w ? $"api/media/books/{bookId}/cover?v={version}&w={w}" : $"api/media/books/{bookId}/cover?v={version}";

    /// <summary>Muestra para una colección a partir del libro elegido y su versión (null si no hay libro con portada).</summary>
    public static string? Sample(int? bookId, IReadOnlyDictionary<int, long> versions) =>
        bookId is int id ? For(id, versions.GetValueOrDefault(id), SampleWidth) : null;

    /// <summary>Versiones de portada de los libros de muestra, en una sola consulta.</summary>
    public static async Task<Dictionary<int, long>> VersionsAsync(IQueryable<Book> books, IEnumerable<int?> bookIds, CancellationToken cancellationToken = default)
    {
        var ids = bookIds.Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<int, long>();
        return await books.AsNoTracking().Where(b => ids.Contains(b.Id)).ToDictionaryAsync(b => b.Id, b => b.CoverVersion, cancellationToken);
    }
}
