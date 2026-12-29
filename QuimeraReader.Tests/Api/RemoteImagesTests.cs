using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Tests.Integration;

namespace QuimeraReader.Tests.Api;

public class RemoteImagesTests
{
    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("64:ff9b::808:808", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.100.1.1", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:192.168.1.10", false)]
    [InlineData("64:ff9b::7f00:1", false)]
    [InlineData("2002:7f00:1::", false)]
    public void OnlyPublicAddressesAreAllowed(string address, bool expected) =>
        RemoteImages.IsPublic(IPAddress.Parse(address)).Should().Be(expected);

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task CoversClient_NeverReachesALocalServer(string host)
    {
        using var factory = new QuimeraApiFactory();
        var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(RemoteImages.ClientName);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var download = () => RemoteImages.DownloadAsync(client, $"http://{host}:{port}/cover.jpg");
            await download.Should().ThrowAsync<HttpRequestException>();
            listener.Pending().Should().BeFalse();
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void Scanner_IsStillOnePerScope()
    {
        using var factory = new QuimeraApiFactory();
        using var scope = factory.Services.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<EpubScannerService>();
        scope.ServiceProvider.GetRequiredService<EpubScannerService>().Should().BeSameAs(scanner);
    }

    private class Body(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    // Sin Content-Length: el tope se aplica también a lo que llega de verdad
    private class Unsized(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public async Task Download_StopsAtTheLimit(int size, bool accepted)
    {
        foreach (var content in new HttpContent[] { new ByteArrayContent(new byte[size]), new Unsized(new byte[size]) })
        {
            using var client = new HttpClient(new Body(content));
            var bytes = await RemoteImages.DownloadAsync(client, "https://example.com/c.jpg", maxBytes: 100);
            (bytes != null).Should().Be(accepted);
        }
    }
}
