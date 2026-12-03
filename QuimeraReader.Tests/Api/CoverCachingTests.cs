using System.Net.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.API.Controllers;
using QuimeraReader.API.Security;
using QuimeraReader.Application.Common;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Domain.Interfaces;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Tests.Common;
using SkiaSharp;

namespace QuimeraReader.Tests.Api;

public class CoverCachingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qr-thumbs-" + Guid.NewGuid().ToString("N"));

    public CoverCachingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(new SKColor(180, 40, 60));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private CoverThumbnailService Thumbnails() => new(Path.Combine(_root, "cache"), NullLogger<CoverThumbnailService>.Instance);

    private class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("Sin red en los tests");
    }

    // ---- Miniaturas ----

    [Fact]
    public void Thumbnail_IsResizedToTheRequestedWidth_KeepingAspect_AsWebp()
    {
        var thumb = CoverThumbnailService.CreateThumbnail(Jpeg(900, 1350), 300);

        thumb.Should().NotBeNull();
        thumb!.Value.Width.Should().Be(300);
        thumb.Value.Height.Should().Be(450);
        thumb.Value.Extension.Should().Be(".webp");
        CoverRepairService.ImageExtension(thumb.Value.Bytes).Should().Be(".webp");
    }

    [Fact]
    public void Thumbnail_NeverUpscalesASmallCover()
    {
        var thumb = CoverThumbnailService.CreateThumbnail(Jpeg(180, 270), 600);

        thumb!.Value.Width.Should().Be(180);
        thumb.Value.Height.Should().Be(270);
    }

    [Fact]
    public void Thumbnail_OfSomethingThatIsNotAnImage_IsNull()
    {
        CoverThumbnailService.CreateThumbnail(new byte[2048], 300).Should().BeNull();
    }

    [Fact]
    public async Task Thumbnail_IsCachedOnDiskPerVersion_AndOldVersionsAreDeleted()
    {
        var source = Path.Combine(_root, "cover.jpg");
        await File.WriteAllBytesAsync(source, Jpeg(800, 1200));
        var service = Thumbnails();

        service.TryGetCached(1234, 5, 300).Should().BeNull();
        var first = await service.GetOrCreateAsync(1234, 5, 300, source);

        first.Should().NotBeNull();
        File.Exists(first).Should().BeTrue();
        Path.GetFileName(first).Should().Be("1234-5-300.webp");
        service.TryGetCached(1234, 5, 300).Should().Be(first);

        var second = await service.GetOrCreateAsync(1234, 6, 300, source);
        File.Exists(second).Should().BeTrue();
        File.Exists(first).Should().BeFalse("una portada nueva deja obsoletas las miniaturas de la anterior");
    }

    [Fact]
    public async Task Thumbnail_ConcurrentRequests_ShareOneGeneration()
    {
        var source = Path.Combine(_root, "cover.jpg");
        await File.WriteAllBytesAsync(source, Jpeg(800, 1200));
        var service = Thumbnails();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.GetOrCreateAsync(7, 1, 200, source)));

        results.Distinct().Should().ContainSingle();
        Directory.GetFiles(Path.GetDirectoryName(results[0])!).Should().ContainSingle();
    }

    // ---- Versión de la portada ----

    [Fact]
    public void CoverUrls_CarryTheVersion_AndOnlyAllowedWidths()
    {
        CoverUrls.For(12, 34).Should().Be("api/media/books/12/cover?v=34");
        CoverUrls.For(12, 34, 300).Should().Be("api/media/books/12/cover?v=34&w=300");
        CoverUrls.Sample(null, new Dictionary<int, long>()).Should().BeNull();
        CoverUrls.Sample(5, new Dictionary<int, long> { [5] = 9 }).Should().Be("api/media/books/5/cover?v=9&w=300");
        CoverUrls.IsAllowedWidth(300).Should().BeTrue();
        CoverUrls.IsAllowedWidth(301).Should().BeFalse();
    }

    [Fact]
    public async Task CoverVersion_ChangesWhenTheCoverPathChanges_ButNotForOtherEdits()
    {
        using var db = TestDbContextFactory.CreateInMemoryDbContext();
        var book = new Book { Title = "Libro", EpubFilePath = "x.epub", CoverImagePath = "/lib/a/cover.jpg" };
        db.Books.Add(book);
        await db.SaveChangesAsync();
        var v1 = book.CoverVersion;
        v1.Should().BeGreaterThan(0);

        book.Title = "Otro título";
        book.PercentageCompleted = 40;
        await db.SaveChangesAsync();
        book.CoverVersion.Should().Be(v1);

        book.CoverImagePath = "/lib/a/cover.png";
        await db.SaveChangesAsync();
        book.CoverVersion.Should().BeGreaterThan(v1);
    }

    [Fact]
    public void MarkCoverChanged_AlwaysIncreasesTheVersion()
    {
        var book = new Book { CoverVersion = long.MaxValue - 10 };
        book.MarkCoverChanged();
        book.CoverVersion.Should().Be(long.MaxValue - 9);
    }

    // ---- Cola de reparación ----

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task RepairQueue_DeduplicatesAndWaitsBeforeRetryingTheSameBook()
    {
        var time = new ManualTime();
        var queue = new CoverRepairQueue(time);

        queue.TryEnqueue(42).Should().BeTrue();
        queue.TryEnqueue(42).Should().BeFalse("ya está en cola");

        using var cts = new CancellationTokenSource();
        await foreach (var id in queue.DequeueAllAsync(cts.Token))
        {
            id.Should().Be(42);
            break;
        }

        queue.TryEnqueue(42).Should().BeFalse("se acaba de intentar");
        time.Now = time.Now.AddHours(2);
        queue.TryEnqueue(42).Should().BeTrue();
    }

    [Fact]
    public async Task RepairMissing_EpubWithoutCover_ClearsTheDeadLocalPath()
    {
        var epub = Path.Combine(_root, "lib", "Autor", "Libro", "Libro.epub");
        Directory.CreateDirectory(Path.GetDirectoryName(epub)!);
        TestEpub.Write(epub, "Libro", "Autor", cover: null);
        var book = new Book { Id = 3, Title = "Libro", EpubFilePath = epub, CoverImagePath = Path.Combine(_root, "gone", "cover.jpg") };
        var service = new CoverRepairService(null!, new NoHttp(), Array.Empty<IMetadataProvider>(), NullLogger<CoverRepairService>.Instance);

        var source = await service.RepairMissingAsync(book, Path.Combine(_root, "lib"));

        source.Should().Be(CoverRepairService.Source.None);
        book.CoverImagePath.Should().BeNull("así el libro pasa a 'sin portada' y deja de pedirse");
    }

    // ---- Endpoint ----

    private MediaController Controller(QuimeraReader.Infrastructure.AppDbContext db) =>
        new(db, null!, new ApiKeyAuth(null)) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private CoverRepairService Repair(QuimeraReader.Infrastructure.AppDbContext db) =>
        new(db, new NoHttp(), Array.Empty<IMetadataProvider>(), NullLogger<CoverRepairService>.Instance);

    [Fact]
    public async Task GetCover_WithoutCover_Is404NoStore()
    {
        using var db = TestDbContextFactory.CreateInMemoryDbContext();
        db.Books.Add(new Book { Id = 1, Title = "Sin portada", EpubFilePath = "x.epub" });
        await db.SaveChangesAsync();
        var controller = Controller(db);
        var queue = new CoverRepairQueue();

        var result = await controller.GetCover(1, null, null, Thumbnails(), queue, Repair(db), CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Fact]
    public async Task GetCover_MissingFile_Is404Fast_AndQueuesTheRepair()
    {
        using var db = TestDbContextFactory.CreateInMemoryDbContext();
        db.Books.Add(new Book { Id = 2, Title = "Perdida", EpubFilePath = "x.epub", CoverImagePath = Path.Combine(_root, "nope.jpg") });
        await db.SaveChangesAsync();
        var queue = new CoverRepairQueue();

        var result = await Controller(db).GetCover(2, null, null, Thumbnails(), queue, Repair(db), CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        queue.TryEnqueue(2).Should().BeFalse("ya quedó encolada por la petición");
    }

    [Fact]
    public async Task GetCover_CurrentVersion_IsImmutableThumbnail_OldVersionIsRevalidated()
    {
        var cover = Path.Combine(_root, "cover.jpg");
        await File.WriteAllBytesAsync(cover, Jpeg(600, 900));
        using var db = TestDbContextFactory.CreateInMemoryDbContext();
        var book = new Book { Id = 4, Title = "Con portada", EpubFilePath = "x.epub", CoverImagePath = cover };
        db.Books.Add(book);
        await db.SaveChangesAsync();
        var thumbnails = Thumbnails();

        var controller = Controller(db);
        var result = await controller.GetCover(4, book.CoverVersion, 300, thumbnails, new CoverRepairQueue(), Repair(db), CancellationToken.None);

        var file = result.Should().BeOfType<PhysicalFileResult>().Subject;
        file.ContentType.Should().Be("image/webp");
        file.EntityTag.Should().NotBeNull();
        controller.Response.Headers.CacheControl.ToString().Should().Be("public, max-age=31536000, immutable");

        var stale = Controller(db);
        await stale.GetCover(4, book.CoverVersion - 1, null, thumbnails, new CoverRepairQueue(), Repair(db), CancellationToken.None);
        stale.Response.Headers.CacheControl.ToString().Should().Be("public, no-cache");
    }

    [Fact]
    public async Task GetCover_UnknownWidth_IsRejected()
    {
        using var db = TestDbContextFactory.CreateInMemoryDbContext();
        var result = await Controller(db).GetCover(1, 1, 123, Thumbnails(), new CoverRepairQueue(), Repair(db), CancellationToken.None);
        result.Should().BeOfType<BadRequestObjectResult>();
    }
}
