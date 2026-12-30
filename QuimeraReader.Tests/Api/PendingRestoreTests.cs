using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Tests.Common;

namespace QuimeraReader.Tests.Api;

public class PendingRestoreTests : IDisposable
{
    private readonly SqliteFileLibrary _lib = new();
    public void Dispose() => _lib.Dispose();

    private async Task<BackupService.RestoreReport?> ApplyAsync()
    {
        await using var db = _lib.Db();
        return await SqliteFileLibrary.Backup(db).ApplyPendingRestoreAsync();
    }

    private async Task AddAsync(object entity)
    {
        await using var db = _lib.Db();
        db.Add(entity);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task OnlyWhatIsStillMissingStaysPending_SoDeletedNotesDoNotComeBack()
    {
        BackupService.BackupBook Saved(string hash) => new()
        {
            Hash = hash, Title = hash, Annotations = { new BackupService.BackupAnnotation { CfiRange = "epubcfi(/6/2)", SelectedText = "nota" } }
        };
        string path;
        await using (var db = _lib.Db()) path = BackupService.PendingRestorePath(db);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new BackupService.Manifest
        {
            Books = { Saved("uno"), Saved("dos") },
            Universes = { new BackupService.BackupUniverse { Name = "U", Series = { "Primera", "Segunda" } } }
        }, BackupService.JsonOptions));

        await AddAsync(new Book { Title = "uno", ContentHash = "uno", Series = new Series { Name = "Primera" } });
        (await ApplyAsync())!.AnnotationsAdded.Should().Be(1);

        await using (var db = _lib.Db()) (await db.BookAnnotations.ExecuteDeleteAsync()).Should().Be(1);
        (await ApplyAsync())!.AnnotationsAdded.Should().Be(0);

        var left = JsonSerializer.Deserialize<BackupService.Manifest>(await File.ReadAllTextAsync(path), BackupService.JsonOptions)!;
        left.Books.Should().ContainSingle().Which.Hash.Should().Be("dos");
        left.Universes.Should().ContainSingle().Which.Series.Should().Equal("Segunda");

        await AddAsync(new Book { Title = "dos", ContentHash = "dos", Series = new Series { Name = "Segunda" } });
        (await ApplyAsync())!.AnnotationsAdded.Should().Be(1);

        File.Exists(path).Should().BeFalse();
        (await ApplyAsync()).Should().BeNull();
        await using (var db = _lib.Db())
        {
            (await db.BookAnnotations.Select(a => a.Book.Title).ToListAsync()).Should().Equal("dos");
            (await db.Series.CountAsync(s => s.UniverseId != null)).Should().Be(2);
        }
    }
}
