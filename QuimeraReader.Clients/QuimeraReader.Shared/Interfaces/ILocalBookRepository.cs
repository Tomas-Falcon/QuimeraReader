using System.Collections.Generic;
using System.Threading.Tasks;
using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Interfaces;

public interface ILocalBookRepository
{
    /// <summary>Termina cuando la base local está lista para consultarse (al arrancar tarda unos segundos).</summary>
    Task Ready => Task.CompletedTask;
    Task<List<Book>> GetOfflineBooksAsync();
    Task<Book?> GetBookByIdAsync(int id);
    Task SaveBookAsync(Book book);
    Task SaveBooksAsync(IEnumerable<Book> books);
    Task DeleteBookAsync(int id);
    Task UpdateProgressAsync(int id, string cfi, double? audioPosition, double? percentage, int? audioTrackNumber = null);
    /// <summary>Marcas en espera de versiones anteriores; ahora van en PendingReading (ver ImportQueuedAnnotationsAsync).</summary>
    Task<List<AnnotationQueueItem>> GetQueuedAnnotationsAsync();
    Task RemoveQueuedAnnotationAsync(string id);
    Task EnsureCreatedAsync();
    Task<List<AnnotationDto>> GetAnnotationsAsync(int bookId);
    Task SyncAnnotationsAsync(int bookId, List<AnnotationDto> annotations);
    Task<string?> GetBookFileUrlAsync(int bookId, string fileType);
}
