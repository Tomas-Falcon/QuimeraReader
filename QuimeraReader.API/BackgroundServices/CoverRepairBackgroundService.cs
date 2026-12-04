using Microsoft.EntityFrameworkCore;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;

namespace QuimeraReader.API.BackgroundServices;

/// <summary>
/// Repara, de una en una, las portadas que se pidieron y no estaban en disco (las encola MediaController.GetCover,
/// que responde 404 al momento en vez de abrir el EPUB dentro de la petición). Al repararla cambia la versión de la
/// portada, así que el cliente la ve con una URL nueva la próxima vez que cargue la lista.
/// </summary>
public class CoverRepairBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly CoverRepairQueue _queue;
    private readonly ILogger<CoverRepairBackgroundService> _logger;

    public CoverRepairBackgroundService(IServiceProvider serviceProvider, CoverRepairQueue queue, ILogger<CoverRepairBackgroundService> logger)
    {
        _serviceProvider = serviceProvider;
        _queue = queue;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var bookId in _queue.DequeueAllAsync(stoppingToken))
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var repair = scope.ServiceProvider.GetRequiredService<CoverRepairService>();

                var book = await db.Books.FirstOrDefaultAsync(b => b.Id == bookId, stoppingToken);
                if (book == null) continue;
                var libraryRoot = await db.SystemSettings.Where(s => s.Key == "LibraryRootPath").Select(s => s.Value).FirstOrDefaultAsync(stoppingToken);

                var source = await repair.RepairMissingAsync(book, libraryRoot, stoppingToken);
                await db.SaveChangesAsync(stoppingToken);
                _logger.LogDebug("Portada del libro {BookId} reparada en segundo plano: {Source}", bookId, source);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No se pudo reparar la portada del libro {BookId}", bookId);
            }
        }
    }
}
