using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Tests.Common;

namespace QuimeraReader.Tests.Api;

public class MigrationSnapshotTests : IDisposable
{
    private readonly SqliteFileLibrary _lib = new(createSchema: false);
    private string Backups => Path.Combine(Path.GetDirectoryName(_lib.DbPath)!, "backups");
    public void Dispose() => _lib.Dispose();

    private async Task MigrateAsync()
    {
        await using var db = _lib.Db();
        await BackupService.MigrateWithSnapshotAsync(db, NullLogger.Instance);
    }

    private async Task<string> OldDatabaseAsync()
    {
        await using var db = _lib.Db();
        var previous = db.Database.GetMigrations().Reverse().Skip(1).First();
        await db.GetService<IMigrator>().MigrateAsync(previous);
        return previous;
    }

    [Fact]
    public async Task NewDatabase_NeedsNoSnapshot()
    {
        await MigrateAsync();
        await MigrateAsync();
        Directory.Exists(Backups).Should().BeFalse();
    }

    [Fact]
    public async Task ExistingDatabase_IsCopiedBeforeMigrating_AndOtherSnapshotsAreKept()
    {
        await OldDatabaseAsync();
        Directory.CreateDirectory(Backups);
        for (int i = 1; i <= 6; i++) await File.WriteAllTextAsync(Path.Combine(Backups, $"quimerareader-2026010{i}-000000-antes-de-vaciar.db"), "");

        await MigrateAsync();

        Directory.GetFiles(Backups, "*-antes-de-vaciar.db").Should().HaveCount(6);
        Directory.GetFiles(Backups, "*-antes-de-migrar.db").Should().ContainSingle().Which.Should().Match(f => new FileInfo(f).Length > 0);
        await using var db = _lib.Db();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task IfTheCopyFails_NothingIsMigrated()
    {
        await OldDatabaseAsync();
        await File.WriteAllTextAsync(Backups, "un archivo donde iría la carpeta");

        await FluentActions.Awaiting(MigrateAsync).Should().ThrowAsync<InvalidOperationException>();

        await using var db = _lib.Db();
        (await db.Database.GetPendingMigrationsAsync()).Should().ContainSingle();
    }
}
