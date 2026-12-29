using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;

namespace QuimeraReader.Tests.Common;

/// <summary>Biblioteca temporal: carpetas library y media, y una base SQLite en archivo.</summary>
public sealed class SqliteFileLibrary : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("qr-lib-").FullName;
    public string Library => Path.Combine(Root, "library");
    public string Media => Path.Combine(Root, "media");
    public string DbPath => Path.Combine(Root, "config", "quimerareader.db");

    public SqliteFileLibrary(string mode = "MoveAndOrganize", bool createSchema = true)
    {
        foreach (var dir in new[] { Library, Media, Path.GetDirectoryName(DbPath)! }) Directory.CreateDirectory(dir);
        if (!createSchema) return;
        using var db = Db();
        db.Database.EnsureCreated();
        db.SystemSettings.AddRange(
            new SystemSetting { Key = "LibraryRootPath", Value = Library },
            new SystemSetting { Key = "IncomingScanFolder", Value = Media },
            new SystemSetting { Key = "IngestionMode", Value = mode });
        db.SaveChanges();
    }

    public AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={DbPath}").Options);

    public static EpubScannerService Scanner(AppDbContext db) =>
        new([], new HttpClient(), db, new AudioAlignmentQueue(), NullLogger<EpubScannerService>.Instance);

    public static BackupService Backup(AppDbContext db) => new(db, Scanner(db), NullLogger<BackupService>.Instance);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, true); } catch { }
    }
}
