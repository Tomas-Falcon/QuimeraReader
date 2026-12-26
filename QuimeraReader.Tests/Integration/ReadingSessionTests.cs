using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Tests.Integration;

public class ReadingSessionTests(QuimeraApiFactory factory) : IClassFixture<QuimeraApiFactory>
{
    [Fact]
    public async Task The_same_session_sent_twice_counts_once()
    {
        var admin = await factory.AdminClientAsync();
        var bookId = await factory.WithDbAsync(async db =>
        {
            var book = new Book { Title = "Dailan Kifki", EpubFilePath = "/library/dailan.epub" };
            db.Books.Add(book);
            await db.SaveChangesAsync();
            return book.Id;
        });
        var start = new DateTime(2026, 12, 25, 22, 0, 0, DateTimeKind.Utc).AddTicks(1234567);
        object Session(DateTime startedAt) => new { BookId = bookId, StartedAt = startedAt, EndedAt = startedAt.AddMinutes(2), ActiveSeconds = 100, WordsRead = 300 };

        foreach (var startedAt in new[] { start, start, start.AddMinutes(5) })
            (await admin.PostAsJsonAsync("api/reading/sessions", Session(startedAt))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await factory.WithDbAsync(db => db.ReadingSessions.CountAsync(s => s.BookId == bookId))).Should().Be(2);
    }
}
