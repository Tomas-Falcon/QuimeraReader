using FluentAssertions;
using QuimeraReader.Shared.Services;
using Xunit;

namespace QuimeraReader.Tests.Clients;

public class MediaProxyTests
{
    [Theory]
    [InlineData("http://nas:5000", "api/media/books/1/cover?v=3&w=300", "http://nas:5000/api/media/books/1/cover?v=3&w=300")]
    [InlineData("https://nas/libros/", "api/media/books/1/audio", "https://nas/libros/api/media/books/1/audio")]
    public void ServerPaths_AreForwarded(string server, string relative, string expected) =>
        MediaProxy.ResolveTarget(server, relative)!.AbsoluteUri.Should().Be(expected);

    // El token de sesión va en la petición: nada de esto puede salir hacia otro sitio ni cerrar la app
    [Theory]
    [InlineData("https://otro.example/x")]
    [InlineData("//otro.example/x")]
    [InlineData("http://nas:5001/x")]
    [InlineData("http://user@nas:5000/x")]
    [InlineData("C:Usersana%0AppData")]
    [InlineData("C:/Users/ana/cover_1.jpg")]
    [InlineData("file:///C:/Users/ana/cover_1.jpg")]
    public void AnythingElse_IsRefused(string relative) =>
        MediaProxy.ResolveTarget("http://nas:5000", relative).Should().BeNull();

    [Fact]
    public void PathsOutsideTheServerFolder_AreRefused() =>
        MediaProxy.ResolveTarget("https://nas/libros", "../otra/x").Should().BeNull();
}
