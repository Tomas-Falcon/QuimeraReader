using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.API.BackgroundServices;
using QuimeraReader.Infrastructure.Services;

namespace QuimeraReader.Tests.Integration;

public class LibraryScanRequestTests(QuimeraApiFactory factory) : IClassFixture<QuimeraApiFactory>, IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("qr-scan-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static async Task Until(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        condition().Should().BeTrue();
    }

    private Task<string?> FolderSettingAsync() => factory.WithDbAsync(db =>
        db.SystemSettings.Where(s => s.Key == "IncomingScanFolder").Select(s => (string?)s.Value).FirstOrDefaultAsync());

    [Fact]
    public async Task A_requested_scan_runs_now_and_finishes_even_with_nothing_new()
    {
        var admin = await factory.AdminClientAsync();
        var state = factory.Services.GetRequiredService<LibraryScanState>();
        using var scanner = new LibraryScanBackgroundService(factory.Services, NullLogger<LibraryScanBackgroundService>.Instance, state);
        await scanner.StartAsync(default);
        await Task.Delay(300); // ya dio su primera vuelta: ahora descansa 5 minutos

        (await admin.PostAsJsonAsync("api/books/scan", new { FolderPath = _folder })).StatusCode.Should().Be(HttpStatusCode.OK);

        await Until(() => !state.IsScanning);
        await scanner.StopAsync(default);
    }

    [Fact]
    public async Task Cancelling_keeps_the_folder_setting_and_leaves_the_rest_unimported()
    {
        var admin = await factory.AdminClientAsync();
        var state = factory.Services.GetRequiredService<LibraryScanState>();
        await File.WriteAllTextAsync(Path.Combine(_folder, "libro.epub"), "no se debe leer");
        File.SetLastWriteTimeUtc(Path.Combine(_folder, "libro.epub"), DateTime.UtcNow.AddHours(-1));

        (await admin.PostAsJsonAsync("api/books/scan", new { FolderPath = _folder })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsync("api/books/scan/cancel", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        using var scanner = new LibraryScanBackgroundService(factory.Services, NullLogger<LibraryScanBackgroundService>.Instance, state);
        await scanner.StartAsync(default);
        await Until(() => state.TotalFilesFound == 1 && !state.IsScanning);
        await Task.Delay(200);
        await scanner.StopAsync(default);

        state.FilesProcessed.Should().Be(0);
        (await FolderSettingAsync()).Should().Be(_folder);
    }
}
