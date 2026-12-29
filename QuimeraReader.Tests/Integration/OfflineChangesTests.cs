using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Tests.Integration;

/// <summary>Los cambios que llegan tarde conservan la hora en que se hicieron.</summary>
public class OfflineChangesTests(QuimeraApiFactory factory) : IClassFixture<QuimeraApiFactory>
{
    private Task<int> AddBookAsync() => factory.WithDbAsync(async db =>
    {
        var book = new Book { Title = "Libro", EpubFilePath = $"/library/{Guid.NewGuid():N}.epub" };
        db.Books.Add(book);
        await db.SaveChangesAsync();
        return book.Id;
    });

    [Fact]
    public async Task A_late_status_does_not_overwrite_what_was_read_afterwards()
    {
        var admin = await factory.AdminClientAsync();
        var id = await AddBookAsync();
        var readAt = DateTime.UtcNow.AddHours(-1);
        (await admin.PostAsJsonAsync($"api/Books/{id}/positions", new { CurrentEpubCfi = "a", PercentageCompleted = 10, ReadAt = readAt })).EnsureSuccessStatusCode();
        Task<string?> StatusAsync() => factory.WithDbAsync(db => db.Set<UserBookState>().Where(s => s.BookId == id).Select(s => s.ReadingStatus).SingleAsync());

        (await admin.PutAsJsonAsync("api/Books/bulk/status", new { BookIds = new[] { id }, Status = "Unread", ChangedAt = readAt.AddHours(-1) })).EnsureSuccessStatusCode();
        (await StatusAsync()).Should().Be("Reading");

        (await admin.PutAsJsonAsync("api/Books/bulk/status", new { BookIds = new[] { id }, Status = "Read", ChangedAt = readAt.AddMinutes(1) })).EnsureSuccessStatusCode();
        (await StatusAsync()).Should().Be("Read");
    }

    [Fact]
    public async Task A_mark_made_offline_keeps_its_time()
    {
        var admin = await factory.AdminClientAsync();
        var id = await AddBookAsync();
        var madeAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        (await admin.PostAsJsonAsync($"api/Books/{id}/annotations", new { CfiRange = "x", SelectedText = "t", CreatedAt = madeAt })).EnsureSuccessStatusCode();
        (await factory.WithDbAsync(db => db.BookAnnotations.Where(a => a.BookId == id).Select(a => a.CreatedAt).SingleAsync())).Should().BeCloseTo(madeAt, TimeSpan.FromSeconds(1));
    }
}
