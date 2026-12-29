using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http.Json;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Models;
using QuimeraReader.Shared.Services;
using QuimeraReader.Desktop.Data;

namespace QuimeraReader.Desktop.Services;

public class DesktopOfflineSyncWorker : IOfflineSyncWorker
{
    private readonly ILogger<DesktopOfflineSyncWorker> _logger;
    private readonly INetworkStateService _networkState;
    private readonly IServiceProvider _serviceProvider;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private bool _isSyncing;

    public DesktopOfflineSyncWorker(ILogger<DesktopOfflineSyncWorker> logger, INetworkStateService networkState, IServiceProvider serviceProvider)
    {
        _logger = logger;
        _networkState = networkState;
        _serviceProvider = serviceProvider;
    }

    public bool IsSyncing => _isSyncing;

    public async Task SyncNowAsync()
    {
        if (_networkState.IsOffline) return;
        if (!await _syncLock.WaitAsync(0)) return;

        try
        {
            _isSyncing = true;
            _logger.LogInformation("Iniciando sincronización offline en Desktop...");

            using var scope = _serviceProvider.CreateScope();
            var httpClient = scope.ServiceProvider.GetRequiredService<HttpClient>();
            var bookService = scope.ServiceProvider.GetRequiredService<IBookService>();
            var localRepo = scope.ServiceProvider.GetRequiredService<ILocalBookRepository>();
            var pages = scope.ServiceProvider.GetService<IOfflinePageStore>();
            var dbContext = scope.ServiceProvider.GetRequiredService<DesktopLocalAppDbContext>();
            
            await localRepo.EnsureCreatedAsync();
            // Lo leído sin conexión, antes de pedir nada: así lo que se baje ya lo tiene en cuenta
            await scope.ServiceProvider.GetRequiredService<PendingReadingSender>().FlushAsync();

            // 0. SYNC LOGS: Push local logs to Server
            try
            {
                var localLogs = await dbContext.ClientLogs.ToListAsync();
                if (localLogs.Any())
                {
                    httpClient = scope.ServiceProvider.GetRequiredService<HttpClient>();
                    var logDtos = localLogs.Select(l => new QuimeraReader.Shared.Models.ClientLogDto 
                    { 
                        Level = l.Level, Message = l.Message, Exception = l.Exception, CreatedAt = l.CreatedAt 
                    }).ToList();
                    
                    var response = await httpClient.PostAsJsonAsync("api/Logs", logDtos);
                    if (response.IsSuccessStatusCode)
                    {
                        dbContext.ClientLogs.RemoveRange(localLogs);
                        await dbContext.SaveChangesAsync();
                        _logger.LogInformation("Sincronizados {Count} logs con el servidor.", localLogs.Count);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error syncing logs: " + ex.Message);
            }

            // 1. PUSH: Local -> Server
            var localBooks = await localRepo.GetOfflineBooksAsync();
            QuimeraReader.Shared.Models.PaginatedResult<QuimeraReader.Shared.Models.Book>? paginatedBooks = null;
            try 
            {
                httpClient = scope.ServiceProvider.GetRequiredService<HttpClient>();
                var response = await httpClient.GetAsync("api/Books?page=1&pageSize=10000&isAvailableOffline=true");
                if (!response.IsSuccessStatusCode) 
                {
                    _logger.LogWarning("API failed with status {Status}. Aborting sync to prevent deletion.", response.StatusCode);
                    return;
                }
                paginatedBooks = await response.Content.ReadFromJsonAsync<QuimeraReader.Shared.Models.PaginatedResult<QuimeraReader.Shared.Models.Book>>();
            } 
            catch (Exception ex) 
            {
                _logger.LogError(ex, "Network error during sync pull. Aborting sync.");
                return;
            }

            if (paginatedBooks == null || paginatedBooks.Data == null) return;
            var serverBooks = paginatedBooks.Data;

            foreach (var localBook in localBooks)
            {
                var serverBook = serverBooks.FirstOrDefault(b => b.Id == localBook.Id);
                if (serverBook == null)
                {
                    try {
                        serverBook = await bookService.GetBookAsync(localBook.Id);
                    } catch (Exception ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Pedir el libro al servidor al sincronizar"); }
                }

                if (serverBook != null)
                {
                    if (ProgressSync.ShouldPushLocalProgress(localBook, serverBook))
                    {
                        try
                        {
                            if (!await ProgressSync.PushLocalProgressAsync(httpClient, localBook))
                            {
                                _logger.LogInformation("El servidor tiene un progreso más reciente para el libro {Id}; no se sube el local", localBook.Id);
                                continue;
                            }
                            _logger.LogInformation("Push completado para libro {Id}", localBook.Id);
                            
                            serverBook.CurrentEpubCfi = localBook.CurrentEpubCfi;
                            serverBook.CurrentAudioPosition = localBook.CurrentAudioPosition;
                            serverBook.CurrentAudioTrackNumber = localBook.CurrentAudioTrackNumber;
                            serverBook.PercentageCompleted = localBook.PercentageCompleted;
                            serverBook.LastReadAt = localBook.LastReadAt;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error al hacer PUSH del progreso local del libro {Id}", localBook.Id);
                        }
                    }
                }
            }

            // 1.5 PUSH: Sync Annotations
            var queuedAnnotations = await localRepo.GetQueuedAnnotationsAsync();
            foreach (var ann in queuedAnnotations)
            {
                try
                {
                    var payload = new { CfiRange = ann.CfiRange, SelectedText = ann.SelectedText, ColorHex = ann.ColorHex, Note = ann.Note };
                    var response = await httpClient.PostAsJsonAsync($"api/Books/{ann.BookId}/annotations", payload);
                    if (response.IsSuccessStatusCode)
                    {
                        await localRepo.RemoveQueuedAnnotationAsync(ann.Id);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Failed to sync queued annotation {ann.Id}");
                }
            }

            // 2. DELETE: Local books no longer available offline
            var offlineBooks = serverBooks.Where(b => b.IsAvailableOffline).ToList();
            var offlineBooksIds = offlineBooks.Select(b => b.Id).ToHashSet();
            
            var booksToDelete = localBooks.Where(b => !offlineBooksIds.Contains(b.Id)).ToList();
            foreach (var b in booksToDelete)
            {
                try
                {
                    if (!string.IsNullOrEmpty(b.LocalEpubPath) && File.Exists(b.LocalEpubPath)) File.Delete(b.LocalEpubPath);
                    if (!string.IsNullOrEmpty(b.LocalCoverPath) && File.Exists(b.LocalCoverPath)) File.Delete(b.LocalCoverPath);
                    if (!string.IsNullOrEmpty(b.LocalAudioPath) && File.Exists(b.LocalAudioPath)) File.Delete(b.LocalAudioPath);
                    foreach (var track in b.AudioTracks)
                    {
                        if (!string.IsNullOrEmpty(track.LocalPath) && File.Exists(track.LocalPath)) File.Delete(track.LocalPath);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error eliminando archivos locales para el libro {Id}", b.Id);
                }
                if (pages != null) await pages.DeleteAsync(b.Id);
                await localRepo.DeleteBookAsync(b.Id);
                _logger.LogInformation("Eliminado localmente libro {Id} porque ya no está offline.", b.Id);
            }

            // 3. PULL: Server -> Local
            httpClient = scope.ServiceProvider.GetRequiredService<HttpClient>();

            foreach (var book in offlineBooks)
            {
                // Un cómic (u otro libro de páginas): se guardan las páginas que sirve su plugin, no el archivo
                if (book.HasEpub && book.OfflinePages && pages != null)
                {
                    try { await pages.DownloadAsync(httpClient, book.Id); }
                    catch (Exception ex) { _logger.LogWarning(ex, "No se pudieron guardar las páginas del libro {Id}", book.Id); }
                }

                // Un EPUB se descarga entero; un cómic no (el archivo sin su plugin no se puede leer): se guardan sus páginas
                var localEpub = book.IsPageBook ? book.EpubUrl : await DownloadFileAsync(httpClient, book.EpubUrl, $"epub_{book.Id}.epub");
                if (localEpub != book.EpubUrl) book.LocalEpubPath = localEpub;
                
                var localCover = await DownloadFileAsync(httpClient, book.CoverUrl, $"cover_{book.Id}.jpg");
                if (localCover != book.CoverUrl) book.LocalCoverPath = localCover;

                var localAudio = await DownloadFileAsync(httpClient, book.AudioUrl, $"audio_{book.Id}.mp3");
                if (localAudio != book.AudioUrl) book.LocalAudioPath = localAudio;

                foreach (var track in OfflineAudio.ExtraTracks(book))
                {
                    var trackUrl = OfflineAudio.TrackServerPath(book.Id, track.TrackNumber);
                    var localTrack = await DownloadFileAsync(httpClient, trackUrl, OfflineAudio.LocalFileName(book.Id, track));
                    if (localTrack != trackUrl) track.LocalPath = localTrack;
                }

                await localRepo.SaveBookAsync(book);

                try {
                    var syncMapStr = await bookService.GetSyncMapAsync(book.Id);
                    if (!string.IsNullOrEmpty(syncMapStr)) {
                        var existingMap = await dbContext.Books.Include(b => b.SyncMap).FirstOrDefaultAsync(b => b.Id == book.Id);
                        if (existingMap != null) {
                            if (existingMap.SyncMap == null) existingMap.SyncMap = new QuimeraReader.Domain.Entities.SyncMap { BookId = book.Id, SyncMapJson = syncMapStr };
                            else existingMap.SyncMap.SyncMapJson = syncMapStr;
                            await dbContext.SaveChangesAsync();
                        }
                    }
                } catch (Exception ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Guardar el mapa de sincronización"); }

                try {
                    var serverAnnotations = await bookService.GetAnnotationsAsync(book.Id);
                    if (serverAnnotations != null && serverAnnotations.Any()) {
                        await localRepo.SyncAnnotationsAsync(book.Id, serverAnnotations);
                    }
                } catch (Exception ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Traer las anotaciones"); }
            }
            
            await scope.ServiceProvider.GetRequiredService<OfflineWarmup>().RunAsync();
            _logger.LogInformation("Sincronización offline completada.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error durante la sincronización offline.");
        }
        finally
        {
            _isSyncing = false;
            _syncLock.Release();
        }
    }

    private async Task<string> DownloadFileAsync(HttpClient httpClient, string serverPath, string localFileName)
    {
        if (string.IsNullOrEmpty(serverPath)) return serverPath;
        if (serverPath.StartsWith(DesktopStorage.AppDataDirectory)) return serverPath;

        var localPath = Path.Combine(DesktopStorage.AppDataDirectory, localFileName);
        if (File.Exists(localPath))
        {
            var existingInfo = new FileInfo(localPath);
            if (existingInfo.Length > 0) return localPath;
            try { File.Delete(localPath); } catch (Exception ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Comprobar el archivo ya descargado"); }
        }

        var tempPath = localPath + ".tmp";
        try
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
            using var response = await httpClient.GetAsync(serverPath, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
            if (response.IsSuccessStatusCode)
            {
                await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await response.Content.CopyToAsync(fs);
                    await fs.FlushAsync();
                }

                var tempInfo = new FileInfo(tempPath);
                if (tempInfo.Length > 0)
                {
                    File.Move(tempPath, localPath, overwrite: true);
                    return localPath;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error descargando archivo {Path}", serverPath);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (Exception ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Borrar la descarga temporal"); }
        }
        return serverPath; 
    }
}
