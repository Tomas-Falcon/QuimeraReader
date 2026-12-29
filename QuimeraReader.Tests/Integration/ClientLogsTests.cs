using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace QuimeraReader.Tests.Integration;

public class ClientLogsTests : IDisposable
{
    private readonly QuimeraApiFactory _factory = new();
    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task ClientLogs_AreTruncated_AndCannotForgeLines()
    {
        var admin = await _factory.AdminClientAsync();
        var marker = Guid.NewGuid().ToString("N");
        var response = await admin.PostAsJsonAsync("api/logs", new[]
        {
            new { Level = "Info\r\nX", Message = marker + "\r\n[Error] falso " + new string('a', 10_000), Exception = new string('b', 50_000), CreatedAt = DateTime.UtcNow }
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var logs = (await admin.GetFromJsonAsync<JsonElement>("api/logs?limit=1000")).GetProperty("logs");
        var log = logs.EnumerateArray().Single(l => l.GetProperty("message").GetString()!.StartsWith(marker));
        log.GetProperty("level").GetString().Should().NotContainAny("\r", "\n");
        log.GetProperty("message").GetString().Should().NotContainAny("\r", "\n");
        log.GetProperty("message").GetString()!.Length.Should().BeLessThan(4100);
        log.GetProperty("exception").GetString()!.Length.Should().BeLessThan(16100);
    }
}
