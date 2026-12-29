using System.Net;
using System.Net.Http.Json;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Tests.Integration;

public class EpubLocationsTests : IDisposable
{
    private readonly QuimeraApiFactory _factory = new();
    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task OnlyValidLocationsAreSaved_AndAReaderCannotReplaceThem()
    {
        const string first = "[\"epubcfi(/6/2!/4/2,/1:0,/1:90)\",\"epubcfi(/6/4!/4/2)\"]";
        const string second = "[\"epubcfi(/6/8!/4/2)\"]";
        var admin = await _factory.AdminClientAsync();
        var (reader, _, _) = await _factory.ReaderClientAsync(admin, "lectora");
        var id = await _factory.WithDbAsync(async db =>
        {
            var book = new Book { Title = "Libro", EpubFilePath = "/library/libro.epub" };
            db.Books.Add(book);
            await db.SaveChangesAsync();
            return book.Id;
        });
        var url = $"api/Books/{id}/epub-locations";
        Task<string?> Saved() => _factory.WithDbAsync(async db => (await db.Books.FindAsync(id))!.EpubLocationsCache);

        foreach (var bad in new[] { "no es json", "{}", "[]", "[1]", "[\"<script>\"]", "\"epubcfi(/6)\"" })
            (await reader.PostAsJsonAsync(url, bad)).StatusCode.Should().Be(HttpStatusCode.BadRequest, bad);
        (await Saved()).Should().BeNull();

        (await reader.PostAsJsonAsync(url, first)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Saved()).Should().Be(first);

        (await reader.PostAsJsonAsync(url, second)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Saved()).Should().Be(first);

        (await admin.PostAsJsonAsync(url, second)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Saved()).Should().Be(second);
    }
}
