using System.Text;
using QuimeraReader.Shared.Models;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Clients;

public sealed class OfflineStorageTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("quimera-offline-").FullName;
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    [Fact]
    public async Task Responses_survive_a_restart_and_go_away_with_the_user()
    {
        await new FileResponseCache(_directory).SetAsync("http://a/api/series", Encoding.UTF8.GetBytes("[1]"));

        var reopened = new FileResponseCache(_directory);
        Encoding.UTF8.GetString((await reopened.GetAsync("http://a/api/series"))!).Should().Be("[1]");
        (await reopened.GetAsync("http://b/api/series")).Should().BeNull();

        reopened.Clear();
        (await reopened.GetAsync("http://a/api/series")).Should().BeNull();
    }

    [Fact]
    public async Task Old_responses_make_room_for_new_ones()
    {
        var cache = new FileResponseCache(_directory, maxFiles: 10);
        for (var i = 0; i < 80; i++) await cache.SetAsync($"k{i}", [1]);
        Directory.GetFiles(_directory).Length.Should().BeLessThanOrEqualTo(50);
        (await cache.GetAsync("k79")).Should().NotBeNull();
    }

    [Fact]
    public async Task A_cover_is_served_from_disk_only_for_its_version_and_offline_any_size_will_do()
    {
        var covers = new CoverDiskCache(_directory);
        await covers.SaveAsync("api/media/books/5/cover?v=1&w=300", Jpeg);

        covers.Find("api/media/books/5/cover?v=1&w=300", offline: false).Should().NotBeNull();
        covers.Find("api/media/books/5/cover?v=2&w=300", offline: false).Should().BeNull();
        covers.Find("api/media/books/5/cover?v=1&w=600", offline: false).Should().BeNull();
        covers.Find("api/media/books/5/cover?v=1&w=600", offline: true).Should().NotBeNull();
        covers.Find("api/media/books/55/cover?v=1&w=300", offline: true).Should().BeNull();
        covers.Find("api/media/books/5/file.epub", offline: true).Should().BeNull();
    }

    [Fact]
    public async Task An_error_page_is_not_a_cover()
    {
        var covers = new CoverDiskCache(_directory);
        await covers.SaveAsync("api/media/books/5/cover?v=1", Encoding.UTF8.GetBytes("<html>login</html>"));
        Directory.GetFiles(_directory).Should().BeEmpty();
    }

    [Theory]
    [InlineData("/data/epub_1.epub", "epub", true)]
    [InlineData("", "pages", true)] // un cómic guarda páginas, no el archivo
    [InlineData("", "epub", false)] // solo audiolibro
    [InlineData(null, null, false)]
    public void A_downloaded_comic_can_be_opened_from_its_page(string? epubPath, string? reader, bool expected) =>
        OfflineCatalog.HasReadingFile(epubPath, reader).Should().Be(expected);

    [Fact]
    public void Finishing_a_book_offline_moves_it_between_lists()
    {
        Book[] storedReading = [new() { Id = 1, ReadingStatus = "Reading" }, new() { Id = 2, ReadingStatus = "Reading" }];
        Book[] storedRead = [new() { Id = 9, ReadingStatus = "Read" }];
        Book[] downloaded = [new() { Id = 1, ReadingStatus = "Read" }];
        Func<Book, bool> Status(string status) => b => OfflineCatalog.Matches(b, null, status, null, null, null);

        OfflineCatalog.Merge(storedReading, downloaded, Status("Reading")).Select(b => b.Id).Should().Equal(2);
        OfflineCatalog.Merge(storedRead, downloaded, Status("Read")).Select(b => b.Id).Should().Equal(1, 9);
    }

    [Fact]
    public void The_downloaded_list_respects_author_and_genre()
    {
        var book = new Book { Id = 1, Title = "Cadáver exquisito", Authors = ["Agustina Bazterrica"], Categories = ["Terror"] };
        OfflineCatalog.Matches(book, null, null, "agustina bazterrica", null, null).Should().BeTrue();
        OfflineCatalog.Matches(book, null, null, "Otra persona", null, null).Should().BeFalse();
        OfflineCatalog.Matches(book, null, null, null, "Romance", null).Should().BeFalse();
        OfflineCatalog.Matches(book, null, null, null, null, ["Terror", "Humor"]).Should().BeTrue();
        OfflineCatalog.Matches(book, null, null, null, null, []).Should().BeFalse();
    }

    [Fact]
    public void Pages_read_offline_survive_a_restart_with_the_latest_of_each_kind()
    {
        var path = Path.Combine(_directory, "pending.json");
        var at = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var pending = new PendingReading(path);
        pending.AddPosition(new PendingOwner("http://server/", 1), 58, new UpdatePositionRequest { CurrentEpubCfi = "a", PercentageCompleted = 3, ReadAt = at });
        pending.AddPosition(new PendingOwner("http://server/", 1), 58, new UpdatePositionRequest { CurrentAudioPosition = 40, ReadAt = at.AddMinutes(1) });
        pending.AddPosition(new PendingOwner("http://server/", 2), 58, new UpdatePositionRequest { CurrentEpubCfi = "otro usuario", ReadAt = at });
        pending.AddSession(new PendingOwner("http://server/", 1), new ReadingSessionDto(58, at, at.AddMinutes(2), 105, 396, 0, 4.1));

        var reopened = new PendingReading(path);
        var saved = reopened.Positions(new PendingOwner("http://server/", 1)).Should().ContainSingle().Subject.Request;
        (saved.CurrentEpubCfi, saved.PercentageCompleted, saved.CurrentAudioPosition, saved.ReadAt).Should().Be(("a", 3d, 40d, at.AddMinutes(1)));
        reopened.Sessions(new PendingOwner("http://server/", 1)).Should().ContainSingle().Which.Data.ActiveSeconds.Should().Be(105);
    }

    [Fact]
    public void Sending_an_old_position_does_not_drop_the_one_saved_meanwhile()
    {
        var pending = new PendingReading(null);
        pending.AddPosition(new PendingOwner("http://server/", 1), 58, new UpdatePositionRequest { CurrentEpubCfi = "a" });
        var sending = pending.Positions(new PendingOwner("http://server/", 1)).Single();
        pending.AddPosition(new PendingOwner("http://server/", 1), 58, new UpdatePositionRequest { CurrentEpubCfi = "b" });

        pending.Remove(sending);

        pending.Positions(new PendingOwner("http://server/", 1)).Single().Request.CurrentEpubCfi.Should().Be("b");
    }
}
