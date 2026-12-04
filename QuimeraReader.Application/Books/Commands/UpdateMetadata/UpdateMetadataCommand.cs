using System.Collections.Generic;
using MediatR;

namespace QuimeraReader.Application.Books.Commands.UpdateMetadata;

public class UpdateMetadataCommand : IRequest<Unit>
{
    public int BookId { get; set; }
    /// <summary>Usuario que edita: el estado de lectura es el suyo (título y categorías son globales).</summary>
    public int UserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string ReadingStatus { get; set; } = string.Empty;
    public List<string> Categories { get; set; } = new List<string>();
}
