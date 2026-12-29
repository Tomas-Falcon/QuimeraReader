using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.API.BackgroundServices;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure.Services;

namespace QuimeraReader.Tests.Integration;

public class ScanUnfinishedFilesTests : IDisposable
{
    private readonly QuimeraApiFactory _factory = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("qr-scan-").FullName;

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private string Broken(string name, TimeSpan age)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, "no es un EPUB");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    private Task<List<ScannedSourceFile>> RowsAsync() => _factory.WithDbAsync(db => db.ScannedSourceFiles.AsNoTracking().ToListAsync());

    private async Task ScanUntilAsync(LibraryScanBackgroundService scanner, Func<List<ScannedSourceFile>, bool> done)
    {
        _factory.Services.GetRequiredService<LibraryScanState>().RequestScan();
        var clock = Stopwatch.StartNew();
        while (!done(await RowsAsync()) && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
        done(await RowsAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task FilesStillBeingCopied_AreLeftForLater_AndFailedOnesAreRetriedWhenTheyChange()
    {
        await _factory.WithDbAsync(async db =>
        {
            db.SystemSettings.RemoveRange(db.SystemSettings.Where(s => s.Key == "IncomingScanFolder"));
            await db.SaveChangesAsync();
            db.SystemSettings.Add(new SystemSetting { Key = "IncomingScanFolder", Value = _folder });
            await db.SaveChangesAsync();
        });
        var state = _factory.Services.GetRequiredService<LibraryScanState>();
        using var scanner = new LibraryScanBackgroundService(_factory.Services, NullLogger<LibraryScanBackgroundService>.Instance, state);
        var old = Broken("a-viejo.epub", TimeSpan.FromHours(1));
        var copying = Broken("b-copiando.epub", TimeSpan.Zero);
        // Su audio todavía se está copiando: el libro se lo llevaría a medias
        var withAudio = Broken("c-audio.epub", TimeSpan.FromHours(1));
        Broken("c-audio.mp3", TimeSpan.Zero);
        await scanner.StartAsync(default);

        await ScanUntilAsync(scanner, rows => rows.Any(r => r.Path == old));
        await Task.Delay(500);
        (await RowsAsync()).Select(r => r.Path).Should().Equal(old);

        // Termina la copia: se importa sin reiniciar
        File.SetLastWriteTimeUtc(copying, DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(Path.Combine(_folder, "c-audio.mp3"), DateTime.UtcNow.AddMinutes(-5));
        await ScanUntilAsync(scanner, rows => rows.Any(r => r.Path == copying) && rows.Any(r => r.Path == withAudio));

        // El que falló se reemplaza después de aquel intento: se vuelve a probar (aquí, sin esperar a que pase el tiempo)
        var longAgo = DateTime.UtcNow.AddDays(-1);
        await _factory.WithDbAsync(db => db.ScannedSourceFiles.Where(r => r.Path == old).ExecuteUpdateAsync(s => s.SetProperty(r => r.ScannedAt, longAgo)));
        await ScanUntilAsync(scanner, rows => rows.Single(r => r.Path == old).ScannedAt > longAgo.AddHours(1));
        await scanner.StopAsync(default);
    }
}
