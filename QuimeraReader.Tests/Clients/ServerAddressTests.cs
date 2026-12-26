using System.Net;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Clients;

public class ServerAddressTests
{
    [Theory]
    [InlineData("192.168.1.100:5000", "http://192.168.1.100:5000/")]
    [InlineData("  https://libros.example.com ", "https://libros.example.com/")]
    [InlineData("http://servidor:5000/", "http://servidor:5000/")]
    [InlineData("http://", null)]
    [InlineData("   ", null)]
    [InlineData("http://mal escrito", null)]
    public void Normalize_completes_what_was_typed(string input, string? expected) =>
        ServerAddress.Normalize(input).Should().Be(expected);

    private sealed class Answer(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = answer(request.RequestUri!.ToString());
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Page() => new(HttpStatusCode.OK) { Content = new StringContent("<html></html>", null, "text/html") };

    private static Task<string?> Find(string url, Func<string, HttpResponseMessage> answer) => ServerAddress.FindAsync(url, new Answer(answer));

    [Fact]
    public async Task Only_a_real_server_counts_as_an_answer()
    {
        const string url = "http://servidor:5000/";
        (await Find(url, _ => new(HttpStatusCode.OK))).Should().Be(url);
        (await Find(url, _ => new(HttpStatusCode.NotFound))).Should().BeNull();
        (await Find(url, _ => Page())).Should().BeNull();
        (await Find(url, _ => throw new HttpRequestException("sin conexión"))).Should().BeNull();
    }

    [Theory]
    [InlineData("https://servidor:5000/library/")]
    [InlineData("https://servidor:5000/book/15?tab=audio/")]
    public async Task An_address_copied_from_the_browser_finds_the_server(string pasted) =>
        (await Find(pasted, asked => asked == "https://servidor:5000/api/health" ? new(HttpStatusCode.OK) : Page())).Should().Be("https://servidor:5000/");

    [Fact]
    public async Task A_server_under_a_path_keeps_it() =>
        (await Find("https://casa/libros/", asked => asked == "https://casa/libros/api/health" ? new(HttpStatusCode.OK) : Page())).Should().Be("https://casa/libros/");

    [Fact]
    public async Task A_redirect_to_https_is_what_gets_saved() =>
        (await Find("http://servidor:5000/", _ => new(HttpStatusCode.OK) { RequestMessage = new(HttpMethod.Get, "https://servidor:5000/api/health") })).Should().Be("https://servidor:5000/");
}
