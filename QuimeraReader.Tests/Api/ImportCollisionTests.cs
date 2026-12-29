using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Tests.Common;

namespace QuimeraReader.Tests.Api;

public class ImportCollisionTests : IDisposable
{
    private readonly SqliteFileLibrary _lib = new();
    public void Dispose() => _lib.Dispose();

    private async Task<Book> ImportAsync(string file, string title, string author, byte cover, string? audio = null)
    {
        var source = Path.Combine(_lib.Media, file);
        TestEpub.Write(source, title, author, TestEpub.FakeJpeg(cover));
        if (audio != null) await File.WriteAllTextAsync(Path.ChangeExtension(source, ".mp3"), audio);
        await using var db = _lib.Db();
        var book = await SqliteFileLibrary.Scanner(db).ScanEpubAsync(source, "GoogleBooks");
        if (book.Id == 0) db.Books.Add(book);
        await db.SaveChangesAsync();
        return book;
    }

    [Fact]
    public async Task DifferentBooksWithTheSameFolderName_DoNotOverwriteEachOther()
    {
        // "A:B" y "A/B" son títulos distintos que dan la misma carpeta "A_B"
        var first = await ImportAsync("1.epub", "A:B", "Autora", 1, "audio uno");
        var firstHash = await BookFingerprint.ComputeAsync(first.EpubFilePath);
        var second = await ImportAsync("2.epub", "A/B", "Autora", 2, "audio dos");

        second.Id.Should().NotBe(first.Id);
        second.EpubFilePath.Should().NotBe(first.EpubFilePath);
        Path.GetFileName(Path.GetDirectoryName(second.EpubFilePath)).Should().Be("A_B (2)");
        (await BookFingerprint.ComputeAsync(first.EpubFilePath)).Should().Be(firstHash);
        (await File.ReadAllBytesAsync(first.CoverImagePath!)).Should().Equal(TestEpub.FakeJpeg(1));
        (await File.ReadAllTextAsync(first.AudioTracks.Single().FilePath)).Should().Be("audio uno");
        (await File.ReadAllTextAsync(second.AudioTracks.Single().FilePath)).Should().Be("audio dos");
    }

    [Fact]
    public async Task AFileThatNoBookKnows_IsNotOverwrittenEither()
    {
        var dir = Path.Combine(_lib.Library, "Autora", "Libro");
        Directory.CreateDirectory(dir);
        var unknown = Path.Combine(dir, "Libro.epub");
        await File.WriteAllTextAsync(unknown, "otro contenido");

        var book = await ImportAsync("1.epub", "Libro", "Autora", 1);

        book.EpubFilePath.Should().NotBe(unknown);
        (await File.ReadAllTextAsync(unknown)).Should().Be("otro contenido");
    }
}
