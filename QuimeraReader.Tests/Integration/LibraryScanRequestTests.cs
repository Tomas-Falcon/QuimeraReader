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

    private async Task SetFolderAsync(string folder) => await factory.WithDbAsync(async db =>
    {
        await db.SystemSettings.Where(s => s.Key == "IncomingScanFolder").ExecuteDeleteAsync();
        db.SystemSettings.Add(new QuimeraReader.Domain.Entities.SystemSetting { Key = "IncomingScanFolder", Value = folder });
        await db.SaveChangesAsync();
    });

    [Fact]
    public async Task Asking_to_scan_a_missing_folder_says_which_one()
    {
        var admin = await factory.AdminClientAsync();
        var missing = Path.Combine(_folder, "disco-externo");

        var response = await admin.PostAsJsonAsync("api/books/scan", new { FolderPath = missing });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("error").GetString().Should().Contain(missing);
    }

    [Fact]
    public async Task A_folder_that_disappears_is_reported_keeps_its_books_and_is_scanned_when_it_returns()
    {
        var admin = await factory.AdminClientAsync();
        var state = factory.Services.GetRequiredService<LibraryScanState>();
        var folder = Path.Combine(_folder, "disco");
        await SetFolderAsync(folder);
        await factory.WithDbAsync(async db =>
        {
            db.Books.Add(new QuimeraReader.Domain.Entities.Book { Title = "En el disco", EpubFilePath = Path.Combine(folder, "a.epub") });
            await db.SaveChangesAsync();
        });
        using var scanner = new LibraryScanBackgroundService(factory.Services, NullLogger<LibraryScanBackgroundService>.Instance, state);
        await scanner.StartAsync(default);
        await Until(() => state.UnavailableFolders.Count == 1);

        var status = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>("api/books/scan/status");
        status.GetProperty("unavailableFolders")[0].GetString().Should().Be(folder);
        (await factory.WithDbAsync(db => db.Books.CountAsync(b => b.Title == "En el disco"))).Should().Be(1);

        Directory.CreateDirectory(folder);
        state.RequestScan();
        await Until(() => state.UnavailableFolders.Count == 0 && !state.IsScanning);
        await scanner.StopAsync(default);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_now_is_not_marked_as_broken()
    {
        await factory.AdminClientAsync();
        var state = factory.Services.GetRequiredService<LibraryScanState>();
        var busy = Path.Combine(_folder, "ocupado.epub");
        var broken = Path.Combine(_folder, "roto.epub");
        await File.WriteAllTextAsync(busy, "copiándose todavía");
        await File.WriteAllTextAsync(broken, "esto no es un EPUB");
        foreach (var file in new[] { busy, broken }) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        await SetFolderAsync(_folder);
        using (new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var scanner = new LibraryScanBackgroundService(factory.Services, NullLogger<LibraryScanBackgroundService>.Instance, state);
            state.FilesProcessed = 0;
            state.RequestScan();
            await scanner.StartAsync(default);
            await Until(() => state.FilesProcessed == 2 && !state.IsScanning);
            await scanner.StopAsync(default);
        }

        (await factory.WithDbAsync(db => db.ScannedSourceFiles.Where(f => f.Path == busy || f.Path == broken).Select(f => f.Path).ToListAsync()))
            .Should().Equal(broken);
    }

    [Fact]
    public void An_unreadable_subfolder_does_not_hide_the_others()
    {
        var unavailable = new List<string>();
        var files = QuimeraReader.Application.Common.FolderAccess.ListFiles("raiz", unavailable, folder => folder switch
        {
            "raiz" => (["raiz/a.epub"], ["raiz/privada", "raiz/b"]),
            "raiz/b" => (["raiz/b/b.epub"], []),
            _ => throw new UnauthorizedAccessException()
        });

        files.Should().BeEquivalentTo("raiz/a.epub", "raiz/b/b.epub");
        unavailable.Should().Equal("raiz/privada");
    }
}
