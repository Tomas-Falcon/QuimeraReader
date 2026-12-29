using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using QuimeraReader.Shared;

namespace QuimeraReader.Tests.Clients;

public class ClientLogTests
{
    public static IEnumerable<object[]> Levels() =>
    [
        [new TaskCanceledException(), LogLevel.Debug],
        [new JSDisconnectedException("cerrada"), LogLevel.Debug],
        [new HttpRequestException("sin red"), LogLevel.Debug],
        [new HttpRequestException("fallo", null, System.Net.HttpStatusCode.InternalServerError), LogLevel.Warning],
        [new IOException("disco lleno"), LogLevel.Warning]
    ];

    [Theory]
    [MemberData(nameof(Levels))]
    public void ExpectedFailuresAreDebug_TheRestWarning(Exception exception, LogLevel expected) =>
        ClientLog.LevelFor(exception).Should().Be(expected);
}
