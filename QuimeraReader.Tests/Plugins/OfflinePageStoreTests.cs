using System.Net;
using System.Net.Http.Headers;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Plugins;

/// <summary>Cómics sin conexión en Android, Windows y Desktop: las páginas del plugin guardadas en la carpeta de la app.</summary>
public sealed class OfflinePageStoreTests : IDisposable
{
    private readonly string _dir = ComicTestFiles.TempDir("qr-offline-pages-");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public int Requests;
        public int FailAt = -1;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/pages"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("""{"format":"comic","pageCount":3,"direction":"rtl","flow":null}""", System.Text.Encoding.UTF8, "application/json") });
            var page = int.Parse(path[(path.LastIndexOf('/') + 1)..]);
            if (page == FailAt) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var content = new ByteArrayContent([1, 2, 3, (byte)page]);
            content.Headers.ContentType = new MediaTypeHeaderValue(page == 1 ? "image/png" : "image/jpeg");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class FakeMediaServer : ILocalMediaServer
    {
        public string? GetUrl(string localFilePath) => File.Exists(localFilePath) ? "local/" + Path.GetFileName(localFilePath) : null;
    }

    [Fact]
    public async Task Download_SavesEveryPage_AndTheReaderGetsLocalUrls()
    {
        var server = new FakeServer();
        using var http = new HttpClient(server) { BaseAddress = new Uri("https://server/") };
        var store = new FileOfflinePageStore(_dir, new FakeMediaServer());

        (await store.GetAsync(7)).Should().BeNull();
        (await store.DownloadAsync(http, 7)).Should().BeTrue();

        var set = await store.GetAsync(7);
        set!.Manifest.PageCount.Should().Be(3);
        set.Manifest.Direction.Should().Be("rtl");
        set.Urls.Should().Equal("local/pages_7_0000.jpg", "local/pages_7_0001.png", "local/pages_7_0002.jpg");

        var before = server.Requests;
        (await store.DownloadAsync(http, 7)).Should().BeTrue();
        server.Requests.Should().Be(before, "ya está completo: no se vuelve a pedir nada");
    }

    [Fact]
    public async Task InterruptedDownload_IsNotUsable_AndResumesWithoutRefetching()
    {
        var server = new FakeServer { FailAt = 2 };
        using var http = new HttpClient(server) { BaseAddress = new Uri("https://server/") };
        var store = new FileOfflinePageStore(_dir, new FakeMediaServer());

        (await store.DownloadAsync(http, 7)).Should().BeFalse();
        (await store.GetAsync(7)).Should().BeNull("a medias no sirve para leer sin conexión");

        server.FailAt = -1;
        server.Requests = 0;
        (await store.DownloadAsync(http, 7)).Should().BeTrue();
        server.Requests.Should().Be(2, "el índice y la página que faltaba");
        (await store.GetAsync(7)).Should().NotBeNull();
    }

    [Fact]
    public async Task Delete_RemovesOnlyThatBook()
    {
        using var http = new HttpClient(new FakeServer()) { BaseAddress = new Uri("https://server/") };
        var store = new FileOfflinePageStore(_dir, new FakeMediaServer());
        await store.DownloadAsync(http, 1);
        await store.DownloadAsync(http, 10);

        await store.DeleteAsync(1);

        (await store.GetAsync(1)).Should().BeNull();
        (await store.GetAsync(10)).Should().NotBeNull();
        Directory.GetFiles(_dir, "pages_1_*").Should().BeEmpty();
    }
}
