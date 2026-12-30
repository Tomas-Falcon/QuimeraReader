using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Infrastructure.Services;

public static class EditionGroups
{
    /// <summary>Mete el libro en el grupo de ediciones; si ya estaba en otro, los dos grupos pasan a ser uno. No guarda.</summary>
    public static async Task JoinAsync(AppDbContext db, Book book, string? group, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(group) || book.EditionGroup == group) return;
        if (book.EditionGroup is { } previous)
            foreach (var other in await db.Books.Where(b => b.EditionGroup == previous).ToListAsync(cancellationToken))
                other.EditionGroup = group;
        book.EditionGroup = group;
    }
}
