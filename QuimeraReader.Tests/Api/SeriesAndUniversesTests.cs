using System.Collections;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.API.Controllers;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;
using Xunit;

namespace QuimeraReader.Tests.Api;

/// <summary>
/// Controladores de sagas y universos contra SQLite real: algunas consultas que funcionan en memoria
/// necesitan APPLY en SQL y fallan solo en SQLite (pasó con las sugerencias y la lista de sagas).
/// </summary>
public class SeriesAndUniversesTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private AppDbContext _db = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();

        var riordan = new Author { Name = "Rick Riordan" };
        var percy = new Series { Name = "Percy Jackson" };
        var magnus = new Series { Name = "Magnus Chase" };
        _db.Books.AddRange(
            Book("El ladrón del rayo", riordan, percy, 1),
            Book("El mar de los monstruos", riordan, percy, 2),
            Book("La espada del tiempo", riordan, magnus, 1));
        await _db.SaveChangesAsync();
    }

    private static Book Book(string title, Author author, Series series, double volume)
    {
        var book = new Book { Title = title, EpubFilePath = $"/library/{title}.epub", Series = series, SeriesVolume = volume };
        book.Authors.Add(new BookAuthor { Author = author });
        return book;
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static JsonElement Json(IActionResult result) =>
        JsonSerializer.SerializeToElement(((OkObjectResult)result).Value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    [Fact]
    public async Task SeriesList_WithAuthorsAndCounts_AndAccentInsensitiveSearch()
    {
        var controller = new SeriesController(_db);

        var all = Json(await controller.GetSeries());
        all.EnumerateArray().Select(s => s.GetProperty("name").GetString()).Should().Equal("Magnus Chase", "Percy Jackson");
        all[1].GetProperty("bookCount").GetInt32().Should().Be(2);
        all[1].GetProperty("authors")[0].GetString().Should().Be("Rick Riordan");

        var found = Json(await controller.GetSeries(search: "PERCY"));
        found.GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task SeriesDetail_OrdersBooksByVolume()
    {
        var percyId = await _db.Series.Where(s => s.Name == "Percy Jackson").Select(s => s.Id).SingleAsync();
        var detail = Json(await new SeriesController(_db).GetSeriesById(percyId));

        detail.GetProperty("books").EnumerateArray().Select(b => b.GetProperty("title").GetString())
            .Should().Equal("El ladrón del rayo", "El mar de los monstruos");
    }

    [Fact]
    public async Task Suggestions_GroupSeriesOfTheSameAuthor_AndCreatingTheUniverseConsumesThem()
    {
        var universes = new UniversesController(_db);

        var suggestions = Json(await universes.GetSuggestions());
        suggestions.GetArrayLength().Should().Be(1);
        suggestions[0].GetProperty("author").GetString().Should().Be("Rick Riordan");
        var seriesIds = suggestions[0].GetProperty("series").EnumerateArray().Select(s => s.GetProperty("id").GetInt32()).ToList();
        seriesIds.Should().HaveCount(2);

        var created = await universes.Create(new UniversesController.UniverseRequest { Name = "Riordanverso", SeriesIds = seriesIds });
        created.Should().BeOfType<OkObjectResult>();

        Json(await universes.GetSuggestions()).GetArrayLength().Should().Be(0);
        var list = Json(await universes.GetUniverses());
        list[0].GetProperty("seriesCount").GetInt32().Should().Be(2);
        list[0].GetProperty("bookCount").GetInt32().Should().Be(3);
        list[0].GetProperty("seriesNames").EnumerateArray().Select(n => n.GetString()).Should().Equal("Magnus Chase", "Percy Jackson");
    }

    [Fact]
    public async Task CaseDuplicates_AreMerged_AndNewImportsReuseTheSeries()
    {
        var duplicate = new Series { Name = "PERCY JACKSON" };
        var book = new Book { Title = "La maldición del titán", EpubFilePath = "/library/x.epub", Series = duplicate, SeriesVolume = 3 };
        _db.Books.Add(book);
        await _db.SaveChangesAsync();

        var removed = await QuimeraReader.Infrastructure.Services.SeriesMaintenance.MergeCaseDuplicatesAsync(_db);

        removed.Should().Be(1);
        _db.ChangeTracker.Clear();
        (await _db.Series.CountAsync(s => s.Name.ToLower() == "percy jackson")).Should().Be(1);
        (await _db.Books.CountAsync(b => b.Series!.Name == "Percy Jackson")).Should().Be(3);

        // Un import posterior con otra capitalización reutiliza la saga existente
        var reused = await QuimeraReader.Infrastructure.Services.SeriesAssigner.FindOrCreateAsync(_db, "percy jackson");
        reused.Name.Should().Be("Percy Jackson");
    }

    [Fact]
    public async Task DeletingAUniverse_KeepsItsSeriesAndBooks()
    {
        var universes = new UniversesController(_db);
        var seriesIds = await _db.Series.Select(s => s.Id).ToListAsync();
        var created = Json(await universes.Create(new UniversesController.UniverseRequest { Name = "Riordanverso", SeriesIds = seriesIds }));

        (await universes.Delete(created.GetProperty("id").GetInt32())).Should().BeOfType<OkResult>();

        _db.ChangeTracker.Clear();
        (await _db.Series.CountAsync(s => s.UniverseId == null)).Should().Be(2);
        (await _db.Books.CountAsync()).Should().Be(3);
    }

    private Task<int> IdOf(string title) => _db.Books.Where(b => b.Title == title).Select(b => b.Id).SingleAsync();
    private Task<int> SeriesIdOf(string name) => _db.Series.Where(s => s.Name == name).Select(s => s.Id).SingleAsync();

    private async Task<Book> AddBook(string title, string series, double number, string? unit = null, string? cover = null)
    {
        var riordan = await _db.Authors.SingleAsync(a => a.Name == "Rick Riordan");
        var book = Book(title, riordan, await SeriesAssigner.FindOrCreateAsync(_db, series), number);
        book.SeriesNumberUnit = unit;
        book.CoverImagePath = cover;
        _db.Books.Add(book);
        await _db.SaveChangesAsync();
        return book;
    }

    [Fact]
    public async Task SeriesSetByHand_IsNotOverwrittenByAScan_EvenWhenItWasRemoved()
    {
        var controller = new SeriesController(_db);
        var id = await IdOf("La espada del tiempo");

        (await controller.SetBookSeries(id, new() { SeriesName = "percy  jackson", Volume = 6, NumberUnit = "volume" })).Should().BeOfType<OkObjectResult>();
        _db.ChangeTracker.Clear();
        var book = await _db.Books.Include(b => b.Series).SingleAsync(b => b.Id == id);
        (book.Series!.Name, book.SeriesVolume, book.SeriesNumberUnit).Should().Be(("Percy Jackson", 6d, "volume"));

        await controller.SetBookSeries(id, new() { SeriesName = "" });
        _db.ChangeTracker.Clear();
        book = await _db.Books.SingleAsync(b => b.Id == id);
        (await SeriesAssigner.ApplyAsync(_db, book, new QuimeraReader.Application.Common.EpubSeriesInfo("Magnus Chase", 1))).Should().BeFalse();
        (book.SeriesId, book.SeriesVolume).Should().Be((null, null));
    }

    [Fact]
    public async Task Merge_MovesTheBooks_AndTheOldNameKeepsLeadingToTheMergedSeries()
    {
        await AddBook("El último héroe", "Las crónicas de Percy Jackson", 3);
        var controller = new SeriesController(_db);

        var suggestion = Json(await controller.GetMergeSuggestions()).EnumerateArray().Should().ContainSingle().Subject;
        suggestion.GetProperty("series").EnumerateArray().Select(s => s.GetProperty("name").GetString())
            .Should().Equal("Percy Jackson", "Las crónicas de Percy Jackson");

        var keep = await SeriesIdOf("Percy Jackson");
        await controller.Merge(keep, new() { SeriesIds = { await SeriesIdOf("Las crónicas de Percy Jackson") } });

        _db.ChangeTracker.Clear();
        (await _db.Books.CountAsync(b => b.SeriesId == keep)).Should().Be(3);
        (await _db.Series.CountAsync()).Should().Be(2);
        (await SeriesAssigner.FindOrCreateAsync(_db, "las crónicas de percy jackson")).Id.Should().Be(keep);
        Json(await controller.GetMergeSuggestions()).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Rename_RemembersTheOldName_AndRefusesANameInUse()
    {
        var controller = new SeriesController(_db);
        var id = await SeriesIdOf("Magnus Chase");

        (await controller.Rename(id, new() { Name = "percy jackson" })).Should().BeOfType<ConflictObjectResult>();
        await controller.Rename(id, new() { Name = "Los dioses de Asgard" });

        _db.ChangeTracker.Clear();
        (await SeriesAssigner.FindOrCreateAsync(_db, "Magnus Chase")).Id.Should().Be(id);
    }

    [Fact]
    public async Task LooseChapters_AreGroupedInAVolume_ButAVolumeIsNot()
    {
        var volume1 = await AddBook("Tomo 1", "Manga", 1, "volume");
        var volume3 = await AddBook("Tomo 3", "Manga", 3, "volume");
        var ch10 = await AddBook("Cap 10", "Manga", 10, "chapter");
        var ch11 = await AddBook("Cap 11", "Manga", 11, "chapter");
        var controller = new SeriesController(_db);
        var id = volume1.SeriesId!.Value;

        (await controller.GroupInVolume(id, new() { BookIds = { ch10.Id, volume3.Id }, Volume = 2 })).Should().BeOfType<BadRequestObjectResult>();
        (await controller.GroupInVolume(id, new() { BookIds = { ch10.Id }, Volume = 2 })).Should().BeOfType<OkResult>();

        Json(await controller.GetSeriesById(id)).GetProperty("books").EnumerateArray().Select(b => b.GetProperty("title").GetString())
            .Should().Equal("Tomo 1", "Cap 10", "Tomo 3", "Cap 11");
        ch10.SeriesVolume.Should().Be(10);
    }

    [Fact]
    public async Task SeriesCover_IsTheFirstVolume_UnlessOneIsChosen()
    {
        var second = await AddBook("Dos", "Con portada", 2, cover: "/c/2.jpg");
        var first = await AddBook("Uno", "Con portada", 1, cover: "/c/1.jpg");
        var controller = new SeriesController(_db);
        var id = first.SeriesId!.Value;
        async Task<string?> Cover() => Json(await controller.GetSeries(search: "Con portada"))[0].GetProperty("sampleCoverUrl").GetString();

        (await Cover()).Should().Contain($"/books/{first.Id}/");
        (await controller.SetCover(id, new() { BookId = second.Id })).Should().BeOfType<OkResult>();
        (await Cover()).Should().Contain($"/books/{second.Id}/");
        (await controller.SetCover(id, new() { BookId = await IdOf("La espada del tiempo") })).Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Editions_AreLinkedBothWays_AndCanBeUnlinked()
    {
        var editions = new EditionsController(_db);
        var (a, b, c) = (await IdOf("El ladrón del rayo"), await IdOf("El mar de los monstruos"), await IdOf("La espada del tiempo"));
        async Task<int> Count(int id) => Json(await editions.Get(id)).GetArrayLength();

        await editions.Link(a, b);
        await editions.Link(c, a);
        (await Count(a), await Count(b), await Count(c)).Should().Be((2, 2, 2));

        await editions.Unlink(a);
        (await Count(a), await Count(b)).Should().Be((0, 1));
    }

    [Theory]
    [InlineData(typeof(SeriesController), nameof(SeriesController.SetBookSeries))]
    [InlineData(typeof(SeriesController), nameof(SeriesController.Merge))]
    [InlineData(typeof(SeriesController), nameof(SeriesController.GetMergeSuggestions))]
    [InlineData(typeof(SeriesController), nameof(SeriesController.GroupInVolume))]
    [InlineData(typeof(SeriesController), nameof(SeriesController.SetCover))]
    [InlineData(typeof(EditionsController), nameof(EditionsController.Link))]
    [InlineData(typeof(EditionsController), nameof(EditionsController.Unlink))]
    public void Corrections_AreAdminOnly(System.Type controller, string action) =>
        controller.GetMethod(action)!.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Should().ContainSingle(a => a.Policy == QuimeraReader.API.Security.Policies.Admin);
}
