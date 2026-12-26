using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Domain.Interfaces;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Plugins.Comics;

namespace QuimeraReader.Tests.Plugins;

/// <summary>El escáner importa un CBZ por el mismo camino que un EPUB, con los metadatos del plugin.</summary>
public sealed class ComicScannerTests : IAsyncLifetime
{
    private readonly string _root = ComicTestFiles.TempDir("qr-comic-scan-");
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private AppDbContext _db = null!;
    private string Library => Path.Combine(_root, "library");
    private string Incoming => Path.Combine(_root, "incoming");

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _db.SystemSettings.Add(new SystemSetting { Key = "LibraryRootPath", Value = Library });
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private sealed class FailingProvider : IMetadataProvider
    {
        public string ProviderName => "GoogleBooks";
        public Task<BookMetadata?> GetMetadataAsync(string query, IEnumerable<string>? isbns = null, Dictionary<string, string>? settings = null, string? authorHint = null)
            => throw new InvalidOperationException("Un cómic no debe consultar proveedores de libros al importarse");
        public Task<List<CoverCandidate>> SearchCoversAsync(string title, string? author, Dictionary<string, string>? settings = null)
            => throw new InvalidOperationException();
    }

    private EpubScannerService Scanner() => new(
        [new FailingProvider()], new HttpClient(), _db, new AudioAlignmentQueue(), NullLogger<EpubScannerService>.Instance,
        new BookFormatRegistry([new ComicBookFormatHandler(Path.Combine(_root, "cache"))]));

    [Fact]
    public async Task Cbz_WithComicInfo_IsImportedWithItsMetadata_CoverAndExtension()
    {
        var source = ComicTestFiles.CreateCbz(Path.Combine(Incoming, "akira_03.cbz"), ["001.jpg", "002.jpg", "003.jpg"], ComicTestFiles.MangaComicInfo);
        var scanner = Scanner();

        var book = await scanner.ScanEpubAsync(source, "GoogleBooks");
        _db.Books.Add(book);
        await _db.SaveChangesAsync();

        scanner.LastScanOutcome.Should().Be("Imported");
        book.Title.Should().Be("El despertar");
        book.Authors.Select(a => a.Author.Name).Should().Equal("Katsuhiro Otomo", "Steve Oliff");
        book.Series!.Name.Should().Be("Akira");
        book.SeriesVolume.Should().Be(3);
        book.Description.Should().Be("Neo-Tokio, 2019.");
        book.Isbn.Should().Be("9788411122334");
        book.TotalPages.Should().Be(3);
        book.Categories.Select(c => c.Category.Name).Should().Contain(["Ciencia ficción", "Acción", "Manga"]);
        book.ContentHash.Should().NotBeNullOrEmpty();

        // Se organiza como un EPUB (autor/saga/título) pero conserva su extensión, de la que sale el formato
        book.EpubFilePath.Should().EndWith(".cbz").And.StartWith(Library);
        File.Exists(book.EpubFilePath).Should().BeTrue();
        File.Exists(source).Should().BeFalse("en modo mover, el original se borra");
        (await File.ReadAllBytesAsync(book.CoverImagePath!)).Should().Equal(ComicTestFiles.PageBytes("001.jpg"));
    }

    [Fact]
    public async Task Cbz_WithoutComicInfo_TakesTheTitleFromTheFileName()
    {
        var source = ComicTestFiles.CreateCbz(Path.Combine(Incoming, "Mortadelo 12.cbz"), ["1.png"]);

        var book = await Scanner().ScanEpubAsync(source, "GoogleBooks");

        book.Title.Should().Be("Mortadelo 12");
        book.Authors.Should().BeEmpty();
        book.EpubFilePath.Should().EndWith(".cbz");
        book.Categories.Select(c => c.Category.Name).Should().Contain("Falta Metadatos");
    }

    [Fact]
    public async Task SameComicTwice_IsADuplicate()
    {
        var first = ComicTestFiles.CreateCbz(Path.Combine(Incoming, "a.cbz"), ["1.png", "2.png"]);
        var copyPath = Path.Combine(_root, "copia.cbz");
        File.Copy(first, copyPath);
        var scanner = Scanner();

        var book = await scanner.ScanEpubAsync(first, "GoogleBooks");
        _db.Books.Add(book);
        await _db.SaveChangesAsync();
        var again = await scanner.ScanEpubAsync(copyPath, "GoogleBooks");

        scanner.LastScanOutcome.Should().Be("Duplicate");
        again.Id.Should().Be(book.Id);
    }

