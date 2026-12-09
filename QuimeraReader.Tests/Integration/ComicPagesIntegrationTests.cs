using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Tests.Plugins;

namespace QuimeraReader.Tests.Integration;

/// <summary>Un cómic de punta a punta con la API real: subirlo, verlo como libro de páginas, leer sus páginas y guardar el progreso.</summary>
public class ComicPagesIntegrationTests : IClassFixture<QuimeraApiFactory>, IDisposable
{
    private readonly QuimeraApiFactory _factory;
    private readonly string _dir = ComicTestFiles.TempDir("qr-comic-it-");

    public ComicPagesIntegrationTests(QuimeraApiFactory factory) => _factory = factory;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private async Task<int> UploadAsync(HttpClient admin, string fileName, string? comicInfo = null)
    {
        await _factory.WithDbAsync(async db =>
        {
            var library = Path.Combine(_dir, "library");
            var setting = db.SystemSettings.FirstOrDefault(s => s.Key == "LibraryRootPath");
            if (setting == null) db.SystemSettings.Add(new SystemSetting { Key = "LibraryRootPath", Value = library });
            else setting.Value = library;
            await db.SaveChangesAsync();
        });

        var cbz = ComicTestFiles.CreateCbz(Path.Combine(_dir, "src", fileName), ["p1.png", "p2.png", "p10.png"], comicInfo);
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(await File.ReadAllBytesAsync(cbz));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);

        var response = await admin.PostAsync("api/books/upload", content);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("id").GetInt32();
    }

    [Fact]
    public async Task UploadedComic_IsServedAsPages_AndRemembersThePage()
    {
        var admin = await _factory.AdminClientAsync();
        var id = await UploadAsync(admin, "Akira 3.cbz", ComicTestFiles.MangaComicInfo);

        var book = await admin.GetFromJsonAsync<JsonElement>($"api/books/{id}");
        book.GetProperty("format").GetString().Should().Be("comic");
        book.GetProperty("reader").GetString().Should().Be("pages");
        book.GetProperty("totalPages").GetInt32().Should().Be(3);

        var manifest = await admin.GetFromJsonAsync<JsonElement>($"api/media/books/{id}/pages");
        manifest.GetProperty("pageCount").GetInt32().Should().Be(3);
        manifest.GetProperty("direction").GetString().Should().Be("rtl");

        var page = await admin.GetAsync($"api/media/books/{id}/pages/2");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        page.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        page.Headers.ETag.Should().NotBeNull();
        (await page.Content.ReadAsByteArrayAsync()).Should().Equal(ComicTestFiles.PageBytes("p10.png"), "orden natural: p1, p2, p10");

        // Con el mismo ETag el navegador no vuelve a descargar la página
        var again = new HttpRequestMessage(HttpMethod.Get, $"api/media/books/{id}/pages/2");
        again.Headers.IfNoneMatch.Add(page.Headers.ETag!);
        (await admin.SendAsync(again)).StatusCode.Should().Be(HttpStatusCode.NotModified);

        (await admin.GetAsync($"api/media/books/{id}/pages/3")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // El progreso viaja como en un EPUB: "page:N" + porcentaje
        var save = await admin.PostAsJsonAsync($"api/books/{id}/positions", new { CurrentEpubCfi = "page:2", PercentageCompleted = 66.67, ReadAt = DateTime.UtcNow });
        save.IsSuccessStatusCode.Should().BeTrue(await save.Content.ReadAsStringAsync());
        book = await admin.GetFromJsonAsync<JsonElement>($"api/books/{id}");
        book.GetProperty("currentEpubCfi").GetString().Should().Be("page:2");
    }

    [Fact]
    public async Task Epub_HasNoPages()
    {
        var admin = await _factory.AdminClientAsync();
        var id = await _factory.WithDbAsync(async db =>
        {
            var book = new Book { Title = "Un EPUB", EpubFilePath = Path.Combine(_dir, "x.epub") };
            db.Books.Add(book);
            await db.SaveChangesAsync();
            return book.Id;
        });

        (await admin.GetAsync($"api/media/books/{id}/pages")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var book = await admin.GetFromJsonAsync<JsonElement>($"api/books/{id}");
        book.GetProperty("reader").GetString().Should().Be("epub");
    }

    [Fact]
    public async Task Pages_RequireASession()
    {
        (await _factory.NewClient().GetAsync("api/media/books/1/pages/0")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task UnsupportedFormat_IsRejectedOnUpload()
    {
        var admin = await _factory.AdminClientAsync();
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent([1, 2, 3]), "file", "libro.pdf");

        var response = await admin.PostAsync("api/books/upload", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(".cbz");
    }

    [Fact]
    public async Task PluginStatus_ListsTheBuiltInComicsPlugin()
    {
        var admin = await _factory.AdminClientAsync();

        var status = await admin.GetFromJsonAsync<JsonElement>("api/settings/plugins");

        var plugins = status.GetProperty("plugins").EnumerateArray().ToList();
        plugins.Should().Contain(p => p.GetProperty("id").GetString() == "quimera.comics"
                                      && p.GetProperty("loaded").GetBoolean()
                                      && p.GetProperty("source").GetString() == "bundled");
    }
}
