using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using QuimeraReader.Application.Books.Queries.GetBooks;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Tests.Common;
using Xunit;

namespace QuimeraReader.Tests.Application;

public class GetBooksQueryHandlerTests
{
    [Fact]
    public async Task Handle_ShouldExcludeGhostBooksWithoutEpubOrAudio()
    {
        // Arrange
        using var context = TestDbContextFactory.CreateInMemoryDbContext();
        var handler = new GetBooksQueryHandler(context, new Moq.Mock<QuimeraReader.Application.Interfaces.ISearchIndex>().Object);

        // Libro válido con EPUB
        context.Books.Add(new Book
        {
            Id = 1,
            Title = "Libro con EPUB",
            EpubFilePath = "/media/book1.epub"
        });

        // Libro válido con Audio
        var bookWithAudio = new Book
        {
            Id = 2,
            Title = "Audiolibro",
            EpubFilePath = ""
        };
        bookWithAudio.AudioTracks.Add(new BookAudioTrack { TrackNumber = 1, FilePath = "/media/audio1.mp3" });
        context.Books.Add(bookWithAudio);

        // Libro fantasma (sin EPUB y sin Audio)
        context.Books.Add(new Book
        {
            Id = 3,
            Title = "Libro Fantasma",
            EpubFilePath = ""
        });

        await context.SaveChangesAsync();

        var query = new GetBooksQuery { Page = 1, PageSize = 10 };

        // Act
        var result = await handler.Handle(query, CancellationToken.None);

        // Assert
        result.Total.Should().Be(2);
        result.Data.Should().HaveCount(2);
        result.Data.Should().NotContain(b => b.Id == 3);
    }

    [Fact]
    public async Task Handle_ShouldFilterByReadingStatus()
    {
        // Arrange
        using var context = TestDbContextFactory.CreateInMemoryDbContext();
        var handler = new GetBooksQueryHandler(context, new Moq.Mock<QuimeraReader.Application.Interfaces.ISearchIndex>().Object);

        // El estado de lectura es por usuario (UserBookState): el usuario 7 lee el libro 1; el 8 lee el 2
        context.Books.AddRange(
            new Book { Id = 1, Title = "Libro En Lectura", EpubFilePath = "/books/b1.epub" },
            new Book { Id = 2, Title = "Libro Terminado", EpubFilePath = "/books/b2.epub" },
            new Book { Id = 3, Title = "Libro Sin Empezar", EpubFilePath = "/books/b3.epub" }
        );
        context.UserBookStates.AddRange(
            new UserBookState { UserId = 7, BookId = 1, ReadingStatus = "Reading", PercentageCompleted = 0.4 },
            new UserBookState { UserId = 7, BookId = 2, ReadingStatus = "Read" },
            new UserBookState { UserId = 8, BookId = 2, ReadingStatus = "Reading" }
        );
        await context.SaveChangesAsync();

        var query = new GetBooksQuery { UserId = 7, ReadingStatus = "Reading", Page = 1, PageSize = 10 };

        // Act
        var result = await handler.Handle(query, CancellationToken.None);

        // Assert
        result.Total.Should().Be(1);
        result.Data.Should().ContainSingle(b => b.Title == "Libro En Lectura");
        result.Data[0].ReadingStatus.Should().Be("Reading");
        result.Data[0].PercentageCompleted.Should().Be(0.4);
    }

    [Fact]
    public async Task Handle_ProjectsOnlyTheRequestingUsersState()
    {
        using var context = TestDbContextFactory.CreateInMemoryDbContext();
        var handler = new GetBooksQueryHandler(context, new Moq.Mock<QuimeraReader.Application.Interfaces.ISearchIndex>().Object);

        context.Books.Add(new Book { Id = 1, Title = "Compartido", EpubFilePath = "/books/b1.epub" });
        context.UserBookStates.Add(new UserBookState { UserId = 1, BookId = 1, ReadingStatus = "Read", IsAvailableOffline = true, PercentageCompleted = 1 });
        await context.SaveChangesAsync();

        var other = await handler.Handle(new GetBooksQuery { UserId = 2, Page = 1, PageSize = 10 }, CancellationToken.None);
        var owner = await handler.Handle(new GetBooksQuery { UserId = 1, Page = 1, PageSize = 10 }, CancellationToken.None);

        other.Data.Should().ContainSingle().Which.ReadingStatus.Should().BeNull();
        other.Data[0].IsAvailableOffline.Should().BeFalse();
        owner.Data[0].ReadingStatus.Should().Be("Read");
        owner.Data[0].IsAvailableOffline.Should().BeTrue();
    }
}
