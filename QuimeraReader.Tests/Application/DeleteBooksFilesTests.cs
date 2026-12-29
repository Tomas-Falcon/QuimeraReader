using QuimeraReader.Application.Books.Commands.DeleteBooks;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure;
using QuimeraReader.Tests.Common;

namespace QuimeraReader.Tests.Application;

public class DeleteBooksFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("qr-delete-").FullName;
    private string Library => Path.Combine(_root, "library");
    private string Incoming => Path.Combine(_root, "incoming");

    public void Dispose() => Directory.Delete(_root, true);

    private AppDbContext Db(string mode)
    {
        var db = TestDbContextFactory.CreateInMemoryDbContext();
        db.SystemSettings.AddRange(
            new SystemSetting { Key = "LibraryRootPath", Value = Library },
            new SystemSetting { Key = "IncomingScanFolder", Value = Incoming },
            new SystemSetting { Key = "IngestionMode", Value = mode });
        return db;
    }

    private static string Write(params string[] parts)
    {
        var path = Path.Combine(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, path);
        return path;
    }

    private static async Task DeleteAsync(AppDbContext db, Book book)
    {
        await db.SaveChangesAsync();
        await new DeleteBooksCommandHandler(db).Handle(new DeleteBooksCommand { Ids = [book.Id] }, default);
    }

    [Fact]
    public async Task LeaveInPlace_WithoutSymlink_NeverTouchesTheIncomingFolder()
    {
        var original = Write(Incoming, "a.epub");
        var audio = Write(Incoming, "a.mp3");
        var unrelated = Write(Incoming, "sub", "b.epub");
        using var db = Db("LeaveInPlace");
        var book = new Book { Title = "A", EpubFilePath = original, SourceFilePath = original };
        book.AudioTracks.Add(new BookAudioTrack { FilePath = audio, TrackNumber = 1 });
        db.Books.Add(book);

        await DeleteAsync(db, book);

        db.Books.Should().BeEmpty();
        new[] { original, audio, unrelated }.Should().OnlyContain(f => File.Exists(f));
    }

    [Fact]
    public async Task LeaveInPlace_DeletesTheLibraryCopyButNotTheOriginal()
    {
        var original = Write(Incoming, "a.epub");
        var inLibrary = Write(Library, "Autora", "A", "A.epub");
        using var db = Db("LeaveInPlace");
        var book = new Book { Title = "A", EpubFilePath = inLibrary, SourceFilePath = original };
        db.Books.Add(book);

        await DeleteAsync(db, book);

        File.Exists(original).Should().BeTrue();
        Directory.Exists(Path.Combine(Library, "Autora")).Should().BeFalse("las carpetas vacías se quitan");
        Directory.Exists(Library).Should().BeTrue("la raíz de la biblioteca no se borra nunca");
    }

    [Fact]
    public async Task SharedFolder_KeepsTheOtherBooksFiles()
    {
        var epub = Write(Library, "Autora", "X", "X.epub");
        var cover = Write(Library, "Autora", "X", "cover.jpg");
        var other = Write(Library, "Autora", "X", "X.cbz");
        using var db = Db("MoveAndOrganize");
        var book = new Book { Title = "X", EpubFilePath = epub, CoverImagePath = cover };
        db.Books.AddRange(book, new Book { Title = "X", EpubFilePath = other, CoverImagePath = cover });

        await DeleteAsync(db, book);

        File.Exists(epub).Should().BeFalse();
        File.Exists(other).Should().BeTrue();
        File.Exists(cover).Should().BeTrue("la portada también es del otro libro");
    }
}
