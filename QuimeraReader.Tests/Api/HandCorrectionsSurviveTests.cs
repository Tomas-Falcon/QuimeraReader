using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Domain.Interfaces;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Tests.Common;

namespace QuimeraReader.Tests.Api;

/// <summary>Lo que el usuario corrige a mano en las sagas sobrevive a copias, vaciados, duplicados, proveedores y migraciones.</summary>
public class HandCorrectionsSurviveTests
{
    private static Book NewBook(string title, Author author)
    {
        var book = new Book { Title = title, EpubFilePath = "/x.epub", ContentHash = "hash-" + title };
        book.Authors.Add(new BookAuthor { Author = author });
        return book;
    }

    private static void Correct(AppDbContext db, Author author)
    {
        var saga = new Series { Name = "Matabot", Aliases = "Los diarios de Matabot" };
        var chapter = NewBook("Capítulo 10", author);
        (chapter.Series, chapter.SeriesVolume, chapter.SeriesNumberUnit, chapter.GroupedInVolume, chapter.SeriesEditedByUser) = (saga, 10, "chapter", 2, true);
        var cover = NewBook("Tomo 5", author);
        (cover.Series, cover.SeriesVolume, cover.EditionGroup) = (saga, 5, "g1");
        var loose = NewBook("Sin saga", author);
        (loose.SeriesEditedByUser, loose.EditionGroup) = (true, "g1");
        db.Books.AddRange(chapter, cover, loose);
        db.SaveChanges();
        saga.CoverBookId = cover.Id;
        db.SaveChanges();
    }

    private static async Task AssertCorrected(AppDbContext db)
    {
        var books = await db.Books.AsNoTracking().Include(b => b.Series).ToDictionaryAsync(b => b.Title);
        var chapter = books["Capítulo 10"];
        (chapter.Series?.Name, chapter.SeriesVolume, chapter.SeriesNumberUnit, chapter.GroupedInVolume, chapter.SeriesEditedByUser)
            .Should().Be(("Matabot", 10d, "chapter", 2d, true));
        (books["Sin saga"].SeriesId, books["Sin saga"].SeriesEditedByUser).Should().Be((null, true));
        books["Tomo 5"].EditionGroup.Should().NotBeNull().And.Be(books["Sin saga"].EditionGroup);
        var saga = (await db.Series.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        (saga.Name, saga.Aliases, saga.CoverBookId).Should().Be(("Matabot", "Los diarios de Matabot", books["Tomo 5"].Id));
    }

    // Como los deja un escaneo que no sabe nada de las correcciones
    private static async Task RescanAsync(AppDbContext db, params string[] titles)
    {
        foreach (var title in titles)
        {
            db.ChangeTracker.Clear();
            var author = await db.Authors.FirstOrDefaultAsync(a => a.Name == "Martha Wells") ?? new Author { Name = "Martha Wells" };
            var book = NewBook(title, author);
            book.Series = await SeriesAssigner.FindOrCreateAsync(db, "Los diarios de Matabot");
            book.SeriesVolume = 1;
            if (title.StartsWith("Cap")) book.SeriesNumberUnit = "chapter";
            db.Books.Add(book);
            await db.SaveChangesAsync();
        }
    }

    private static Task WipeAsync(AppDbContext db) =>
        new LibraryResetService(db, null!, null!, new LibraryScanState(), NullLogger<LibraryResetService>.Instance).WipeAsync();

    [Fact]
    public async Task Backup_BringsTheCorrectionsBack_IntoALibraryScannedAgain()
    {
        using var library = new SqliteFileLibrary();
        await using var db = library.Db();
        Correct(db, new Author { Name = "Martha Wells" });
        var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(await SqliteFileLibrary.Backup(db).BuildManifestAsync(), BackupService.JsonOptions));
        await WipeAsync(db);
        await RescanAsync(db, "Capítulo 10", "Tomo 5", "Sin saga");
        db.ChangeTracker.Clear();

        var report = await SqliteFileLibrary.Backup(db).RestoreAsync(json, isZip: false);

        (report.CorrectionsApplied, report.CorrectionsPending, report.Remaining.IsEmpty).Should().Be((3, 0, true));
        await AssertCorrected(db);
    }

