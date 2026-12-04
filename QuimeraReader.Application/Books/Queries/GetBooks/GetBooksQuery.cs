using MediatR;
using QuimeraReader.Application.Books.DTOs;

namespace QuimeraReader.Application.Books.Queries.GetBooks;

public record GetBooksQuery : IRequest<PaginatedListDto<BookDto>>
{
    /// <summary>Usuario que consulta: el estado de lectura, el progreso y "sin conexión" son los suyos.</summary>
    public int UserId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
    public int? Skip { get; init; }
    public int? Take { get; init; }
    public string? Search { get; init; }
    public string? ReadingStatus { get; init; }
    public System.Collections.Generic.List<int>? CategoryIds { get; init; }
    public bool? IsAvailableOffline { get; init; }
    /// <summary>"Recent" (por defecto), "Title" o "Author".</summary>
    public string? SortBy { get; init; }
    /// <summary>Filtro exacto por nombre de autor (páginas /author/{name}).</summary>
    public string? AuthorName { get; init; }
    /// <summary>Filtro exacto por nombre de categoría (páginas /category/{name}).</summary>
    public string? CategoryName { get; init; }
}