    [Fact]
    public async Task Upload_UsesTheOriginalNameToDetectTheFormat()
    {
        // Las subidas llegan a un temporal: el formato sale del nombre que mandó el cliente
        var temp = ComicTestFiles.CreateCbz(Path.Combine(_root, "upload.tmp.cbr"), ["1.png"]);

        var book = await Scanner().ScanEpubAsync(temp, "GoogleBooks", "Blacksad.cbr", forceMove: true);

        book.Title.Should().Be("Blacksad");
        book.EpubFilePath.Should().EndWith(".cbr");
    }

    [Fact]
    public async Task Issues_GroupIntoOneSeries_InsideThePublishersUniverse()
    {
        // Dos números de Flash (ComicInfo con editorial) y uno de Flash: Earth-X: dos series en el universo «DC»
        string Info(string series, string number) =>
            $"<ComicInfo><Series>{series}</Series><Number>{number}</Number><Publisher>DC Comics</Publisher></ComicInfo>";
        var scanner = Scanner();
        var imported = new List<Book>();
        foreach (var (file, series, number) in new[] { ("flash-10.cbz", "Flash", "10"), ("flash-2.cbz", "Flash", "2"), ("earthx-1.cbz", "Flash: Earth-X", "1") })
        {
            var source = ComicTestFiles.CreateCbz(Path.Combine(Incoming, file), [$"{file}.png"], Info(series, number));
            var book = await scanner.ScanEpubAsync(source, "GoogleBooks");
            _db.Books.Add(book);
            await _db.SaveChangesAsync();
            imported.Add(book);
        }

        var universe = await _db.Universes.Include(u => u.Series).ThenInclude(s => s.Books).SingleAsync();
        universe.Name.Should().Be("DC");
        universe.Series.Select(s => s.Name).Should().BeEquivalentTo("Flash", "Flash: Earth-X");
        universe.Series.Single(s => s.Name == "Flash").Books.OrderBy(b => b.SeriesVolume).Select(b => b.SeriesVolume).Should().Equal(2d, 10d);
    }

    [Fact]
    public async Task VolumesAndLooseChapters_ShareTheSeries_AndTheUnitSurvivesALibraryReset()
    {
        var scanner = Scanner();
        async Task<Book> Import(string file)
        {
            var source = ComicTestFiles.CreateCbz(Path.Combine(Incoming, file), [$"{file}.png"]);
            var book = await scanner.ScanEpubAsync(source, "GoogleBooks");
            scanner.LastScanOutcome.Should().Be("Imported");
            _db.Books.Add(book);
            await _db.SaveChangesAsync();
            return book;
        }
        foreach (var file in new[] { "Naruto c003.cbz", "Naruto v04.cbz", "Naruto v03.cbz", "Naruto v05 c040.cbz", "Naruto v05 c041.cbz" }) await Import(file);

        var detail = await new QuimeraReader.API.Controllers.SeriesController(_db).GetSeriesById((await _db.Series.SingleAsync()).Id);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(((Microsoft.AspNetCore.Mvc.OkObjectResult)detail).Value);
        json.GetProperty("Books").EnumerateArray().Select(b => b.GetProperty("Title").GetString())
            .Should().Equal("Naruto v03", "Naruto v04", "Naruto c003", "Naruto v05 c040", "Naruto v05 c041");
        (await _db.Series.CountAsync()).Should().Be(1);

        await MetadataCacheService.SnapshotLibraryAsync(_db);
        var cached = await _db.BookMetadataCache.SingleAsync(c => c.Title == "Naruto v04");
        cached.SeriesNumberUnit.Should().Be("volume");
    }

    [Fact]
    public async Task FileNameRange_SetsSeriesAndFirstNumber()
    {
        var temp = ComicTestFiles.CreateCbz(Path.Combine(_root, "upload.tmp.cbr"), ["1.png"]);

        var book = await Scanner().ScanEpubAsync(temp, "GoogleBooks", "Invencible #14-19.cbr", forceMove: true);

        book.Title.Should().Be("Invencible #14-19");
        book.Series!.Name.Should().Be("Invencible");
        book.SeriesVolume.Should().Be(14);
        book.SeriesNumberUnit.Should().Be("issue");
        book.Series.Universe.Should().BeNull("sin ComicInfo no se sabe la editorial");
    }
}