    [Fact]
    public async Task AfterAReset_CorrectionsArriveWithTheirBooks_AndLaterChangesAreNotUndone()
    {
        using var library = new SqliteFileLibrary();
        await using var db = library.Db();
        Correct(db, new Author { Name = "Martha Wells" });
        var manifest = await SqliteFileLibrary.Backup(db).BuildManifestAsync();
        await WipeAsync(db);
        Directory.CreateDirectory(BackupService.BackupsDir(db));
        await BackupService.SavePendingRestoreAsync(db, manifest);
        async Task<BackupService.RestoreReport?> Pass()
        {
            db.ChangeTracker.Clear();
            return await SqliteFileLibrary.Backup(db).ApplyPendingRestoreAsync();
        }

        // Todavía no hay ningún libro: nada se crea vacío y nada se da por hecho
        (await Pass())!.CorrectionsPending.Should().Be(4, "tres libros y una portada");
        (await db.Series.CountAsync()).Should().Be(0);

        await RescanAsync(db, "Capítulo 10");
        (await Pass())!.CorrectionsPending.Should().Be(3);
        var chapter = await db.Books.Include(b => b.Series).SingleAsync();
        (chapter.Series!.Name, chapter.GroupedInVolume).Should().Be(("Matabot", 2));
        chapter.GroupedInVolume = null;
        await db.SaveChangesAsync();

        await RescanAsync(db, "Tomo 5", "Sin saga");
        (await Pass())!.Remaining.IsEmpty.Should().BeTrue();
        File.Exists(BackupService.PendingRestorePath(db)).Should().BeFalse();

        db.ChangeTracker.Clear();
        chapter = await db.Books.SingleAsync(b => b.Title == "Capítulo 10");
        chapter.GroupedInVolume.Should().BeNull("el usuario lo soltó entre dos pasadas");
        chapter.GroupedInVolume = 2;
        await db.SaveChangesAsync();
        await AssertCorrected(db);
    }

    [Fact]
    public async Task AnOldBackup_WithoutCorrections_StillLoads_AndKeepsTheCurrentOnes()
    {
        using var library = new SqliteFileLibrary();
        await using var db = library.Db();
        Correct(db, new Author { Name = "Martha Wells" });
        db.ChangeTracker.Clear();
        var old = """
            {"version":1,"books":[{"title":"Sin saga","authors":["Martha Wells"],"hash":"hash-Sin saga","seriesName":"Los diarios de Matabot","seriesVolume":3}],"universes":[]}
            """u8.ToArray();

        var report = await SqliteFileLibrary.Backup(db).RestoreAsync(new MemoryStream(old), isZip: false);

        report.MatchedByHash.Should().Be(1);
        report.Errors.Should().BeEmpty();
        await AssertCorrected(db);
    }

    [Fact]
    public async Task Deduplicating_MovesTheCorrectionsToTheBookThatStays()
    {
        using var library = new SqliteFileLibrary();
        await using var db = library.Db();
        var author = new Author { Name = "Martha Wells" };
        Correct(db, author);
        var scanned = new Series { Name = "Otra saga" };
        foreach (var dup in await db.Books.Include(b => b.Series).OrderBy(b => b.Id).ToListAsync())
        {
            var keeper = NewBook(dup.Title, author);
            (keeper.Series, keeper.SeriesVolume) = (dup.Title == "Tomo 5" ? dup.Series : scanned, 1);
            db.Books.Add(keeper);
            await db.SaveChangesAsync();
            await BookDeduplicator.MergeAsync(db, keeper.Id, new[] { dup.Id });
            await db.SaveChangesAsync();
        }
        db.Series.Remove(scanned);
        await db.SaveChangesAsync();

        (await db.Books.CountAsync()).Should().Be(3);
        await AssertCorrected(db);
    }

    [Fact]
    public async Task Deduplicator_DoesNotDeleteACorrectedBookAsAnOrphan()
    {
        using var library = new SqliteFileLibrary();
        await using var db = library.Db();
        Correct(db, new Author { Name = "Martha Wells" });

        var report = await BookDeduplicator.RunAsync(db, library.Library, apply: true, deleteOrphans: true);

        report.OrphansDeleted.Should().Be(0);
        report.MissingKeptWithUserData.Should().HaveCount(3);
    }

    private class SeriesProvider : IMetadataProvider
    {
        public string ProviderName => "GoogleBooks";
        public Task<BookMetadata?> GetMetadataAsync(string query, IEnumerable<string>? isbns = null, Dictionary<string, string>? settings = null, string? authorHint = null) =>
            Task.FromResult<BookMetadata?>(new BookMetadata { Title = query, Authors = new() { "Martha Wells" }, SeriesName = "Los diarios de Matabot" });
        public Task<List<CoverCandidate>> SearchCoversAsync(string title, string? author, Dictionary<string, string>? settings = null) => Task.FromResult(new List<CoverCandidate>());
    }

