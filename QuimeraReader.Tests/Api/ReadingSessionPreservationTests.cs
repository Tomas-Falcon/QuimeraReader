using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure.Identity;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Tests.Common;

namespace QuimeraReader.Tests.Api;

public class ReadingSessionPreservationTests : IDisposable
{
    private static readonly DateTime Start = new DateTime(2026, 11, 1, 20, 0, 0).AddTicks(1234567);
    private readonly SqliteFileLibrary _lib = new();
    public void Dispose() => _lib.Dispose();

    private static ReadingSession Session(int userId, int bookId, DateTime start) =>
        new() { UserId = userId, BookId = bookId, StartedAt = start, EndedAt = start.AddMinutes(10), ActiveSeconds = 600, WordsRead = 2500, StartPercentage = 0.1, EndPercentage = 0.2 };

    [Fact]
    public async Task Merge_MovesTheSessionsToTheKeptBook()
    {
        await using var db = _lib.Db();
        var user = new AppUser { UserName = "ana" };
        var keep = new Book { Title = "X" };
        var dup = new Book { Title = "X" };
        db.AddRange(user, keep, dup);
        await db.SaveChangesAsync();
        db.ReadingSessions.AddRange(Session(user.Id, keep.Id, Start), Session(user.Id, dup.Id, Start.AddDays(1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await BookDeduplicator.MergeAsync(db, keep.Id, [dup.Id]);
        await db.SaveChangesAsync();

        (await db.ReadingSessions.AsNoTracking().Select(s => s.BookId).ToListAsync()).Should().Equal(keep.Id, keep.Id);
    }

    [Fact]
    public async Task Backup_RestoresSessionsByUserName_WithoutDuplicates()
    {
        using var other = new SqliteFileLibrary();
        string json;
        await using (var db = _lib.Db())
        {
            var user = new AppUser { UserName = "ana" };
            var book = new Book { Title = "Solo con sesiones", ContentHash = "h" };
            db.AddRange(user, book);
            await db.SaveChangesAsync();
            db.ReadingSessions.Add(Session(user.Id, book.Id, Start));
            await db.SaveChangesAsync();
            json = JsonSerializer.Serialize(await SqliteFileLibrary.Backup(db).BuildManifestAsync(), BackupService.JsonOptions);
        }

        await using (var db = other.Db())
        {
            db.AddRange(new AppUser { UserName = "otro" }, new AppUser { UserName = "Ana" }, new Book { Title = "Solo con sesiones", ContentHash = "h" });
            await db.SaveChangesAsync();
        }
        for (int i = 0; i < 2; i++)
        {
            await using var db = other.Db();
            var report = await SqliteFileLibrary.Backup(db).RestoreAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)), isZip: false);
            report.Errors.Should().BeEmpty();
        }

        await using (var db = other.Db())
        {
            var session = await db.ReadingSessions.SingleAsync();
            session.UserId.Should().Be((await db.Users.SingleAsync(u => u.UserName == "Ana")).Id);
            session.StartedAt.Should().Be(Start);
            session.ActiveSeconds.Should().Be(600);
            session.WordsRead.Should().Be(2500);
            session.EndPercentage.Should().Be(0.2);
        }
    }

    [Fact]
    public async Task OldBackupWithoutSessions_StillLoads()
    {
        await using var db = _lib.Db();
        db.Books.Add(new Book { Title = "Viejo", ContentHash = "h" });
        await db.SaveChangesAsync();
        var json = """{"version":1,"books":[{"hash":"h","title":"Viejo","authors":[],"readingStatus":"Read"}],"universes":[]}""";

        var report = await SqliteFileLibrary.Backup(db).RestoreAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)), isZip: false);

        report.Errors.Should().BeEmpty();
        (await db.Books.SingleAsync()).ReadingStatus.Should().Be("Read");
    }
}
