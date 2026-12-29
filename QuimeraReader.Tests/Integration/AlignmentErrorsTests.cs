using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.API.BackgroundServices;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Tests.Common;

namespace QuimeraReader.Tests.Integration;

public class AlignmentErrorsTests(QuimeraApiFactory factory) : IClassFixture<QuimeraApiFactory>, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("qr-align-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task A_failed_alignment_shows_its_reason_and_can_be_retried()
    {
        var admin = await factory.AdminClientAsync();
        // Modo externo sin modelo: falla antes de convertir el audio, así que no hace falta FFmpeg
        await admin.PostAsJsonAsync("api/settings", new { Key = "WhisperMode", Value = "ExternalApi" });
        await admin.PostAsJsonAsync("api/settings", new { Key = "OpenAIEndpoint", Value = "http://127.0.0.1:9/v1/" });

        var epub = Path.Combine(_dir, "libro.epub");
        TestEpub.Write(epub, "Con audio", "Autora");
        var audio = Path.Combine(_dir, "libro.mp3");
        await File.WriteAllTextAsync(audio, "audio");
        var id = await factory.WithDbAsync(async db =>
        {
            var book = new Book { Title = "Con audio", EpubFilePath = epub, ProcessingStatus = "PENDING_SYNC" };
            book.AudioTracks.Add(new BookAudioTrack { FilePath = audio, FileName = "libro.mp3", TrackNumber = 1 });
            db.Books.Add(book);
            await db.SaveChangesAsync();
            return book.Id;
        });

        using var worker = new AudioAlignmentBackgroundService(factory.Services, factory.Services.GetRequiredService<AudioAlignmentQueue>(),
            NullLogger<AudioAlignmentBackgroundService>.Instance);
        await worker.StartAsync(default);
        var failed = await UntilAsync(admin, id, "ERROR");
        await worker.StopAsync(default);
        failed.GetProperty("code").GetString().Should().Be("not_configured");
        failed.GetProperty("message").GetString().Should().NotBeNullOrEmpty();
        (await admin.GetStringAsync("api/settings")).Should().NotContain("alignment-error");

        (await admin.PostAsync($"api/settings/whisper/retry?bookId={id}", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var retried = await UntilAsync(admin, id, "PENDING_SYNC");
        retried.GetProperty("code").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task The_key_never_leaves_the_server_and_the_mask_keeps_it()
    {
        const string key = "sk-test-not-real";
        var admin = await factory.AdminClientAsync();
        await admin.PostAsJsonAsync("api/settings", new { Key = "OpenAIApiKey", Value = key });

        var settings = await admin.GetFromJsonAsync<Dictionary<string, string>>("api/settings");
        settings!["OpenAIApiKey"].Should().NotBeNullOrEmpty().And.NotContain(key);
        await admin.PostAsJsonAsync("api/settings", new { Key = "OpenAIApiKey", Value = settings["OpenAIApiKey"] });

        (await factory.WithDbAsync(db => db.SystemSettings.Where(s => s.Key == "OpenAIApiKey").Select(s => s.Value).SingleAsync())).Should().Be(key);
    }

    [Fact]
    public async Task Readers_cannot_see_or_retry_alignments()
    {
        var admin = await factory.AdminClientAsync();
        var (reader, _, _) = await factory.ReaderClientAsync(admin, "lectora");
        (await reader.GetAsync("api/settings/whisper/books")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.PostAsync("api/settings/whisper/retry", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static async Task<JsonElement> UntilAsync(HttpClient client, int id, string status)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var books = await client.GetFromJsonAsync<JsonElement>($"api/settings/whisper/books?bookId={id}");
            if (books.GetArrayLength() == 1 && books[0].GetProperty("status").GetString() == status) return books[0];
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15), "debía llegar a {0}; está en {1}", status, books);
            await Task.Delay(50);
        }
    }
}
