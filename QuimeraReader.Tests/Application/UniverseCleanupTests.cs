using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.Application.Books.Commands.DeleteBooks;
using QuimeraReader.Application.Books.Commands.MergeDuplicates;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Tests.Common;

namespace QuimeraReader.Tests.Application;

public class UniverseCleanupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UniverseWithOnlyStandaloneBooks_IsKept_AndEmptyOnesAreRemoved(bool deleting)
    {
        using var db = TestDbContextFactory.CreateInMemoryDbContext();
        var other = new Book { Title = "Otro" };
        db.Books.AddRange(other, new Book { Title = "Suelto", Universe = new Universe { Name = "Cosmere" } });
        db.Universes.Add(new Universe { Name = "Vacío" });
        await db.SaveChangesAsync();

        if (deleting) await new DeleteBooksCommandHandler(db).Handle(new DeleteBooksCommand { Ids = [other.Id] }, default);
        else await new MergeDuplicatesCommandHandler(db, NullLogger<MergeDuplicatesCommandHandler>.Instance).Handle(new MergeDuplicatesCommand(), default);

        db.Universes.Select(u => u.Name).Should().Equal("Cosmere");
    }
}
