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

    private sealed class Answer(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri!.ToString().Should().Be("http://servidor:5000/api/health");
            return Task.FromResult(answer());
        }
    }

    private static Task<bool> Responds(Func<HttpResponseMessage> answer) => ServerAddress.RespondsAsync("http://servidor:5000/", new Answer(answer));

    [Fact]
    public async Task Only_a_real_server_counts_as_an_answer()
    {
        (await Responds(() => new(HttpStatusCode.OK))).Should().BeTrue();
        (await Responds(() => new(HttpStatusCode.NotFound))).Should().BeFalse();
        (await Responds(() => new(HttpStatusCode.OK) { Content = new StringContent("<html>router</html>", null, "text/html") })).Should().BeFalse();
        (await Responds(() => throw new HttpRequestException("sin conexión"))).Should().BeFalse();
    }
}