    [Fact]
    public async Task FetchingMetadata_DoesNotPutBackARemovedSeries_NorRecreateAMergedOne()
    {
        using var library = new SqliteFileLibrary();
        await using var db = library.Db();
        var author = new Author { Name = "Martha Wells" };
        Correct(db, author);
        db.Books.Add(NewBook("Nuevo", author));
        await db.SaveChangesAsync();
        var scanner = new EpubScannerService(new[] { new SeriesProvider() }, new HttpClient(), db, new AudioAlignmentQueue(), NullLogger<EpubScannerService>.Instance);

        foreach (var title in new[] { "Sin saga", "Nuevo" })
        {
            await scanner.EnrichMetadataAsync(await db.Books.Include(b => b.Series).Include(b => b.Authors).ThenInclude(a => a.Author)
                .Include(b => b.Categories).ThenInclude(c => c.Category).SingleAsync(b => b.Title == title), "GoogleBooks");
            await db.SaveChangesAsync();
        }

        (await db.Books.Include(b => b.Series).SingleAsync(b => b.Title == "Nuevo")).Series!.Name.Should().Be("Matabot");
        await AssertCorrected(db);
    }

    [Fact]
    public async Task Migration_OverADatabaseWithData_KeepsEveryValue()
    {
        using var library = new SqliteFileLibrary(createSchema: false);
        var columns = new Dictionary<string, List<string>>();
        Dictionary<string, List<string>> before;
        await using (var db = library.Db())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261223132801_AddSeriesNumberUnit");
            await db.Database.OpenConnectionAsync();
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await QueryAsync(connection, "PRAGMA foreign_keys=OFF");
            foreach (var table in await QueryAsync(connection, "SELECT name FROM sqlite_master WHERE type='table'"))
            {
                // Las del índice de búsqueda y las internas se regeneran solas
                if (table.StartsWith("sqlite_") || table.StartsWith("__EF") || table.Contains("Search") || table.Contains("FTS")) continue;
                columns[table] = await QueryAsync(connection, $"SELECT name FROM pragma_table_info('{table}')");
                var types = await QueryAsync(connection, $"SELECT type FROM pragma_table_info('{table}')");
                // Cada fila enlaza con la que tiene su mismo número en las demás tablas
                for (int row = 1; row <= 3; row++)
                    await QueryAsync(connection, $"INSERT INTO \"{table}\" ({string.Join(",", columns[table].Select(c => $"\"{c}\""))}) VALUES ({string.Join(",", types.Select(t => t == "TEXT" ? $"'2026-01-0{row} 10:00:00'" : row.ToString()))})");
            }
            columns.Should().ContainKeys("Books", "Series", "Universes", "UserBookStates", "BookAnnotations", "AspNetUsers");
            before = await DumpAsync(connection, columns);
            before.Values.Should().OnlyContain(rows => rows.Count == 3);
        }
        SqliteConnection.ClearAllPools();

        await using (var db = library.Db())
        {
            await db.Database.MigrateAsync();
            (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
            await db.Database.OpenConnectionAsync();
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            (await DumpAsync(connection, columns)).Should().BeEquivalentTo(before);
            (await QueryAsync(connection, "PRAGMA integrity_check")).Should().Equal("ok");
            (await QueryAsync(connection, "PRAGMA foreign_key_check")).Should().BeEmpty();

            var books = await db.Books.AsNoTracking().Select(b => new { b.SeriesId, b.SeriesEditedByUser, b.GroupedInVolume, b.EditionGroup }).ToListAsync();
            books.Should().HaveCount(3).And.OnlyContain(b => b.SeriesId != null && !b.SeriesEditedByUser && b.GroupedInVolume == null && b.EditionGroup == null);
        }
    }

    private static async Task<List<string>> QueryAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetValue(i).ToString())));
        return rows;
    }

    private static async Task<Dictionary<string, List<string>>> DumpAsync(SqliteConnection connection, Dictionary<string, List<string>> columns)
    {
        var dump = new Dictionary<string, List<string>>();
        foreach (var (table, names) in columns)
            dump[table] = await QueryAsync(connection, $"SELECT {string.Join(",", names.Select(c => $"\"{c}\""))} FROM \"{table}\" ORDER BY rowid");
        return dump;
    }
}
